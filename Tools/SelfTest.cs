using System.Globalization;
using System.Text.Json;
using Photino.Mcp.Input;
using Photino.Mcp.Mcp;
using Photino.Mcp.Photino;

namespace Photino.Mcp.Tools;

/// <summary>
///     The self test: the one tool that answers "does this machine actually run input through the
///     protocol, and does the real mouse stay where the user left it".
/// </summary>
/// <remarks>
///     It drives a built-in page rather than the application under test, because the point is to check
///     the transport, not the app. The page records every event together with <c>isTrusted</c>, so a
///     synthetic DOM event would fail the check even if it looked identical otherwise.
/// </remarks>
public sealed partial class PhotinoToolHost
{
    private async Task<ToolCallResult> SelfTestAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var restore = args.Flag("restore", true);
        var keepTestPage = args.Flag("keepTestPage", false);
        var originalUrl = (await _session.HealthAsync(cancellationToken))?.Href;
        var dataUrl = "data:text/html;charset=utf-8," + Uri.EscapeDataString(TestPage.Html);

        if (!await _session.NavigateAsync(dataUrl, TimeSpan.FromSeconds(15), cancellationToken))
            return ToolCallResult.Error(
                "the test page did not finish loading. A data: URL can be blocked by the application; "
                + "run the self test against a window that allows it, or drive page_eval by hand.");

