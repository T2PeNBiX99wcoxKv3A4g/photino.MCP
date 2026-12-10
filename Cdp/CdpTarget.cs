namespace Photino.Mcp.Cdp;

/// <summary>
///     One DevTools target of the WebView2 browser that a Photino window runs on.
///     A Photino application with several windows has one target per window.
/// </summary>
public sealed record CdpTarget(
    string Id,
    string Type,
    string Title,
    string Url,
    string WebSocketDebuggerUrl)
{
    /// <summary>True for a target that renders a page, which is the only kind that takes input.</summary>
    public bool IsPage => string.Equals(Type, "page", StringComparison.Ordinal);

    /// <summary>A short "(id, title)" label that tools can show the caller.</summary>
    public override string ToString() => $"{Id} '{Title}'";
}
