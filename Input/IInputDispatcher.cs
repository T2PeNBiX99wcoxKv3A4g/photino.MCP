namespace Photino.Mcp.Input;

/// <summary>
///     Dispatches pointer and keyboard input into a page through the browser's own input pipeline.
/// </summary>
/// <remarks>
///     Nothing here touches the operating system's cursor or the SendInput queue: the events are
///     delivered to the renderer of one WebView2 target, which is what makes them arrive with
///     <c>isTrusted</c> true while the real mouse keeps working.
/// </remarks>
public interface IInputDispatcher
{
    /// <summary>Moves the pointer without pressing anything.</summary>
    Task MoveAsync(double x, double y, InputModifiers modifiers = InputModifiers.None,
        CancellationToken cancellationToken = default);

    /// <summary>Presses or releases one button at a position, leaving the other buttons as they are.</summary>
    Task ButtonAsync(MouseButton button, bool pressed, double x, double y, int clickCount = 1,
        InputModifiers modifiers = InputModifiers.None, CancellationToken cancellationToken = default);

    /// <summary>Presses and releases one button. <paramref name="clickCount" /> 2 makes a double click.</summary>
    Task ClickAsync(double x, double y, MouseButton button = MouseButton.Left, int clickCount = 1,
        InputModifiers modifiers = InputModifiers.None, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Drags with the button held: press on the first point, move through the rest with the
    ///     button still down, release on the last one. The intermediate points are what lets an
    ///     application see a trajectory instead of a teleport.
    /// </summary>
    Task DragAsync(IReadOnlyList<ScreenPoint> path, MouseButton button = MouseButton.Left,
        int stepsPerSegment = 8, int stepDelayMs = 16, CancellationToken cancellationToken = default);

    /// <summary>Scrolls at a position. Positive <paramref name="deltaY" /> scrolls down.</summary>
    Task WheelAsync(double x, double y, double deltaX, double deltaY,
        InputModifiers modifiers = InputModifiers.None, CancellationToken cancellationToken = default);

    /// <summary>Presses or releases one key. <paramref name="key" /> is a protocol key name such as <c>Escape</c>.</summary>
    Task KeyAsync(string key, bool pressed, InputModifiers modifiers = InputModifiers.None,
        CancellationToken cancellationToken = default);

    /// <summary>Presses and releases one key.</summary>
    Task KeyPressAsync(string key, InputModifiers modifiers = InputModifiers.None,
        CancellationToken cancellationToken = default);

    /// <summary>Types text as composed characters, without going through individual key codes.</summary>
    Task InsertTextAsync(string text, CancellationToken cancellationToken = default);
}
