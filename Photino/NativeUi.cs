using System.Runtime.InteropServices;
using System.Text;

// This file is the Win32 layer: EnumWindows, the process snapshot and the UI Automation client that only
// Windows ships. The analyzer cannot see that, because the project targets net11.0 rather than net11.0-windows
// (a MCP server is started as a plain .NET program), so its platform warning is turned off here instead of
// every call site carrying an attribute that would then leak into the handlers.
#pragma warning disable CA1416

namespace Photino.Mcp.Photino;

/// <summary>A rectangle in physical screen pixels, as Win32 and UI Automation report it.</summary>
/// <param name="Left">Distance from the left edge of the virtual screen.</param>
/// <param name="Top">Distance from the top edge of the virtual screen.</param>
/// <param name="Right">Distance of the right edge.</param>
/// <param name="Bottom">Distance of the bottom edge.</param>
/// <remarks>
///     UI Automation reports physical pixels even when the caller's process is DPI aware on a scaled
///     display, so a rectangle here is only comparable with another rectangle from the same source.
/// </remarks>
internal readonly record struct NativeRect(int Left, int Top, int Right, int Bottom)
{
    /// <summary>Width in pixels, never negative for a normalised rectangle.</summary>
    public int Width => Math.Max(0, Right - Left);

    /// <summary>Height in pixels, never negative for a normalised rectangle.</summary>
    public int Height => Math.Max(0, Bottom - Top);

    /// <summary>True when the rectangle covers no pixels at all.</summary>
    public bool IsEmpty => Width == 0 || Height == 0;


    /// <inheritdoc />
    public override string ToString() => $"{Left},{Top} {Width}x{Height}";

    internal static NativeRect From(UiaRect rect) => new(rect.Left, rect.Top, rect.Right, rect.Bottom);
}

