// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Proxy.Kestrel.Http;
using Microsoft.Extensions.Logging;

namespace DevProxy.Proxy.Kestrel.Internal;

/// <summary>
/// Relays a WebSocket connection between the client and the origin. A WebSocket
/// handshake cannot go through <see cref="UpstreamForwarder"/> (pooled
/// <see cref="HttpClient"/>): it needs the raw, long-lived socket that survives the
/// <c>101 Switching Protocols</c> response. This mirrors what the Titanium engine
/// does today — frames are relayed verbatim and opaque; no plugin inspects them.
///
/// <code>
///   client                         proxy                          origin
///     │  GET … Upgrade: websocket    │                              │
///     │ ───────────────────────────► │  (replay handshake, origin-  │
///     │                              │   form, preserving Upgrade/   │
///     │                              │   Connection/Sec-WebSocket-*) ─►
///     │                              │  ◄─ 101 Switching Protocols ──│
///     │ ◄── 101 (verbatim) ──────────│                              │
///     │ ◄═══════════ raw WebSocket frames spliced both ways ═══════► │
/// </code>
///
/// <para>
/// The <c>101</c> is written to the client <b>verbatim</b> (never via
/// <see cref="ResponseWriter"/>, which strips <c>Upgrade</c>/<c>Connection</c> and
/// injects <c>Content-Length</c> — that would corrupt the handshake).
/// </para>
///
/// <para>
/// <b>Deferred (tracked, see plan §7):</b> decoding frames into messages and exposing
/// them to plugins for inspection/mocking. Until then this is a transparent relay.
/// </para>
/// </summary>
internal sealed class WebSocketRelay(ILogger logger, UpstreamConnection? upstream = null, ProxyErrorRedactor? redactor = null)
{
    private const int MaxResponseHeadBytes = 64 * 1024;

