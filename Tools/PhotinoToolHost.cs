using System.Globalization;
using System.Text.Json;
using Photino.Mcp.Cdp;
using Photino.Mcp.Input;
using Photino.Mcp.Mcp;
using Photino.Mcp.Photino;

namespace Photino.Mcp.Tools;

/// <summary>
///     The tool surface: everything a caller can ask this server to do to a Photino window.
/// </summary>
/// <remarks>
///     The tools deliberately mirror what a person does with one mouse and one keyboard. Nothing here
///     synthesises operating system input, so a test can run against a window the user is not using
///     and the real pointer never leaves where they left it.
/// </remarks>
public sealed partial class PhotinoToolHost : IMcpToolHost, IAsyncDisposable
{
    private readonly PhotinoSession _session = new();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _session.DisposeAsync();

    /// <inheritdoc />
    public IReadOnlyList<ToolDescriptor> GetTools() =>
        ToolCatalog.Tools.Select(tool => new ToolDescriptor(tool.Name, tool.Description, tool.Schema)).ToArray();

    /// <inheritdoc />
    public async Task<ToolCallResult> InvokeAsync(string name, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var args = new JsonArgs(arguments);

        try
        {
            return name switch
            {
                "session_targets" => await TargetListAsync(args, cancellationToken),
                "session_attach" => await AttachAsync(args, cancellationToken),
                "session_launch" => await LaunchAsync(args, cancellationToken),
                "session_info" => await SessionInfoAsync(cancellationToken),
                "session_detach" => await DetachAsync(cancellationToken),
                "mouse_move" => await MouseMoveAsync(args, cancellationToken),
                "mouse_click" => await MouseClickAsync(args, cancellationToken),
                "mouse_down" => await MouseButtonAsync(args, true, cancellationToken),
                "mouse_up" => await MouseButtonAsync(args, false, cancellationToken),
                "mouse_drag" => await MouseDragAsync(args, cancellationToken),
                "mouse_wheel" => await MouseWheelAsync(args, cancellationToken),
                "click" => await ClickSelectorAsync(args, cancellationToken),
                "key_press" => await KeyAsync(args, "press", cancellationToken),
                "key_down" => await KeyAsync(args, "down", cancellationToken),
                "key_up" => await KeyAsync(args, "up", cancellationToken),
                "type_text" => await TypeTextAsync(args, cancellationToken),
                "page_eval" => await PageEvalAsync(args, cancellationToken),
                "page_shot" => await PageShotAsync(cancellationToken),
                "page_find" => await PageFindAsync(args, cancellationToken),
                "page_navigate" => await PageHandlers.NavigateAsync(_session, args, cancellationToken),
                "page_reload" => await PageHandlers.ReloadAsync(_session, args, cancellationToken),
                "page_text" => await PageHandlers.TextAsync(_session, args, cancellationToken),
                "wait_for" => await PageHandlers.WaitForAsync(_session, args, cancellationToken),
                "select_text" => await PageHandlers.SelectTextAsync(_session, args, cancellationToken),
                "native_windows" => await NativeHandlers.WindowsAsync(_session, args, cancellationToken),
                "native_find" => await NativeHandlers.FindAsync(_session, args, cancellationToken),
                "native_click" => await NativeHandlers.ClickAsync(_session, args, cancellationToken),
                "native_menu" => await NativeHandlers.MenuAsync(_session, args, cancellationToken),
                "abi_probe" => AbiProbeTool(args),
                "selftest" => await SelfTestAsync(args, cancellationToken),
                _ => ToolCallResult.Error($"unknown tool '{name}'")
            };
        }
        catch (ToolException exception)
        {
            return ToolCallResult.Error(exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            return ToolCallResult.Error(exception.Message);
        }
        catch (CdpException exception)
        {
            return ToolCallResult.Error($"the browser refused the command: {exception.Message}");
        }
        catch (TimeoutException exception)
        {
            return ToolCallResult.Error(exception.Message);
        }
    }

    private async Task<ToolCallResult> TargetListAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var port = Port(args);
        var targets = await PhotinoSession.ListTargetsAsync(port, cancellationToken);

        if (targets.Count == 0)
            return ToolCallResult.Text($"No DevTools targets on port {port}.");

        var lines = targets.Select(target =>
            $"{target.Id}  [{(target.IsPage ? "page" : target.Type)}]  '{target.Title}'  {Truncate(target.Url, 120)}");

        return ToolCallResult.Text(
            $"Targets on port {port}:{Environment.NewLine}{string.Join(Environment.NewLine, lines)}");
    }