/// <summary>One top-level window: everything the desktop shows that is not inside the web page.</summary>
/// <param name="Handle">The window handle, which the other tools accept indirectly through a name.</param>
/// <param name="ProcessId">The process that owns the window.</param>
/// <param name="ClassName">
///     Its window class, which is how a menu (<c>#32768</c>) or a dialog (<c>#32770</c>) is
///     recognised.
/// </param>
/// <param name="Text">Its window text, which is the title for a normal window and empty for many helpers.</param>
/// <param name="Visible">The value of <c>IsWindowVisible</c>; a tracked popup menu is visible, a hidden owner is not.</param>
/// <param name="Bounds">The window rectangle in screen pixels.</param>
/// <param name="ProcessName">The executable name of the owning process, which separates an app window from a helper.</param>
internal sealed record NativeWindowInfo(
    nint Handle,
    int ProcessId,
    string ClassName,
    string Text,
    bool Visible,
    NativeRect Bounds,
    string ProcessName)
{
    /// <summary>True for the window Win32 creates for an open menu, class <c>#32768</c>.</summary>
    public bool IsPopupMenu => ClassName.Equals(NativeWindows.PopupMenuClass, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a standard dialog or message box, class <c>#32770</c>.</summary>
    public bool IsDialog => ClassName.Equals(NativeWindows.DialogClass, StringComparison.OrdinalIgnoreCase);

    /// <summary>What this window probably is, in one word, for the listing.</summary>
    /// <remarks>
    ///     The class name alone answers the question a caller actually has - is this the webview, a native
    ///     dialog, or a menu - and guessing further would be wrong often enough to be useless.
    /// </remarks>
    public string Kind =>
        IsPopupMenu ? "menu"
        : IsDialog ? "dialog"
        : ClassName.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ? "webview-host"
        : Visible ? "window" : "hidden";
}

/// <summary>
///     The top-level windows of this desktop, and the process relationships between them.
/// </summary>
/// <remarks>
///     A Photino application is a normal Win32 process hosting WebView2, so its title bar, its dialogs
///     and its popup menus are all ordinary windows. Enumerating them is the part of the picture the
///     DevTools connection cannot see, and it needs no injection into the application.
/// </remarks>
internal static class NativeWindows
{
    /// <summary>The class Windows gives the window behind an open menu.</summary>
    internal const string PopupMenuClass = "#32768";

    /// <summary>The class of a dialog or a message box.</summary>
    internal const string DialogClass = "#32770";

    private const uint SnapshotProcesses = 0x00000002;
    private const uint GwOwner = 4;
    private static readonly nint InvalidHandle = -1;

    /// <summary>Every top-level window of the requested process tree, or the interesting ones.</summary>
    /// <param name="processId">
    ///     The application process. When null the caller has no pid, so the interesting windows of every
    ///     process are returned: open menus, dialogs, the foreground window and anything whose title
    ///     contains <paramref name="titleHint" />.
    /// </param>
    /// <param name="titleHint">The attached page title, used to point at the application when the pid is unknown.</param>
    /// <param name="limit">A cap, so a desktop with hundreds of windows cannot produce a wall of text.</param>
    internal static IReadOnlyList<NativeWindowInfo> Enumerate(int? processId, string? titleHint, int limit = 200)
    {
        var processes = ProcessSnapshot();
        var tree = processId is { } root ? Tree(processes, root) : null;
        var rows = new List<NativeWindowInfo>();

        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var owner);
            var pid = (int)owner;


            if (tree is not null && !tree.Contains(pid))
                return true;

            var info = Describe(handle, pid, processes);

            if (tree is null && !IsInteresting(info, titleHint))
                return true;

            rows.Add(info);

            return rows.Count < limit;
        }, 0);

        return rows;
    }

    /// <summary>Just the handles <see cref="Enumerate" /> would report, for the UI Automation walk.</summary>
    internal static IReadOnlyList<nint> Handles(int? processId, string? titleHint, int limit = 64)
    {
        var processes = ProcessSnapshot();
        var tree = processId is { } root ? Tree(processes, root) : null;
        var handles = new List<nint>();

        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var owner);
            var pid = (int)owner;

            if (tree is not null)
            {
                if (tree.Contains(pid))
                    handles.Add(handle);
            }
            else if (IsInteresting(Describe(handle, pid, processes), titleHint))
                handles.Add(handle);

            return handles.Count < limit;
        }, 0);

        return handles;
    }

    /// <summary>The first visible window of a class, optionally of one process, or zero.</summary>
    internal static nint Find(string className, int? processId)
    {
        nint found = 0;

        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)
                || !ClassNameOf(handle).Equals(className, StringComparison.OrdinalIgnoreCase))
                return true;

            if (processId is { } pid && ProcessOf(handle) != pid)
                return true;

            found = handle;
            return false;
        }, 0);

        return found;
    }

    /// <summary>The window that owns a popup menu window, which is where its <c>WM_COMMAND</c> goes.</summary>
    /// <remarks>
    ///     The menu window does not record its notify window as a <c>GW_OWNER</c>, and while the menu loop
    ///     runs the owning thread reports it through <c>GetGUIThreadInfo</c> instead. When neither answer
    ///     exists, the visible top-level window of the process that created the menu is the last candidate.
    /// </remarks>
    internal static nint OwnerOf(nint window)
    {
        var thread = GetWindowThreadProcessId(window, out _);
        var info = new GuiThreadInfo
        {
            Size = Marshal.SizeOf<GuiThreadInfo>()
        };

        if (GetGUIThreadInfo(thread, ref info) && info.MenuOwner != 0)
            return info.MenuOwner;

        var owner = GetWindow(window, GwOwner);

        if (owner != 0)
            return owner;

        var menuProcess = ProcessOf(window);
        nint candidate = 0;

        EnumWindows((handle, _) =>
        {
            if (handle == window || !IsWindowVisible(handle))
                return true;

            GetWindowThreadProcessId(handle, out var process);

            if (process != menuProcess || GetWindow(handle, GwOwner) == window)
                return true;

            candidate = handle;
            return false;
        }, 0);

        return candidate;
    }

    /// <summary>The process that owns a window.</summary>
    internal static int ProcessOf(nint window)
    {
        GetWindowThreadProcessId(window, out var process);
        return (int)process;
    }

    /// <summary>The window class name, which is what tells a menu from a dialog.</summary>
    internal static string ClassNameOf(nint window)
    {
        var buffer = new StringBuilder(256);
        var length = GetClassNameW(window, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : "";
    }

    /// <summary>The window text, which is the title for a top-level window.</summary>
    internal static string TextOf(nint window)
    {
        var length = GetWindowTextLengthW(window);

        if (length <= 0)
            return "";

        var buffer = new StringBuilder(Math.Min(length + 1, 4096));

        return GetWindowTextW(window, buffer, buffer.Capacity) is var written and > 0
            ? buffer.ToString(0, written)
            : "";
    }

    /// <summary>The window rectangle, or an empty rectangle when the window is gone.</summary>
    internal static NativeRect BoundsOf(nint window) =>
        GetWindowRect(window, out var rect) ? NativeRect.From(rect) : default;

    /// <summary>pid to (parent pid, executable name) for every process on the machine.</summary>
    internal static IReadOnlyDictionary<int, ProcessRow> ProcessSnapshot()
    {
        var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);

        if (snapshot == InvalidHandle)
            return new Dictionary<int, ProcessRow>();

        try
        {
            var entry = new ProcessEntry32
            {
                Size = (uint)Marshal.SizeOf<ProcessEntry32>(),
                ExeFile = ""
            };

            var processes = new Dictionary<int, ProcessRow>();

            if (!Process32FirstW(snapshot, ref entry))
                return processes;

            do
            {
                processes[(int)entry.ProcessId] = new((int)entry.ParentProcessId, entry.ExeFile);
            } while (Process32NextW(snapshot, ref entry));

            return processes;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    /// <summary>The process itself plus every descendant, or just the process when it is already gone.</summary>
    internal static HashSet<int> Tree(IReadOnlyDictionary<int, ProcessRow> processes, int root)
    {
        var tree = new HashSet<int>
        {
            root
        };

        // One pass per generation. The snapshot is a few hundred entries, so the repeated scan is cheaper
        // than building and maintaining a children index, and it cannot loop forever on a recycled pid.
        for (var generation = 0; generation < 16; generation++)
        {
            var added = false;

            foreach (var (pid, row) in processes)
                if (tree.Contains(row.Parent) && tree.Add(pid))
                    added = true;

            if (!added)
                break;
        }

        return tree;
    }

    private static bool IsInteresting(NativeWindowInfo info, string? titleHint) =>
        info.IsPopupMenu
        || info.IsDialog
        || info.Handle == GetForegroundWindow()
        || titleHint is { Length: > 0 } hint && info.Text.Contains(hint, StringComparison.OrdinalIgnoreCase);

    private static NativeWindowInfo Describe(
        nint handle,
        int processId,
        IReadOnlyDictionary<int, ProcessRow> processes) =>
        new(
            handle,
            processId,
            ClassNameOf(handle),
            TextOf(handle),
            IsWindowVisible(handle),
            BoundsOf(handle),
            processes.TryGetValue(processId, out var row) && row.ExeFile.Length > 0 ? row.ExeFile : "?");

    // DllImport keeps the export declarations next to their callers; unsafe code is confined to the
    // UI Automation vtable calls at the bottom of this file.
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassNameW(nint window, StringBuilder buffer, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(nint window, StringBuilder buffer, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextLengthW(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out UiaRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);


    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(nint snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    /// <summary>One row of the process snapshot.</summary>
    /// <param name="Parent">The pid that created the process, which forms the tree the tools enumerate.</param>
    /// <param name="ExeFile">The image name, such as <c>YetAnotherFileManager.exe</c>.</param>
    internal readonly record struct ProcessRow(int Parent, string ExeFile);


    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint ThreadCount;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public nint Active;
        public nint Focus;
        public nint Capture;
        public nint MenuOwner;
        public nint MoveSize;
        public nint Caret;
        public UiaRect CaretRect;
    }

    private delegate bool EnumWindowsProc(nint window, nint parameter);
}

/// <summary>The control types this server can name, mapped both ways.</summary>
/// <remarks>
///     UI Automation identifies a control type by number. A tool caller types <c>MenuItem</c>, and an
///     error message has to say which names are valid instead of echoing a number back.
/// </remarks>
internal static class NativeControlTypes
{
    private static readonly (int Id, string Name)[] Known =
    [
        (50000, "Button"), (50001, "Calendar"), (50002, "CheckBox"), (50003, "ComboBox"),
        (50004, "Edit"), (50005, "Hyperlink"), (50006, "Image"), (50007, "ListItem"),
        (50008, "List"), (50009, "Menu"), (50010, "MenuBar"), (50011, "MenuItem"),
        (50012, "ProgressBar"), (50013, "RadioButton"), (50014, "ScrollBar"), (50015, "Slider"),
        (50016, "Spinner"), (50017, "StatusBar"), (50018, "Tab"), (50019, "TabItem"),
        (50020, "Text"), (50021, "ToolBar"), (50022, "ToolTip"), (50023, "Tree"),
        (50024, "TreeItem"), (50025, "Custom"), (50026, "Group"), (50027, "Thumb"),
        (50028, "DataGrid"), (50029, "DataItem"), (50030, "Document"), (50031, "SplitButton"),
        (50032, "Window"), (50033, "Pane"), (50034, "Header"), (50035, "HeaderItem"),
        (50036, "Table"), (50037, "TitleBar"), (50038, "Separator"), (50039, "SemanticZoom"),
        (50040, "AppBar")
    ];

    /// <summary>The names a caller may pass, for an error message.</summary>
    internal static string Catalogue => string.Join(", ", Known.Select(entry => entry.Name));

    /// <summary>The control type id for a name, ignoring case, spaces and underscores.</summary>
    internal static int? Id(string? text)
    {
        if (text is not { Length: > 0 })
            return null;

        var wanted = Normalise(text);

        foreach (var (id, name) in Known)
            if (Normalise(name) == wanted)
                return id;

        return null;
    }

    /// <summary>The name of a control type id, or the number when it is one this table does not list.</summary>
    internal static string Name(uint id) =>
        Known.FirstOrDefault(entry => entry.Id == id) is { Name: { Length: > 0 } name }
            ? name
            : $"Custom({id})";

    private static string Normalise(string text) =>
        new(text.Where(character => !char.IsWhiteSpace(character) && character != '_' && character != '-')
            .Select(char.ToLowerInvariant)
            .ToArray());
}

/// <summary>What one control in the UI Automation tree looks like from the outside.</summary>
/// <param name="Name">Its accessible name: the caption of a button, the text of a menu item.</param>
/// <param name="ControlType">Its control type name, such as <c>MenuItem</c>.</param>
/// <param name="ClassName">Its window class, which is still the fastest way to recognise a native control.</param>
/// <param name="ProcessId">The process that provides the element.</param>
/// <param name="Bounds">Where it is on screen, in physical pixels.</param>
/// <param name="Enabled">False for a greyed menu item or a disabled button.</param>
/// <param name="Offscreen">True when the provider says it is not visible.</param>
/// <param name="HasInvoke">True when it exposes the Invoke pattern, which is what a click uses.</param>
/// <param name="HasLegacyAction">True when it exposes LegacyIAccessible, the fallback for a click.</param>
internal sealed record NativeControlInfo(
    string Name,
    string ControlType,
    string ClassName,
    int ProcessId,
    NativeRect Bounds,
    bool Enabled,
    bool Offscreen,
    bool HasInvoke,
    bool HasLegacyAction)
{
    /// <summary>One line for a tool result, with everything a caller needs to pick or quote it.</summary>
    public string Describe()
    {
        var flags = new List<string>();

        if (!Enabled) flags.Add("disabled");
        if (Offscreen) flags.Add("offscreen");

        flags.Add(HasInvoke ? "invoke" : HasLegacyAction ? "legacy-action" : "no-action");

        var className = ClassName.Length > 0 ? $" class '{ClassName}'" : "";

        return $"'{Name}' {ControlType}{className} at {Bounds} pid {ProcessId} [{string.Join(", ", flags)}]";
    }
}

/// <summary>A control found in the tree, together with the element needed to act on it.</summary>
/// <remarks>
///     The element is a live COM reference to the provider, so it is held only for as long as the caller
///     needs to invoke it and then released: a search that keeps thousands of those alive would hold the
///     target's UI thread hostage.
/// </remarks>
internal sealed class NativeControl(UiaElement element, NativeControlInfo info) : IDisposable
{
    /// <summary>The provider element itself.</summary>
    internal UiaElement Element { get; } = element;

    /// <summary>What was read from it.</summary>
    internal NativeControlInfo Info { get; } = info;

    /// <inheritdoc />
    public void Dispose() => Element.Dispose();
}

/// <summary>What to look for in the UI Automation tree.</summary>
/// <param name="Name">Case-insensitive substring of the accessible name, or null for any name.</param>
/// <param name="ControlType">A control type id such as <c>MenuItem</c>, or null for any type.</param>
/// <param name="ProcessId">The application process, or null to scan the interesting windows only.</param>
/// <param name="TitleHint">The attached page title, used to find the application when the pid is unknown.</param>
/// <param name="Timeout">How long to keep polling for a control that has not appeared yet.</param>
internal sealed record NativeQuery(
    string? Name,
    int? ControlType,
    int? ProcessId,
    string? TitleHint,
    TimeSpan Timeout);

/// <summary>The outcome of a search: the matches, how much of the tree was read, and anything that went wrong.</summary>
/// <param name="Controls">The matches, in tree order. The caller owns them and must dispose them.</param>
/// <param name="Visited">How many elements were read, which tells a slow scan from an empty desktop.</param>
/// <param name="Truncated">True when the scan stopped at its budget rather than at the end of the tree.</param>
/// <param name="Problem">A sentence to show instead of results when UI Automation could not be used.</param>
internal sealed record NativeSearchResult(
    IReadOnlyList<NativeControl> Controls,
    int Visited,
    bool Truncated,
    string? Problem);

/// <summary>Which route invoked a control, and what happened on the way.</summary>
/// <param name="Ok">True when the call to the provider succeeded.</param>
/// <param name="Route">The pattern or API that worked, empty when none did.</param>
/// <param name="Detail">A sentence naming every route that was tried.</param>
internal sealed record NativeInvokeResult(bool Ok, string Route, string Detail);

/// <summary>
///     Reads the UI Automation tree and invokes what it finds, without touching the pointer.
/// </summary>
/// <remarks>
///     <para>
///         The managed <c>System.Windows.Automation</c> wrapper is not part of the shared framework, and
///         this project takes no external packages, so the client is built from the COM interfaces that
///         ship with Windows: <c>CUIAutomation</c> and the pattern objects it hands out. Invoking through
///         those interfaces is the only way to press a native control without moving the real cursor.
///     </para>
///     <para>
///         The walk is deliberate about two things. It reads only the name and the control type of each
///         element until something matches, because every property read is a cross-process call. And it
///         does not descend into a <c>Document</c>: that is where the web page hands its DOM to UI
///         Automation, and entering it would turn one native menu search into a scan of thousands of
///         HTML elements.
///     </para>
/// </remarks>
internal static class NativeAutomation
{
    private const int TreeScopeChildren = 0x2;
    private const int InvokePatternId = 10000;
    private const int LegacyAccessiblePatternId = 10018;
    private const int MaxVisited = 2000;
    private const int MaxDepth = 24;

    private const uint DocumentControlType = 50030;

    private static readonly Guid AutomationClassId = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");

    /// <summary>Finds controls, polling until one appears or the timeout elapses.</summary>
    internal static async Task<NativeSearchResult> FindAsync(NativeQuery query, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + query.Timeout;

        while (true)
        {
            var pass = await Task.Run(() => Scan(query), cancellationToken);

            if (pass.Problem is not null || pass.Controls.Count > 0 || DateTime.UtcNow >= deadline)
                return pass;

            await Task.Delay(150, cancellationToken);
        }
    }

    /// <summary>Reads the tree of one window only, used for the menu's UI Automation fallback.</summary>
    internal static NativeSearchResult ScanWindow(nint window, string? name, int? controlType)
    {
        var query = new NativeQuery(name, controlType, null, null, TimeSpan.Zero);
        return Scan(query, [window]);
    }

    /// <summary>Finds a control inside one window and invokes it, used by the menu's last resort.</summary>
    internal static NativeInvokeResult InvokeInWindow(nint window, string name)
    {
        var found = ScanWindow(window, name, null);

        if (found.Problem is not null)
            return new(false, "", found.Problem);

        if (found.Controls.Count == 0)
            return new(false, "",
                $"UI Automation did not see an item named '{name}' in window 0x{window:X}.");

        try
        {
            return Invoke(found.Controls[0]);
        }
        finally
        {
            foreach (var control in found.Controls)
                control.Dispose();
        }
    }

    /// <summary>Invokes a found control through UI Automation, then through its legacy action.</summary>
    /// <remarks>
    ///     A menu item, a button and a list row all expose Invoke often enough to try first. What does not
    ///     is usually reachable through LegacyIAccessible, which is the bridge every Win32 control still
    ///     answers, so that is the second attempt rather than a click at a coordinate.
    /// </remarks>
    internal static NativeInvokeResult Invoke(NativeControl control)
    {
        var tried = new List<string>();

        if (control.Element.TryGetPattern(InvokePatternId, UiaInvokePattern.Iid, out var invoke))
            try
            {
                try
                {
                    UiaInvokePattern.Invoke(invoke);
                    return new(true, "UI Automation Invoke pattern",
                        "'" + control.Info.Name + "' was invoked through the UI Automation Invoke pattern.");
                }
                catch (COMException exception)
                {
                    tried.Add($"the Invoke pattern failed ({exception.HResult:X8}: {exception.Message})");
                }
            }
            finally
            {
                Com.Release(invoke);
            }
        else
            tried.Add("it exposes no Invoke pattern");

        if (control.Element.TryGetPattern(LegacyAccessiblePatternId, UiaLegacyAccessiblePattern.Iid, out var legacy))
            try
            {
                try
                {
                    UiaLegacyAccessiblePattern.DoDefaultAction(legacy);
                    return new(true, "LegacyIAccessible.DoDefaultAction",
                        "'" + control.Info.Name + "' was invoked through LegacyIAccessible.DoDefaultAction.");
                }
                catch (COMException exception)
                {
                    tried.Add($"LegacyIAccessible.DoDefaultAction failed ({exception.HResult:X8}: {exception.Message})");
                }
            }
            finally
            {
                Com.Release(legacy);
            }
        else
            tried.Add("it exposes no LegacyIAccessible pattern");

        return new(false, "",
            $"'{control.Info.Name}' could not be invoked: {string.Join("; ", tried)}. "
            + "Nothing was clicked, because a click at a guessed coordinate would move the real pointer.");
    }

    /// <summary>Reads the tree of the windows in scope and keeps the elements that match.</summary>
    private static NativeSearchResult Scan(NativeQuery query, IReadOnlyList<nint>? windows = null)
    {
        UiaAutomation automation;

        try
        {
            automation = UiaAutomation.Create(AutomationClassId);
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or NotSupportedException)
        {
            return new([], 0, false,
                "UI Automation could not be started: " + exception.Message
                                                       + ". Native dialogs and menus cannot be reached without it.");
        }

        var handles = windows ?? NativeWindows.Handles(query.ProcessId, query.TitleHint);
        var matches = new List<NativeControl>();
        var visited = 0;
        var truncated = false;

        using (automation)
        {
            var condition = automation.CreateTrueCondition();

            try
            {
                foreach (var handle in handles)
                {
                    UiaElement root;

                    try
                    {
                        root = automation.ElementFromHandle(handle);
                    }
                    catch (COMException)
                    {
                        // An empty or vanished window has no element; the next one may still have one.
                        continue;
                    }

                    Walk(condition, root, query, matches, ref visited, ref truncated);

                    if (visited >= MaxVisited || matches.Count >= 50)
                    {
                        truncated = truncated || matches.Count >= 50;
                        break;
                    }
                }
            }
            catch (Exception exception) when (exception is COMException or InvalidCastException)
            {
                foreach (var match in matches)
                    match.Dispose();

                return new([], visited, truncated,
                    "UI Automation refused the search: " + exception.Message);
            }
            finally
            {
                Com.Release(condition);
            }
        }

        return new(matches, visited, truncated, null);
    }

    private static void Walk(
        nint condition,
        UiaElement root,
        NativeQuery query,
        List<NativeControl> matches,
        ref int visited,
        ref bool truncated)
    {
        var stack = new Stack<(UiaElement Element, int Depth)>();
        stack.Push((root, 0));

        try
        {
            while (stack.Count > 0)
            {
                var (element, depth) = stack.Pop();
                var keep = false;

                try
                {
                    if (visited >= MaxVisited)
                    {
                        truncated = true;
                        return;
                    }

                    visited++;

                    if (QuickLook(element) is not { } look)
                        continue;

                    if (Matches(query, look))
                    {
                        matches.Add(new(element, Describe(element, look)));
                        keep = true;

                        if (matches.Count >= 50)
                        {
                            truncated = true;
                            return;
                        }
                    }

                    if (depth >= MaxDepth || look.ControlType == DocumentControlType)
                        continue;

                    UiaElementArray children;

                    try
                    {
                        children = element.FindAll(TreeScopeChildren, condition);
                    }
                    catch (COMException)
                    {
                        continue;
                    }

                    using (children)
                    {
                        var count = 0;

                        try
                        {
                            count = children.Length;
                        }
                        catch (COMException)
                        {
                            count = 0;
                        }

                        for (var index = count - 1; index >= 0; index--)
                            try
                            {
                                stack.Push((children.GetElement(index), depth + 1));
                            }
                            catch (COMException)
                            {
                                // A child that vanished between the enumeration and the read is skipped.
                            }
                    }
                }
                finally
                {
                    if (!keep)
                        element.Dispose();
                }
            }
        }
        finally
        {
            while (stack.Count > 0)
                stack.Pop().Element.Dispose();
        }
    }

    /// <summary>The name and control type of an element, read as cheaply as the provider allows.</summary>
    private static (string Name, uint ControlType)? QuickLook(UiaElement element)
    {
        try
        {
            return (element.CurrentName, (uint)element.CurrentControlType);
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static bool Matches(NativeQuery query, (string Name, uint ControlType) look)
    {
        if (query.ControlType is { } type && look.ControlType != (uint)type)
            return false;

        return query.Name is not { Length: > 0 } name
               || look.Name.Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    private static NativeControlInfo Describe(UiaElement element, (string Name, uint ControlType) look)
    {
        var controlType = NativeControlTypes.Name(look.ControlType);

        try
        {
            return new(
                look.Name,
                controlType,
                element.CurrentClassName,
                element.CurrentProcessId,
                NativeRect.From(element.CurrentBoundingRectangle),
                element.CurrentIsEnabled != 0,
                element.CurrentIsOffscreen != 0,
                HasPattern(element, InvokePatternId, UiaInvokePattern.Iid),
                HasPattern(element, LegacyAccessiblePatternId, UiaLegacyAccessiblePattern.Iid));
        }
        catch (COMException)
        {
            // The element went away between the search and the read. Its name and type are still true
            // enough to report, and a caller looking for that menu item will simply run the search again.
            return new(look.Name, controlType, "", 0, default, false, true, false, false);
        }
    }

    private static bool HasPattern(UiaElement element, int patternId, Guid iid)
    {
        if (!element.TryGetPattern(patternId, iid, out var pattern))
            return false;

        Com.Release(pattern);
        return true;
    }
}

/// <summary>One item of an open native menu, as the menu itself reports it.</summary>
/// <param name="Position">Its index in the menu, counting separators, which is what the keyboard walks.</param>
/// <param name="CommandId">The id it posts in <c>WM_COMMAND</c>; zero for a submenu or an owner-drawn row.</param>
/// <param name="Text">Its label without the accelerator column.</param>
/// <param name="Accelerator">The shortcut the menu displays, when it has one.</param>
/// <param name="Enabled">False for a greyed item, which the menu refuses to run.</param>
/// <param name="Checked">True for a checked or radio item.</param>
/// <param name="Submenu">True when the row opens a submenu instead of running a command.</param>
internal sealed record NativeMenuItem(
    int Position,
    uint CommandId,
    string Text,
    string Accelerator,
    bool Enabled,
    bool Checked,
    bool Submenu);

/// <summary>How an item of an open menu was activated, and everything that was tried.</summary>
/// <param name="Ok">True when the route ran.</param>
/// <param name="Closed">
///     True when the menu window was gone afterwards, which is the only proof that the
///     application accepted the choice and left <c>TrackPopupMenu</c>.
/// </param>
/// <param name="Route">The route that ran, empty when none did.</param>
/// <param name="Detail">A sentence listing every route that was attempted.</param>
internal sealed record NativeActivation(bool Ok, bool Closed, string Route, string Detail);

/// <summary>
///     The native popup menu that is currently open, the one window the webview cannot reach.
/// </summary>
/// <remarks>
///     When a menu is tracked, Windows creates a window of class <c>#32768</c> and blocks the application
///     inside <c>TrackPopupMenu</c>. That window answers <c>MN_GETHMENU</c> with the handle of the menu it
///     is showing, which turns the whole menu - labels, accelerator keys, greyed rows, command ids - into
///     data, and makes choosing a row a matter of posting the command the menu would have posted itself.
/// </remarks>
internal static class NativePopupMenu
{
    /// <summary><c>MN_GETHMENU</c> as winuser.h defines it, which the menu window answers.</summary>
    private const uint MnGetMenu = 0x01E1;

    /// <summary>The same request written as <c>WM_USER + 0x1E1</c>, as some documentation spells it.</summary>
    private const uint MnGetMenuAsUser = 0x0400 + 0x01E1;

    private const uint WmCommand = 0x0111;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint VirtualKeyDown = 0x28;
    private const uint VirtualKeyReturn = 0x0D;

    private const uint MfByPosition = 0x0400;
    private const uint MfGrayed = 0x00000001;
    private const uint MfDisabled = 0x00000002;
    private const uint MfChecked = 0x00000008;
    private const uint MfPopup = 0x00000010;
    private const uint MfSeparator = 0x00000800;
    private const uint StateInvalid = 0xFFFFFFFF;

    /// <summary>The window of the open menu, preferring the requested process, or zero when none is open.</summary>
    /// <remarks>
    ///     Only a visible <c>#32768</c> window is a menu the user is looking at; a hidden one is a menu that
    ///     was created and destroyed, or one belonging to another session.
    /// </remarks>
    internal static nint FindOpenMenu(int? processId) => NativeWindows.Find(NativeWindows.PopupMenuClass, processId);

    /// <summary>The menu handle behind the popup window, or zero when the window does not answer.</summary>
    /// <remarks>
    ///     The request is sent twice because the constant is written two ways in the wild, and a window
    ///     that answers the other spelling simply returns nothing for the first. The answer is accepted
    ///     only when it is a menu with rows, so a stray reply cannot be mistaken for one.
    /// </remarks>
    internal static nint MenuHandle(nint menuWindow)
    {
        foreach (var message in (uint[])[MnGetMenu, MnGetMenuAsUser])
        {
            if (SendMessageTimeoutW(menuWindow, message, 0, 0, 0x0002, 500, out var answer) == 0)
                continue;

            if (answer != 0 && GetMenuItemCount(answer) > 0)
                return answer;
        }

        return 0;
    }

    /// <summary>The rows of a menu, separators removed, with the raw positions kept for the keyboard walk.</summary>
    internal static IReadOnlyList<NativeMenuItem> Items(nint menu)
    {
        var count = GetMenuItemCount(menu);
        var items = new List<NativeMenuItem>();

        for (var position = 0; position < count; position++)
        {
            var state = GetMenuState(menu, (uint)position, MfByPosition);

            if (state == StateInvalid)
                continue;

            var label = new StringBuilder(512);
            var length = GetMenuStringW(menu, (uint)position, label, label.Capacity, MfByPosition);
            var text = length > 0 ? label.ToString(0, Math.Min(length, label.Capacity - 1)) : "";

            var separator = (state & MfSeparator) != 0 || text.Length == 0 && GetMenuItemID(menu, position) == 0;

            if (separator)
                continue;

            var tab = text.IndexOf('\t');
            var accelerator = "";

            if (tab >= 0)
            {
                accelerator = text[(tab + 1)..].Trim();
                text = text[..tab];
            }

            items.Add(new(
                position,
                GetMenuItemID(menu, position),
                text.Replace("&", "", StringComparison.Ordinal).Trim(),
                accelerator,
                (state & (MfGrayed | MfDisabled)) == 0,
                (state & MfChecked) != 0,
                (state & MfPopup) != 0));
        }

        return items;
    }

    /// <summary>Posts the command the menu would have posted, which is how a row is chosen without a pointer.</summary>
    /// <remarks>
    ///     The menu loop sends <c>WM_COMMAND</c> with the item id to the owner window when a row is picked,
    ///     so posting the same message is the closest thing to the user's choice that stays in the message
    ///     queue. It is not certain to end the menu - a menu that returns its id rather than posting it
    ///     keeps the application inside <c>TrackPopupMenu</c> - which is why the caller checks whether the
    ///     menu closed and falls back to the keyboard.
    /// </remarks>
    internal static NativeActivation PostCommand(nint menuWindow, NativeMenuItem item)
    {
        if (item.CommandId == 0)
            return new(false, false, "", "the row has no command id, so there is no WM_COMMAND to post");

        var owner = NativeWindows.OwnerOf(menuWindow);

        if (owner == 0)
            return new(false, false, "", "the menu window reported no owner to send WM_COMMAND to");

        if (!PostMessageW(owner, WmCommand, item.CommandId, 0))
            return new(false, false, "",
                $"posting WM_COMMAND to 0x{owner:X} failed (error {Marshal.GetLastWin32Error()})");

        var closed = WaitForClose(menuWindow, 600);

        return new(true, closed, "WM_COMMAND",
            $"posted WM_COMMAND {item.CommandId} to 0x{owner:X} "
            + $"(class '{NativeWindows.ClassNameOf(owner)}'"
            + (NativeWindows.TextOf(owner) is { Length: > 0 } title ? $", \"{title}\"" : "")
            + ")" + (closed ? "; the menu closed." : "; the menu is still open."));
    }

    /// <summary>Walks the highlight down to the row and presses Enter, as a keyboard user would.</summary>
    /// <remarks>
    ///     The menu runs its own message loop and reads messages addressed to its window, so posted key
    ///     messages are delivered to it without touching the global input queue. Rows that are greyed are
    ///     skipped by the menu itself, so only the enabled rows before the target are counted.
    /// </remarks>
    internal static NativeActivation PressKeys(nint menuWindow, IReadOnlyList<NativeMenuItem> items, int listedIndex)
    {
        var steps = 1;

        for (var index = 0; index < listedIndex && index < items.Count; index++)
            if (items[index].Enabled)
                steps++;

        for (var step = 0; step < steps; step++)
        {
            PostMessageW(menuWindow, WmKeyDown, VirtualKeyDown, 0);
            PostMessageW(menuWindow, WmKeyUp, VirtualKeyDown, 0);
        }

        PostMessageW(menuWindow, WmKeyDown, VirtualKeyReturn, 0);
        PostMessageW(menuWindow, WmKeyUp, VirtualKeyReturn, 0);

        var closed = WaitForClose(menuWindow, 600);

        return new(true, closed, "keyboard",
            $"posted {steps} VK_DOWN then VK_RETURN to the menu window"
            + (closed ? "; the menu closed." : "; the menu is still open."));
    }

    /// <summary>True while the menu window still exists, which means the application is still inside the menu.</summary>
    internal static bool IsOpen(nint menuWindow) => menuWindow != 0 && IsWindow(menuWindow);

    /// <summary>Dismisses a menu that every route left open, so the application is not left blocked.</summary>
    internal static bool Dismiss(nint menuWindow)
    {
        PostMessageW(menuWindow, WmKeyDown, 0x1B, 0);
        PostMessageW(menuWindow, WmKeyUp, 0x1B, 0);

        return WaitForClose(menuWindow, 400);
    }

    private static bool WaitForClose(nint window, int milliseconds)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);

        while (DateTime.UtcNow < deadline)
        {
            if (!IsWindow(window))
                return true;

            Thread.Sleep(25);
        }

        return !IsWindow(window);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam,
        uint flags, uint timeoutMs, out nint result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMenuItemCount(nint menu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetMenuStringW(nint menu, uint item, StringBuilder text, int capacity, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetMenuState(nint menu, uint item, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetMenuItemID(nint menu, int position);
}

/// <summary>
///     Calls UI Automation through the COM vtable instead of built-in COM interop.
/// </summary>
/// <remarks>
///     Native AOT does not support the runtime COM activation and reflection behind
///     Type.GetTypeFromCLSID and Activator.CreateInstance. The client is created with CoCreateInstance and
///     its methods are invoked through vtable slots with function pointers, so nothing is marshalled by
///     the CLR and no COM metadata is needed at runtime. Each member number is the COM interface's
///     declaration order starting at 1, after IUnknown's QueryInterface/AddRef/Release slots.
/// </remarks>
internal static unsafe class Com
{
    private const uint ClsCtxInProcServer = 0x1;
    private const uint ClsCtxLocalServer = 0x4;

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid classId, nint outer, uint context, in Guid interfaceId,
        out nint instance);

    [DllImport("oleaut32.dll")]
    private static extern void SysFreeString(nint value);

    internal static nint CreateInstance(Guid classId, Guid interfaceId)
    {
        var hr = CoCreateInstance(in classId, 0, ClsCtxInProcServer | ClsCtxLocalServer, in interfaceId,
            out var instance);
        ThrowIfFailed(hr);
        return Require(instance, "CoCreateInstance returned no interface");
    }

    /// <summary>The vtable address of one interface member, counted from 1 after IUnknown.</summary>
    internal static nint Slot(nint instance, int member) => ((nint*)(*(nint**)instance))[member + 2];

    internal static void Release(nint instance)
    {
        if (instance == 0)
            return;

        ((delegate* unmanaged[Stdcall]<nint, uint>)((nint*)(*(nint**)instance))[2])(instance);
    }

    internal static void ThrowIfFailed(int hr)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);
    }

    internal static nint Require(nint instance, string detail) =>
        instance == 0 ? throw new COMException(detail) : instance;

    internal static void FreeBstr(nint value) => SysFreeString(value);
}

/// <summary>Owns one COM interface pointer and releases it deterministically, with a finalizer as a net.</summary>
internal abstract unsafe class ComObject(nint pointer) : IDisposable
{
    private nint _pointer = pointer;

    protected nint Pointer => _pointer;

    public void Dispose()
    {
        var pointer = Interlocked.Exchange(ref _pointer, 0);
        Com.Release(pointer);
        GC.SuppressFinalize(this);
    }

    ~ComObject() => Dispose();
}

internal sealed unsafe class UiaAutomation(nint pointer) : ComObject(pointer)
{
    private const int ElementFromHandleMember = 4;
    private const int CreateTrueConditionMember = 19;

    internal static readonly Guid Iid = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");

    internal static UiaAutomation Create(Guid classId) => new(Com.CreateInstance(classId, Iid));

    internal UiaElement ElementFromHandle(nint window)
    {
        nint element = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Com.Slot(Pointer, ElementFromHandleMember))(
            Pointer, window, &element);
        Com.ThrowIfFailed(hr);
        return new UiaElement(Com.Require(element, "IUIAutomation.ElementFromHandle returned null"));
    }

    internal nint CreateTrueCondition()
    {
        nint condition = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Com.Slot(Pointer, CreateTrueConditionMember))(
            Pointer, &condition);
        Com.ThrowIfFailed(hr);
        return Com.Require(condition, "IUIAutomation.CreateTrueCondition returned null");
    }
}

internal sealed unsafe class UiaElement(nint pointer) : ComObject(pointer)
{
    private const int FindAllMember = 4;
    private const int GetCurrentPatternAsMember = 12;
    private const int CurrentProcessIdMember = 18;
    private const int CurrentControlTypeMember = 19;
    private const int CurrentNameMember = 21;
    private const int CurrentIsEnabledMember = 26;
    private const int CurrentClassNameMember = 28;
    private const int CurrentIsOffscreenMember = 36;
    private const int CurrentBoundingRectangleMember = 41;

    internal static readonly Guid Iid = new("d22108aa-8ac5-49a5-837b-37bbb3d7591e");

    internal int CurrentProcessId => GetInt(CurrentProcessIdMember);

    internal int CurrentControlType => GetInt(CurrentControlTypeMember);

    internal string CurrentName => GetString(CurrentNameMember);

    internal int CurrentIsEnabled => GetInt(CurrentIsEnabledMember);

    internal string CurrentClassName => GetString(CurrentClassNameMember);

    internal int CurrentIsOffscreen => GetInt(CurrentIsOffscreenMember);

    internal UiaRect CurrentBoundingRectangle => GetRect(CurrentBoundingRectangleMember);

    internal UiaElementArray FindAll(int scope, nint condition)
    {
        nint found = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int, nint, nint*, int>)Com.Slot(Pointer, FindAllMember))(
            Pointer, scope, condition, &found);
        Com.ThrowIfFailed(hr);
        return new UiaElementArray(Com.Require(found, "IUIAutomationElement.FindAll returned null"));
    }

    internal bool TryGetPattern(int patternId, Guid iid, out nint pattern)
    {
        nint result = 0;
        var interfaceId = iid;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)Com.Slot(Pointer,
            GetCurrentPatternAsMember))(Pointer, patternId, &interfaceId, &result);

        if (hr < 0)
        {
            if (result != 0)
                Com.Release(result);

            pattern = 0;
            return false;
        }

        pattern = result;
        return result != 0;
    }

    private int GetInt(int member)
    {
        var value = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)Com.Slot(Pointer, member))(Pointer, &value);
        Com.ThrowIfFailed(hr);
        return value;
    }

    private string GetString(int member)
    {
        nint value = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Com.Slot(Pointer, member))(Pointer, &value);
        Com.ThrowIfFailed(hr);

        if (value == 0)
            return "";

        try
        {
            return Marshal.PtrToStringBSTR(value) ?? "";
        }
        finally
        {
            Com.FreeBstr(value);
        }
    }

    private UiaRect GetRect(int member)
    {
        var value = default(UiaRect);
        var hr = ((delegate* unmanaged[Stdcall]<nint, UiaRect*, int>)Com.Slot(Pointer, member))(Pointer, &value);
        Com.ThrowIfFailed(hr);
        return value;
    }
}

