using System.Globalization;
using System.Text;
using Photino.Mcp.Mcp;
using Photino.Mcp.Photino;

namespace Photino.Mcp.Tools;

/// <summary>
///     The tools for everything that lives outside the web page: native dialogs, message boxes and the
///     application's shell context menu.
/// </summary>
/// <remarks>
///     <para>
///         The rest of this server drives the page over DevTools, which is exact and cannot move the user's
///         pointer. A native dialog or a shell popup menu is not in the page at all, so it needs the two
///         layers underneath: <c>EnumWindows</c> to see it and UI Automation to press it. Every handler here
///         keeps the same promise - the real cursor never moves and no global input is synthesised.
///     </para>
///     <para>
///         The awkward part is identity. The attached target is a <c>CdpTarget</c> with an id, a title and a
///         URL, and none of those carries a process id; the DevTools port the server is talking to is not
///         exposed by the connection either. So the process is a tool argument: pass <c>processId</c> when
///         the caller knows it, and when it is absent the tools fall back to the interesting windows of the
///         whole desktop, narrowed by the attached title. Every result says which of the two happened.
///     </para>
/// </remarks>
internal static class NativeHandlers
{
    /// <summary>Lists the top-level windows of the application, including the ones outside the webview.</summary>
    public static Task<ToolCallResult> WindowsAsync(PhotinoSession session, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var processId = ProcessId(args, session);
        var titleHint = session.Target?.Title;

        return Task.Run(() => List(processId, titleHint), cancellationToken);
    }

    /// <summary>Finds a native control by accessible name and control type.</summary>
    public static async Task<ToolCallResult> FindAsync(PhotinoSession session, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var query = Query(session, args);
        var found = await NativeAutomation.FindAsync(query, cancellationToken);

        try
        {
            if (found.Problem is not null)
                return ToolCallResult.Error(found.Problem);

            if (found.Controls.Count == 0)
                return ToolCallResult.Text(Missing(query, found, "control"));

            var builder = new StringBuilder();
            builder.AppendLine($"{found.Controls.Count} control(s) matched, after reading {found.Visited} element(s):");

            for (var index = 0; index < found.Controls.Count; index++)
                builder.AppendLine($"[{index}] {found.Controls[index].Info.Describe()}");

            AppendTruncation(builder, found);
            AppendScope(builder, query.ProcessId, session.Target?.Title);

            return ToolCallResult.Text(builder.ToString().TrimEnd());
        }
        finally
        {
            foreach (var control in found.Controls)
                control.Dispose();
        }
    }

    /// <summary>Invokes a native control through UI Automation, without moving the cursor.</summary>
    public static async Task<ToolCallResult> ClickAsync(PhotinoSession session, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var query = Query(session, args);
        var index = args.Integer("index", 0);
        if (index < 0)
            return ToolCallResult.Error("'index' must not be negative.");

        var found = await FindEnoughAsync(query, index, cancellationToken);

        try
        {
            if (found.Problem is not null)
                return ToolCallResult.Error(found.Problem);

            if (found.Controls.Count == 0)
                return ToolCallResult.Error(Missing(query, found, "control"));

            if (found.Controls.Count <= index)
                return ToolCallResult.Error(
                    $"only {found.Controls.Count} control(s) matched, so index {index} does not exist. "
                    + "Call native_find to see what did match.");

            var target = found.Controls[index];
            var outcome = await Task.Run(() => NativeAutomation.Invoke(target), cancellationToken);

            return outcome.Ok
                ? ToolCallResult.Text($"{outcome.Route}: {outcome.Detail}")
                : ToolCallResult.Error(outcome.Detail);
        }
        finally
        {
            foreach (var control in found.Controls)
                control.Dispose();
        }
    }

    /// <summary>Lists or chooses an item of a native popup menu that is currently open.</summary>
    /// <remarks>
    ///     Both actions wait for the menu to react, which is a few hundred milliseconds of polling, so they
    ///     run on the pool rather than on the thread that reads the protocol.
    /// </remarks>
    public static async Task<ToolCallResult> MenuAsync(PhotinoSession session, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var action = (args.String("action") ?? "list").Trim().ToLowerInvariant();
        var processId = ProcessId(args, session);

        return action switch
        {
            "list" => await Task.Run(() => ListMenu(processId), cancellationToken),
            "click" => await Task.Run(() => ClickMenuAsync(processId, args, cancellationToken), cancellationToken),
            _ => throw new ToolException("'action' must be 'list' or 'click'.")
        };
    }

