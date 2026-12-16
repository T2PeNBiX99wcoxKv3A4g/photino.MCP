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
    /// <param name="method">The DevTools protocol method, such as <c>Page.reload</c>.</param>
    /// <param name="writeParameters">Writes the properties of the <c>params</c> object, or null for none.</param>
    /// <param name="cancellationToken">Cancels the wait for the reply.</param>
    /// <remarks>
    ///     Parameters are written directly by the caller rather than serialised from an arbitrary object:
    ///     reflection-based JSON serialisation needs runtime code generation, which Native AOT does not
    ///     have. A callback also keeps the wire names next to the command that uses them.
    /// </remarks>
    /// <exception cref="CdpException">The browser answered with an <c>error</c>.</exception>
    Task<JsonElement> SendAsync(string method, Action<Utf8JsonWriter>? writeParameters = null,
        CancellationToken cancellationToken = default);

    /// <summary>Closes the socket. Safe to call twice.</summary>
    Task CloseAsync();
}