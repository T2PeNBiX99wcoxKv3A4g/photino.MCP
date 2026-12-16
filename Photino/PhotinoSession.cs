using System.Diagnostics;
using System.Text.Json;
using Photino.Mcp.Cdp;
using Photino.Mcp.Input;

namespace Photino.Mcp.Photino;

/// <summary>What the attached page says about itself.</summary>
/// <param name="Href">Its URL.</param>
/// <param name="ReadyState">The document readiness.</param>
/// <param name="NodeCount">How many elements it has, which separates a real UI from a blank page.</param>
/// <param name="IsErrorPage">True when the browser is showing its own error page rather than app content.</param>
public sealed record PageHealth(string Href, string ReadyState, int NodeCount, bool IsErrorPage);

/// <summary>The result of attaching, including anything the caller should know before testing.</summary>
public sealed record AttachResult(CdpTarget Target, string? BrowserVersion, PageHealth? Health, string? Warning);

/// <summary>
///     One attached Photino window: the connection, the input dispatcher, and the small amount of
///     page inspection the tools need.
/// </summary>
/// <remarks>
///     A Photino application is a WebView2 host, so each of its windows is one DevTools target. That
///     is what makes a multi-window application addressable: a file picker the app opens is a second
///     target on the same browser, not a separate process.
/// </remarks>
public sealed class PhotinoSession : IAsyncDisposable
{
    private const string NavigationMarker = "__photinoMcpNavigationMarker";

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The target currently driven by the tools, or null before the first attach.</summary>
    public CdpTarget? Target { get; private set; }

    /// <summary>The open protocol connection.</summary>
    public ICdpConnection? Connection { get; private set; }

    /// <summary>The pointer and keyboard dispatcher for <see cref="Connection" />.</summary>
    public IInputDispatcher? Input { get; private set; }

    /// <summary>The Chromium build behind the window, useful when a protocol call misbehaves.</summary>
    public string? BrowserVersion { get; private set; }

    /// <summary>The application process behind the attached window, or null when it could not be found.</summary>
    public int? AttachedProcessId { get; private set; }

    /// <summary>The connection, or an exception that names the missing step.</summary>
    public ICdpConnection Attached =>
        Connection ?? throw new InvalidOperationException(
            "No target is attached. Call session_attach (or session_launch) first.");