    private static ToolCallResult List(int? processId, string? titleHint)
    {
        var windows = NativeWindows.Enumerate(processId, titleHint);

        if (windows.Count == 0)
            return ToolCallResult.Error(
                processId is { } empty
                    ? $"no top-level window belongs to process {empty} or any process it started. "
                      + "The application may have exited, or its windows belong to a process it did not start; "
                      + "call native_windows without processId to see everything on the desktop."
                    : "no top-level window matched: no menu is open, no dialog is showing, and no window "
                      + "belongs to the foreground application. Call session_info to check that a target is "
                      + "attached, or pass processId to list one application's windows.");

        var builder = new StringBuilder();
        builder.AppendLine(processId is { } root
            ? $"Top-level windows of process {root} and the processes it started ({windows.Count}):"
            : $"Top-level windows of every process ({windows.Count}), filtered to the interesting ones:");

        builder.AppendLine();
        builder.AppendLine(Table(windows));

        var helpers = windows.Count(window => processId is { } owner && window.ProcessId != owner);
        var menus = windows.Count(window => window.IsPopupMenu);
        var dialogs = windows.Count(window => window.IsDialog);

        builder.AppendLine();
        builder.AppendLine($"{menus} popup menu(s), {dialogs} dialog(s), {helpers} window(s) from a child process.");

        AppendScope(builder, processId, titleHint);

        return ToolCallResult.Text(builder.ToString().TrimEnd());
    }

