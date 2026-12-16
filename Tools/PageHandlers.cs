using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Photino.Mcp.Cdp;
using Photino.Mcp.Mcp;
using Photino.Mcp.Photino;

namespace Photino.Mcp.Tools;

/// <summary>
///     The page-level tools: navigation, reloading, reading text, waiting for something to appear, and
///     selecting a text range.
/// </summary>
/// <remarks>
///     <para>
///         These tools exist because the questions a test actually asks are about what the page shows,
///         not about one more protocol call: "did the reload finish", "what does this list say", "is
///         the new row there yet". Each answers in the words of the page instead of handing back a
///         <c>Runtime.evaluate</c> envelope, so a caller does not have to decode a <c>RemoteObject</c>.
///     </para>
///     <para>
///         Every caller-supplied selector and offset is serialised as JSON into the evaluated script
///         instead of being pasted into it. A selector is data: one containing a quote has to stay a
///         string literal inside the page, and must never become a syntax error or code.
///     </para>
/// </remarks>
internal static class PageHandlers
{
    /// <summary>
    ///     The global left in the outgoing document, because both <c>Page.reload</c> and
    ///     <c>Page.navigate</c> keep the old document answering <c>complete</c> until the replacement
    ///     commits, and a readiness check alone would therefore succeed against the wrong document.
    /// </summary>
    private const string DocumentMarker = "__photinoMcpDocumentMarker";

    /// <summary>How often a wait for a new document re-asks the page, in milliseconds.</summary>
    private const int DocumentPollMs = 100;

    /// <summary>
    ///     Navigates the window and answers once the new document is usable, because a navigation that
    ///     returns before the document is loaded turns the caller's next assertion into a race.
    /// </summary>
    public static async Task<ToolCallResult> NavigateAsync(PhotinoSession session, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var url = args.RequiredString("url");
        var timeout = Timeout(args, 15000);

        var previous = await session.HealthAsync(cancellationToken);
        var deadline = DateTime.UtcNow + timeout;
        var stopwatch = Stopwatch.StartNew();

        await session.EvaluateTextAsync($"window.{DocumentMarker} = true", cancellationToken);

        // The session's own wait cannot tell the outgoing document from the replacement, so it only
        // starts the wait; the marker check below decides when the new document is really there.
        await session.NavigateAsync(url, timeout, cancellationToken);

        var (ready, replaced, health) =
            await WaitForNewDocumentAsync(session, deadline, previous?.Href, cancellationToken);

        stopwatch.Stop();

        if (!ready)
            return ToolCallResult.Error(
                $"'{url}' did not reach readyState 'complete' within {Seconds(stopwatch.Elapsed.TotalSeconds)}s. "
                + (replaced
                    ? "The new document never finished loading. "
                    : "The window is still on the previous document. ")
                + "Current state: " + Summary(health ?? previous));

        if (health is { IsErrorPage: true })
            return ToolCallResult.Error(
                $"'{url}' did not load: the window is showing the browser's own error page instead. "
                + "The URL is unreachable, or the webview refused it; current state: "
                + Summary(health));

        return ToolCallResult.Text(
            $"Navigated to {health?.Href ?? url} in {Seconds(stopwatch.Elapsed.TotalSeconds)}s"
            + $" (ready={health?.ReadyState ?? "?"}, elements={health?.NodeCount ?? 0}).");
    }