        try
        {
            return await RunSelfTestPageAsync(cancellationToken);
        }
        finally
        {
            if (keepTestPage is false)
            {
                using var restoreTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                if (restore && originalUrl is { Length: > 0 } url)
                    await _session.NavigateAsync(url, TimeSpan.FromSeconds(15), restoreTimeout.Token);
                else
                    await _session.EvaluateTextAsync(TestPage.ResetExpression, restoreTimeout.Token);
            }
        }
    }

    private async Task<ToolCallResult> RunSelfTestPageAsync(CancellationToken cancellationToken)
    {
        var input = _session.AttachedInput;
        var cursorBefore = CursorProbe.Position();

        await _session.EvaluateTextAsync(TestPage.RecorderScript, cancellationToken);

        var boxes = await ReadBoxesAsync(cancellationToken);

        if (boxes.Count < 6)
            return ToolCallResult.Error(
                $"the test page came up with only {boxes.Count} of its targets, so the test cannot run.");

        // 1. hover
        await input.MoveAsync(boxes["hover"].X, boxes["hover"].Y, cancellationToken: cancellationToken);

        // 2. left click
        await input.ClickAsync(boxes["lclick"].X, boxes["lclick"].Y, cancellationToken: cancellationToken);

        // 3. right click, then dismiss whatever menu it opened
        await input.ClickAsync(boxes["rclick"].X, boxes["rclick"].Y, MouseButton.Right,
            cancellationToken: cancellationToken);

        // 4. double click
        await input.ClickAsync(boxes["dbl"].X, boxes["dbl"].Y, MouseButton.Left, 2,
            cancellationToken: cancellationToken);

        // 5. drag with the button held, through the dragged square and into the drop zone
        var dragFrom = new ScreenPoint(boxes["dragsrc"].X, boxes["dragsrc"].Y);
        var dragTo = new ScreenPoint(boxes["dragdst"].X, boxes["dragdst"].Y);

        await input.MoveAsync(dragFrom.X, dragFrom.Y, cancellationToken: cancellationToken);
        await input.DragAsync([dragFrom, dragTo], MouseButton.Left, 8,
            20, cancellationToken);

        // 6. wheel over the scroll box
        await input.MoveAsync(boxes["scroll"].X, boxes["scroll"].Y, cancellationToken: cancellationToken);
        await input.WheelAsync(boxes["scroll"].X, boxes["scroll"].Y, 0, 400, cancellationToken: cancellationToken);
        await input.WheelAsync(boxes["scroll"].X, boxes["scroll"].Y, 0, 400, cancellationToken: cancellationToken);

        // 7. select text by dragging along the paragraph's first line, whose exact box the page reports
        var line = await ReadTextLineAsync(cancellationToken);
        var probe = "not measured";
        string? midDragLength = null;

        if (line is { } first)
        {
            probe = await _session.EvaluateTextAsync($$"""
                                                       (() => {
                                                           const at = document.elementFromPoint({{first.StartX.ToString(CultureInfo.InvariantCulture)}}, {{first.Y.ToString(CultureInfo.InvariantCulture)}});
                                                           const el = document.getElementById('text');
                                                           const style = getComputedStyle(el);
                                                           const caret = document.caretRangeFromPoint
                                                               ? document.caretRangeFromPoint({{first.StartX.ToString(CultureInfo.InvariantCulture)}}, {{first.Y.ToString(CultureInfo.InvariantCulture)}})
                                                               : null;
                                                           return JSON.stringify({
                                                               at: at ? (at.id || at.tagName) : 'none',
                                                               userSelect: style.userSelect || style.webkitUserSelect,
                                                               caretOffset: caret ? caret.startOffset : -1,
                                                               textLength: (el.textContent || '').length
                                                           });
                                                       })()
                                                       """, cancellationToken) ?? "null";

            await input.MoveAsync(first.StartX, first.Y, cancellationToken: cancellationToken);
            await input.ButtonAsync(MouseButton.Left, true, first.StartX, first.Y, cancellationToken: cancellationToken);

            for (var step = 1; step <= 6; step++)
            {
                await input.MoveAsync(first.StartX + (first.EndX - first.StartX) * step / 6, first.Y,
                    cancellationToken: cancellationToken);

                if (step == 3)
                    midDragLength = await _session.EvaluateTextAsync(
                        "String(window.getSelection()).length", cancellationToken);
            }

            await input.ButtonAsync(MouseButton.Left, false, first.EndX, first.Y, cancellationToken: cancellationToken);
        }

        await Task.Delay(250, cancellationToken);

        var dragSelection = await _session.EvaluateTextAsync(
            "String(window.getSelection()).length", cancellationToken);

        // Both selection paths are checked. A drag has to extend a selection, which only happens when
        // the movement events name the held button and not just the mask, and a double click has to
        // select the word under the pointer.
        var wordSelection = "0";

        if (line is { } word)
        {
            await _session.EvaluateTextAsync("window.getSelection().removeAllRanges(); 'ok'", cancellationToken);
            await input.ClickAsync(word.StartX + 40, word.Y, MouseButton.Left, 2,
                cancellationToken: cancellationToken);
            await Task.Delay(200, cancellationToken);

            wordSelection = await _session.EvaluateTextAsync(
                "String(window.getSelection()).length", cancellationToken) ?? "0";
        }

        var selectionLength = wordSelection;

        var log = await ReadLogAsync(cancellationToken);
        var scrollTop = await _session.EvaluateTextAsync(
            "Math.round(document.getElementById('scroll').scrollTop)", cancellationToken);
        var menuShown = await _session.EvaluateTextAsync(
            "(() => { const m = document.getElementById('menu'); return m ? String(getComputedStyle(m).display) : 'missing'; })()",
            cancellationToken);

        var cursorAfter = CursorProbe.Position();

        var report = BuildReport(log, scrollTop, menuShown, selectionLength, dragSelection, cursorBefore, cursorAfter);
        var text = report.Text + Environment.NewLine
                               + $"selection probe: {probe} (mid-drag {midDragLength ?? "?"}, drag release {dragSelection ?? "?"}, "
                               + $"double click {selectionLength ?? "?"})";

        return report.Passed
            ? ToolCallResult.Text(text)
            : new([ContentBlock.FromText(text)], true);
    }

    /// <summary>
    ///     The first line of the paragraph, measured from a text range rather than from the element's
    ///     box: a drag that starts in the padding or between two lines selects nothing, which is a
    ///     failure of the test rather than of the input path.
    /// </summary>
    private async Task<TextLine?> ReadTextLineAsync(CancellationToken cancellationToken)
    {
        const string script = """
                              (() => {
                                  const element = document.getElementById('text');
                                  if (!element) return JSON.stringify({ found: false });
                                  const range = document.createRange();
                                  range.selectNodeContents(element);
                                  const lines = Array.from(range.getClientRects()).filter(rect => rect.width > 4);
                                  if (lines.length === 0) return JSON.stringify({ found: false });
                                  const first = lines[0];
                                  return JSON.stringify({
                                      found: true,
                                      startX: first.left + 2,
                                      endX: first.right - 2,
                                      y: first.top + first.height / 2,
                                      lines: lines.length
                                  });
                              })()
                              """;

        var json = await _session.EvaluateTextAsync(script, cancellationToken);

        if (json is null)
            return null;

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (!root.TryGetProperty("found", out var found) || found.ValueKind != JsonValueKind.True)
            return null;

        return new TextLine(
            root.GetProperty("startX").GetDouble(),
            root.GetProperty("endX").GetDouble(),
            root.GetProperty("y").GetDouble());
    }

    private async Task<Dictionary<string, Box>> ReadBoxesAsync(CancellationToken cancellationToken)
    {
        const string script = """
                              (() => {
                                  const ids = ['hover', 'lclick', 'rclick', 'dbl', 'dragsrc', 'dragdst', 'scroll', 'text'];
                                  const boxes = {};
                                  for (const id of ids) {
                                      const element = document.getElementById(id);
                                      if (!element) continue;
                                      const rect = element.getBoundingClientRect();
                                      boxes[id] = {
                                          x: rect.left + rect.width / 2,
                                          y: rect.top + rect.height / 2,
                                          left: rect.left,
                                          top: rect.top,
                                          width: rect.width,
                                          height: rect.height
                                      };
                                  }
                                  return JSON.stringify(boxes);
                              })()
                              """;

        var json = await _session.EvaluateTextAsync(script, cancellationToken);

        if (json is null)
            return [];

        var result = new Dictionary<string, Box>(StringComparer.Ordinal);

        using var document = JsonDocument.Parse(json);

        foreach (var property in document.RootElement.EnumerateObject())
        {
            var value = property.Value;
            result[property.Name] = new(
                value.GetProperty("x").GetDouble(),
                value.GetProperty("y").GetDouble(),
                value.GetProperty("left").GetDouble(),
                value.GetProperty("top").GetDouble());
        }

        return result;
    }

    private async Task<List<RecordedEvent>> ReadLogAsync(CancellationToken cancellationToken)
    {
        var json = await _session.EvaluateTextAsync(TestPage.ReadLogExpression, cancellationToken);
        var events = new List<RecordedEvent>();

        if (json is null)
            return events;

        using var document = JsonDocument.Parse(json);

        foreach (var entry in document.RootElement.EnumerateArray())
        {
            var name = entry.TryGetProperty("ev", out var ev) ? ev.GetString() ?? "" : "";

            var trusted = TryBoolean(entry, "trusted");
            var overDst = TryBoolean(entry, "overDst");
            var detail = TryInteger(entry, "detail");
            var buttons = TryInteger(entry, "buttons");
            var length = TryInteger(entry, "length");

            events.Add(new(name, trusted, overDst, detail, buttons, length));
        }

        return events;

        static bool? TryBoolean(JsonElement entry, string name) =>
            entry.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean()
                : null;

        static int? TryInteger(JsonElement entry, string name) =>
            entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                ? value.GetInt32()
                : null;
    }

    private static SelfTestReport BuildReport(
        IReadOnlyList<RecordedEvent> log,
        string? scrollTop,
        string? menuShown,
        string? selectionLength,
        string? dragSelection,
        (int X, int Y)? cursorBefore,
        (int X, int Y)? cursorAfter)
    {
        var checks = new List<(string Name, bool Passed, string Detail)>();

        var trusted = log.Where(record => record.Trusted is true).Count();
        var untrusted = log.Where(record => record.Trusted is false).Count();

        checks.Add(("events reach the page", log.Count > 0, $"{log.Count} recorded"));
        checks.Add(("every event is trusted", untrusted == 0 && trusted > 0, $"{trusted} trusted, {untrusted} not"));
        checks.Add(("hover", Has("mouseenter"), Count("mouseenter") + " mouseenter"));
        checks.Add(("left click", Has("click"), Count("click") + " click"));
        checks.Add(("right click opens a menu", Has("contextmenu"), Count("contextmenu") + " contextmenu"));
        checks.Add(("double click", Has("dblclick"), Count("dblclick") + " dblclick"));

        var dragSteps = log.Count(record => record.Name == "mousemove" && record.Buttons is > 0);
        checks.Add(("drag is seen as a trajectory", dragSteps >= 3,
            $"{dragSteps} mousemove events with a button held"));
        checks.Add(("drag ends in the drop zone", log.Any(record => record.OverDst is true), "mouseup overDst"));
        checks.Add(("wheel scrolls", int.TryParse(scrollTop, out var top) && top > 0, $"scrollTop {scrollTop ?? "?"}"));
        checks.Add(("drag selects text", int.TryParse(dragSelection, out var dragged) && dragged > 0,
            $"{dragSelection ?? "?"} character(s) selected by dragging"));
        checks.Add(("word selected by double click", int.TryParse(selectionLength, out var selected) && selected > 0,
            $"{selectionLength ?? "?"} character(s)"));

        var cursorMoved = cursorBefore.HasValue && cursorAfter.HasValue && cursorBefore != cursorAfter;
        checks.Add(("the real cursor did not move", !cursorMoved,
            cursorBefore.HasValue && cursorAfter.HasValue
                ? $"{cursorBefore} to {cursorAfter}"
                : "the cursor position could not be read"));

        var passed = checks.All(check => check.Passed);

        var lines = new List<string>
        {
            "Photino input self test",
            ""
        };

        lines.AddRange(checks.Select(check =>
            $"  {(check.Passed ? "PASS" : "FAIL")}  {check.Name,-32}  {check.Detail}"));

        lines.Add("");
        lines.Add($"events: {string.Join(", ", log.GroupBy(record => record.Name)
            .OrderByDescending(group => group.Count())
            .Select(group => $"{group.Key} x{group.Count()}"))}");
        lines.Add($"context menu after the right click: {menuShown ?? "unknown"}");
        lines.Add(passed ? "RESULT: all checks passed" : "RESULT: at least one check failed");

        return new(passed, string.Join(Environment.NewLine, lines));

        bool Has(string name) => log.Any(record => record.Name == name);

        int Count(string name) => log.Count(record => record.Name == name);
    }

    private readonly record struct Box(double X, double Y, double Left, double Top);

    private readonly record struct TextLine(double StartX, double EndX, double Y);

    private readonly record struct RecordedEvent(
        string Name,
        bool? Trusted,
        bool? OverDst,
        int? Detail,
        int? Buttons,
        int? Length);

    private readonly record struct SelfTestReport(bool Passed, string Text);
}