    private static string Table(IReadOnlyList<NativeWindowInfo> windows)
    {
        var builder = new StringBuilder();

        builder.AppendLine(
            "hwnd        pid     vis  kind          class                          rect                 process");
        builder.AppendLine(
            "----------  ------  ---  ------------  -----------------------------  -------------------  ----------------------------");

        foreach (var window in windows)
        {
            builder
                .Append(Format(window.Handle).PadRight(10)).Append("  ")
                .Append(window.ProcessId.ToString(CultureInfo.InvariantCulture).PadRight(6)).Append("  ")
                .Append((window.Visible ? "yes" : "no").PadRight(3)).Append("  ")
                .Append(window.Kind.PadRight(12)).Append("  ")
                .Append(Clip(window.ClassName, 29).PadRight(29)).Append("  ")
                .Append(window.Bounds.ToString().PadRight(19)).Append("  ")
                .Append(Clip(window.ProcessName, 28));

            if (window.Text.Length > 0)
                builder.Append("  \"").Append(Clip(window.Text, 80)).Append('"');

            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }

    private static ToolCallResult ListMenu(int? processId)
    {
        var menuWindow = NativePopupMenu.FindOpenMenu(processId);

        if (menuWindow == 0)
            return ToolCallResult.Error(
                "no native popup menu is open (no visible #32768 window). Open the menu first - a right "
                + "click in the application, or whatever it uses to show its shell menu - and call native_menu "
                + "again while it is up. If the menu belongs to a process this server did not guess, pass processId.");

        var items = NativePopupMenu.Items(NativePopupMenu.MenuHandle(menuWindow)) is { Count: > 0 } native
            ? native
            : null;

        var builder = new StringBuilder();
        builder.AppendLine($"Menu window 0x{menuWindow:X} at {NativeWindows.BoundsOf(menuWindow)}.");

        if (items is null)
        {
            var viaAutomation = MenuThroughAutomation(menuWindow);

            if (viaAutomation.Problem is not null)
                return ToolCallResult.Error(viaAutomation.Problem);

            if (viaAutomation.Controls.Count == 0)
                return ToolCallResult.Error(
                    $"the menu window 0x{menuWindow:X} answered neither MN_GETHMENU with rows nor UI Automation "
                    + "with items, so there is nothing to list. The menu may have closed between the two reads; "
                    + "call native_menu again while it is open.");

            builder.AppendLine("The menu window did not answer MN_GETHMENU, so its rows were read through "
                               + "UI Automation: no command ids and no separators are available this way.");
            builder.AppendLine();

            for (var index = 0; index < viaAutomation.Controls.Count; index++)
                builder.AppendLine($"[{index}] {viaAutomation.Controls[index].Info.Describe()}");

            foreach (var control in viaAutomation.Controls)
                control.Dispose();

            return ToolCallResult.Text(builder.ToString().TrimEnd());
        }

        builder.AppendLine($"{items.Count} item(s), read through MN_GETHMENU:");

        for (var index = 0; index < items.Count; index++)
            builder.AppendLine($"[{index}] {Row(items[index])}");

        builder.AppendLine();
        builder.Append("Choose one with native_menu action=click, either text=<substring> or index=<the number "
                       + "above>. Clicking posts the command the menu would have posted itself; the pointer does not move.");

        return ToolCallResult.Text(builder.ToString());
    }

    private static async Task<ToolCallResult> ClickMenuAsync(int? processId, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var menuWindow = NativePopupMenu.FindOpenMenu(processId);

        if (menuWindow == 0)
            return ToolCallResult.Error(
                "no native popup menu is open (no visible #32768 window), so there is nothing to click. "
                + "Open the application's menu first and call native_menu with action=click while it is up.");

        var wanted = args.String("text");
        var requestedIndex = args.Integer("index", 0);
        var items = NativePopupMenu.Items(NativePopupMenu.MenuHandle(menuWindow));

        if (items.Count == 0)
            return await ClickMenuThroughAutomationAsync(menuWindow, wanted, requestedIndex, cancellationToken);

        var chosen = wanted is { Length: > 0 }
            ? Chosen(items, wanted)
            : requestedIndex >= 0 && requestedIndex < items.Count
                ? requestedIndex
                : -1;

        if (chosen < 0)
            return ToolCallResult.Error(wanted is { Length: > 0 } text
                ? $"no item of the open menu contains '{text}'. The menu has: "
                  + string.Join("; ", items.Select(item => $"'{item.Text}'")) + "."
                : $"index {requestedIndex} is outside the menu, which has {items.Count} item(s). "
                  + "Call native_menu action=list to see them.");

        var item = items[chosen];

        if (!item.Enabled)
            return ToolCallResult.Error(
                $"'{item.Text}' is greyed out in the open menu, so the application would refuse it. "
                + "Nothing was posted.");

        var attempts = new List<string>();

        // Route (a): the command the menu itself would have posted. The menu runs its own modal loop and
        // keeps the owner's queue idle, so a posted command is delivered when that loop ends - which means
        // posting it and then also pressing keys would run the action twice. The menu is therefore closed
        // with Escape instead, which lets the queued command run exactly once.
        var posted = NativePopupMenu.PostCommand(menuWindow, item);

        if (posted.Ok && posted.Closed)
            return ToolCallResult.Text($"Clicked '{item.Text}' through {posted.Route}: {posted.Detail}");

        attempts.Add(posted.Detail);

        if (posted.Ok && NativePopupMenu.Dismiss(menuWindow))
            return ToolCallResult.Text(
                $"Clicked '{item.Text}' through {posted.Route}: {posted.Detail} The menu stayed open, so it "
                + "was dismissed with Escape and the posted command runs once, as soon as the application "
                + "returns from TrackPopupMenu. If this application ignores WM_COMMAND while its menu is up - "
                + "one that acts on the id TrackPopupMenu returns does - then nothing ran, and native_menu "
                + "cannot tell the difference from here. Verify the effect before relying on it.");

        if (posted.Ok)
            return ToolCallResult.Error(
                $"'{item.Text}' was posted through {posted.Route}: {posted.Detail} The menu is still open and "
                + "did not close on Escape. No other route was tried, because posting the command and then "
                + "pressing keys could run the action twice. Press Escape in the application to close it.");

        // Route (b): keyboard navigation, for a menu that could not be given a command at all.
        var keys = NativePopupMenu.PressKeys(menuWindow, items, chosen);

        if (keys.Closed)
            return ToolCallResult.Text($"Clicked '{item.Text}' through {keys.Route}: {keys.Detail} "
                                       + $"{Environment.NewLine}Tried before that: {string.Join("; ", attempts)}");

        attempts.Add(keys.Detail);

        // Route (c): the menu's own UI Automation items, for a menu that ignores both.
        var automation = NativeAutomation.InvokeInWindow(menuWindow, item.Text);
        attempts.Add(automation.Ok ? automation.Detail : "UI Automation: " + automation.Detail);

        if (automation.Ok && !NativePopupMenu.IsOpen(menuWindow))
            return ToolCallResult.Text($"Clicked '{item.Text}' through UI Automation: {automation.Detail} "
                                       + $"{Environment.NewLine}Tried before that: {string.Join("; ", attempts)}");

        var dismissed = NativePopupMenu.Dismiss(menuWindow);

        return ToolCallResult.Error(
            $"'{item.Text}' was not activated. Every route was tried: {string.Join("; ", attempts)}. "
            + (dismissed
                ? "The menu was dismissed so the application is not left blocked."
                : "The menu is still open; press Escape in the application to close it."));
    }

    private static async Task<ToolCallResult> ClickMenuThroughAutomationAsync(nint menuWindow, string? wanted,
        int requestedIndex, CancellationToken cancellationToken)
    {
        var byText = wanted is { Length: > 0 };
        var found = await Task.Run(() => NativeAutomation.ScanWindow(menuWindow, wanted, null), cancellationToken);

        try
        {
            if (found.Problem is not null)
                return ToolCallResult.Error(found.Problem);

            if (found.Controls.Count == 0)
                return ToolCallResult.Error(
                    "the menu window did not answer MN_GETHMENU with any row, and UI Automation did not see the "
                    + "item " + (byText ? $"containing '{wanted}'" : $"at index {requestedIndex}")
                    + " either. Call native_menu action=list to see what the menu does expose.");

            var index = byText ? 0 : requestedIndex;

            if (index < 0)
                return ToolCallResult.Error("'index' must not be negative.");

            if (index >= found.Controls.Count)
                return ToolCallResult.Error(
                    $"index {requestedIndex} is outside the menu, which exposes {found.Controls.Count} item(s) "
                    + "through UI Automation.");

            var outcome = await Task.Run(() => NativeAutomation.Invoke(found.Controls[index]), cancellationToken);

            return outcome.Ok
                ? ToolCallResult.Text($"{outcome.Route}: {outcome.Detail} (the menu did not answer "
                                      + "MN_GETHMENU, so this went through UI Automation instead)")
                : ToolCallResult.Error(outcome.Detail);
        }
        finally
        {
            foreach (var control in found.Controls)
                control.Dispose();
        }
    }

    private static NativeSearchResult MenuThroughAutomation(nint menuWindow) =>
        NativeAutomation.ScanWindow(menuWindow, null, null);

    private static async Task<NativeSearchResult> FindEnoughAsync(NativeQuery query, int needed,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + query.Timeout;

        while (true)
        {
            var found = await NativeAutomation.FindAsync(query with
            {
                Timeout = TimeSpan.Zero
            }, cancellationToken);

            if (found.Problem is not null || found.Controls.Count > needed || DateTime.UtcNow >= deadline)
                return found;

            foreach (var control in found.Controls)
                control.Dispose();

            await Task.Delay(150, cancellationToken);
        }
    }

    private static NativeQuery Query(PhotinoSession session, JsonArgs args)
    {
        var type = args.String("controlType");

        return new(
            args.String("name"),
            type is { Length: > 0 } text
                ? NativeControlTypes.Id(text) ?? throw new ToolException(
                    $"'{text}' is not a control type this server knows. Use one of: {NativeControlTypes.Catalogue}.")
                : null,
            ProcessId(args, session),
            session.Target?.Title,
            TimeSpan.FromMilliseconds(Math.Clamp(args.Integer("timeoutMs", 3000), 0, 60_000)));
    }

    private static int? ProcessId(JsonArgs args, PhotinoSession session) =>
        args.Number("processId") is { } value ? (int)Math.Round(value) : session.AttachedProcessId;

    private static int Chosen(IReadOnlyList<NativeMenuItem> items, string text)
    {
        for (var index = 0; index < items.Count; index++)
            if (items[index].Text.Contains(text, StringComparison.OrdinalIgnoreCase))
                return index;

        return -1;
    }

    private static string Row(NativeMenuItem item)
    {
        var builder = new StringBuilder();

        builder.Append($"id {item.CommandId,5}  '{item.Text}'");

        if (item.Accelerator.Length > 0)
            builder.Append("  ").Append(item.Accelerator);

        if (!item.Enabled)
            builder.Append("  [disabled]");

        if (item.Checked)
            builder.Append("  [checked]");

        if (item.Submenu)
            builder.Append("  [submenu]");

        return builder.ToString();
    }

    private static string Missing(NativeQuery query, NativeSearchResult found, string what)
    {
        var named = query.Name is { Length: > 0 } name ? $" named '{name}'" : "";
        var typed = query.ControlType is { } type ? $" of type {NativeControlTypes.Name((uint)type)}" : "";

        var text = $"no native {what}{typed}{named} appeared within {query.Timeout.TotalMilliseconds:0} ms; "
                   + $"{found.Visited} element(s) were read.";

        if (query.ProcessId is null)
            text += " No processId was given, so only the interesting windows of the whole desktop were read: "
                    + "open menus, dialogs, the foreground window and windows whose title matches the attached one. "
                    + "Pass processId when the control is inside an ordinary application window.";

        return text;
    }

    private static void AppendTruncation(StringBuilder builder, NativeSearchResult found)
    {
        if (found.Truncated)
            builder.AppendLine("The scan stopped at its budget, and more controls may exist below what was read. "
                               + "Narrow the search with controlType or processId.");
    }

    private static void AppendScope(StringBuilder builder, int? processId, string? titleHint)
    {
        builder.AppendLine();

        builder.Append(processId is { } pid
            ? $"processId {pid} scopes the listing to that process and the processes it started."
            : "No processId is known. The target is attached but its application process could not be "
              + "found from the DevTools port, so the whole desktop was read and narrowed to the windows "
              + "that matter. Pass processId - 'Get-Process <name>' prints it - to restrict the result "
              + "to one application.");

        if (titleHint is { Length: > 0 } title)
            builder.Append($" The attached title is '{Clip(title, 80)}'; windows whose title matches it belong to it.");
    }

    private static string Format(nint handle) => $"0x{handle:X8}";

    private static string Clip(string value, int length)
    {
        var single = value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

        return single.Length <= length ? single : single[..length] + "...";
    }
}