    /// <summary>
    /// Connects to the origin, replays the upgrade handshake, invokes
    /// <paramref name="onHandshakeResponse"/> with the origin's parsed response (so the
    /// caller can run the response pipeline / log it), writes that response back to the
    /// client verbatim, and — on <c>101</c> — relays WebSocket messages in both directions
    /// until either peer closes. Each relayed message is reported via
    /// <paramref name="onMessage"/> (when non-null) for HAR / reporting capture.
    /// When <paramref name="messageInterceptor"/> is provided, each client→origin message
    /// is offered to the interceptor first; if it returns <c>true</c>, the message is not
    /// forwarded to the origin (per-message mocking).
    /// When the origin can't be resolved or reached, <paramref name="onConnectFailed"/>
    /// receives the socket error so the caller can explain it.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the origin was reachable and the relay ran (or completed);
    /// <c>false</c> if the origin could not be reached (caller can fall back).
    /// </returns>
    public async Task<bool> RelayAsync(
        Stream clientStream,
        IHttpRequest request,
        Uri origin,
        Func<MutableHttpResponse, Task> onHandshakeResponse,
        Action<WebSocketMessageRecord>? onMessage,
        Func<WebSocketMessage, IWebSocketConnection, CancellationToken, Task<bool>>? messageInterceptor,
        Func<IWebSocketConnection, CancellationToken, Task>? onConnected,
        CancellationToken ct,
        Action<SocketException>? onConnectFailed = null)
    {
        ArgumentNullException.ThrowIfNull(clientStream);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(onHandshakeResponse);

        var useTls = string.Equals(origin.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || string.Equals(origin.Scheme, "wss", StringComparison.OrdinalIgnoreCase);

        Stream network;
        try
        {
            network = upstream is null
                ? await UpstreamConnection.ConnectDirectAsync(origin, ct).ConfigureAwait(false)
                : await upstream.ConnectAsync(origin, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or HttpRequestException)
        {
            logger.LogDebug(redactor?.Redact(ex) ?? ex, "WebSocket connect to {Host}:{Port} failed", origin.Host, origin.Port);
            if ((ex as SocketException ?? ex.InnerException as SocketException) is { } socketError)
            {
                onConnectFailed?.Invoke(socketError);
            }
            return false;
        }

        await using var originStream = await OpenOriginStreamAsync(network, origin, useTls, ct).ConfigureAwait(false);

        await WriteHandshakeAsync(originStream, request, origin, ct).ConfigureAwait(false);

        var head = await ReadResponseHeadAsync(originStream, ct).ConfigureAwait(false);
        if (head is null)
        {
            logger.LogDebug("WebSocket origin {Host} closed before sending a handshake response", origin.Host);
            return true; // origin was reachable, just closed early
        }

        var (statusCode, reason, headers, _, leftover) = head.Value;

        var originUpgraded = statusCode == (int)HttpStatusCode.SwitchingProtocols;
        var body = originUpgraded
            ? []
            : await ReadHttpResponseBodyAsync(
                originStream, leftover, headers, request.Method, (HttpStatusCode)statusCode, ct).ConfigureAwait(false);

        if (!originUpgraded && !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            _ = headers.Remove("Transfer-Encoding");
            headers.Replace("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture));
        }

        var response = new MutableHttpResponse(
            (HttpStatusCode)statusCode, HttpVersion.Version11, headers, body, reason);
        await onHandshakeResponse(response).ConfigureAwait(false);

        if (!originUpgraded || response.StatusCode != HttpStatusCode.SwitchingProtocols)
        {
            await WriteHttpResponseAsync(clientStream, response, request.Method, ct).ConfigureAwait(false);
            logger.LogDebug("WebSocket origin {Host} declined upgrade with {Status}", origin.Host, statusCode);
            return true;
        }

        // Serialize the post-pipeline response so intentional status/header changes
        // are reflected on the wire.
        await clientStream.WriteAsync(BuildResponseHead(response), ct).ConfigureAwait(false);
        await clientStream.FlushAsync(ct).ConfigureAwait(false);

        // Extract sub-protocol from handshake response for WebSocket creation.
        var subProtocol = headers.GetFirst("Sec-WebSocket-Protocol")?.Value;

        logger.LogDebug("WebSocket {Scheme}://{Host}:{Port}{Path} established",
            useTls ? "wss" : "ws", origin.Host, origin.Port, origin.PathAndQuery);

        // Wrap both sides as WebSocket instances for frame-level relay and message
        // capture. Any leftover bytes (read past the response head) are prepended to
        // the origin stream so the first origin frame isn't lost.
#pragma warning disable CA2000 // PrefixedStream is disposed via await using below; ownership is clear.
        await using var prefixed = leftover.Length > 0 ? new PrefixedStream(leftover, originStream) : null;
#pragma warning restore CA2000
        Stream effectiveOriginStream = prefixed ?? originStream;

        using var clientWs = WebSocket.CreateFromStream(
            clientStream, new WebSocketCreationOptions { IsServer = true, SubProtocol = subProtocol, KeepAliveInterval = KeepAliveInterval });
        using var originWs = WebSocket.CreateFromStream(
            effectiveOriginStream, new WebSocketCreationOptions { IsServer = false, SubProtocol = subProtocol, KeepAliveInterval = KeepAliveInterval });

        // When an interceptor is present, we need a send-serialized client connection
        // wrapper and a semaphore — the interceptor and the origin→client relay task both
        // send to the client WebSocket and must not overlap.
        SemaphoreSlim? clientSendLock = messageInterceptor is not null ? new SemaphoreSlim(1, 1) : null;
        InterceptorClientConnection? clientConnection = messageInterceptor is not null
            ? new InterceptorClientConnection(clientWs, clientSendLock!, onMessage)
            : null;

        try
        {
            if (onConnected is not null && clientConnection is not null)
            {
                await onConnected(clientConnection, ct).ConfigureAwait(false);
            }

            await RelayWebSocketAsync(clientWs, originWs, onMessage, messageInterceptor, clientConnection, clientSendLock, ct).ConfigureAwait(false);
        }
        finally
        {
            clientSendLock?.Dispose();
        }

        return true;
    }

    /// <summary>
    /// Opens the origin stream, layering TLS (with http/1.1 ALPN, matching our downgrade
    /// policy) for <c>wss</c>. On a TLS failure the half-built <see cref="SslStream"/> is
    /// disposed before the exception propagates.
    /// </summary>
    private static async Task<Stream> OpenOriginStreamAsync(Stream network, Uri origin, bool useTls, CancellationToken ct)
    {
        if (!useTls)
        {
            return network;
        }

        var ssl = new SslStream(network, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = origin.Host,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, ct).ConfigureAwait(false);
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return ssl;
    }

    /// <summary>
    /// Replays the handshake to the origin in origin-form. WebSocket-essential headers
    /// (<c>Upgrade</c>, <c>Connection</c>, <c>Sec-WebSocket-*</c>) MUST be preserved —
    /// they are normally hop-by-hop but are exactly what the handshake needs — so only
    /// the proxy-scoped headers are dropped.
    /// </summary>
    private static async Task WriteHandshakeAsync(Stream origin, IHttpRequest request, Uri target, CancellationToken ct)
    {
        var builder = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"{request.Method} {target.PathAndQuery} HTTP/1.1\r\n");

        foreach (var header in request.Headers)
        {
            if (string.Equals(header.Name, "Proxy-Connection", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header.Name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header.Name, "Host", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            _ = builder.Append(CultureInfo.InvariantCulture, $"{header.Name}: {header.Value}\r\n");
        }
        _ = builder.Append(CultureInfo.InvariantCulture, $"Host: {target.Authority}\r\n");
        _ = builder.Append("\r\n");

        await origin.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), ct).ConfigureAwait(false);
        await origin.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the origin's HTTP response head (status line + headers) up to the
    /// terminating CRLFCRLF, returning the parsed status/headers, the exact raw head
    /// bytes (to relay verbatim) and any bytes read past the head (the first frame).
    /// Returns null on EOF before a complete head arrived.
    /// </summary>
    private static async Task<(int StatusCode, string Reason, HeaderCollection Headers, byte[] RawHead, byte[] Leftover)?>
        ReadResponseHeadAsync(Stream origin, CancellationToken ct)
    {
        var accumulator = new List<byte>(512);
        var buffer = new byte[4096];

        while (true)
        {
            var terminator = Http1RequestReader.IndexOfDoubleCrlf(accumulator);
            if (terminator >= 0)
            {
                var headEnd = terminator + 4;
                var rawHead = accumulator.GetRange(0, headEnd).ToArray();
                var leftover = accumulator.Count > headEnd
                    ? accumulator.GetRange(headEnd, accumulator.Count - headEnd).ToArray()
                    : [];

                var headerText = Encoding.ASCII.GetString(accumulator.ToArray(), 0, terminator);
                var (statusCode, reason, headers) = ParseResponseHead(headerText);
                return (statusCode, reason, headers, rawHead, leftover);
            }

            if (accumulator.Count > MaxResponseHeadBytes)
            {
                throw new InvalidOperationException("WebSocket origin response head too large.");
            }

            var read = await origin.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }
            accumulator.AddRange(buffer.AsSpan(0, read));
        }
    }

    /// <summary>
    /// Parses a response head block: <c>HTTP/1.1 101 Switching Protocols</c> followed
    /// by header lines.
    /// </summary>
    internal static (int StatusCode, string Reason, HeaderCollection Headers) ParseResponseHead(string headerText)
    {
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0)
        {
            throw new InvalidOperationException("Empty WebSocket origin response head.");
        }

        var statusLine = lines[0];
        var firstSpace = statusLine.IndexOf(' ', StringComparison.Ordinal);
        if (firstSpace < 0)
        {
            throw new InvalidOperationException($"Malformed status line: '{statusLine}'.");
        }

        var afterVersion = statusLine[(firstSpace + 1)..].TrimStart();
        var secondSpace = afterVersion.IndexOf(' ', StringComparison.Ordinal);
        var codeToken = secondSpace < 0 ? afterVersion : afterVersion[..secondSpace];
        if (!int.TryParse(codeToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out var statusCode))
        {
            throw new InvalidOperationException($"Malformed status code in '{statusLine}'.");
        }
        var reason = secondSpace < 0 ? string.Empty : afterVersion[(secondSpace + 1)..];

        var headers = new HeaderCollection();
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
            {
                continue;
            }
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }
            headers.Add(line[..colon].Trim(), line[(colon + 1)..].Trim());
        }

