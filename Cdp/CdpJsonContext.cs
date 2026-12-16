using System.Text.Json.Serialization;

namespace Photino.Mcp.Cdp;

/// <summary>Parameters for <c>Page.captureScreenshot</c>.</summary>
internal sealed record CaptureScreenshotParameters
{
    public string Format => "png";

    public bool FromSurface => true;

    public bool CaptureBeyondViewport => false;
}

/// <summary>Parameters for <c>Page.reload</c>.</summary>
internal sealed record ReloadParameters(bool IgnoreCache);

/// <summary>Parameters for <c>Runtime.evaluate</c>.</summary>
internal sealed record EvaluateParameters(string Expression)
{
    public bool ReturnByValue => true;

    public bool AwaitPromise => true;
}

/// <summary>Parameters for <c>Page.navigate</c>.</summary>
internal sealed record NavigateParameters(string Url);

/// <summary>Parameters for <c>Input.insertText</c>.</summary>
internal sealed record InsertTextParameters(string Text);

/// <summary>Parameters for <c>Input.dispatchKeyEvent</c>.</summary>
internal sealed record KeyEventParameters(
    string Type,
    string Key,
    string Code,
    int WindowsVirtualKeyCode,
    int NativeVirtualKeyCode,
    int Modifiers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null);

/// <summary>Parameters for <c>Input.dispatchMouseEvent</c>, covering moves, button events and the wheel.</summary>
internal sealed record MouseEventParameters(
    string Type,
    double X,
    double Y,
    string Button,
    int Buttons,
    int Modifiers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ClickCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DeltaX = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DeltaY = null);

/// <summary>
///     Source-generated metadata for the DevTools parameter records and script string literals, so no
///     reflection or runtime code generation is needed under Native AOT.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(CaptureScreenshotParameters))]
[JsonSerializable(typeof(ReloadParameters))]
[JsonSerializable(typeof(EvaluateParameters))]
[JsonSerializable(typeof(NavigateParameters))]
[JsonSerializable(typeof(InsertTextParameters))]
[JsonSerializable(typeof(KeyEventParameters))]
[JsonSerializable(typeof(MouseEventParameters))]
internal partial class CdpJsonContext : JsonSerializerContext
{
}