    private async Task<ToolCallResult> AttachAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var result = await _session.AttachAsync(
            Port(args),
            args.String("targetId"),
            args.String("titleContains"),
            cancellationToken);

        var text = $"Attached to {result.Target}{Environment.NewLine}"
                   + $"browser: {result.BrowserVersion ?? "unknown"}{Environment.NewLine}"
                   + $"page: {result.Health?.Href ?? "unknown"} (ready={result.Health?.ReadyState ?? "?"}, "
                   + $"elements={result.Health?.NodeCount ?? 0})";

        if (result.Warning is { Length: > 0 } warning)
            text += $"{Environment.NewLine}{Environment.NewLine}WARNING: {warning}";

        return ToolCallResult.Text(text);
    }

    private async Task<ToolCallResult> LaunchAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var executable = args.RequiredString("executablePath");
        var port = args.Integer("port", 0);
        if (port is < 0 or > 65535)
            throw new ToolException("'port' must be 0 (let the browser choose) or between 1 and 65535.");

        var arguments = args.Root.TryGetProperty("arguments", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(item => item.GetString() ?? "").ToArray()
            : [];

        var timeout = TimeSpan.FromSeconds(args.Integer("timeoutSeconds", 30));

        var (processId, actualPort) = await _session.LaunchAsync(
            executable,
            arguments,
            port,
            args.String("workingDirectory"),
            timeout,
            cancellationToken);

        var attach = await _session.AttachAsync(actualPort, null, args.String("titleContains"), cancellationToken);

        var text =
            $"Launched {Path.GetFileName(executable)} as process {processId}, DevTools port {actualPort}.{Environment.NewLine}"
            + $"Attached to {attach.Target}{Environment.NewLine}"
            + $"browser: {attach.BrowserVersion ?? "unknown"}{Environment.NewLine}"
            + $"page: {attach.Health?.Href ?? "unknown"} (ready={attach.Health?.ReadyState ?? "?"}, "
            + $"elements={attach.Health?.NodeCount ?? 0})";

        if (attach.Warning is { Length: > 0 } warning)
            text += $"{Environment.NewLine}{Environment.NewLine}WARNING: {warning}";

        return ToolCallResult.Text(text);
    }

    private async Task<ToolCallResult> SessionInfoAsync(CancellationToken cancellationToken)
    {
        if (_session.Target is null)
            return ToolCallResult.Text("No target attached.");

        var health = await _session.HealthAsync(cancellationToken);

        return ToolCallResult.Text(
            $"target: {_session.Target}{Environment.NewLine}"
            + $"browser: {_session.BrowserVersion ?? "unknown"}{Environment.NewLine}"
            + $"process: {_session.AttachedProcessId?.ToString() ?? "unknown"}{Environment.NewLine}"
            + $"page: {health?.Href ?? "unknown"} (ready={health?.ReadyState ?? "?"}, elements={health?.NodeCount ?? 0})"
            + (health?.IsErrorPage == true
                ? $"{Environment.NewLine}WARNING: the target shows a browser error page."
                : ""));
    }

    private async Task<ToolCallResult> DetachAsync(CancellationToken cancellationToken)
    {
        var target = await _session.DetachAsync(cancellationToken);

        return ToolCallResult.Text(target is null
            ? "Nothing was attached."
            : $"Detached from {target}.");
    }

    private async Task<ToolCallResult> MouseMoveAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var point = Point(args);

        await _session.AttachedInput.MoveAsync(point.X, point.Y, args.Modifiers(), cancellationToken);

        return ToolCallResult.Text($"Moved to {Format(point)}.");
    }

    private async Task<ToolCallResult> MouseClickAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var point = Point(args);
        var button = args.Button("button");
        var clickCount = Math.Max(1, args.Integer("clickCount", 1));

        await _session.AttachedInput.ClickAsync(point.X, point.Y, button, clickCount, args.Modifiers(),
            cancellationToken);

        return ToolCallResult.Text(
            $"Clicked {button} at {Format(point)}" + (clickCount > 1 ? $" {clickCount} times." : "."));
    }

    private async Task<ToolCallResult> MouseButtonAsync(JsonArgs args, bool pressed,
        CancellationToken cancellationToken)
    {
        var point = Point(args);
        var button = args.Button("button");
        var clickCount = Math.Max(1, args.Integer("clickCount", 1));

        await _session.AttachedInput.ButtonAsync(button, pressed, point.X, point.Y, clickCount, args.Modifiers(),
            cancellationToken);

        return ToolCallResult.Text($"{(pressed ? "Pressed" : "Released")} {button} at {Format(point)}.");
    }

    private async Task<ToolCallResult> MouseDragAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var from = args.Point("from")
                   ?? (args.Has("x1")
                       ? new ScreenPoint(args.RequiredNumber("x1"), args.RequiredNumber("y1"))
                       : (ScreenPoint?)null)
                   ?? throw new ToolException("'from' is required, as { \"x\": 10, \"y\": 20 }.");

        var to = args.Point("to")
                 ?? (args.Has("x2")
                     ? new ScreenPoint(args.RequiredNumber("x2"), args.RequiredNumber("y2"))
                     : (ScreenPoint?)null)
                 ?? throw new ToolException("'to' is required, as { \"x\": 10, \"y\": 20 }.");

        var button = args.Button("button");
        var steps = Math.Max(1, args.Integer("steps", 8));
        var delay = Math.Max(0, args.Integer("stepDelayMs", 16));

        await _session.AttachedInput.DragAsync([from, to], button, steps, delay, cancellationToken);

        return ToolCallResult.Text($"Dragged with {button} from {Format(from)} to {Format(to)} in {steps} steps.");
    }

    private async Task<ToolCallResult> MouseWheelAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var point = Point(args);
        var deltaX = args.Number("deltaX") ?? 0;
        var deltaY = args.Number("deltaY") ?? throw new ToolException("'deltaY' is required; positive scrolls down.");

        await _session.AttachedInput.WheelAsync(point.X, point.Y, deltaX, deltaY, args.Modifiers(), cancellationToken);

        return ToolCallResult.Text($"Scrolled by ({deltaX:0.#}, {deltaY:0.#}) at {Format(point)}.");
    }

    private async Task<ToolCallResult> KeyAsync(JsonArgs args, string action, CancellationToken cancellationToken)
    {
        var key = args.RequiredString("key");
        var modifiers = args.Modifiers();

        switch (action)
        {
            case "down":
                await _session.AttachedInput.KeyAsync(key, true, modifiers, cancellationToken);
                break;
            case "up":
                await _session.AttachedInput.KeyAsync(key, false, modifiers, cancellationToken);
                break;
            default:
                await _session.AttachedInput.KeyPressAsync(key, modifiers, cancellationToken);
                break;
        }

        return ToolCallResult.Text($"{action} {key}.");
    }

    private async Task<ToolCallResult> TypeTextAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var text = args.RequiredString("text");

        await _session.AttachedInput.InsertTextAsync(text, cancellationToken);

        return ToolCallResult.Text($"Typed {text.Length} character(s).");
    }

    private async Task<ToolCallResult> PageEvalAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var expression = args.RequiredString("expression");
        var value = await _session.EvaluateTextAsync(expression, cancellationToken);

        return ToolCallResult.Text(value ?? "null");
    }

    private async Task<ToolCallResult> PageShotAsync(CancellationToken cancellationToken)
    {
        var result = await _session.Attached.SendAsync("Page.captureScreenshot",
            new CaptureScreenshotParameters(), CdpJsonContext.Default.CaptureScreenshotParameters,
            cancellationToken);

        var base64 = result.GetProperty("data").GetString()
                     ?? throw new CdpException("the screenshot reply carried no data.");

        var bytes = Convert.FromBase64String(base64);

        return ToolCallResult.Ok(
            ContentBlock.FromText($"Screenshot: {bytes.Length:N0} bytes of PNG."),
            ContentBlock.FromImage(bytes));
    }

    private async Task<ToolCallResult> PageFindAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var found = await LocateAsync(args.RequiredString("selector"), cancellationToken);

        if (!found.Found)
            return ToolCallResult.Error($"no element matches '{found.Selector}'.");

        return ToolCallResult.Text(found.ToJson());
    }

    /// <summary>
    ///     Clicks an element by selector: finds its centre, refuses when something else covers it, and
    ///     then uses the same pointer path as <c>mouse_click</c>.
    /// </summary>
    /// <remarks>
    ///     Working in element coordinates is what a test actually means; converting to a point by hand
    ///     is where most flaky tests come from, because the point is stale the moment the list scrolls.
    /// </remarks>
    private async Task<ToolCallResult> ClickSelectorAsync(JsonArgs args, CancellationToken cancellationToken)
    {
        var selector = args.RequiredString("selector");
        var found = await LocateAsync(selector, cancellationToken);

        if (!found.Found)
            return ToolCallResult.Error($"no element matches '{selector}'.");

        if (found.CoveredBy is { Length: > 0 } covering)
            return ToolCallResult.Error(
                $"'{selector}' is covered by '{covering}' at {found.CenterX:0.#},{found.CenterY:0.#}; "
                + "scroll it clear, close the overlay, or use page_find and a coordinate click.");

        var button = args.Button("button");
        var clickCount = Math.Max(1, args.Integer("clickCount", 1));

        await _session.AttachedInput.ClickAsync(found.CenterX, found.CenterY, button, clickCount,
            args.Modifiers(), cancellationToken);

        return ToolCallResult.Text(
            $"Clicked {button} on '{selector}' ({found.Tag}, '{found.Text}') at "
            + $"({found.CenterX:0.#}, {found.CenterY:0.#})"
            + (clickCount > 1 ? $" {clickCount} times." : "."));
    }

    /// <summary>Measures one element and reports what is on top of its centre.</summary>
    private async Task<LocatedElement> LocateAsync(string selector, CancellationToken cancellationToken)
    {
        var script = $$"""
                       (() => {
                           const element = document.querySelector({{PageHandlers.ScriptLiteral(selector)}});
                           if (!element) return JSON.stringify({ found: false, selector: {{PageHandlers.ScriptLiteral(selector)}} });
                           element.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
                           const rect = element.getBoundingClientRect();
                           const x = rect.left + rect.width / 2;
                           const y = rect.top + rect.height / 2;
                           const inView = x >= 0 && y >= 0 && x < window.innerWidth && y < window.innerHeight;
                           const top = document.elementFromPoint(x, y);
                           const covers = rect.width <= 0 || rect.height <= 0 ? 'zero-size element'
                               : !inView ? 'outside viewport'
                               : top && top !== element && !element.contains(top) && !top.contains(element)
                                   ? (top.id ? '#' + top.id : top.tagName.toLowerCase())
                                   : '';
                           return JSON.stringify({
                               found: true,
                               selector: {{PageHandlers.ScriptLiteral(selector)}},
                               tag: element.tagName.toLowerCase(),
                               text: (element.innerText || element.textContent || '').trim().slice(0, 80),
                               x: rect.left, y: rect.top, width: rect.width, height: rect.height,
                               centerX: x, centerY: y,
                               coveredBy: covers
                           });
                       })()
                       """;

        var json = await _session.EvaluateTextAsync(script, cancellationToken)
                   ?? throw new CdpException("the page answered nothing for that selector.");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (!root.TryGetProperty("found", out var found) || found.ValueKind != JsonValueKind.True)
            return new(selector, false, "", "", 0, 0, 0, 0, "", json);

        return new(
            selector,
            true,
            root.GetProperty("tag").GetString() ?? "",
            root.GetProperty("text").GetString() ?? "",
            root.GetProperty("x").GetDouble(),
            root.GetProperty("y").GetDouble(),
            root.GetProperty("centerX").GetDouble(),
            root.GetProperty("centerY").GetDouble(),
            root.TryGetProperty("coveredBy", out var cover) ? cover.GetString() ?? "" : "",
            json);
    }

    private static ToolCallResult AbiProbeTool(JsonArgs args)
    {
        var path = args.RequiredString("path");
        var report = AbiProbe.Inspect(path);

        if (!File.Exists(report.Path))
            return ToolCallResult.Error($"not found: {report.Path}");

        return ToolCallResult.Text(report.Describe());
    }

    private static ScreenPoint Point(JsonArgs args)
    {
        if (args.Point("point") is { } point)
            return point;

        if (args.Has("x") && args.Has("y"))
            return new(args.RequiredNumber("x"), args.RequiredNumber("y"));

        throw new ToolException("a position is required: pass 'x' and 'y', or 'point': { \"x\": 1, \"y\": 2 }.");
    }

    private static int Port(JsonArgs args) =>
        args.Integer("port", 0) is var port and > 0
            ? port
            : throw new ToolException("'port' is required; it is the DevTools port the application was started with.");

    private static string Format(ScreenPoint point) =>
        string.Create(CultureInfo.InvariantCulture, $"({point.X:0.#}, {point.Y:0.#})");

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length] + "...";

    private readonly record struct LocatedElement(
        string Selector,
        bool Found,
        string Tag,
        string Text,
        double X,
        double Y,
        double CenterX,
        double CenterY,
        string CoveredBy,
        string Json)
    {
        public string ToJson() => Json;
    }
}