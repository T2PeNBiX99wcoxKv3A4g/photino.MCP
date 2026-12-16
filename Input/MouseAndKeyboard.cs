using System.Text.Json;
using Photino.Mcp.Cdp;

namespace Photino.Mcp.Input;

/// <summary>
///     Drives the pointer and the keyboard of one attached target through the DevTools input domain.
/// </summary>
/// <remarks>
///     <para>
///         The protocol wants every mouse event to carry the set of buttons that are down <em>after</em>
///         that event, while <see cref="ButtonAsync" /> only names one of them. This class therefore keeps
///         the held set itself: that mask is invisible to a user but it is the whole difference between a
///         move and a drag for the page, because a <c>mousemove</c> with bit 1 set is a drag and without
///         it is a hover.
///     </para>
///     <para>
///         A move has to name the held button too, not <c>none</c>. Chromium decides from the button field,
///         not from the mask alone, whether a move continues an interaction: with <c>button: "none"</c> the
///         page still receives every move with <c>buttons: 1</c> and a drag target still reacts, but the
///         native text selection is never extended. Measured on Edge 158: six moves with
///         <c>button: "none"</c> left 0 characters selected, the same six moves with <c>button: "left"</c>
///         selected 40. Nothing else was needed - not a <c>clickCount</c>, not a move before the press, not
///         slower steps, not <c>pointerType</c>, not drag interception, and not <c>Page.bringToFront</c>.
///     </para>
///     <para>
///         Instances may be shared between callers: mouse events take a small gate that keeps the mask each
///         event carries in the same order as the events themselves. Keyboard and text calls never take it.
///     </para>
/// </remarks>
public sealed class MouseAndKeyboard(ICdpConnection connection) : IInputDispatcher
{
    /// <summary>Wire bit for the left button, the value the protocol uses in <c>buttons</c>.</summary>
    private const int LeftBit = 1;

    /// <summary>Wire bit for the right button.</summary>
    private const int RightBit = 2;

    /// <summary>Wire bit for the middle button.</summary>
    private const int MiddleBit = 4;

    /// <summary>Wire bit for the back button.</summary>
    private const int BackBit = 8;

    /// <summary>Wire bit for the forward button.</summary>
    private const int ForwardBit = 16;

    /// <summary>
    ///     Every key the dispatcher can address. The Windows virtual key code doubles as the native code on
    ///     Windows, and Chromium needs it to run the browser side shortcuts a page expects.
    /// </summary>
    private static readonly Dictionary<string, KeyStroke> KeyTable = BuildKeyTable();

    /// <summary>
    ///     Serialises the read-modify-write of <see cref="_buttons" /> and the send that carries the result.
    /// </summary>
    /// <remarks>
    ///     The mask a move reports is the mask the previous press left behind, so two callers racing on one
    ///     instance could otherwise publish a press and a move whose buttons disagree with the order the
    ///     browser sees them in. Only mouse events take the gate, so a keyboard or text call is never held up
    ///     by a drag, and the gate is released before the caller's next step is awaited.
    /// </remarks>
    private readonly SemaphoreSlim _mouseGate = new(1, 1);

    /// <summary>Buttons currently held, as the protocol bitmask. Read and rewritten by every mouse event.</summary>
    private int _buttons;

    /// <inheritdoc />
    /// <remarks>
    ///     The button field of a move is the held one or <c>none</c>, which is what a real pointer sends and
    ///     what Chromium needs before it treats the move as a continuation of a drag instead of a hover.
    /// </remarks>
    public Task MoveAsync(double x, double y, InputModifiers modifiers = InputModifiers.None,
        CancellationToken cancellationToken = default) =>
        SendMouseAsync(held => (held, writer =>
        {
            writer.WriteString("type", "mouseMoved");
            writer.WriteNumber("x", x);
            writer.WriteNumber("y", y);
            writer.WriteString("button", ButtonNameForMask(held));
            writer.WriteNumber("buttons", held);
            writer.WriteNumber("modifiers", (int)modifiers);
        }), cancellationToken);

