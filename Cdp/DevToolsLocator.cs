using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Photino.Mcp.Cdp;

/// <summary>
///     Finds the loopback DevTools endpoints of a running WebView2 application and reads its targets.
/// </summary>
/// <remarks>
///     <para>
///         WebView2 starts Chromium as a tree of child processes and publishes the DevTools HTTP endpoint
///         on the loopback interface. Photino does not expose the port to the outside, so it is discovered
///         the way a human would: which loopback ports belong to processes under the app's PID.
///     </para>
///     <para>
///         Everything here is read-only. Processes are inspected, never signalled: attaching to an
///         application under test must not change its behaviour, and killing the wrong PID would take
///         the whole desktop session with it.
///     </para>
/// </remarks>
public static class DevToolsLocator
{
    private const string LoopbackHost = "127.0.0.1";

    private const uint Th32CsSnapProcess = 0x00000002;

    private const int MaxPath = 260;

    private const int MaxProcessDepth = 64;

    private static readonly string[] LoopbackHosts = [LoopbackHost, "[::1]"];

    /// <summary>
    ///     Loopback either answers or refuses at once, so this only covers a port that accepts a
    ///     connection and then never speaks. Probing a handful of ports must stay fast enough to poll.
    /// </summary>
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(2);

    private static readonly HttpClient Http = new()
    {
        Timeout = HttpTimeout
    };

    private static readonly nint InvalidHandleValue = -1;

    /// <summary>
    ///     Lists the attachable targets the DevTools endpoint reports.
    /// </summary>
    /// <returns>
    ///     An empty list when nothing is listening on that port or the answer is not a target list, which
    ///     is what a caller has to treat as "not ready yet" while it polls.
    /// </returns>
    public static async Task<IReadOnlyList<CdpTarget>> ListTargetsAsync(int port,
        CancellationToken cancellationToken = default)
    {
        using var document = await GetJsonAsync(port, "json/list", cancellationToken).ConfigureAwait(false);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var targets = new List<CdpTarget>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                continue;

            var id = ReadString(element, "id");
            var socketUrl = ReadString(element, "webSocketDebuggerUrl");

            // A target without a socket URL cannot be driven, so it is not a target for this server.
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(socketUrl))
                continue;

