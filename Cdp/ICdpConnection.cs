using System.Text.Json;

namespace Photino.Mcp.Cdp;

/// <summary>
///     A live Chrome DevTools Protocol connection to one target.
/// </summary>
/// <remarks>
///     Every call is JSON-RPC over the target's WebSocket. The protocol is used directly rather than
///     through an automation library because the Chromium inside WebView2 is whatever the machine
///     happens to have, and the input commands this server depends on are stable while the wrappers
///     are version-pinned.
/// </remarks>
public interface ICdpConnection : IAsyncDisposable
{
    /// <summary>The target this connection is attached to.</summary>
    CdpTarget Target { get; }

    /// <summary>Raised for every protocol event that is not a reply to a request.</summary>
    event Action<string, JsonElement>? EventReceived;

    /// <summary>
    ///     Sends one command and returns its <c>result</c> element.
    /// </summary>
    /// <exception cref="CdpException">The browser answered with an <c>error</c>.</exception>
    Task<JsonElement> SendAsync(string method, object? parameters = null,
        CancellationToken cancellationToken = default);

    /// <summary>Closes the socket. Safe to call twice.</summary>
    Task CloseAsync();
}
