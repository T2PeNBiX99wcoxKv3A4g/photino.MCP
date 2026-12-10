namespace Photino.Mcp.Cdp;

/// <summary>Raised when the browser refuses a protocol command or the socket cannot be used.</summary>
public sealed class CdpException(string message, string? code = null) : Exception(message)
{
    /// <summary>The protocol error code, when the browser supplied one.</summary>
    public string? Code { get; } = code;
}