            targets.Add(new(
                id,
                ReadString(element, "type") ?? string.Empty,
                ReadString(element, "title") ?? string.Empty,
                ReadString(element, "url") ?? string.Empty,
                socketUrl));
        }

        return targets;
    }

    /// <summary>
    ///     Reads the browser's own version string from <c>/json/version</c>, for example
    ///     <c>Edg/158.0.4370.61</c>.
    /// </summary>
    /// <returns><c>null</c> when the port is not a DevTools endpoint.</returns>
    public static async Task<string?> GetBrowserVersionAsync(int port,
        CancellationToken cancellationToken = default)
    {
        using var document = await GetJsonAsync(port, "json/version", cancellationToken).ConfigureAwait(false);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
            return null;

        var browser = ReadString(document.RootElement, "Browser");
        return string.IsNullOrWhiteSpace(browser) ? null : browser;
    }

    /// <summary>
    ///     Tells a DevTools endpoint apart from any other program that happens to hold a loopback port.
    /// </summary>
    /// <remarks>
    ///     The version endpoint is used because it is the smallest proof: a web server, a database or an
    ///     IPC bridge answers it with something that has no <c>Browser</c> field.
    /// </remarks>
    public static async Task<bool> IsDevToolsEndpointAsync(int port, CancellationToken cancellationToken = default) =>
        await GetBrowserVersionAsync(port, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    ///     Finds the first loopback port that a descendant of <paramref name="rootProcessId" /> listens on.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Both halves of the answer come from one pass each: the parent links from a Toolhelp snapshot,
    ///         the listening endpoints from a single <c>netstat</c> run. Repeated WMI queries or a probe per
    ///         process would be far slower, and the caller polls this while the application starts.
    ///     </para>
    ///     <para>
    ///         A port that answers as a DevTools endpoint wins over one that does not, so an application
    ///         with its own local server does not send the caller to the wrong port. When none of them
    ///         answer yet, the first candidate is returned anyway: the endpoint may simply not be up at
    ///         this instant, and the caller's retry loop decides what to do with it.
    ///     </para>
    /// </remarks>
    public static async Task<int?> FindPortForProcessTreeAsync(int rootProcessId,
        CancellationToken cancellationToken = default)
    {
        if (rootProcessId <= 0)
            return null;

        var tree = ReadProcessTree(rootProcessId);
        if (tree.Count == 0)
            return null;

        var netstat = await RunNetstatAsync(cancellationToken).ConfigureAwait(false);
        if (netstat is null)
            return null;

        var candidates = ParseListeningEndpoints(netstat)
            .Where(endpoint => IsLoopback(endpoint.Host) && tree.Contains(endpoint.Pid))
            .Select(endpoint => endpoint.Port)
            .Distinct()
            .ToList();

        if (candidates.Count == 0)
            return null;

        foreach (var port in candidates)
            if (await IsDevToolsEndpointAsync(port, cancellationToken).ConfigureAwait(false))
                return port;

        return candidates[0];
    }

    /// <summary>
    ///     Polls <see cref="FindPortForProcessTreeAsync" /> until a port appears or the timeout elapses.
    /// </summary>
    /// <remarks>
    ///     The DevTools endpoint is published a moment after the window opens, so the caller cannot ask
    ///     once and conclude the application is not debuggable.
    /// </remarks>
    public static async Task<int?> WaitForPortAsync(int rootProcessId, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var port = await FindPortForProcessTreeAsync(rootProcessId, cancellationToken).ConfigureAwait(false);
            if (port is not null && await IsDevToolsEndpointAsync(port.Value, cancellationToken).ConfigureAwait(false))
                return port;

            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return null;

            var delay = remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250);
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Fetches and parses one of the endpoint's JSON documents.
    /// </summary>
    /// <returns>
    ///     <c>null</c> for a refused connection, a timeout, a non-success status or a body that is not
    ///     JSON. A caller that is probing ports of an unknown application must not have to catch anything.
    /// </returns>
    /// <remarks>
    ///     WebView2 publishes the endpoint on <c>127.0.0.1</c>, but a browser that could not take an IPv4
    ///     port listens on <c>[::1]</c> alone. The second host is only tried after the first one failed, and
    ///     a refused loopback connection costs nothing, so the common case pays no extra time.
    /// </remarks>
    private static async Task<JsonDocument?> GetJsonAsync(int port, string path,
        CancellationToken cancellationToken)
    {
        if (port is <= 0 or > 65535)
            return null;

        foreach (var host in LoopbackHosts)
        {
            var document = await TryGetJsonAsync(host, port, path, cancellationToken).ConfigureAwait(false);
            if (document is not null)
                return document;
        }

        return null;
    }

    private static async Task<JsonDocument?> TryGetJsonAsync(string host, int port, string path,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http
                .GetAsync(new Uri($"http://{host}:{port}/{path}"), cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   ex is HttpRequestException or TaskCanceledException or JsonException
                                       or IOException or NotSupportedException)
        {
            // A silent port is an ordinary answer here, not an error worth reporting.
            return null;
        }
    }

    /// <summary>
    ///     Collects the root PID and every process below it.
    /// </summary>
    private static HashSet<int> ReadProcessTree(int rootProcessId)
    {
        var tree = new HashSet<int>
        {
            rootProcessId
        };
        var parents = ReadParentProcessIds();
        if (parents.Count == 0)
            return tree;

        foreach (var processId in parents.Keys)
            if (IsDescendantOrSelf(parents, processId, rootProcessId))
                tree.Add(processId);

        return tree;
    }

    private static bool IsDescendantOrSelf(Dictionary<int, int> parents, int processId, int rootProcessId)
    {
        var current = processId;
        for (var depth = 0; depth < MaxProcessDepth; depth++)
        {
            if (current == rootProcessId)
                return true;

            // A PID that is gone, or one whose parent was reused, ends the chain: no root, not ours.
            if (!parents.TryGetValue(current, out var parent) || parent == 0)
                return false;

            current = parent;
        }

        return false;
    }

    /// <summary>
    ///     Reads every (pid, parent pid) pair in one pass.
    /// </summary>
    /// <remarks>
    ///     Toolhelp is used because the framework has no parent PID at all, and neither
    ///     <c>System.Management</c> nor WMI can be assumed on a modern Windows image. The exe name in the
    ///     entry is ignored; the snapshot is only a parent map.
    /// </remarks>
    private static Dictionary<int, int> ReadParentProcessIds()
    {
        var parents = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snapshot == InvalidHandleValue)
            return parents;

        try
        {
            var entry = CreateEntry();
            if (!Process32First(snapshot, ref entry))
                return parents;

            do
            {
                parents[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
            } while (Process32Next(snapshot, ref entry));
        }
        catch (Exception ex)
        {
            Log($"The process snapshot could not be read: {ex.Message}");
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return parents;
    }

    private static ProcessEntry32 CreateEntry() => new()
    {
        dwSize = (uint)Marshal.SizeOf<ProcessEntry32>(),
        szExeFile = new byte[MaxPath]
    };

    /// <summary>
    ///     Runs <c>netstat -ano</c> and returns its output.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>TcpTable2</c> P/Invoke would be a few milliseconds faster, but this output is documented,
    ///         stable and trivially parseable, and the call happens a few times per second at most.
    ///     </para>
    ///     <para>
    ///         The call deliberately does not pass <c>-p tcp</c>: that filter lists only IPv4 sockets, and a
    ///         browser that could not take an IPv4 port falls back to listening on <c>[::1]</c> alone. The
    ///         filtering happens in <see cref="ParseListeningEndpoints" /> instead, which keeps the IPv6
    ///         listeners visible.
    ///     </para>
    /// </remarks>
    private static async Task<string?> RunNetstatAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("netstat")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList =
                {
                    "-ano"
                }
            });

            if (process is null)
                return null;

            // Both streams are drained together: a redirected stream that nobody reads fills its buffer
            // and stalls the child.
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(output, errors).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                Log($"netstat exited with code {process.ExitCode}: {errors.Result.Trim()}");
                return null;
            }

            return output.Result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"netstat could not be run: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    ///     The process that hosts the application, found from the DevTools port: the port belongs to the
    ///     browser process, so the answer is the nearest ancestor that is not the webview runtime.
    /// </summary>
    /// <remarks>
    ///     A CDP target carries an id, a title and a URL - nothing that names a process. Tools that work
    ///     on native windows need one, and making the caller pass a pid that attaching already implied is
    ///     a worse experience than deriving it here.
    /// </remarks>
    public static async Task<int?> FindApplicationProcessAsync(int port,
        CancellationToken cancellationToken = default)
    {
        var netstat = await RunNetstatAsync(cancellationToken).ConfigureAwait(false);

        if (netstat is null)
            return null;

        var owners = ParseListeningEndpoints(netstat)
            .Where(endpoint => endpoint.Port == port)
            .Select(endpoint => endpoint.Pid)
            .Distinct()
            .ToArray();

        if (owners.Length == 0)
            return null;

        var parents = ReadParentProcessIds();
        var current = owners[0];

        for (var depth = 0; depth < 16; depth++)
        {
            if (!IsWebViewRuntime(current))
                return current;

            if (!parents.TryGetValue(current, out var parent) || parent <= 0 || parent == current)
                return current;

            current = parent;
        }

        return current;
    }

    private static bool IsWebViewRuntime(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName.StartsWith("msedgewebview2", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                              or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    ///     Extracts the listening TCP endpoints from netstat output.
    /// </summary>
    /// <remarks>
    ///     Columns are whitespace separated: protocol, local address, foreign address, state, PID. The
    ///     local address is split on its last colon so that IPv6 forms such as <c>[::1]:9222</c> keep
    ///     their brackets instead of being cut at the wrong place.
    /// </remarks>
    private static IEnumerable<(string Host, int Port, int Pid)> ParseListeningEndpoints(string output)
    {
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("TCP", StringComparison.OrdinalIgnoreCase))
                continue;

            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 5)
                continue;

            // netstat translates the state name on localized Windows; a listening TCP row is also the
            // one whose foreign endpoint is port zero (0.0.0.0:0 / [::]:0), which is locale-neutral.
            var listening = string.Equals(fields[^2], "LISTENING", StringComparison.OrdinalIgnoreCase);
            if (!listening)
            {
                var foreign = fields[2];
                var foreignColon = foreign.LastIndexOf(':');
                listening = foreignColon >= 0
                            && int.TryParse(foreign[(foreignColon + 1)..], NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out var foreignPort)
                            && foreignPort == 0;
            }

            if (!listening)
                continue;

            if (!int.TryParse(fields[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                continue;

            var local = fields[1];
            var colon = local.LastIndexOf(':');
            if (colon <= 0)
                continue;

            var host = local[..colon];
            if (!int.TryParse(local[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out var port))
                continue;

            yield return (host, port, pid);
        }
    }

    /// <summary>
    ///     True for an address that is reachable as <see cref="LoopbackHost" /> from this machine. The
    ///     wildcard forms are included because a dual-stack listener accepts IPv4 loopback too.
    /// </summary>
    private static bool IsLoopback(string host) => host switch
    {
        LoopbackHost or "localhost" or "::1" or "[::1]" or "::" or "[::]" or "0.0.0.0" => true,
        _ => host.StartsWith("127.", StringComparison.Ordinal)
             || host.StartsWith("[::ffff:127.", StringComparison.OrdinalIgnoreCase)
    };

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    ///     Diagnostics go to <see cref="Trace" /> because stdout carries the MCP protocol and must stay
    ///     clean; Trace is silent unless a listener is attached.
    /// </summary>
    private static void Log(string message) => Trace.WriteLine($"[cdp] {message}");

    // LibraryImport cannot marshal the fixed-size array inside PROCESSENTRY32, so the classic marshaller
    // is the only option for this snapshot.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(nint hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(nint hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    /// <summary>
    ///     The ANSI layout of <c>PROCESSENTRY32</c>. Only the parent PID is wanted, so the executable
    ///     name is kept as a placeholder that gives the struct its documented size.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxPath)]
        public byte[] szExeFile;
    }
}