    /// <summary>
    ///     Reloads the document and waits for the *new* one, because the document being replaced keeps
    ///     answering <c>complete</c> for as long as the browser has not committed the reload yet.
    /// </summary>
    /// <remarks>
    ///     A readiness poll alone therefore returns instantly and wrongly. The tool leaves a marker
    ///     global in the outgoing document first and then waits for the marker to disappear, which is
    ///     the moment the renderer has swapped in the new one.
    /// </remarks>
    public static async Task<ToolCallResult> ReloadAsync(PhotinoSession session, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var ignoreCache = args.Flag("ignoreCache", false);
        var timeout = Timeout(args, 15000);

        await session.EvaluateTextAsync($"window.{DocumentMarker} = true", cancellationToken);
        await session.Attached.SendAsync("Page.reload", new ReloadParameters(ignoreCache),
            CdpJsonContext.Default.ReloadParameters, cancellationToken);

        var deadline = DateTime.UtcNow + timeout;
        var stopwatch = Stopwatch.StartNew();

        var (ready, replaced, health) = await WaitForNewDocumentAsync(session, deadline, null, cancellationToken);

        stopwatch.Stop();

        if (!ready)
            return ToolCallResult.Error(
                $"the page did not finish reloading within {Seconds(stopwatch.Elapsed.TotalSeconds)}s. "
                + (replaced
                    ? "The new document never reached readyState 'complete'. "
                    : "The old document was still the one answering, so the reload was not committed. ")
                + "Current state: " + Summary(health));

        if (health is { IsErrorPage: true })
            return ToolCallResult.Error(
                "the reload landed on the browser's own error page instead of the application; current state: "
                + Summary(health));

        return ToolCallResult.Text(
            $"Reloaded {health!.Href} in {Seconds(stopwatch.Elapsed.TotalSeconds)}s"
            + $" (ignoreCache={ignoreCache.ToString().ToLowerInvariant()}, ready={health.ReadyState}, "
            + $"elements={health.NodeCount}).");
    }

    /// <summary>
    ///     Reads what a person would read, because an assertion about the UI is nearly always about
    ///     rendered text, while <c>page_eval</c> would hand back raw markup or one hand-picked property.
    /// </summary>
    /// <remarks>
    ///     A selector that matches nothing is an answer rather than a failure: a test asking "what does
    ///     this say" has to be able to assert that the element is absent.
    /// </remarks>
    public static async Task<ToolCallResult> TextAsync(PhotinoSession session, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var selector = Optional(args, "selector");
        var trim = args.Flag("trim", true);
        var maxLength = Math.Max(1, args.Integer("maxLength", 4000));

        var script = $$"""
                       (() => {
                           const selector = {{ScriptLiteral(selector)}};
                           const body = document.body;
                           if (selector === null)
                               return JSON.stringify({ found: true, text: String(body ? body.innerText || '' : '') });

                           let element;
                           try { element = document.querySelector(selector); }
                           catch (error) {
                               return JSON.stringify({ invalid: String(error && error.message ? error.message : error) });
                           }

                           if (!element) return JSON.stringify({ found: false, text: '' });
                           return JSON.stringify({ found: true, text: String(element.innerText || '') });
                       })()
                       """;

        var json = await EvaluateJsonAsync(session, script, cancellationToken);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (InvalidSelector(root) is { } invalid)
            throw new ToolException($"'{selector}' is not a valid CSS selector: {invalid}");

        if (!root.GetProperty("found").GetBoolean())
            return ToolCallResult.Text($"No element matches '{selector}'.");

        var raw = root.TryGetProperty("text", out var value) ? value.GetString() ?? "" : "";
        var text = trim ? raw.Trim() : raw;
        var label = selector is null ? "the body" : $"'{selector}'";

        if (text.Length == 0)
            return ToolCallResult.Text($"Text of {label}: empty.");

        var shown = Cut(text, maxLength);

        var answer = $"Text of {label} ({text.Length} chars):" + Environment.NewLine + shown;

        if (shown.Length < text.Length)
            answer += Environment.NewLine
                      + $"[truncated: showing the first {shown.Length} of {text.Length} characters; "
                      + "raise maxLength for the rest]";

        return ToolCallResult.Text(answer);
    }

