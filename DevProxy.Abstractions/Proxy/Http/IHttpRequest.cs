// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Abstractions.Proxy.Http;

/// <summary>
/// An intercepted HTTP request in the canonical Dev Proxy model.
/// </summary>
public interface IHttpRequest : IHttpMessage
{
    /// <summary>Absolute request URI. The canonical identity of the request target.</summary>
    Uri RequestUri { get; }

    /// <summary>
    /// Convenience accessor equal to <see cref="RequestUri"/>.<c>AbsoluteUri</c>.
    /// </summary>
    string Url { get; set; }

    /// <summary>
    /// The URL that identifies the request for URL matching (<c>urlsToWatch</c>) and
    /// reporting. It's the URL the client requested and doesn't change when a plugin
    /// sets <see cref="Url"/> to route the request elsewhere, so plugins keep treating
    /// the request as targeting the original API. A plugin sets it only to make
    /// another URL the request's identity.
    /// </summary>
    /// <remarks>
    /// Implementations that don't track it separately return and set <see cref="Url"/>.
    /// </remarks>
    string OriginalUrl
    {
        get => Url;
        set => Url = value;
    }

    /// <summary>HTTP method (e.g. <c>GET</c>, <c>POST</c>), upper-cased.</summary>
    string Method { get; }

    /// <summary>Negotiated HTTP version for this request.</summary>
    Version HttpVersion { get; }

    /// <summary>
    /// True when this request is a WebSocket upgrade handshake
    /// (<c>Upgrade: websocket</c>).
    /// </summary>
    bool IsWebSocketRequest { get; }
}