internal sealed unsafe class UiaElementArray(nint pointer) : ComObject(pointer)
{
    private const int LengthMember = 1;
    private const int GetElementMember = 2;

    internal int Length
    {
        get
        {
            var value = 0;
            var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)Com.Slot(Pointer, LengthMember))(Pointer, &value);
            Com.ThrowIfFailed(hr);
            return value;
        }
    }

    internal UiaElement GetElement(int index)
    {
        nint element = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)Com.Slot(Pointer, GetElementMember))(
            Pointer, index, &element);
        Com.ThrowIfFailed(hr);
        return new UiaElement(Com.Require(element, "IUIAutomationElementArray.GetElement returned null"));
    }
}

internal static unsafe class UiaInvokePattern
{
    private const int InvokeMember = 1;

    internal static readonly Guid Iid = new("fb377fbe-8ea6-46d5-9c73-6499642d3059");

    internal static void Invoke(nint instance)
    {
        var hr = ((delegate* unmanaged[Stdcall]<nint, int>)Com.Slot(instance, InvokeMember))(instance);
        Com.ThrowIfFailed(hr);
    }
}

internal static unsafe class UiaLegacyAccessiblePattern
{
    private const int DoDefaultActionMember = 2;

    internal static readonly Guid Iid = new("944de083-8fb8-45cf-bcb7-c477acb2f897");

    internal static void DoDefaultAction(nint instance)
    {
        var hr = ((delegate* unmanaged[Stdcall]<nint, int>)Com.Slot(instance, DoDefaultActionMember))(instance);
        Com.ThrowIfFailed(hr);
    }
}

/// <summary>A rectangle as the UI Automation vtable writes it.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct UiaRect
{
    /// <summary>Left edge.</summary>
    public int Left;

    /// <summary>Top edge.</summary>
    public int Top;

    /// <summary>Right edge.</summary>
    public int Right;

    /// <summary>Bottom edge.</summary>
    public int Bottom;
}