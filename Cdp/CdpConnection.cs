using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Photino.Mcp.Cdp;

/// <summary>
///     A JSON-RPC-over-WebSocket connection to one DevTools target.
/// </summary>
/// <remarks>
///     <para>
///         The protocol is spoken directly, over <see cref="ClientWebSocket" />, instead of through an
///         automation library. WebView2 ships whatever Chromium the machine already has, and the
///         commands this server needs are stable while the wrappers are version-pinned to specific
///         Chromium builds.
///     </para>
///     <para>
///         One receive loop owns the only reader on the socket. Replies are correlated to the request
///         waiting for them by the protocol's <c>id</c> field; everything carrying a <c>method</c> is an
///         event. The loop never throws: a connection that dies takes the pending calls down with a
///         <see cref="CdpException" />, but a malformed frame or a misbehaving event handler must not
///         kill the loop that the next call depends on.
///     </para>
/// </remarks>
public sealed class CdpConnection : ICdpConnection
{
    /// <summary>
    ///     Ceiling for one inbound message. A screenshot result arrives as a single WebSocket message,
    ///     so this has to be generous; beyond it the payload is dropped instead of being buffered until
    ///     the server runs out of memory, and the waiting call fails on its own timeout.
    /// </summary>
    private const int MaxMessageBytes = 128 * 1024 * 1024;

    private const string SocketClosedMessage = "the DevTools socket closed";

    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private readonly ClientWebSocket _socket;
    private int _closed;
    private long _lastRequestId;
    private Task? _receiveLoop;

    private CdpConnection(CdpTarget target, ClientWebSocket socket)
    {
        Target = target;
        _socket = socket;
    }

    /// <summary>
    ///     How long one command may stay unanswered before it is abandoned.
    /// </summary>
    /// <remarks>
    ///     A page stuck in a long script never replies, and a tool call has to fail with a readable
    ///     message rather than hang the caller forever. The default matches the longest interaction a
    ///     normal page load needs, with room to spare.
    /// </remarks>
    public TimeSpan CommandTimeout { get; set; } = DefaultCommandTimeout;

    /// <inheritdoc />
    public CdpTarget Target { get; }

    /// <inheritdoc />
    public event Action<string, JsonElement>? EventReceived;

    /// <inheritdoc />
    /// <remarks>
    ///     The wait is bounded by <see cref="CommandTimeout" /> so that a wedged renderer cannot wedge the
    ///     tool call that is driving it. Cancelling the caller's token cancels the call only; the
    ///     connection stays usable.
    /// </remarks>
    /// <exception cref="CdpException">
    ///     The browser rejected the command, the socket is unusable, or no answer arrived in time.
    /// </exception>
    public Task<JsonElement> SendAsync(string method, CancellationToken cancellationToken = default) =>
        SendRequestAsync(method, null, cancellationToken);

    public Task<JsonElement> SendAsync<T>(string method, T parameters, JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return SendRequestAsync(method,
            writer => JsonSerializer.Serialize(writer, parameters, typeInfo), cancellationToken);
    }

