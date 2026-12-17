// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Text;
using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Proxy.Kestrel.Http;

namespace DevProxy.Integration.Tests;

/// <summary>
/// Builds the engine's real canonical exchange types (<see cref="CanonicalProxySession"/>,
/// <see cref="MutableHttpRequest"/>, <see cref="MutableHttpResponse"/>) so plugin hooks can
/// be driven directly. This is the high-fidelity path for plugins gated on a fixed upstream
/// host (e.g. <c>graph.microsoft.com</c>) that the loopback <see cref="FakeOrigin"/> cannot
/// impersonate through real engine routing — the session object is byte-identical to what the
/// engine constructs, so the test exercises the migrated plugin against the production model.
///
/// <code>
///   MutableHttpRequest ─┐
///                       ├─► CanonicalProxySession ─► ProxyRequestArgs  (BeforeRequest)
///   (+ MutableHttpResponse via SetResponse) ───────► ProxyResponseArgs (Before/AfterResponse)
/// </code>
/// </summary>
internal sealed class TestExchange
{
    public CanonicalProxySession Session { get; }
    public ResponseState State { get; } = new();

    private TestExchange(CanonicalProxySession session) => Session = session;

    public ProxyRequestArgs RequestArgs => new(Session, State);
    public ProxyResponseArgs ResponseArgs => new(Session, State);

    public static TestExchange Request(
        string method,
        string url,
        IEnumerable<(string Name, string Value)>? headers = null,
        string? body = null)
    {
        var collection = new HeaderCollection();
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
            {
                collection.Add(new HttpHeader(name, value));
            }
        }

        ReadOnlyMemory<byte> bodyBytes = body is null
            ? ReadOnlyMemory<byte>.Empty
            : Encoding.UTF8.GetBytes(body);

        var request = new MutableHttpRequest(
            method,
            new Uri(url, UriKind.Absolute),
            HttpVersion.Version11,
            collection,
            bodyBytes);

        return new TestExchange(new CanonicalProxySession(Guid.NewGuid().ToString(), request, processId: null));
    }

    public TestExchange WithResponse(
        HttpStatusCode statusCode,
        IEnumerable<(string Name, string Value)>? headers = null,
        string? body = null) =>
        WithResponse(statusCode, headers, body is null ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(body));

    public TestExchange WithResponse(
        HttpStatusCode statusCode,
        IEnumerable<(string Name, string Value)>? headers,
        ReadOnlyMemory<byte> bodyBytes)
    {
        var collection = new HeaderCollection();
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
            {
                collection.Add(new HttpHeader(name, value));
            }
        }

        Session.SetOriginResponse(new MutableHttpResponse(
            statusCode,
            HttpVersion.Version11,
            collection,
            bodyBytes));
        return this;
    }

    /// <summary>
    /// Projects this exchange into a <see cref="RequestLog"/> exactly as the engine pipeline
    /// emits one (method/url derived from the session request), for feeding reporter and
    /// generator plugins' <c>AfterRecordingStopAsync</c>.
    /// </summary>
    public RequestLog AsRequestLog(MessageType messageType = MessageType.InterceptedRequest) =>
        new($"{Session.Request.Method} {Session.Request.Url}", messageType, new LoggingContext(Session));

    /// <summary>
    /// Builds a WebSocket upgrade exchange (GET with <c>Upgrade: websocket</c> + a
    /// <c>101 Switching Protocols</c> response) and records the supplied relayed
    /// messages on the session, exactly as the engine does after the handshake. Used to
    /// exercise the WebSocket HAR extension (<c>_resourceType</c> / <c>_webSocketMessages</c>).
    /// </summary>
    public static TestExchange WebSocket(string url, params WebSocketMessageRecord[] messages)
    {
        var exchange = Request("GET", url, headers: [("Upgrade", "websocket"), ("Connection", "Upgrade")])
            .WithResponse(HttpStatusCode.SwitchingProtocols);
        foreach (var message in messages)
        {
            exchange.Session.RecordWebSocketMessage(message);
        }

        return exchange;
    }
}
