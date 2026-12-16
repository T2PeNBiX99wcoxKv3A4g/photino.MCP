using System.Runtime.InteropServices;

namespace Photino.Mcp.Photino;

/// <summary>What a native Photino library says about itself.</summary>
/// <param name="Path">The library that was inspected.</param>
/// <param name="SizeBytes">Its size on disk, which alone identifies the build in practice.</param>
/// <param name="AbiVersion">The value of <c>Photino_AbiVersion()</c>, or null when the export is absent.</param>
/// <param name="WindowRecordSize">The record size the library accepts, or null when it predates the handshake.</param>
/// <param name="ApplicationRecordSize">The application record size, or null.</param>
/// <param name="LoadError">The Win32 error when the library exists but could not be loaded, or null.</param>
public sealed record AbiReport(
    string Path,
    long SizeBytes,
    uint? AbiVersion,
    nuint? WindowRecordSize,
    nuint? ApplicationRecordSize,
    int? LoadError = null)
{
    /// <summary>
    ///     The record size and ABI version Photino.NET 4.4.x marshals. The pair moves together: a
    ///     library that reports a different size refuses every window record the managed side sends,
    ///     and the managed side can only report that as "the native library refused the window
    ///     record", which says nothing about which half is older.
    /// </summary>
    public const uint KnownAbiVersion = 2;

    /// <inheritdoc cref="KnownAbiVersion" />
    public const nuint KnownWindowRecordSize = 456;

    /// <summary>True when the handshake exports exist at all: an older build has none.</summary>
    public bool HasHandshake => AbiVersion.HasValue && WindowRecordSize.HasValue;

    /// <summary>True when this library can host a window built against Photino.NET 4.4.x.</summary>
    public bool MatchesPhotinoNet44 =>
        AbiVersion == KnownAbiVersion && WindowRecordSize == KnownWindowRecordSize;

    /// <summary>A one-line verdict for a tool result.</summary>
    public string Describe()
    {
        if (LoadError is { } error)
            return $"{System.IO.Path.GetFileName(Path)} ({SizeBytes:N0} bytes): the library could not be loaded "
                   + $"(Win32 error {error}). It may target a different architecture or be missing a dependency, "
                   + "so its ABI cannot be read.";

        if (!HasHandshake)
            return $"{System.IO.Path.GetFileName(Path)} ({SizeBytes:N0} bytes): no ABI handshake exports. "
                   + "This build predates Photino_AbiVersion and cannot host a current Photino.NET window.";

        var verdict = MatchesPhotinoNet44
            ? "matches Photino.NET 4.4.x"
            : $"does NOT match Photino.NET 4.4.x (expected ABI {KnownAbiVersion}, record {KnownWindowRecordSize})";

        return $"{System.IO.Path.GetFileName(Path)} ({SizeBytes:N0} bytes): ABI {AbiVersion}, "
               + $"window record {WindowRecordSize}, application record {ApplicationRecordSize} - {verdict}.";
    }
}

/// <summary>
///     Reads the ABI handshake out of a native Photino library.
/// </summary>
/// <remarks>
///     The handshake exists so a version mismatch fails loudly instead of silently reading the wrong
///     fields. Its weakness is the message: the managed side reports a null window as "the native
///     library refused the window record", which is the same sentence for a stale library, a wrong
///     record size and a window that simply failed to create. This probe answers the first question a
///     person asks at that point - which library is actually loaded, and what does it expect - without
///     needing to start the application.
/// </remarks>
public static class AbiProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryW(string path);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint module);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint module, string name);

    /// <summary>Inspects one library. Never throws for a missing file or a library without exports.</summary>
    public static AbiReport Inspect(string path)
    {
        var full = Path.GetFullPath(path);

        if (!File.Exists(full))
            return new(full, 0, null, null, null);

        var size = new FileInfo(full).Length;
        var module = LoadLibraryW(full);

        if (module == nint.Zero)
            return new(full, size, null, null, null, Marshal.GetLastWin32Error());

        try
        {
            return new(
                full,
                size,
                Call<uint>(module, "Photino_AbiVersion", out var version) ? version : null,
                Call<nuint>(module, "Photino_AbiSize", out var windowSize) ? windowSize : null,
                Call<nuint>(module, "Photino_AbiAppSize", out var appSize) ? appSize : null);
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    private static bool Call<T>(nint module, string export, out T value) where T : unmanaged
    {
        value = default;

        var address = GetProcAddress(module, export);

        if (address == nint.Zero)
            return false;

        if (typeof(T) == typeof(uint))
        {
            value = (T)(object)Marshal.GetDelegateForFunctionPointer<VersionExport>(address)();
            return true;
        }

        value = (T)(object)Marshal.GetDelegateForFunctionPointer<SizeExport>(address)();
        return true;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint VersionExport();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nuint SizeExport();
}