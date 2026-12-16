using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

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

    /// <summary>Sends one command without parameters and returns its <c>result</c> element.</summary>
    /// <exception cref="CdpException">The browser answered with an <c>error</c>.</exception>
    Task<JsonElement> SendAsync(string method, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Sends one command and returns its <c>result</c> element.
    /// </summary>
    /// <param name="method">The DevTools protocol method, such as <c>Page.navigate</c>.</param>
    /// <param name="parameters">The <c>params</c> object to serialise.</param>
    /// <param name="typeInfo">Source-generated metadata for <paramref name="parameters" />.</param>
    /// <param name="cancellationToken">Cancels the wait for the reply.</param>
    /// <remarks>
    ///     Serialisation takes explicit <see cref="JsonTypeInfo{T}" /> metadata from the source-generated
    ///     context rather than reflecting over the runtime type, which keeps the call free of runtime
    ///     code generation under Native AOT.
    /// </remarks>
    /// <exception cref="CdpException">The browser answered with an <c>error</c>.</exception>
    Task<JsonElement> SendAsync<T>(string method, T parameters, JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken = default);

    /// <summary>Closes the socket. Safe to call twice.</summary>
    Task CloseAsync();
}