    // writeParameters writes the complete params value (normally one object through the generated
    // serializer). BuildRequest only supplies the property name, so the two writers never nest.
    private async Task<JsonElement> SendRequestAsync(string method, Action<Utf8JsonWriter>? writeParameters,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (Volatile.Read(ref _closed) != 0)
            throw new CdpException("The DevTools connection is already closed.");

        var id = Interlocked.Increment(ref _lastRequestId);
        var payload = BuildRequest(id, method, writeParameters);
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = pending;

        var timeout = CommandTimeout > TimeSpan.Zero ? CommandTimeout : DefaultCommandTimeout;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            // Closing can happen between the check above and the registration; without this the call
            // would sit until the timeout instead of reporting that the socket is gone.
            if (Volatile.Read(ref _closed) != 0)
            {
                _pending.TryRemove(id, out _);
                _ = pending.Task.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw new CdpException($"Could not send '{method}': {SocketClosedMessage}.");
            }

            await SendFrameAsync(payload, deadline.Token).ConfigureAwait(false);
            return await pending.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Release the slot before throwing: the reply may still arrive and must not fault an
            // unobserved task.
            pending.TrySetCanceled();
            throw new CdpException(
                $"'{method}' did not answer within {timeout.TotalSeconds:0.#}s; the page or the browser is not responding.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>
    ///     Closes the connection. Safe to call twice, and safe to call while a command is in flight.
    /// </summary>
    /// <remarks>
    ///     The caller's pending commands are failed immediately rather than being left to their
    ///     timeouts, because a tool that is waiting for an answer has to learn that the page is gone.
    /// </remarks>
    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;

        FailPending(SocketClosedMessage);
        await SendCloseFrameAsync().ConfigureAwait(false);
        await WaitForReceiveLoopAsync().ConfigureAwait(false);
        _socket.Dispose();
    }

    /// <summary>
    ///     Closes the connection and waits for the receive loop to stop.
    /// </summary>
    /// <remarks>
    ///     Waiting matters for test harnesses: a renderer that is still delivering events while the
    ///     process shuts down would otherwise surface as unobserved exceptions. The socket is the only
    ///     member holding an OS handle, so the semaphore and the token source are left to the collector.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);

        if (_receiveLoop is { } loop)
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"The receive loop ended with '{ex.Message}'.");
            }
    }

    /// <summary>
    ///     Attaches to the target's DevTools WebSocket.
    /// </summary>
    /// <exception cref="CdpException">
    ///     The target's URL is not a WebSocket URL, or the socket could not be opened.
    /// </exception>
    public static async Task<CdpConnection> ConnectAsync(CdpTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (!Uri.TryCreate(target.WebSocketDebuggerUrl, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeWs && endpoint.Scheme != Uri.UriSchemeWss)
            throw new CdpException($"'{target.WebSocketDebuggerUrl}' is not a WebSocket URL.");

        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            socket.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            socket.Dispose();
            throw new CdpException($"Could not connect to the DevTools socket of target {target}: {ex.Message}");
        }

        var connection = new CdpConnection(target, socket);
        connection._receiveLoop = connection.RunReceiveLoopAsync(connection._lifetime.Token);
        return connection;
    }

    /// <summary>
    ///     Serialises one outbound frame. The protocol expects whole JSON messages, and two callers
    ///     writing at the same time would interleave their bytes into one invalid message.
    /// </summary>
    private async Task SendFrameAsync(byte[] payload, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _socket
                .SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            throw new CdpException($"Could not send to the DevTools socket: {ex.Message}");
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>
    ///     Says goodbye the way the protocol expects, then lets the loop read the browser's answer.
    /// </summary>
    /// <remarks>
    ///     Sending the close frame is best effort and must not block shutdown: a browser that has
    ///     already gone away refuses it, and closing the socket afterwards still works.
    /// </remarks>
    private async Task SendCloseFrameAsync()
    {
        try
        {
            if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                return;

            if (!await _sendGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
                return;

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket
                    .CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "photino-mcp disconnect", timeout.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }
        catch (Exception ex)
        {
            Log($"The close frame was not delivered ('{ex.Message}'); the socket is dropped instead.");
        }
    }

    /// <summary>
    ///     Gives the receive loop a moment to end on its own, then cancels it.
    /// </summary>
    private async Task WaitForReceiveLoopAsync()
    {
        if (_receiveLoop is not { } loop)
            return;

        try
        {
            // The browser answers the close frame at once; this only waits out a peer that does not.
            await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"The receive loop did not stop in time ('{ex.Message}'); it is being cancelled.");
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Reads frames until the socket ends, dispatching each complete message.
    /// </summary>
    /// <remarks>
    ///     Nothing may escape from here: this task is not awaited by the senders, so an unhandled
    ///     exception would take the whole connection down silently and leave every later call waiting
    ///     for a reply that can no longer arrive.
    /// </remarks>
    private async Task RunReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var frame = new MemoryStream();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                frame.SetLength(0);
                var skip = false;
                bool endOfMessage;
                do
                {
                    var received = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (received.MessageType == WebSocketMessageType.Close)
                    {
                        Log($"The browser closed the DevTools socket ({received.CloseStatus}).");
                        return;
                    }

                    endOfMessage = received.EndOfMessage;
                    if (skip)
                        continue;

                    if (frame.Length + received.Count > MaxMessageBytes)
                    {
                        skip = true;
                        frame.SetLength(0);
                        Log($"A DevTools message above {MaxMessageBytes} bytes was dropped.");
                        continue;
                    }

                    frame.Write(buffer, 0, received.Count);
                } while (!endOfMessage);

                if (!skip)
                    Dispatch(frame.GetBuffer().AsMemory(0, (int)frame.Length));
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelling the receive is how this connection shuts down.
        }
        catch (Exception ex)
        {
            Log($"The DevTools socket failed: {ex.Message}");
        }
        finally
        {
            FailPending(SocketClosedMessage);
        }
    }

    /// <summary>
    ///     Routes one message to the waiting request or to the event subscribers.
    /// </summary>
    /// <remarks>
    ///     Events that nobody handles are logged and dropped. WebView2 emits <c>Inspector.*</c> and
    ///     <c>Page.*</c> notifications from the moment of attach, well before the first request, and
    ///     those must never be mistaken for the answer to a call.
    /// </remarks>
    private void Dispatch(ReadOnlyMemory<byte> utf8)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8);
        }
        catch (JsonException ex)
        {
            Log($"A malformed DevTools message was ignored: {ex.Message}");
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            if (root.TryGetProperty("id", out var id) && id.TryGetInt64(out var requestId))
            {
                DispatchReply(requestId, root);
                return;
            }

            if (root.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
                RaiseEvent(method.GetString() ?? string.Empty, root);
        }
    }

    private void DispatchReply(long requestId, JsonElement root)
    {
        if (!_pending.TryRemove(requestId, out var pending))
        {
            Log($"A reply to the unknown request id {requestId} was ignored.");
            return;
        }

        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            pending.TrySetException(new CdpException(ReadErrorMessage(error), ReadErrorCode(error)));
            return;
        }

        var result = root.TryGetProperty("result", out var value) ? value.Clone() : default;
        pending.TrySetResult(result);
    }

    private void RaiseEvent(string method, JsonElement root)
    {
        if (EventReceived is not { } handlers)
        {
            Log($"The DevTools event '{method}' was ignored because nothing is listening.");
            return;
        }

        var parameters = root.TryGetProperty("params", out var value) ? value.Clone() : default;
        foreach (var handler in handlers.GetInvocationList())
            try
            {
                ((Action<string, JsonElement>)handler)(method, parameters);
            }
            catch (Exception ex)
            {
                Log($"An event handler for '{method}' threw: {ex.Message}");
            }
    }

    private void FailPending(string message)
    {
        foreach (var requestId in _pending.Keys)
            if (_pending.TryRemove(requestId, out var pending))
                pending.TrySetException(new CdpException(message));
    }

    private static byte[] BuildRequest(long id, string method, Action<Utf8JsonWriter>? writeParameters)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            if (writeParameters is not null)
            {
                writer.WritePropertyName("params");
                writeParameters(writer);
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static string ReadErrorMessage(JsonElement error) =>
        error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString() ?? "The browser rejected the command."
            : "The browser rejected the command.";

    /// <summary>
    ///     Keeps the browser's code as text. The protocol sends a number, but the value is opaque and
    ///     callers only ever compare or print it, so the raw form avoids a lossy conversion.
    /// </summary>
    private static string? ReadErrorCode(JsonElement error)
    {
        if (!error.TryGetProperty("code", out var code))
            return null;

        return code.ValueKind switch
        {
            JsonValueKind.Number => code.GetRawText(),
            JsonValueKind.String => code.GetString(),
            _ => null
        };
    }

    /// <summary>
    ///     Diagnostics go to <see cref="Trace" /> because stdout carries the MCP protocol and must stay
    ///     clean; Trace is silent unless a listener is attached.
    /// </summary>
    private static void Log(string message) => Trace.WriteLine($"[cdp] {message}");
}