    /// <summary>
    ///     Presses or releases one button, leaving the other held buttons alone.
    /// </summary>
    /// <remarks>
    ///     The mask is committed before the event goes out, because the page must see the post-event state:
    ///     pressing left reports <c>buttons: 1</c> and releasing it reports <c>buttons: 0</c>. If the send
    ///     throws, the previous mask is restored: a mask that still claims a button is down after a press
    ///     that never arrived would turn every later move into a drag the browser has no press for, and a
    ///     mask that dropped a button after a press that did arrive would strand it down forever.
    /// </remarks>
    public Task ButtonAsync(MouseButton button, bool pressed, double x, double y, int clickCount = 1,
        InputModifiers modifiers = InputModifiers.None, CancellationToken cancellationToken = default)
    {
        var bit = ButtonBit(button);
        var name = ButtonName(button);
        return SendMouseAsync(held =>
        {
            var after = pressed ? held | bit : held & ~bit;
            return (after, writer =>
            {
                writer.WriteString("type", pressed ? "mousePressed" : "mouseReleased");
                writer.WriteNumber("x", x);
                writer.WriteNumber("y", y);
                writer.WriteString("button", name);
                writer.WriteNumber("buttons", after);
                writer.WriteNumber("clickCount", Math.Max(1, clickCount));
                writer.WriteNumber("modifiers", (int)modifiers);
            });
        }, cancellationToken);
    }

