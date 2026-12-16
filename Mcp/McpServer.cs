using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Photino.Mcp.Mcp;

/// <summary>
///     The transport half of the MCP server: it owns the stdio JSON-RPC loop and turns the
///     <see cref="IMcpToolHost" /> contract into protocol messages.
/// </summary>
/// <remarks>
///     The loop is deliberately serial: a tool call is awaited inline, so a long drag blocks the next
///     request. That is acceptable for v1 and keeps the state machine trivial to reason about. Nothing
///     but JSON-RPC frames is written to the output stream; diagnostics go to stderr, because the client
///     parses stdout and a stray line corrupts the session.
/// </remarks>
public static class McpServer
{
    /// <summary>Name reported in <c>serverInfo</c>; clients use it to label the session.</summary>
    private const string ServerName = "photino-mcp";

    /// <summary>Fallback protocol version when the client does not ask for a concrete revision.</summary>
    private const string DefaultProtocolVersion = "2025-06-18";

    /// <summary>Short guidance sent with <c>initialize</c> so the model knows what this server is for.</summary>
    private const string Instructions =
        "Drives a Photino (WebView2/Chromium) desktop app for automated testing. " +
        "Call tools to inspect the page, click, type and capture screenshots.";

    private const int ParseErrorCode = -32700;
    private const int InvalidRequestCode = -32600;
    private const int MethodNotFoundCode = -32601;
    private const int InvalidParamsCode = -32602;
    private const int InternalErrorCode = -32603;

    /// <summary>
    ///     Schema handed to the host when a call omits <c>arguments</c>. The backing document is never
    ///     disposed on purpose: it lives for the process and the element stays valid.
    /// </summary>
    private static readonly JsonElement EmptyArguments = JsonDocument.Parse("{}").RootElement;

    /// <summary>Resolved once: reflection per <c>initialize</c> call would be pointless work.</summary>
    private static readonly Lazy<string> ServerVersion = new(() =>
    {
        var informational = typeof(McpServer).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        return string.IsNullOrWhiteSpace(informational) ? "0.0.0" : informational.Trim();
    });

    /// <summary>
    ///     Runs the newline-delimited JSON-RPC 2.0 loop until stdin closes or
    ///     <paramref name="cancellationToken" /> fires.
    /// </summary>
    /// <param name="input">Client-to-server byte stream, normally stdin; one JSON object per line in UTF-8.</param>
    /// <param name="output">Server-to-client byte stream, normally stdout; flushed after every frame.</param>
    /// <param name="host">Supplies the tool list and executes tool calls.</param>
    /// <param name="cancellationToken">Ends the loop; the returned task then completes successfully.</param>
    /// <remarks>
    ///     Cancellation and a closed stream both count as a normal shutdown, not a fault, so the caller can
    ///     exit with code 0 when the client disconnects. A failing tool or a broken line never ends the
    ///     loop; only a dead stream does.
    /// </remarks>
    public static async Task RunAsync(Stream input, Stream output, IMcpToolHost host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(host);

        // A byte order mark is tolerated on the first line, but no BOM is ever written back.
        using var reader = new StreamReader(input, new UTF8Encoding(false), true,
            8192, true);

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                Diagnostics.WriteLine($"cannot read the request stream: {ex.Message}");
                return;
            }

