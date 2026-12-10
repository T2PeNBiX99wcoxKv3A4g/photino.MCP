using System.Runtime.InteropServices;

namespace Photino.Mcp.Photino;

/// <summary>
///     The operating system's pointer position.
/// </summary>
/// <remarks>
///     The whole point of this server is that a test never moves the user's mouse. Reading the
///     position before and after an interaction turns that promise into a measurement instead of a
///     claim, which is why the self test reports both numbers.
/// </remarks>
public static class CursorProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    // DllImport rather than LibraryImport: the latter generates unsafe code, and this project does not
    // turn on unsafe compilation for one two-field struct.
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    /// <summary>The pointer position in virtual screen coordinates, or null when it cannot be read.</summary>
    public static (int X, int Y)? Position() => GetCursorPos(out var point) ? (point.X, point.Y) : null;
}