    /// <summary>
    ///     Polls the page until a condition holds, because after an input step the application updates
    ///     asynchronously and a fixed sleep is either flaky or needlessly slow.
    /// </summary>
    /// <remarks>
    ///     A selector is checked with <c>document.querySelector</c>; an expression is evaluated as the
    ///     caller wrote it, and one that throws while the page is still settling counts as "not yet"
    ///     rather than as a failure, so a chained read such as
    ///     <c>document.querySelector('#x').innerText === 'y'</c> can be awaited before the element exists.
    /// </remarks>
    public static async Task<ToolCallResult> WaitForAsync(PhotinoSession session, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var selector = Optional(args, "selector");
        var expression = Optional(args, "expression");

        if (selector is null && expression is null)
            throw new ToolException("'selector' or 'expression' is required; it names what to wait for.");

        var timeout = Timeout(args, 5000);
        var poll = TimeSpan.FromMilliseconds(Math.Max(1, args.Integer("pollMs", DocumentPollMs)));

        var target = (selector, expression) switch
        {
            (not null, not null) => $"selector '{selector}' and expression `{expression}`",
            (not null, null) => $"selector '{selector}'",
            _ => $"expression `{expression}`"
        };

        if (selector is not null)
            await EnsureValidSelectorAsync(session, selector, cancellationToken);

        var checks = new List<string>();

        if (selector is not null)
            checks.Add("document.querySelector(" + ScriptLiteral(selector) + ") !== null");

        if (expression is not null)
            checks.Add($"!!({expression})");

        // Both conditions are checked together, because silently polling one of two arguments would
        // make a caller believe the other one had been met as well.
        var script = $$"""
                       (() => {
                           try { return JSON.stringify({ ok: {{string.Join(" && ", checks)}} }); }
                           catch (error) {
                               return JSON.stringify({
                                   ok: false,
                                   error: String(error && error.message ? error.message : error)
                               });
                           }
                       })()
                       """;

        var stopwatch = Stopwatch.StartNew();
        var deadline = DateTime.UtcNow + timeout;
        string? lastError = null;
        var satisfied = false;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var json = await EvaluateJsonAsync(session, script, cancellationToken);

                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;

                lastError = root.TryGetProperty("error", out var failure) && failure.ValueKind == JsonValueKind.String
                    ? failure.GetString()
                    : null;

                if (root.GetProperty("ok").GetBoolean())
                {
                    satisfied = true;
                    break;
                }
            }
            catch (CdpException)
            {
                // A navigation or document replacement can destroy the execution context mid-poll.
            }