            // ReadLineAsync returns the remainder of a last line that has no trailing newline, and null
            // only once the stream is exhausted.
            if (line is null)
            {
                Diagnostics.WriteLine("stdin closed; stopping.");
                return;
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            byte[]? reply;
            try
            {
                reply = await HandleMessageAsync(line, host, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Last resort: a defect in this file must not leave the client waiting forever.
                Diagnostics.WriteLine($"failed to handle a message: {ex}");
                reply = BuildErrorReply(null, InternalErrorCode, $"Internal error: {ex.GetType().Name}: {ex.Message}");
            }

            if (reply is null) continue;

            try
            {
                await output.WriteAsync(reply, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The client is gone; there is nobody left to answer.
                Diagnostics.WriteLine($"cannot write to the response stream: {ex.Message}");
                return;
            }
        }
    }

    /// <summary>
    ///     Handles one line. Returns the frame to write, or <see langword="null" /> when nothing must be
    ///     sent, which is every notification and every unaddressable message.
    /// </summary>
    private static async Task<byte[]?> HandleMessageAsync(string line, IMcpToolHost host,
        CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            // A parse error has no id to echo by definition, so the response carries null.
            return BuildErrorReply(null, ParseErrorCode, $"Parse error: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                return BuildErrorReply(null, InvalidRequestCode,
                    "Invalid Request: a JSON-RPC message must be an object.");

            // No id means a notification, or a message so broken that answering would only confuse the
            // client. Both are ignored silently, as the protocol requires.
            if (!TryGetId(root, out var id)) return null;

            var method = TryGetMethod(root);
            if (method is null)
                return BuildErrorReply(id, InvalidRequestCode,
                    "Invalid Request: the \"method\" member must be a string.");

            try
            {
                switch (method)
                {
                    case "initialize":
                        return BuildInitializeReply(id, root);
                    case "notifications/initialized":
                        // Explicitly answer nothing even if a broken client attached an id.
                        return null;
                    case "ping":
                        return BuildResultReply(id, static writer =>
                        {
                            writer.WriteStartObject();
                            writer.WriteEndObject();
                        });
                    case "tools/list":
                        return BuildToolsListReply(id, host);
                    case "tools/call":
                        return await HandleToolCallAsync(id, root, host, cancellationToken).ConfigureAwait(false);
                    default:
                        return BuildErrorReply(id, MethodNotFoundCode, $"Method not found: {method}");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The host or this file failed while building a result; keep the session alive and say so.
                return BuildErrorReply(id, InternalErrorCode, $"Internal error: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Builds the <c>initialize</c> result: version, capabilities and server identity.</summary>
    private static byte[] BuildInitializeReply(JsonElement id, JsonElement root)
    {
        var protocolVersion = NegotiateProtocolVersion(root);

        return BuildResultReply(id, writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("protocolVersion", protocolVersion);
            writer.WritePropertyName("capabilities");
            writer.WriteStartObject();
            writer.WritePropertyName("tools");
            writer.WriteStartObject();
            // The tool list is fixed at startup, so clients never need to listen for changes.
            writer.WriteBoolean("listChanged", false);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WritePropertyName("serverInfo");
            writer.WriteStartObject();
            writer.WriteString("name", ServerName);
            writer.WriteString("version", ServerVersion.Value);
            writer.WriteEndObject();
            writer.WriteString("instructions", Instructions);
            writer.WriteEndObject();
        });
    }

    /// <summary>Serialises <see cref="IMcpToolHost.GetTools" /> as MCP tool definitions.</summary>
    private static byte[] BuildToolsListReply(JsonElement id, IMcpToolHost host)
    {
        var tools = host.GetTools();

        return BuildResultReply(id, writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("tools");
            foreach (var tool in tools ?? [])
            {
                writer.WriteStartObject();
                writer.WriteString("name", tool.Name);
                writer.WriteString("description", tool.Description);
                writer.WritePropertyName("inputSchema");
                WriteSchema(writer, tool.InputSchema);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    /// <summary>
    ///     Runs one tool call. A throwing tool becomes an <c>isError</c> result rather than a JSON-RPC
    ///     error, because the protocol wants tool failures visible to the model instead of the client.
    /// </summary>
    private static async Task<byte[]?> HandleToolCallAsync(JsonElement id, JsonElement root,
        IMcpToolHost host, CancellationToken cancellationToken)
    {
        if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            return BuildErrorReply(id, InvalidParamsCode, "Invalid params: \"tools/call\" requires a params object.");

        if (!parameters.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String
                                                                    || nameElement.GetString() is not
                                                                        { Length: > 0 } name)
            return BuildErrorReply(id, InvalidParamsCode, "Invalid params: \"tools/call\" requires a tool name.");

        var arguments = parameters.TryGetProperty("arguments", out var rawArguments)
                        && rawArguments.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? rawArguments.Clone()
            : EmptyArguments.Clone();

        ToolCallResult result;
        try
        {
            result = await host.InvokeAsync(name, arguments, cancellationToken).ConfigureAwait(false)
                     ?? ToolCallResult.Error($"Tool \"{name}\" returned no result.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.WriteLine($"tool \"{name}\" threw: {ex}");
            result = ToolCallResult.Error($"{ex.GetType().Name}: {ex.Message}");
        }

        return BuildResultReply(id, writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("content");
            foreach (var block in result.Content ?? [])
                WriteContentBlock(writer, block);

            writer.WriteEndArray();
            writer.WriteBoolean("isError", result.IsError);
            writer.WriteEndObject();
        });
    }

    /// <summary>Writes one content block, keeping text and image shapes as the host declared them.</summary>
    private static void WriteContentBlock(Utf8JsonWriter writer, ContentBlock block)
    {
        writer.WriteStartObject();
        writer.WriteString("type", block.Type ?? "text");
        if (block.Text is not null) writer.WriteString("text", block.Text);
        if (block.Data is not null) writer.WriteString("data", block.Data);
        if (block.MimeType is not null) writer.WriteString("mimeType", block.MimeType);
        writer.WriteEndObject();
    }

    /// <summary>Writes a tool schema verbatim, substituting an empty object schema when the host has none.</summary>
    private static void WriteSchema(Utf8JsonWriter writer, JsonElement schema)
    {
        if (schema.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            schema.WriteTo(writer);
            return;
        }

        // An undefined schema would make WriteTo throw; an empty object schema is the honest answer.
        writer.WriteStartObject();
        writer.WriteString("type", "object");
        writer.WritePropertyName("properties");
        writer.WriteStartObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>Frames a successful response around the caller's result writer.</summary>
    private static byte[] BuildResultReply(JsonElement id, Action<Utf8JsonWriter> writeResult)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            id.WriteTo(writer);
            writer.WritePropertyName("result");
            writeResult(writer);
            writer.WriteEndObject();
        }

        return WithNewline(buffer.WrittenSpan);
    }

    /// <summary>Frames a JSON-RPC error; a null id is used when the request had no usable one.</summary>
    private static byte[] BuildErrorReply(JsonElement? id, int code, string message)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            if (id is { } value)
                value.WriteTo(writer);
            else
                writer.WriteNullValue();

            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return WithNewline(buffer.WrittenSpan);
    }

    /// <summary>Copy of the frame plus the newline delimiter, so one write call sends the whole message.</summary>
    private static byte[] WithNewline(ReadOnlySpan<byte> frame)
    {
        var bytes = new byte[frame.Length + 1];
        frame.CopyTo(bytes);
        bytes[^1] = (byte)'\n';
        return bytes;
    }

    /// <summary>Reads the request id without touching its type, so strings and numbers are echoed as-is.</summary>
    private static bool TryGetId(JsonElement root, out JsonElement id)
    {
        id = default;
        if (!root.TryGetProperty("id", out var candidate)) return false;
        if (candidate.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return false;

        id = candidate;
        return true;
    }

    /// <summary>Reads the method name, or null when it is missing or not a string.</summary>
    private static string? TryGetMethod(JsonElement root) =>
        root.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String
            ? method.GetString()
            : null;

    /// <summary>
    ///     Echoes the client's protocol version when it is a real date-shaped revision, so a client that
    ///     asks for an older revision is answered in its own terms; otherwise falls back to the version
    ///     this server implements.
    /// </summary>
    private static string NegotiateProtocolVersion(JsonElement root)
    {
        if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            return DefaultProtocolVersion;

        if (!parameters.TryGetProperty("protocolVersion", out var requested)
            || requested.ValueKind != JsonValueKind.String)
            return DefaultProtocolVersion;

        var version = requested.GetString();
        return version is not null
               && DateOnly.TryParseExact(version, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                   out _)
            ? version
            : DefaultProtocolVersion;
    }

    /// <summary>
    ///     stderr only: stdout belongs to the protocol, so a stray WriteLine there would break the client's
    ///     parser. Kept trivial so it can never throw on a redirected or closed handle.
    /// </summary>
    private static class Diagnostics
    {
        public static void WriteLine(string message)
        {
            try
            {
                Console.Error.WriteLine($"[photino-mcp] {message}");
            }
            catch (IOException)
            {
                // stderr is closed or redirected to a broken pipe: nothing sensible to do.
            }
        }
    }
}