    /// <summary>
    ///     Clicks at a point, replaying the full press/release sequence a real multi click produces.
    /// </summary>
    /// <remarks>
    ///     Chromium decides to fire <c>dblclick</c> from the count carried by the second press, not from two
    ///     independent clicks, so a <paramref name="clickCount" /> of 2 sends press(1), release(1), press(2),
    ///     release(2). Two separate <see cref="ClickAsync" /> calls with the default count would only deliver
    ///     two single clicks and no double click event.
    /// </remarks>
    public async Task ClickAsync(double x, double y, MouseButton button = MouseButton.Left,
        int clickCount = 1, InputModifiers modifiers = InputModifiers.None,
        CancellationToken cancellationToken = default)
    {
        var total = Math.Max(1, clickCount);
        for (var count = 1; count <= total; count++)
        {
            await ButtonAsync(button, true, x, y, count, modifiers, cancellationToken).ConfigureAwait(false);
            await ButtonAsync(button, false, x, y, count, modifiers, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Presses on the first point, walks the path with the button held and releases on the last point.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The intermediate moves are the point of this method: a single jump between two coordinates looks
    ///         like a teleport to the page, and drag targets that track <c>mousemove</c> or check
    ///         <c>e.buttons</c> never see the pointer cross them.
    ///     </para>
    ///     <para>
    ///         Speed is eased over the whole path, not per segment: the pointer starts slowly, accelerates,
    ///         holds speed and settles onto the last point the way a hand does, which is what an application
    ///         that derives velocity from <c>movementX</c> or filters its own pointer stream expects. Easing
    ///         each segment instead would stop the pointer dead at every vertex of a longer path. The number
    ///         of moves and the delay between them are unchanged, so <paramref name="stepDelayMs" /> still
    ///         describes the real duration of the drag.
    ///     </para>
    /// </remarks>
    public async Task DragAsync(IReadOnlyList<ScreenPoint> path, MouseButton button = MouseButton.Left,
        int stepsPerSegment = 8, int stepDelayMs = 16, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(stepsPerSegment, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(stepDelayMs);
        if (path.Count == 0) throw new ArgumentException("A drag needs at least one point.", nameof(path));

        var start = path[0];
        await ButtonAsync(button, true, start.X, start.Y, 1, InputModifiers.None, cancellationToken)
            .ConfigureAwait(false);

        var reach = ReachAlong(path);
        var total = reach[^1];
        var steps = (path.Count - 1) * stepsPerSegment;

        for (var step = 1; step <= steps; step++)
        {
            var point = PointAt(path, reach, EaseInOut((double)step / steps) * total);
            await MoveAsync(point.X, point.Y, InputModifiers.None, cancellationToken).ConfigureAwait(false);
            if (stepDelayMs > 0) await Task.Delay(stepDelayMs, cancellationToken).ConfigureAwait(false);
        }

        var end = path[^1];
        await ButtonAsync(button, false, end.X, end.Y, 1, InputModifiers.None, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Scrolls at a point with the current button state preserved.
    /// </summary>
    /// <remarks>
    ///     The sign is passed through unchanged: Chromium scrolls down for a positive <paramref name="deltaY" />,
    ///     which is the opposite of the raw Windows wheel delta and a frequent source of inverted tests. The
    ///     button stays <c>none</c>: a wheel is its own gesture, and naming a held button on it changes what
    ///     the browser does with the event for no gain.
    /// </remarks>
    public Task WheelAsync(double x, double y, double deltaX, double deltaY,
        InputModifiers modifiers = InputModifiers.None, CancellationToken cancellationToken = default) =>
        SendMouseAsync(held => (held, writer =>
        {
            writer.WriteString("type", "mouseWheel");
            writer.WriteNumber("x", x);
            writer.WriteNumber("y", y);
            writer.WriteString("button", "none");
            writer.WriteNumber("buttons", held);
            writer.WriteNumber("deltaX", deltaX);
            writer.WriteNumber("deltaY", deltaY);
            writer.WriteNumber("modifiers", (int)modifiers);
        }), cancellationToken);

    /// <summary>
    ///     Presses or releases one key named by its protocol name, such as <c>Escape</c>, <c>ArrowLeft</c> or <c>a</c>.
    /// </summary>
    /// <remarks>
    ///     A keyDown of a printable key carries its text so the character is inserted the way a real press
    ///     does; navigation, editing and function keys carry none and are left to the browser's default
    ///     handling. Text is only produced for lower case names, the shift state decides the inserted case.
    /// </remarks>
    /// <exception cref="CdpException">The name is not in the key table.</exception>
    public async Task KeyAsync(string key, bool pressed, InputModifiers modifiers = InputModifiers.None,
        CancellationToken cancellationToken = default)
    {
        var stroke = ResolveKey(key);
        var text = pressed ? TextFor(stroke, modifiers) : null;

        await connection.SendAsync("Input.dispatchKeyEvent", writer =>
        {
            writer.WriteString("type", pressed ? "keyDown" : "keyUp");
            writer.WriteString("key", EffectiveKey(stroke, modifiers));
            writer.WriteString("code", stroke.Code);
            writer.WriteNumber("windowsVirtualKeyCode", stroke.VirtualKeyCode);
            writer.WriteNumber("nativeVirtualKeyCode", stroke.VirtualKeyCode);
            writer.WriteNumber("modifiers", (int)modifiers);
            if (text is not null)
                writer.WriteString("text", text);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task KeyPressAsync(string key, InputModifiers modifiers = InputModifiers.None,
        CancellationToken cancellationToken = default)
    {
        await KeyAsync(key, true, modifiers, cancellationToken).ConfigureAwait(false);
        await KeyAsync(key, false, modifiers, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Inserts text as composed characters, bypassing key codes.
    /// </summary>
    /// <remarks>
    ///     This is how text that has no key on the keyboard arrives, and it keeps surrogate pairs and
    ///     combining marks intact where a sequence of synthetic key presses would split them.
    /// </remarks>
    public async Task InsertTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        await connection.SendAsync("Input.insertText", writer => writer.WriteString("text", text),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     The distance from the first point to each point of the path, so that a fraction of the whole
    ///     gesture can be turned into a position that respects how long every segment is.
    /// </summary>
    private static double[] ReachAlong(IReadOnlyList<ScreenPoint> path)
    {
        var reach = new double[path.Count];

        for (var index = 1; index < path.Count; index++)
        {
            var from = path[index - 1];
            var to = path[index];
            var dx = to.X - from.X;
            var dy = to.Y - from.Y;
            reach[index] = reach[index - 1] + Math.Sqrt(dx * dx + dy * dy);
        }

        return reach;
    }

    /// <summary>The position that lies <paramref name="travelled" /> along the path from its first point.</summary>
    private static ScreenPoint PointAt(IReadOnlyList<ScreenPoint> path, double[] reach, double travelled)
    {
        var total = reach[^1];

        // A path that does not move, and the exact endpoints, are answered directly: interpolating inside a
        // zero-length segment would divide by zero.
        if (total <= 0 || travelled <= 0) return path[0];
        if (travelled >= total) return path[^1];

        var index = 1;
        while (index < reach.Length - 1 && reach[index] < travelled) index++;

        var from = path[index - 1];
        var to = path[index];
        var span = reach[index] - reach[index - 1];
        var fraction = span <= 0 ? 0 : (travelled - reach[index - 1]) / span;

        return new(from.X + (to.X - from.X) * fraction, from.Y + (to.Y - from.Y) * fraction);
    }

    /// <summary>
    ///     Smooth acceleration out of rest and deceleration back into it: the cubic that is flat at both ends
    ///     and leaves the middle at a steady speed.
    /// </summary>
    private static double EaseInOut(double fraction) => fraction * fraction * (3 - 2 * fraction);

    /// <summary>
    ///     Builds one mouse event from the mask that is held, sends it and commits the mask that follows it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The build step runs inside the gate, so the mask an event reports is always the one the
    ///         previous event in wire order left behind, even when two callers interleave their calls.
    ///     </para>
    ///     <para>
    ///         The mask is committed before the send and put back if the send throws, so the tracked state
    ///         keeps matching what the browser believes. A failed send leaves it unknown whether the event
    ///         arrived, and restoring is the safer guess: keeping the new mask would invent a drag with no
    ///         press behind it, or lose a press the browser is still holding, and either drift gets worse with
    ///         every later move.
    ///     </para>
    /// </remarks>
    private async Task SendMouseAsync(Func<int, (int Buttons, Action<Utf8JsonWriter> Write)> build,
        CancellationToken cancellationToken)
    {
        await _mouseGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var before = _buttons;
            var (buttonsAfter, write) = build(before);
            _buttons = buttonsAfter;

            try
            {
                await connection.SendAsync("Input.dispatchMouseEvent", write, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                _buttons = before;
                throw;
            }
        }
        finally
        {
            _mouseGate.Release();
        }
    }

    /// <summary>The protocol bit of one button.</summary>
    private static int ButtonBit(MouseButton button) => button switch
    {
        MouseButton.Left => LeftBit,
        MouseButton.Right => RightBit,
        MouseButton.Middle => MiddleBit,
        MouseButton.Back => BackBit,
        MouseButton.Forward => ForwardBit,
        _ => throw new CdpException($"Unsupported mouse button '{button}'.")
    };

    /// <summary>The name the protocol uses for one button.</summary>
    private static string ButtonName(MouseButton button) => button switch
    {
        MouseButton.Left => "left",
        MouseButton.Right => "right",
        MouseButton.Middle => "middle",
        MouseButton.Back => "back",
        MouseButton.Forward => "forward",
        _ => throw new CdpException($"Unsupported mouse button '{button}'.")
    };

    /// <summary>
    ///     The button a move has to name: the one that is held, or <c>none</c> when nothing is.
    /// </summary>
    /// <remarks>
    ///     Both fields describe one gesture and Chromium reads both. Only a move that names the pressed
    ///     button continues an interaction, which is what lets a pointer drag extend a text selection and
    ///     keeps a drag target tracking the pointer; a move that says <c>none</c> while the mask says a button
    ///     is down is still delivered, and still reaches every page handler, but it never becomes a drag.
    ///     When more than one button is held the lowest bit wins, and in practice a gesture only has one.
    /// </remarks>
    private static string ButtonNameForMask(int held) =>
        (held & LeftBit) != 0 ? "left"
        : (held & RightBit) != 0 ? "right"
        : (held & MiddleBit) != 0 ? "middle"
        : (held & BackBit) != 0 ? "back"
        : (held & ForwardBit) != 0 ? "forward"
        : "none";

    /// <summary>
    ///     Looks a key name up. A single character is taken verbatim so <c> </c>, <c>;</c> and <c>?</c> work,
    ///     longer names are trimmed and matched case insensitively.
    /// </summary>
    /// <exception cref="CdpException">The name has no row in the table.</exception>
    private static KeyStroke ResolveKey(string key)
    {
        if (key is null) throw new ArgumentNullException(nameof(key));
        if (key.Length == 0) throw new ArgumentException("A key name is required.", nameof(key));

        var name = key.Length == 1 ? key : key.Trim();
        return KeyTable.TryGetValue(name, out var stroke)
            ? stroke
            : throw new CdpException($"Unsupported key '{key}'. Known names are Enter, Escape, Tab, Backspace, " +
                                     "Delete, Space, ArrowUp/ArrowDown/ArrowLeft/ArrowRight, Home, End, PageUp, " +
                                     "PageDown, F1 to F12, single letters, digits and single punctuation characters.");
    }

    /// <summary>
    ///     The DOM <c>key</c> value for this event, which differs from the stored one for letters while shift is held.
    /// </summary>
    private static string EffectiveKey(KeyStroke stroke, InputModifiers modifiers)
    {
        if (stroke.Key.Length != 1 || !char.IsAsciiLetter(stroke.Key[0])) return stroke.Key;
        return (modifiers & InputModifiers.Shift) != InputModifiers.None
            ? char.ToUpperInvariant(stroke.Key[0]).ToString()
            : stroke.Key;
    }

    /// <summary>
    ///     The text a keyDown inserts, or <c>null</c> for a key that does not produce a character.
    /// </summary>
    /// <remarks>
    ///     Alt, Control and Meta suppress insertion in a real browser, so they suppress it here too.
    /// </remarks>
    private static string? TextFor(KeyStroke stroke, InputModifiers modifiers)
    {
        if ((modifiers & (InputModifiers.Control | InputModifiers.Meta | InputModifiers.Alt)) != InputModifiers.None)
            return null;
        if (stroke.Key.Length != 1 || stroke.Key[0] < ' ') return null;
        return EffectiveKey(stroke, modifiers);
    }

    /// <summary>Builds the key table once, including the shifted characters of the US layout.</summary>
    private static Dictionary<string, KeyStroke> BuildKeyTable()
    {
        var table = new Dictionary<string, KeyStroke>(StringComparer.OrdinalIgnoreCase);

        void Put(string name, string key, string code, int virtualKeyCode) =>
            table[name] = new(key, code, virtualKeyCode);

        Put("Enter", "Enter", "Enter", 13);
        Put("Tab", "Tab", "Tab", 9);
        Put("Escape", "Escape", "Escape", 27);
        Put("Backspace", "Backspace", "Backspace", 8);
        Put("Delete", "Delete", "Delete", 46);
        Put(" ", " ", "Space", 32);
        Put("ArrowUp", "ArrowUp", "ArrowUp", 38);
        Put("ArrowDown", "ArrowDown", "ArrowDown", 40);
        Put("ArrowLeft", "ArrowLeft", "ArrowLeft", 37);
        Put("ArrowRight", "ArrowRight", "ArrowRight", 39);
        Put("Home", "Home", "Home", 36);
        Put("End", "End", "End", 35);
        Put("PageUp", "PageUp", "PageUp", 33);
        Put("PageDown", "PageDown", "PageDown", 34);

        for (var i = 1; i <= 12; i++) Put($"F{i}", $"F{i}", $"F{i}", 111 + i);
        for (var c = 'a'; c <= 'z'; c++)
            Put(c.ToString(), c.ToString(), $"Key{char.ToUpperInvariant(c)}", char.ToUpperInvariant(c));
        for (var d = '0'; d <= '9'; d++) Put(d.ToString(), d.ToString(), $"Digit{d}", d);

        Put("`", "`", "Backquote", 192);
        Put("~", "~", "Backquote", 192);
        Put("-", "-", "Minus", 189);
        Put("_", "_", "Minus", 189);
        Put("=", "=", "Equal", 187);
        Put("+", "+", "Equal", 187);
        Put("[", "[", "BracketLeft", 219);
        Put("{", "{", "BracketLeft", 219);
        Put("]", "]", "BracketRight", 221);
        Put("}", "}", "BracketRight", 221);
        Put("\\", "\\", "Backslash", 220);
        Put("|", "|", "Backslash", 220);
        Put(";", ";", "Semicolon", 186);
        Put(":", ":", "Semicolon", 186);
        Put("'", "'", "Quote", 222);
        Put("\"", "\"", "Quote", 222);
        Put(",", ",", "Comma", 188);
        Put("<", "<", "Comma", 188);
        Put(".", ".", "Period", 190);
        Put(">", ">", "Period", 190);
        Put("/", "/", "Slash", 191);
        Put("?", "?", "Slash", 191);
        Put("!", "!", "Digit1", 49);
        Put("@", "@", "Digit2", 50);
        Put("#", "#", "Digit3", 51);
        Put("$", "$", "Digit4", 52);
        Put("%", "%", "Digit5", 53);
        Put("^", "^", "Digit6", 54);
        Put("&", "&", "Digit7", 55);
        Put("*", "*", "Digit8", 56);
        Put("(", "(", "Digit9", 57);
        Put(")", ")", "Digit0", 48);

        table["Space"] = table[" "];
        table["Spacebar"] = table[" "];
        table["Esc"] = table["Escape"];
        table["Return"] = table["Enter"];
        table["Del"] = table["Delete"];
        table["Up"] = table["ArrowUp"];
        table["Down"] = table["ArrowDown"];
        table["Left"] = table["ArrowLeft"];
        table["Right"] = table["ArrowRight"];
        table["PgUp"] = table["PageUp"];
        table["PgDn"] = table["PageDown"];
        table["PageDn"] = table["PageDown"];

        return table;
    }

    /// <summary>One row of the key table: the DOM <c>key</c>, the DOM <c>code</c> and the Windows virtual key code.</summary>
    private readonly record struct KeyStroke(string Key, string Code, int VirtualKeyCode);
}