            await Task.Delay(poll, cancellationToken);
        }

        stopwatch.Stop();

        if (satisfied)
            return ToolCallResult.Text(
                $"Waited for {target}: satisfied after {Seconds(stopwatch.Elapsed.TotalSeconds)}s.");

        var health = await session.HealthAsync(cancellationToken);

        var reason = $"{target} was still not satisfied after {Seconds(stopwatch.Elapsed.TotalSeconds)}s "
                     + $"(limit {Seconds(timeout.TotalSeconds)}s).";

        if (lastError is { Length: > 0 })
            reason += Environment.NewLine + $"The expression threw on the last poll: {lastError}";

        return ToolCallResult.Error(reason + Environment.NewLine + "Current state: " + Summary(health));
    }

    /// <summary>
    ///     Selects a text range by offsets, because a pointer drag reaches the page but WebView2 does not
    ///     extend a native selection from it, so a drag-based selection cannot be tested.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The range is built from the element's first text node that holds something other than
    ///         whitespace, because a React tree leaves empty text nodes behind and a range over one of
    ///         those selects nothing. Offsets are clamped to that node's length, so an offset past the
    ///         end selects the end instead of throwing a DOM exception.
    ///     </para>
    ///     <para>
    ///         Chromium keeps a range over text inside a <c>user-select: none</c> subtree yet reports an
    ///         empty selection for it, which is common for application-like UIs. The reply therefore
    ///         reports the range's own text and says when the browser's selection came back empty, so a
    ///         caller is never told that nothing was selected when the range is exactly where they asked.
    ///     </para>
    /// </remarks>
    public static async Task<ToolCallResult> SelectTextAsync(PhotinoSession session, JsonArgs args,
        CancellationToken cancellationToken)
    {
        var selector = args.RequiredString("selector");
        var start = args.Integer("startOffset", 0);
        var end = args.Integer("endOffset", -1);

        var script = $$"""
                       (() => {
                           let element;
                           try { element = document.querySelector({{ScriptLiteral(selector)}}); }
                           catch (error) {
                               return JSON.stringify({ invalid: String(error && error.message ? error.message : error) });
                           }

                           if (!element) return JSON.stringify({ found: false, selected: '' });

                           const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
                           let first = walker.nextNode();
                           let node = first;

                           while (node && node.nodeValue.trim().length === 0) node = walker.nextNode();
                           node = node || first;

                           if (!node) return JSON.stringify({ found: true, selected: '', empty: true });

                           const length = node.nodeValue.length;
                           const from = Math.max(0, Math.min({{Number(start)}}, length));
                           let to = {{(end < 0 ? "length" : Number(end))}};
                           to = Math.max(from, Math.min(to, length));

                           const range = document.createRange();
                           range.setStart(node, from);
                           range.setEnd(node, to);

                           const selection = window.getSelection();
                           selection.removeAllRanges();
                           selection.addRange(range);

                           let blocked = false;
                           for (let parent = node.parentElement; parent; parent = parent.parentElement) {
                               if (getComputedStyle(parent).userSelect === 'none') { blocked = true; break; }
                           }

                           return JSON.stringify({
                               found: true,
                               selected: String(selection.toString()),
                               covered: String(range.toString()),
                               blocked: blocked,
                               start: from,
                               end: to
                           });
                       })()
                       """;

        var json = await EvaluateJsonAsync(session, script, cancellationToken);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (InvalidSelector(root) is { } invalid)
            throw new ToolException($"'{selector}' is not a valid CSS selector: {invalid}");

        if (!root.GetProperty("found").GetBoolean())
            return ToolCallResult.Text($"No element matches '{selector}'.");

        if (root.TryGetProperty("empty", out var empty) && empty.ValueKind == JsonValueKind.True)
            return ToolCallResult.Text($"'{selector}' holds no text node, so there was nothing to select.");

        var selected = root.TryGetProperty("selected", out var value) ? value.GetString() ?? "" : "";
        var covered = root.TryGetProperty("covered", out var range) ? range.GetString() ?? "" : "";
        var blocked = root.TryGetProperty("blocked", out var flag) && flag.ValueKind == JsonValueKind.True;

        var from = root.GetProperty("start").GetInt32();
        var to = root.GetProperty("end").GetInt32();
        var text = selected.Length > 0 ? selected : covered;

        if (text.Length == 0)
            return ToolCallResult.Text($"'{selector}' selected nothing; the range {from}..{to} is empty.");

        var preview = Cut(text, 60);

        var answer = $"Selected {text.Length} character(s) in '{selector}' at offsets {from}..{to}: "
                     + Quote(preview);

        if (preview.Length < text.Length)
            answer += Environment.NewLine + $"[showing the first {preview.Length} of {text.Length} characters]";

        if (selected.Length == 0)
            answer += Environment.NewLine
                      + (blocked
                          ? "[the browser reports no selected text: the range is inside a user-select: none "
                            + "subtree, so a copy would take nothing even though the range is set]"
                          : "[the browser reports no selected text for this range, so a copy would take nothing]");

        return ToolCallResult.Text(answer);
    }

    /// <summary>
    ///     Waits until the marked document is gone and its replacement is complete, because both
    ///     <c>Page.reload</c> and <c>Page.navigate</c> leave the outgoing document answering
    ///     <c>complete</c> and a bare readiness poll would return against the wrong document.
    /// </summary>
    /// <param name="previousHref">
    ///     The URL from before the command. A navigation whose URL changes without replacing the
    ///     document is a same-document navigation such as a hash change, and that counts as arrived too.
    /// </param>
    private static async Task<(bool Ready, bool Replaced, PageHealth? Health)> WaitForNewDocumentAsync(
        PhotinoSession session, DateTime deadline, string? previousHref, CancellationToken cancellationToken)
    {
        PageHealth? health = null;
        var replaced = false;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                replaced = await session.EvaluateTextAsync(
                    $"typeof window.{DocumentMarker} === 'undefined'", cancellationToken) is "true";
            }
            catch (CdpException)
            {
                replaced = false;
            }

            health = await session.HealthAsync(cancellationToken);

            var moved = replaced
                        || previousHref is { Length: > 0 } && health is { Href.Length: > 0 }
                                                           && health.Href != previousHref;

            if (moved && health is { ReadyState: "complete" })
                return (true, replaced, health);

            await Task.Delay(DocumentPollMs, cancellationToken);
        }

        return (false, replaced, health);
    }

    /// <summary>
    ///     Fails before the first poll when the selector cannot be parsed at all, because "nothing matches
    ///     yet" and "that is not a selector" are different mistakes and only one is worth waiting out.
    /// </summary>
    private static async Task EnsureValidSelectorAsync(PhotinoSession session, string selector,
        CancellationToken cancellationToken)
    {
        var script = $$"""
                       (() => {
                           try { return JSON.stringify({ ok: document.querySelector({{ScriptLiteral(selector)}}) !== null }); }
                           catch (error) {
                               return JSON.stringify({ invalid: String(error && error.message ? error.message : error) });
                           }
                       })()
                       """;

        var json = await EvaluateJsonAsync(session, script, cancellationToken);

        using var document = JsonDocument.Parse(json);

        if (InvalidSelector(document.RootElement) is { } invalid)
            throw new ToolException($"'{selector}' is not a valid CSS selector: {invalid}");
    }

    /// <summary>Reads the optional "invalid selector" field a query script reports, if there is one.</summary>
    private static string? InvalidSelector(JsonElement root) =>
        root.TryGetProperty("invalid", out var invalid) && invalid.ValueKind == JsonValueKind.String
            ? invalid.GetString()
            : null;

    /// <summary>Reads an optional text argument, treating an empty string as "not given".</summary>
    private static string? Optional(JsonArgs args, string name) =>
        args.String(name) is { Length: > 0 } text ? text : null;

    /// <summary>
    ///     Turns a caller's string into a JavaScript literal through the source-generated string
    ///     serializer, so a selector containing a quote stays a string and cannot end the expression
    ///     early.
    /// </summary>
    internal static string ScriptLiteral(string? value) =>
        value is null ? "null" : JsonSerializer.Serialize(value, CdpJsonContext.Default.String);

    /// <summary>Formats an integer so it can be pasted into a script without a locale in the way.</summary>
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Formats a number of seconds for a message, keeping at most two decimals.</summary>
    private static string Seconds(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Reads the reply of a script that is expected to produce JSON text.</summary>
    private static async Task<string> EvaluateJsonAsync(PhotinoSession session, string script,
        CancellationToken cancellationToken) =>
        await session.EvaluateTextAsync(script, cancellationToken)
        ?? throw new CdpException("the page produced no value for that expression.");

    /// <summary>The tool-side timeout argument, in milliseconds.</summary>
    private static TimeSpan Timeout(JsonArgs args, int fallbackMs) =>
        TimeSpan.FromMilliseconds(Math.Max(0, args.Integer("timeoutMs", fallbackMs)));

    /// <summary>
    ///     Shortens text without splitting a surrogate pair, which would render as a replacement
    ///     character and make a truncated read look like corruption.
    /// </summary>
    private static string Cut(string text, int length) =>
        text.Length <= length
            ? text
            : char.IsHighSurrogate(text[length - 1])
                ? text[..(length - 1)]
                : text[..length];

    /// <summary>Quotes a preview so newlines and tabs in page text stay visible in the reply.</summary>
    private static string Quote(string text) =>
        "\"" + text
            .Replace("\\", "\\\\")
            .Replace("\r", "\\r")
            .Replace("\n", "\\n")
            .Replace("\t", "\\t")
            .Replace("\"", "\\\"") + "\"";

    /// <summary>One-line page state for an error message, where a short fact beats a report.</summary>
    private static string Summary(PageHealth? health) =>
        health is null
            ? "the page did not answer a readiness check"
            : $"{health.Href} (ready={health.ReadyState}, elements={health.NodeCount}"
              + (health.IsErrorPage ? ", browser error page)" : ")");
}