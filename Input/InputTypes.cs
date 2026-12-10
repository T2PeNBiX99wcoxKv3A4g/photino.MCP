namespace Photino.Mcp.Input;

/// <summary>The mouse buttons the protocol can address.</summary>
public enum MouseButton
{
    Left,
    Middle,
    Right,
    Back,
    Forward
}

/// <summary>A position in CSS pixels, relative to the page's viewport.</summary>
public readonly record struct ScreenPoint(double X, double Y);

/// <summary>
///     The modifier bitmask of the protocol: 1 Alt, 2 Control, 4 Meta, 8 Shift.
///     The values are the wire values, not an arbitrary local choice.
/// </summary>
[Flags]
public enum InputModifiers
{
    None = 0,
    Alt = 1,
    Control = 2,
    Meta = 4,
    Shift = 8
}