    /// <summary>The dispatcher, or an exception that names the missing step.</summary>
    public IInputDispatcher AttachedInput =>
        Input ?? throw new InvalidOperationException(
            "No target is attached. Call session_attach (or session_launch) first.");

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await DetachAsync();
        _gate.Dispose();
    }

    /// <summary>
    ///     Starts the application with a DevTools port and waits until the port answers.
    /// </summary>
    /// <remarks>
    ///     The port is handed to WebView2 through <c>WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS</c>, which
    ///     the runtime reads when it creates the browser environment. That keeps the application
    ///     unmodified: nothing in Photino or in the app has to know this server exists. The variable is
    ///     set for the child process only, so two launches cannot fight over it.
    /// </remarks>
    public async Task<(int ProcessId, int Port)> LaunchAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        int requestedPort,
        string? workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (requestedPort is < 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(requestedPort), "The DevTools port must be 0 or 1..65535.");

        if (!File.Exists(executablePath))
            throw new FileNotFoundException($"the executable was not found: {executablePath}");

        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(executablePath) ?? ".",
            // A launched app must never inherit the protocol pipes: Photino writes diagnostic lines
            // to stdout by default, and one line there would corrupt the MCP JSON-RPC stream.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        var argumentText = $"--remote-debugging-port={Math.Max(requestedPort, 0)}";

        // The runtime appends whatever the variable already holds, so an inherited value would be
        // merged in by surprise. This process is the one that decides.
        startInfo.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"] = argumentText;

        var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException($"the process did not start: {executablePath}");

        process.StandardInput.Close();
        Drain(process.StandardOutput, "stdout");
        Drain(process.StandardError, "stderr");

        int port;

        if (requestedPort > 0)
        {
            port = requestedPort;
            var deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                if (await DevToolsLocator.IsDevToolsEndpointAsync(port, cancellationToken))
                    return (process.Id, port);

                if (process.HasExited)
                    throw new InvalidOperationException(
                        $"the application exited with code {process.ExitCode} before its DevTools port came up.");

                await Task.Delay(200, cancellationToken);
            }

            throw new TimeoutException(
                $"the DevTools port {port} did not answer within {timeout.TotalSeconds:0.#}s.");
        }

        var discovered = await DevToolsLocator.WaitForPortAsync(process.Id, timeout, cancellationToken)
                         ?? throw new TimeoutException(
                             $"no DevTools port appeared under process {process.Id} within {timeout.TotalSeconds:0.#}s. "
                             + "The application may already be running as another instance, in which case this launch "
                             + "exited immediately.");

        port = discovered;

        return (process.Id, port);
    }

    /// <summary>Forwards a launched app's output to stderr, keeping the MCP protocol stream clean.</summary>
    private static void Drain(StreamReader reader, string stream)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    if (line.Length > 0)
                        Console.Error.WriteLine($"[photino-mcp] launched app {stream}: {line}");
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // The app closed its stream or exited; there is no more output to forward.
            }
        });
    }

    /// <summary>
    ///     Attaches to a DevTools endpoint and picks one target.
    /// </summary>
    /// <param name="port">The DevTools port, which is required.</param>
    /// <param name="targetId">A target id from <see cref="ListTargetsAsync" />.</param>
    /// <param name="titleContains">A case-insensitive substring of the window title, used when the id is unknown.</param>
    public async Task<AttachResult> AttachAsync(
        int port,
        string? targetId,
        string? titleContains,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            if (!await DevToolsLocator.IsDevToolsEndpointAsync(port, cancellationToken))
                throw new InvalidOperationException(
                    $"nothing answers the DevTools protocol on 127.0.0.1:{port}. "
                    + "The application has to be started with a debugging port: use session_launch, or "
                    + "set WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=<port> before "
                    + "starting it.");

            var targets = await DevToolsLocator.ListTargetsAsync(port, cancellationToken);
            var pages = targets.Where(target => target.IsPage).ToArray();

            if (pages.Length == 0)
                throw new InvalidOperationException(
                    $"port {port} has {targets.Count} target(s) but no page target to drive.");

            var target =
                targetId is { Length: > 0 }
                    ? pages.FirstOrDefault(page => page.Id == targetId)
                      ?? throw new InvalidOperationException($"no page target has the id '{targetId}'.")
                    : titleContains is { Length: > 0 }
                        ? pages.FirstOrDefault(page =>
                              page.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase))
                          ?? throw new InvalidOperationException(
                              $"no page target title contains '{titleContains}'. Titles seen: "
                              + string.Join(", ", pages.Select(page => $"'{page.Title}'")) + ".")
                        : pages[0];

            await CloseCurrentAsync();

            var connection = await CdpConnection.ConnectAsync(target, cancellationToken);

            try
            {
                var browserVersion = await DevToolsLocator.GetBrowserVersionAsync(port, cancellationToken);
                var attachedProcessId = await DevToolsLocator.FindApplicationProcessAsync(port, cancellationToken);

                Connection = connection;
                Input = new MouseAndKeyboard(connection);
                Target = target;
                BrowserVersion = browserVersion;
                AttachedProcessId = attachedProcessId;

                var health = await HealthAsync(cancellationToken);

                var warning = health switch
                {
                    null => "The page did not answer a readiness check; it may still be loading.",
                    { IsErrorPage: true } => "The target is showing the browser's own error page, not the "
                                             + "application's UI. In a debug build that usually means the UI dev server "
                                             + "(for example Vite on port 3100) is not running.",
                    { NodeCount: < 10 } => "The page has very few elements; it may not have finished loading.",
                    _ => null
                };

                return new(target, browserVersion, health, warning);
            }
            catch
            {
                if (ReferenceEquals(Connection, connection))
                    await CloseCurrentAsync();
                else
                    await connection.DisposeAsync();

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Lists the targets on a port without attaching.</summary>
    public static Task<IReadOnlyList<CdpTarget>> ListTargetsAsync(int port, CancellationToken cancellationToken) =>
        DevToolsLocator.ListTargetsAsync(port, cancellationToken);

    /// <summary>Reads the page's own view of itself.</summary>
    public async Task<PageHealth?> HealthAsync(CancellationToken cancellationToken)
    {
        const string script = """
                              (() => {
                                  const nodes = document.querySelectorAll('*').length;
                                  return JSON.stringify({
                                      href: String(location.href),
                                      ready: String(document.readyState),
                                      nodes: nodes,
                                      error: String(location.protocol) === 'chrome-error:'
                                  });
                              })()
                              """;

        try
        {
            var json = await EvaluateTextAsync(script, cancellationToken);

            if (json is null)
                return null;

            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            return new(
                root.GetProperty("href").GetString() ?? "",
                root.GetProperty("ready").GetString() ?? "",
                root.GetProperty("nodes").GetInt32(),
                root.GetProperty("error").GetBoolean());
        }
        catch (CdpException)
        {
            return null;
        }
    }

    /// <summary>Evaluates an expression in the page and returns its value as text when it is one.</summary>
    public async Task<string?> EvaluateTextAsync(string expression, CancellationToken cancellationToken)
    {
        var result = await Attached.SendAsync("Runtime.evaluate", new EvaluateParameters(expression),
            CdpJsonContext.Default.EvaluateParameters, cancellationToken);

        if (result.TryGetProperty("exceptionDetails", out var exception))
            throw new CdpException(
                "the page threw while evaluating: "
                + (exception.TryGetProperty("text", out var text) ? text.GetString() : "unknown error"));

        if (!result.TryGetProperty("result", out var remote))
            return null;

        // The reply's result is a RemoteObject - { type, value, ... } - not the value itself. Reading
        // it one level too high is what makes a perfectly good expression look like an empty object.
        if (!remote.TryGetProperty("value", out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.GetRawText()
        };
    }

    /// <summary>Navigates the target and waits for the new document to finish loading.</summary>
    public async Task<bool> NavigateAsync(string url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var previous = await HealthAsync(cancellationToken);
        await EvaluateTextAsync($"window.{NavigationMarker} = true", cancellationToken);

        await Attached.SendAsync("Page.navigate", new NavigateParameters(url),
            CdpJsonContext.Default.NavigateParameters, cancellationToken);

        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            var replaced = false;

            try
            {
                replaced = await EvaluateTextAsync($"typeof window.{NavigationMarker} === 'undefined'",
                    cancellationToken) is "true";
            }
            catch (CdpException)
            {
                // A context destroyed by the navigation commit answers this poll with an error; keep polling.
            }

            var health = await HealthAsync(cancellationToken);
            var moved = replaced
                        || previous is { Href.Length: > 0 } && health is { Href.Length: > 0 }
                                                           && health.Href != previous.Href;

            if (moved && health is { ReadyState: "complete" })
                return true;

            await Task.Delay(100, cancellationToken);
        }

        return false;
    }

    private async Task CloseCurrentAsync()
    {
        var connection = Connection;

        Connection = null;
        Input = null;
        Target = null;
        BrowserVersion = null;
        AttachedProcessId = null;

        if (connection is not null)
            await connection.DisposeAsync();
    }

    /// <summary>Closes the connection and forgets the target, leaving the session usable for a new attach.</summary>
    public async Task<string?> DetachAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            var target = Target?.ToString();
            await CloseCurrentAsync();
            return target;
        }
        finally
        {
            _gate.Release();
        }
    }
}