        return (statusCode, reason, headers);
    }

    private static byte[] BuildResponseHead(MutableHttpResponse response)
    {
        var reason = response.StatusDescription ?? response.StatusCode.ToString();
        var builder = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {(int)response.StatusCode} {reason}\r\n");
        foreach (var header in response.Headers)
        {
            _ = builder.Append(CultureInfo.InvariantCulture, $"{header.Name}: {header.Value}\r\n");
        }
        _ = builder.Append("\r\n");
        return Encoding.ASCII.GetBytes(builder.ToString());
    }

    private static async Task<byte[]> ReadHttpResponseBodyAsync(
        Stream origin,
        byte[] leftover,
        HeaderCollection headers,
        string requestMethod,
        HttpStatusCode statusCode,
        CancellationToken ct)
    {
        if (string.Equals(requestMethod, "HEAD", StringComparison.OrdinalIgnoreCase)
            || statusCode is >= HttpStatusCode.Continue and < HttpStatusCode.OK
            || statusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified)
        {
            return [];
        }

        await using var prefixed = new PrefixedStream(leftover, origin);
        var transferCodings = headers
            .Where(h => string.Equals(h.Name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            .SelectMany(h => h.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
        if (transferCodings.Length > 0)
        {
            if (transferCodings.Length != 1
                || !string.Equals(transferCodings[0], "chunked", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Unsupported WebSocket handshake response transfer encoding.");
            }

            return await new Http1ConnectionReader(prefixed).ReadChunkedBodyAsync(ct).ConfigureAwait(false);
        }

        var contentLengthHeaders = headers
            .Where(h => string.Equals(h.Name, "Content-Length", StringComparison.OrdinalIgnoreCase))
            .Select(h => (h.Name, h.Value))
            .ToArray();
        if (contentLengthHeaders.Length > 0)
        {
            var contentLength = Http1RequestReader.GetContentLength(contentLengthHeaders);
            return await new Http1ConnectionReader(prefixed).ReadBodyAsync(contentLength, ct).ConfigureAwait(false);
        }

        using var destination = new BodyAccumulator();
        while (true)
        {
            var read = await prefixed.ReadAsync(destination.GetMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return destination.ToArray();
            }
            if (destination.Length > Http1ConnectionReader.MaxBufferedBodyBytes - read)
            {
                throw new InvalidOperationException("WebSocket handshake response body too large.");
            }
            destination.Advance(read);
        }
    }

    private static async Task WriteHttpResponseAsync(
        Stream client,
        MutableHttpResponse response,
        string requestMethod,
        CancellationToken ct)
    {
        var isHead = string.Equals(requestMethod, "HEAD", StringComparison.OrdinalIgnoreCase);
        var reason = response.StatusDescription ?? response.StatusCode.ToString();
        var builder = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {(int)response.StatusCode} {reason}\r\n");

        string? preservedContentLength = null;
        foreach (var header in response.Headers)
        {
            if (ForwardingInvariants.HopByHopHeaders.Contains(header.Name))
            {
                continue;
            }
            if (string.Equals(header.Name, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (isHead)
                {
                    preservedContentLength ??= header.Value;
                }
                continue;
            }
            _ = builder.Append(CultureInfo.InvariantCulture, $"{header.Name}: {header.Value}\r\n");
        }

        var contentLength = isHead
            ? preservedContentLength ?? response.Body.Length.ToString(CultureInfo.InvariantCulture)
            : response.Body.Length.ToString(CultureInfo.InvariantCulture);
        _ = builder.Append(CultureInfo.InvariantCulture, $"Content-Length: {contentLength}\r\n");
        _ = builder.Append("Connection: close\r\n\r\n");

        await client.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), ct).ConfigureAwait(false);
        if (!isHead && !response.Body.IsEmpty)
        {
            await client.WriteAsync(response.Body, ct).ConfigureAwait(false);
        }
        await client.FlushAsync(ct).ConfigureAwait(false);
    }

    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(30);
    private const int ReceiveChunkSize = 8 * 1024;
    private static readonly TimeSpan CloseHandshakeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Relays complete WebSocket messages between <paramref name="client"/> and
    /// <paramref name="origin"/> in both directions, capturing each message via
    /// <paramref name="onMessage"/>. When <paramref name="interceptor"/> is set,
    /// client→origin messages are offered to it first; handled messages are not
    /// forwarded. Runs until either peer closes or the token fires. When a peer
    /// closes cleanly, waits (bounded) for the other peer's Close reply to be relayed
    /// so the close handshake completes on both sides.
    /// </summary>
    private static async Task RelayWebSocketAsync(
        WebSocket client,
        WebSocket origin,
        Action<WebSocketMessageRecord>? onMessage,
        Func<WebSocketMessage, IWebSocketConnection, CancellationToken, Task<bool>>? interceptor,
        InterceptorClientConnection? clientConnection,
        SemaphoreSlim? clientSendLock,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var clientToOrigin = RelayClientToOriginAsync(
            client, origin, onMessage, interceptor, clientConnection, linked.Token);
        var originToClient = RelayOriginToClientAsync(
            origin, client, onMessage, clientSendLock, linked.Token);

        try
        {
            var first = await Task.WhenAny(clientToOrigin, originToClient).ConfigureAwait(false);
            if (first.IsCompletedSuccessfully && await first.ConfigureAwait(false))
            {
                // One peer started the close handshake and we relayed its Close frame.
                // Keep the other direction running so the peer's Close reply reaches the
                // initiator; cancelling now would drop it and abort the handshake.
                var other = first == clientToOrigin ? originToClient : clientToOrigin;
                _ = await Task.WhenAny(other, Task.Delay(CloseHandshakeTimeout, linked.Token)).ConfigureAwait(false);
            }
            await linked.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await Task.WhenAll(clientToOrigin, originToClient).ConfigureAwait(false);
            }
            catch (Exception ex) when (ConnectionTeardown.IsExpected(ex))
            {
                // Either peer closed — normal teardown.
            }
        }
    }

    /// <summary>
    /// Relays client→origin messages, optionally intercepting them. When the
    /// interceptor handles a message, it is not forwarded to the origin.
    /// Returns <c>true</c> when the client closed cleanly (Close frame relayed).
    /// </summary>
    private static async Task<bool> RelayClientToOriginAsync(
        WebSocket client,
        WebSocket origin,
        Action<WebSocketMessageRecord>? onMessage,
        Func<WebSocketMessage, IWebSocketConnection, CancellationToken, Task<bool>>? interceptor,
        InterceptorClientConnection? clientConnection,
        CancellationToken ct)
    {
        var buffer = new byte[ReceiveChunkSize];

        while (client.State is WebSocketState.Open or WebSocketState.CloseSent)
        {
            var (message, result) = await ReceiveFullMessageAsync(client, buffer, ct).ConfigureAwait(false);
            if (message is null || result is null)
            {
                return false;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                await ForwardCloseAsync(origin, result, ct).ConfigureAwait(false);
                onMessage?.Invoke(new WebSocketMessageRecord(
                    WebSocketMessageDirection.Send, WebSocketMessageType.Close, ReadOnlyMemory<byte>.Empty, DateTimeOffset.UtcNow));
                return true;
            }

            var data = message.Value;
            onMessage?.Invoke(new WebSocketMessageRecord(
                WebSocketMessageDirection.Send, result.MessageType, data, DateTimeOffset.UtcNow));

            // Offer to interceptor before forwarding.
            if (interceptor is not null && clientConnection is not null)
            {
                var wsMessage = new WebSocketMessage(result.MessageType, data);
                var handled = await interceptor(wsMessage, clientConnection, ct).ConfigureAwait(false);
                if (handled)
                {
                    continue; // don't forward to origin
                }
            }
            await origin.SendAsync(data, result.MessageType, endOfMessage: true, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// Relays origin→client messages. When a <paramref name="clientSendLock"/> is
    /// provided (because an interceptor is active), sends are serialized to avoid
    /// overlapping with interceptor-initiated sends.
    /// Returns <c>true</c> when the origin closed cleanly (Close frame relayed).
    /// </summary>
    private static async Task<bool> RelayOriginToClientAsync(
        WebSocket origin,
        WebSocket client,
        Action<WebSocketMessageRecord>? onMessage,
        SemaphoreSlim? clientSendLock,
        CancellationToken ct)
    {
        var buffer = new byte[ReceiveChunkSize];

        while (origin.State is WebSocketState.Open or WebSocketState.CloseSent)
        {
            var (message, result) = await ReceiveFullMessageAsync(origin, buffer, ct).ConfigureAwait(false);
            if (message is null || result is null)
            {
                return false;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (clientSendLock is not null)
                {
                    await clientSendLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await ForwardCloseAsync(client, result, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        clientSendLock.Release();
                    }
                }
                else
                {
                    await ForwardCloseAsync(client, result, ct).ConfigureAwait(false);
                }

                onMessage?.Invoke(new WebSocketMessageRecord(
                    WebSocketMessageDirection.Receive, WebSocketMessageType.Close, ReadOnlyMemory<byte>.Empty, DateTimeOffset.UtcNow));
                return true;
            }

            var data = message.Value;

            if (clientSendLock is not null)
            {
                await clientSendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await client.SendAsync(data, result.MessageType, endOfMessage: true, ct).ConfigureAwait(false);
                }
                finally
                {
                    clientSendLock.Release();
                }
            }
            else
            {
                await client.SendAsync(data, result.MessageType, endOfMessage: true, ct).ConfigureAwait(false);
            }

            onMessage?.Invoke(new WebSocketMessageRecord(
                WebSocketMessageDirection.Receive, result.MessageType, data, DateTimeOffset.UtcNow));
        }

        return false;
    }

    /// <summary>
    /// Forwards a peer's Close frame to <paramref name="target"/>. If the target is
    /// already gone (disposed or aborted), there is nobody left to notify, so the
    /// failure is treated as normal teardown.
    /// </summary>
    private static async Task ForwardCloseAsync(WebSocket target, WebSocketReceiveResult close, CancellationToken ct)
    {
        if (target.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        try
        {
            await target.CloseOutputAsync(
                close.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                close.CloseStatusDescription, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Receives a complete WebSocket message (reassembling fragments). Returns
    /// <c>(null, null)</c> on abrupt connection end and a close-typed result on
    /// clean close.
    /// </summary>
    private static async Task<(ReadOnlyMemory<byte>? Data, WebSocketReceiveResult? Result)> ReceiveFullMessageAsync(
        WebSocket ws, byte[] buffer, CancellationToken ct)
    {
        var assembled = new List<byte>(ReceiveChunkSize);
        WebSocketReceiveResult result;
        do
        {
            try
            {
                result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                return (null, null);
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                return (ReadOnlyMemory<byte>.Empty, result);
            }

            assembled.AddRange(buffer.AsSpan(0, result.Count));
        }
        while (!result.EndOfMessage);

        return (assembled.ToArray(), result);
    }
}

/// <summary>
/// A send-serialized <see cref="IWebSocketConnection"/> wrapper for the client-side
/// WebSocket, used by per-message interceptors. Sends are guarded by a
/// <see cref="SemaphoreSlim"/> to avoid overlapping with the origin→client relay task.
/// Interceptor-sent responses are also captured via <paramref name="onMessage"/> for
/// HAR / reporting.
/// </summary>
internal sealed class InterceptorClientConnection(
    WebSocket clientWs,
    SemaphoreSlim sendLock,
    Action<WebSocketMessageRecord>? onMessage) : IWebSocketConnection
{
    public async Task SendTextAsync(string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var data = Encoding.UTF8.GetBytes(message);
        await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await clientWs.SendAsync(data, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sendLock.Release();
        }
        // Interceptor sends to the client appear as "receive" from the client's perspective.
        onMessage?.Invoke(new WebSocketMessageRecord(
            WebSocketMessageDirection.Receive, WebSocketMessageType.Text, data, DateTimeOffset.UtcNow));
    }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await clientWs.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            sendLock.Release();
        }
        onMessage?.Invoke(new WebSocketMessageRecord(
            WebSocketMessageDirection.Receive, WebSocketMessageType.Binary, message, DateTimeOffset.UtcNow));
    }

    public Task<WebSocketMessage?> ReceiveAsync(CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Receiving is handled by the relay loop; interceptors should not call ReceiveAsync.");

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (clientWs.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await clientWs.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure, statusDescription: null, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (WebSocketException) { }
        catch (OperationCanceledException) { }
        finally
        {
            sendLock.Release();
        }
        // An interceptor-initiated close is proxy→client, i.e. a "receive" from the
        // client's perspective — matching how the relay records origin→client closes.
        onMessage?.Invoke(new WebSocketMessageRecord(
            WebSocketMessageDirection.Receive, WebSocketMessageType.Close, ReadOnlyMemory<byte>.Empty, DateTimeOffset.UtcNow));
    }
}

/// <summary>
/// Decorates an <see cref="IWebSocketConnection"/> so that messages sent to the client
/// (by an interceptor or onConnected callback) are captured as <c>Receive</c> records
/// for HAR / reporting. Used by the interceptor-only fallback where there is no origin
/// relay to observe the scripted responses. Receives are delegated unchanged.
/// </summary>
internal sealed class CapturingWebSocketConnection(
    IWebSocketConnection inner,
    Action<WebSocketMessageRecord> onMessage) : IWebSocketConnection
{
    public async Task SendTextAsync(string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        await inner.SendTextAsync(message, cancellationToken).ConfigureAwait(false);
        onMessage(new WebSocketMessageRecord(
            WebSocketMessageDirection.Receive, WebSocketMessageType.Text,
            Encoding.UTF8.GetBytes(message), DateTimeOffset.UtcNow));
    }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        await inner.SendBinaryAsync(message, cancellationToken).ConfigureAwait(false);
        onMessage(new WebSocketMessageRecord(
            WebSocketMessageDirection.Receive, WebSocketMessageType.Binary, message, DateTimeOffset.UtcNow));
    }

    public Task<WebSocketMessage?> ReceiveAsync(CancellationToken cancellationToken) =>
        inner.ReceiveAsync(cancellationToken);

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        await inner.CloseAsync(cancellationToken).ConfigureAwait(false);
        // A plugin/interceptor-initiated close is proxy→client, i.e. a "receive".
        onMessage(new WebSocketMessageRecord(
            WebSocketMessageDirection.Receive, WebSocketMessageType.Close, ReadOnlyMemory<byte>.Empty, DateTimeOffset.UtcNow));
    }
}

/// <summary>
/// A read-only stream wrapper that prepends a byte prefix to an inner stream.
/// Used to replay leftover bytes read past the HTTP response head before the
/// inner stream is wrapped as a WebSocket.
/// </summary>
internal sealed class PrefixedStream(byte[] prefix, Stream inner) : Stream
{
    private int _prefixOffset;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_prefixOffset < prefix.Length)
        {
            var available = Math.Min(count, prefix.Length - _prefixOffset);
            Array.Copy(prefix, _prefixOffset, buffer, offset, available);
            _prefixOffset += available;
            return available;
        }
        return inner.Read(buffer, offset, count);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_prefixOffset < prefix.Length)
        {
            var available = Math.Min(buffer.Length, prefix.Length - _prefixOffset);
            prefix.AsMemory(_prefixOffset, available).CopyTo(buffer);
            _prefixOffset += available;
            return available;
        }
        return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => await ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => inner.WriteAsync(buffer, offset, count, cancellationToken);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => inner.WriteAsync(buffer, cancellationToken);

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        // Don't dispose inner — it's owned by the caller (TcpClient/SslStream).
        base.Dispose(disposing);
    }
}
