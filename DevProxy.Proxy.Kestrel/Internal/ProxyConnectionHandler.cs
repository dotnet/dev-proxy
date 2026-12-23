// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Proxy.Kestrel.Http;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging;

namespace DevProxy.Proxy.Kestrel.Internal;

/// <summary>
/// Handles one raw TCP connection: parses the proxy request, decides at <c>CONNECT</c>
/// time whether to terminate TLS (watched + downgradable client → MITM) or relay the
/// encrypted bytes untouched (non-watched host, or h2-only/gRPC client → blind-tunnel),
/// runs the plugin pipeline against the canonical model for intercepted traffic, forwards
/// to the origin, and writes the response back.
///
/// <para>
/// CONNECT decision flow:
/// <code>
///   CONNECT host:port
///        │  write 200 Connection Established
///        ▼
///   peek ClientHello (non-destructive: SNI + ALPN)
///        │
///        ├─ host not watched ............→ blind-tunnel (never decrypt)
///        ├─ ALPN is h2-only (gRPC) ......→ blind-tunnel (can't downgrade)
///        ├─ process not watched ........→ blind-tunnel (--watch-pids/-process-names)
///        └─ otherwise ..................→ MITM, advertise http/1.1 so h2 clients downgrade
/// </code>
/// </para>
///
/// <para>
/// Scope: keep-alive HTTP/1.1 (multiple requests per intercepted connection) for
/// plain HTTP + HTTPS-via-CONNECT, mocking short-circuit, selective decrypt + ALPN
/// blind-tunnel, and transparent WebSocket relay (handshake replayed, frames spliced
/// opaque — see <see cref="WebSocketRelay"/>). Streamed (<c>text/event-stream</c>)
/// responses are forwarded incrementally (chunked) with a capped tee to inspectors —
/// see <see cref="WriteStreamingResponseAsync"/>. Deferred hardening (tracked):
/// WebSocket frame inspection/mocking (plan §7).
/// </para>
/// </summary>
internal sealed class ProxyConnectionHandler(
    CertificateAuthority ca,
    UpstreamForwarder forwarder,
    PluginPipeline pipeline,
    HostWatchList watchList,
    ProcessFilter processFilter,
    ILogger logger,
    UpstreamConnection? upstream,
    ProxyErrorRedactor? redactor,
    Action? onRequest = null,
    IProxyFailureRecorder? failureRecorder = null) : ConnectionHandler
{
    // Largest streamed-response body retained in memory for read-only AfterResponse
    // inspectors (e.g. OpenAI telemetry). Beyond this, inspectors simply see no body;
    // the full body is still forwarded to the client. 4 MiB.
    //
    // NOTE (memory): non-streaming watched responses are currently buffered in full by
    // UpstreamForwarder before plugins run, with no upper bound — a large watched download
    // can spike RAM. A capability-driven body-handling design (stream/spool large bodies,
    // per-plugin BodyCapabilities) was prototyped but never wired; it lives at git
    // a2afac1 (DevProxy.Abstractions/Proxy/Http/BodyModeResolver.cs + BodyHandling.cs) and
    // can be restored with `git show a2afac1:<path>`. See plan.md follow-ups.
    private const int InMemoryInspectionCapBytes = 4 * 1024 * 1024;
    private const int MaxReportedFailures = 100;

    private static int _requestCounter;

    private Exception Redact(Exception exception) => redactor?.Redact(exception) ?? exception;
    private readonly WebSocketRelay _webSocketRelay = new(logger, upstream, redactor);
    private readonly WebSocketMockResponder _webSocketMockResponder = new(logger);
    private readonly Lock _reportedFailuresLock = new();
    private readonly HashSet<(string Host, string Diagnostic)> _reportedFailures = [];

    public override async Task OnConnectedAsync(ConnectionContext connection)
    {
        var ct = connection.ConnectionClosed;
        await using var clientStream = new DuplexPipeStream(connection.Transport);
        var reader = new Http1ConnectionReader(clientStream);

        try
        {
            var head = await reader.ReadHeadAsync(ct).ConfigureAwait(false);
            if (head is null)
            {
                return;
            }

            onRequest?.Invoke();

            if (string.Equals(head.Method, "CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                await HandleConnectAsync(connection, clientStream, head, ct).ConfigureAwait(false);
            }
            else
            {
                // Plain HTTP proxy request: the target is an absolute URL. Serve this
                // and any subsequent keep-alive requests on the same connection.
                await ServeConnectionAsync(reader, clientStream, head, httpsHost: null, httpsPort: 0, ct)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ConnectionTeardown.IsExpected(ex))
        {
            // Client disconnect / cancellation — normal teardown, not an error.
        }
        catch (Exception ex)
        {
            logger.LogError(Redact(ex), "Error handling proxy connection");
        }
    }

    private async Task HandleConnectAsync(
        ConnectionContext connection, Stream clientStream, ParsedRequestHead connect, CancellationToken ct)
    {
        // Parse + validate the authority BEFORE acknowledging the tunnel, so a malformed
        // target (bad port, unbracketed IPv6, junk) is refused with a 400 rather than
        // establishing a tunnel we can't actually use.
        if (!ConnectAuthorityParser.TryParse(connect.Target, defaultPort: 443, out var authority))
        {
            await WriteErrorAsync(clientStream, HttpStatusCode.BadRequest, "Malformed CONNECT target", ct).ConfigureAwait(false);
            return;
        }

        var host = authority.Host;
        var port = authority.Port;

        // Acknowledge the tunnel so the client begins its TLS handshake.
        await WriteAsciiAsync(clientStream, "HTTP/1.1 200 Connection Established\r\n\r\n", ct).ConfigureAwait(false);

        // Non-destructively peek the ClientHello (SNI + ALPN) before deciding whether
        // to terminate TLS. The bytes stay buffered for SslStream / the blind tunnel.
        var hello = await PeekClientHelloAsync(connection.Transport.Input, ct).ConfigureAwait(false);
        var isWatched = watchList.IsWatched(host);
        var isH2Only = hello.Status == TlsClientHello.ParseStatus.Ok && hello.IsH2Only;

        if (!isWatched)
        {
            logger.LogDebug("CONNECT {Host}:{Port} → blind-tunnel (host not watched)", host, port);
            await BlindTunnelAsync(clientStream, host, port, ct).ConfigureAwait(false);
            return;
        }

        if (isH2Only)
        {
            logger.LogDebug("CONNECT {Host}:{Port} → blind-tunnel (h2-only/gRPC, never MITM)", host, port);
            await BlindTunnelAsync(clientStream, host, port, ct).ConfigureAwait(false);
            return;
        }

        // Process filter (--watch-pids / --watch-process-names): like the Titanium engine,
        // a watched host whose owning process isn't watched is blind-tunnelled, never
        // decrypted. Resolving the PID shells out, so only do it when a filter is set.
        if (!processFilter.IsEmpty && !processFilter.IsWatchedProcess(GetClientPort(connection)))
        {
            logger.LogDebug("CONNECT {Host}:{Port} → blind-tunnel (process not watched)", host, port);
            await BlindTunnelAsync(clientStream, host, port, ct).ConfigureAwait(false);
            return;
        }

        logger.LogDebug("CONNECT {Host}:{Port} → MITM (decrypt as http/1.1)", host, port);
        var certificate = ca.GetCertificateForHost(host);
        await using var tls = new SslStream(clientStream, leaveInnerStreamOpen: false);
        try
        {
            await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    // Advertise http/1.1 only so any h2-capable client that also offers
                    // http/1.1 downgrades and we intercept it as HTTP/1.1.
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, ct).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            // An unsaved root changes on every run, and the cert commands refuse or replace it,
            // so trusting it can't help until Dev Proxy can save it.
            var guidance = !ca.IsRootPersisted
                ? "Dev Proxy couldn't save its root certificate, so it changes on every run. Set DEV_PROXY_CERT_PATH to the absolute path of a .pfx file in a writable folder, restart Dev Proxy, and then trust the root certificate."
                : OperatingSystem.IsLinux()
                    ? "Run 'devproxy cert export' and manually add the Dev Proxy root certificate to the client's trust store."
                    : "Run 'devproxy cert ensure' and make sure the client trusts the Dev Proxy root certificate.";
            ReportFailure(host, $"TLS handshake with the client failed. If the client doesn't trust Dev Proxy: {guidance}", ex);
            return;
        }

        var tlsReader = new Http1ConnectionReader(tls);
        var head = await tlsReader.ReadHeadAsync(ct).ConfigureAwait(false);
        if (head is null)
        {
            return;
        }

        await ServeConnectionAsync(tlsReader, tls, head, authority.UrlHost, port, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Serves the first request and then every subsequent keep-alive request on the
    /// same (plain or decrypted) connection. Each iteration gets a fresh request id
    /// and a fresh <see cref="CanonicalProxySession"/>, so no per-request plugin state
    /// leaks between pipelined/keep-alive requests on the connection.
    /// </summary>
    /// <param name="httpsHost">Non-null for a decrypted CONNECT tunnel; null for plain HTTP.</param>
    private async Task ServeConnectionAsync(
        Http1ConnectionReader reader,
        Stream clientStream,
        ParsedRequestHead firstHead,
        string? httpsHost,
        int httpsPort,
        CancellationToken ct)
    {
        var head = firstHead;
        while (head is not null)
        {
            onRequest?.Invoke();
            var url = httpsHost is null
                ? head.Target // plain HTTP proxy request: absolute-form target
                : httpsPort == 443
                    ? $"https://{httpsHost}{head.Target}"
                    : $"https://{httpsHost}:{httpsPort.ToString(CultureInfo.InvariantCulture)}{head.Target}";

            var keepAlive = await ExchangeAsync(reader, clientStream, head, url, ct).ConfigureAwait(false);
            if (!keepAlive)
            {
                break;
            }

            head = await reader.ReadHeadAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Relays the raw (still-encrypted) byte stream between the client and the origin
    /// without decrypting, for hosts the proxy must not intercept. The peeked
    /// ClientHello bytes remain buffered on <paramref name="clientStream"/> and are
    /// forwarded as the first bytes of the tunnel.
    /// </summary>
    private async Task BlindTunnelAsync(Stream clientStream, string host, int port, CancellationToken ct)
    {
        var destination = new UriBuilder("https", host, port).Uri;
        Stream origin;
        try
        {
            origin = upstream is null
                ? await UpstreamConnection.ConnectDirectAsync(destination, ct).ConfigureAwait(false)
                : await upstream.ConnectAsync(destination, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or HttpRequestException)
        {
            logger.LogDebug(Redact(ex), "Blind-tunnel connect to {Host}:{Port} failed", host, port);
            return;
        }

        // Relay both directions (still-encrypted bytes) until either side closes.
        await using (origin.ConfigureAwait(false))
        {
            await StreamRelay.RelayBidirectionalAsync(clientStream, origin, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads, without consuming, just enough of the buffered TLS ClientHello to extract
    /// SNI + ALPN. <c>AdvanceTo(buffer.Start)</c> marks nothing consumed and nothing
    /// examined, so the very same bytes are returned to the next reader (SslStream or
    /// the blind tunnel). Using <c>examined = End</c> on the terminal branch would
    /// deadlock — the pipe would wait for bytes the client won't send until it sees a
    /// ServerHello that never comes.
    /// </summary>
    private static async Task<TlsClientHello.Result> PeekClientHelloAsync(PipeReader reader, CancellationToken ct)
    {
        while (true)
        {
            var result = await reader.ReadAsync(ct).ConfigureAwait(false);
            var buffer = result.Buffer;
            var parsed = TlsClientHello.Parse(buffer);

            if (parsed.Status != TlsClientHello.ParseStatus.NeedMore)
            {
                reader.AdvanceTo(buffer.Start);
                return parsed;
            }

            // Need more bytes: examine everything so the next read waits for additions.
            reader.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted)
            {
                return new(TlsClientHello.ParseStatus.NeedMore, null, []);
            }
        }
    }

    /// <summary>
    /// Runs one request/response exchange and returns whether the connection may be
    /// kept alive for a following request. Always consumes the request body (even on
    /// mock/error) so the reader is positioned at the next request when keep-alive
    /// continues.
    /// </summary>
    private async Task<bool> ExchangeAsync(
        Http1ConnectionReader reader, Stream clientStream, ParsedRequestHead head, string absoluteUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(absoluteUrl, UriKind.Absolute, out var requestUri)
            || (requestUri.Scheme != "http" && requestUri.Scheme != "https"))
        {
            await WriteErrorAsync(clientStream, HttpStatusCode.BadRequest, "Malformed request target", ct).ConfigureAwait(false);
            return false;
        }

        var requestReceivedAt = reader.HeadReceivedAt;
        using var request = pipeline.BeginRequest(requestUri);
        var requestChecks = pipeline.BeginRequestChecks(requestUri, requestReceivedAt);
        try
        {
            return await ExchangeCoreAsync(reader, clientStream, head, absoluteUrl, requestUri, requestReceivedAt, requestChecks, request, ct).ConfigureAwait(false);
        }
        finally
        {
            requestChecks?.Dispose();
        }
    }

    private async Task<bool> ExchangeCoreAsync(
        Http1ConnectionReader reader,
        Stream clientStream,
        ParsedRequestHead head,
        string absoluteUrl,
        Uri requestUri,
        DateTime requestReceivedAt,
        IDisposable? requestChecks,
        IDisposable? requestScope,
        CancellationToken ct)
    {
        var framing = Http1RequestReader.DetectBodyFraming(head.Headers);
        if (framing is RequestBodyFraming.Conflicting or RequestBodyFraming.Invalid)
        {
            // Content-Length and chunked Transfer-Encoding disagree on where the body
            // ends — a request-smuggling vector (RFC 9112 §6.3.3). Refuse it.
            await WriteErrorAsync(clientStream, HttpStatusCode.BadRequest,
                "Invalid request body framing", ct).ConfigureAwait(false);
            return false;
        }

        if (Http1RequestReader.HasExpectContinue(head.Headers))
        {
            // The client is waiting for a go-ahead before sending its body. We always
            // buffer and forward the body, so answer the expectation ourselves.
            await ResponseWriter.WriteContinueAsync(clientStream, ct).ConfigureAwait(false);
        }

        byte[] body;
        try
        {
            body = framing == RequestBodyFraming.Chunked
                ? await reader.ReadChunkedBodyAsync(ct).ConfigureAwait(false)
                : await reader.ReadBodyAsync(Http1RequestReader.GetContentLength(head.Headers), ct).ConfigureAwait(false);
        }
        catch (RequestBodyTooLargeException ex)
        {
            logger.LogWarning(ex, "Request body exceeds the buffering limit");
            await WriteErrorAsync(
                clientStream, HttpStatusCode.RequestEntityTooLarge, "Request body too large", ct).ConfigureAwait(false);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            // Malformed chunked framing (bad chunk size, missing CRLF, truncated). The
            // connection's byte stream is no longer framable, so close after replying.
            logger.LogWarning(ex, "Malformed request body framing");
            await WriteErrorAsync(clientStream, HttpStatusCode.BadRequest, "Malformed request body", ct).ConfigureAwait(false);
            return false;
        }

        var keepAlive = ShouldKeepAlive(head);

        var headers = new HeaderCollection();
        foreach (var (name, value) in head.Headers)
        {
            headers.Add(name, value);
        }

        try
        {
            body = DecodeRequestBody(body, headers);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Unsupported or invalid request content encoding");
            await WriteErrorAsync(clientStream, HttpStatusCode.BadRequest, "Invalid request content encoding", ct).ConfigureAwait(false);
            return false;
        }

        var version = ParseHttpVersion(head.Version);
        var request = new MutableHttpRequest(head.Method, requestUri, version, headers, body);
        var session = new CanonicalProxySession(
            Guid.NewGuid().ToString("n"),
            request,
            processId: null,
            requestId: Interlocked.Increment(ref _requestCounter))
        {
            RequestReceivedAt = requestReceivedAt
        };

        RequestPhase phase;
        try
        {
            phase = await pipeline.RunRequestAsync(session, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            pipeline.Forget(session);
            throw;
        }
        catch (Exception ex)
        {
            pipeline.Forget(session);
            logger.LogError(ex, "Error running request pipeline");
            await WriteErrorAsync(clientStream, HttpStatusCode.BadGateway, "Plugin pipeline error", ct).ConfigureAwait(false);
            return false;
        }
        // Plugins checked the request, so expectations no longer wait for it
        requestChecks?.Dispose();

        // Mocked: a plugin produced the response during the request phase. Skip the
        // upstream forward, but still run the response pipeline so reporters/loggers
        // observe the mock and the console formatter flushes its buffered request log.
        if (phase == RequestPhase.Mocked)
        {
            await pipeline.RunResponseAsync(session, innerCt =>
                ResponseWriter.WriteAsync(clientStream, session.MutableResponse!, keepAlive, head.Method, innerCt), ct).ConfigureAwait(false);
            return keepAlive;
        }

        // WebSocket upgrade: HttpClient can't carry a 101, so replay the handshake on a
        // raw socket and splice frames. The relay BLOCKS in the splice until the socket
        // closes, so the response pipeline runs inside the handshake callback (before the
        // splice) — that way a watched request is logged and reporters observe it
        // immediately, not when the WebSocket eventually closes. Either way the
        // connection is consumed (no keep-alive after an upgrade).
        //
        // If a plugin attached a WebSocket mock handler during BeforeRequest, the proxy
        // becomes the WebSocket server (no origin is dialed) — see WebSocketMockResponder.
        if (request.IsWebSocketRequest)
        {
            var handshakeObserved = false;
            SocketException? connectFailure = null;
            async Task OnHandshakeAsync(MutableHttpResponse handshakeResponse)
            {
                handshakeObserved = true;
                if (phase == RequestPhase.Watched)
                {
                    session.SetOriginResponse(handshakeResponse);
                    try
                    {
                        await pipeline.RunResponseAsync(session, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        // The relay can run for a long time, so record the
                        // request's findings once plugins handled the handshake
                        requestScope?.Dispose();
                    }
                }
            }

            try
            {
                // Only capture messages when the request is watched — nothing consumes
                // IProxySession.WebSocketMessages otherwise, and capturing every frame on
                // long-lived/high-volume sockets would grow memory unbounded.
                Action<WebSocketMessageRecord>? onMessage = phase == RequestPhase.Watched
                    ? session.RecordWebSocketMessage
                    : null;

                if (session.WebSocketHandledByPlugin)
                {
                    await _webSocketMockResponder.RespondAsync(
                        clientStream, request, session.WebSocketHandler!, OnHandshakeAsync, ct).ConfigureAwait(false);
                }
                else
                {
                    var relayed = await _webSocketRelay.RelayAsync(clientStream, request, request.RequestUri, OnHandshakeAsync,
                        onMessage,
                        session.WebSocketMessageInterceptor,
                        session.WebSocketOnConnected,
                        ct,
                        ex => connectFailure = ex).ConfigureAwait(false);

                    // Origin unreachable but a per-message interceptor is registered →
                    // fall back to mock-only mode: the proxy becomes the WebSocket server
                    // and runs the interceptor loop without an origin, exactly like
                    // HandleWebSocket but driven by the interceptor callbacks.
                    if (!relayed && session.HasWebSocketInterceptor)
                    {
                        logger.LogDebug("Origin unreachable for {Url}; falling back to interceptor-only WebSocket mode", absoluteUrl);
                        await _webSocketMockResponder.RespondAsync(
                            clientStream, request,
                            (connection, innerCt) => RunInterceptorOnlyAsync(
                                session.WebSocketMessageInterceptor!,
                                session.WebSocketOnConnected,
                                connection,
                                onMessage,
                                innerCt),
                            OnHandshakeAsync, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ConnectionTeardown.IsExpected(ex))
            {
                // Client or origin closed the WebSocket mid-handshake/relay — normal teardown.
                logger.LogDebug(Redact(ex), "WebSocket relay to {Url} ended on connection close", absoluteUrl);
            }
            catch (Exception ex)
            {
                logger.LogError(Redact(ex), "Error relaying WebSocket to {Url}", absoluteUrl);
            }

            // The relay never reached a handshake response (origin connect failed or it
            // closed early). Flush the buffered request log for a watched session so its
            // lines don't linger in the console formatter; otherwise just drop state.
            if (!handshakeObserved)
            {
                if (phase == RequestPhase.Watched)
                {
                    if (connectFailure is not null && UpstreamFailure.GetConnectivityDiagnostic(connectFailure) is { } diagnostic)
                    {
                        // WebSocketRelay already logged the socket exception at debug level.
                        ReportFailure(request.RequestUri.IdnHost, diagnostic, exception: null);
                    }
                    session.SetOriginResponse(new MutableHttpResponse(
                        HttpStatusCode.BadGateway, HttpVersion.Version11, new HeaderCollection(), ReadOnlyMemory<byte>.Empty));
                    await pipeline.RunResponseAsync(session, innerCt =>
                        ResponseWriter.WriteAsync(clientStream, session.MutableResponse!, keepAlive: false, head.Method, innerCt), ct).ConfigureAwait(false);
                }
                else
                {
                    pipeline.Forget(session);
                }
            }
            return false;
        }

        OriginResponse origin;
        try
        {
            origin = await forwarder.ForwardAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            pipeline.Forget(session);

            // An HttpClient timeout throws TaskCanceledException (an OperationCanceledException),
            // the same type a client disconnect produces — UpstreamFailure tells them apart by
            // the connection token so a stalled origin returns 504 instead of silently dropping.
            var outcome = UpstreamFailure.Classify(ex, ct.IsCancellationRequested);
            if (outcome is null)
            {
                return false;
            }

            if (phase != RequestPhase.Watched)
            {
                // Like a failed blind tunnel, an unwatched request's failure is the client's to
                // handle: it gets the gateway error, and Dev Proxy only logs it for debugging.
                logger.LogDebug(Redact(ex), "Error forwarding unwatched request to origin {Url}", absoluteUrl);
            }
            else if (UpstreamFailure.GetConnectivityDiagnostic(ex) is { } diagnostic)
            {
                ReportFailure(request.RequestUri.IdnHost, diagnostic, Redact(ex));
            }
            else
            {
                logger.LogError(Redact(ex), "Error forwarding to origin {Url}", absoluteUrl);
            }
            await WriteErrorAsync(clientStream, outcome.Value.Status, outcome.Value.Message, ct).ConfigureAwait(false);
            return false;
        }

        if (origin.Response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired &&
            request.RequestUri.Scheme == Uri.UriSchemeHttp && IsSentThroughUpstreamProxy(request.RequestUri))
        {
            // Only plain HTTP gets a 407 from the upstream proxy itself; for HTTPS, a rejected
            // CONNECT throws, so a 407 comes from the origin. The credentials belong to Dev Proxy,
            // so the client can't answer this challenge.
            await origin.DisposeAsync().ConfigureAwait(false);
            pipeline.Forget(session);
            if (phase == RequestPhase.Watched)
            {
                ReportFailure(request.RequestUri.IdnHost, UpstreamFailure.ProxyAuthenticationDiagnostic, exception: null);
            }
            else
            {
                logger.LogDebug("Proxy connection to {Host}: {Diagnostic}", request.RequestUri.IdnHost, UpstreamFailure.ProxyAuthenticationDiagnostic);
            }
            await WriteErrorAsync(clientStream, HttpStatusCode.BadGateway, "Upstream proxy authentication failed", ct).ConfigureAwait(false);
            return false;
        }

        await using (origin.ConfigureAwait(false))
        {
            // text/event-stream: forward the body to the client piece-by-piece (chunked)
            // instead of buffering it, so events arrive live and an unbounded stream never
            // hangs the engine.
            if (origin.IsStreaming)
            {
                return await WriteStreamingResponseAsync(clientStream, session, origin, phase, keepAlive, ct)
                    .ConfigureAwait(false);
            }

            if (phase == RequestPhase.Watched)
            {
                session.SetOriginResponse(origin.Response);
                await pipeline.RunResponseAsync(session, innerCt =>
                    ResponseWriter.WriteAsync(clientStream, session.MutableResponse!, keepAlive, head.Method, innerCt), ct).ConfigureAwait(false);
            }
            else
            {
                // NotWatched: pure passthrough, no response-phase plugins.
                await ResponseWriter.WriteAsync(clientStream, origin.Response, keepAlive, head.Method, ct).ConfigureAwait(false);
            }

            return keepAlive;
        }
    }

    // Mirrors how SocketsHttpHandler selects the proxy for the forwarded request.
    private bool IsSentThroughUpstreamProxy(Uri uri) =>
        redactor is not null && !redactor.IsBypassed(uri) && redactor.GetProxy(uri) is not null;

    private void ReportFailure(string host, string diagnostic, Exception? exception)
    {
        host = host.ToLowerInvariant();
        var firstOccurrence = failureRecorder?.RecordProxyFailure(host, diagnostic)
            ?? TryRememberFailure(host, diagnostic);
        if (firstOccurrence)
        {
            logger.LogError("{Diagnostic}", $"Proxy connection to {host}: {diagnostic}");
        }
        if (exception is not null)
        {
            logger.LogDebug(exception, "Proxy connection to {Host}: {Diagnostic}", host, diagnostic);
        }
    }

    private bool TryRememberFailure(string host, string diagnostic)
    {
        lock (_reportedFailuresLock)
        {
            return _reportedFailures.Count < MaxReportedFailures && _reportedFailures.Add((host, diagnostic));
        }
    }

    private static byte[] DecodeRequestBody(byte[] body, HeaderCollection headers)
    {
        var encodings = headers
            .Where(h => string.Equals(h.Name, "Content-Encoding", StringComparison.OrdinalIgnoreCase))
            .SelectMany(h => h.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
        if (encodings.Length == 0)
        {
            return body;
        }

        var decoded = body;
        for (var i = encodings.Length - 1; i >= 0; i--)
        {
            using var input = new MemoryStream(decoded, writable: false);
            using Stream decoder = encodings[i].ToLowerInvariant() switch
            {
                "gzip" => new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress),
                "deflate" => new System.IO.Compression.DeflateStream(input, System.IO.Compression.CompressionMode.Decompress),
                "br" => new System.IO.Compression.BrotliStream(input, System.IO.Compression.CompressionMode.Decompress),
                "identity" => input,
                _ => throw new InvalidOperationException($"Unsupported Content-Encoding '{encodings[i]}'."),
            };
            using var output = new BodyAccumulator();
            while (true)
            {
                var read = decoder.Read(output.GetMemory().Span);
                if (read == 0)
                {
                    break;
                }
                if (output.Length > Http1ConnectionReader.MaxBufferedBodyBytes - read)
                {
                    throw new InvalidOperationException("Decoded request body too large.");
                }
                output.Advance(read);
            }
            decoded = output.ToArray();
        }

        _ = headers.Remove("Content-Encoding");
        _ = headers.Remove("Content-Length");
        _ = headers.Remove("Transfer-Encoding");
        return decoded;
    }

    /// <summary>
    /// Forwards a streamed (<c>text/event-stream</c>) response to the client incrementally.
    /// For a watched session the response head + body are written between the
    /// <c>BeforeResponse</c> and <c>AfterResponse</c> plugin phases, and a capped copy of
    /// the body is exposed to read-only <c>AfterResponse</c> inspectors (e.g. OpenAI
    /// telemetry). <c>BeforeResponse</c> body replacement is not supported on streamed
    /// responses — the live origin body is always forwarded.
    /// </summary>
    private async Task<bool> WriteStreamingResponseAsync(
        Stream clientStream,
        CanonicalProxySession session,
        OriginResponse origin,
        RequestPhase phase,
        bool keepAlive,
        CancellationToken ct)
    {
        const int accumulateCap = InMemoryInspectionCapBytes;

        if (phase == RequestPhase.Watched)
        {
            session.SetOriginResponse(origin.Response);
            await pipeline.RunResponseAsync(session, async innerCt =>
            {
                var (accumulated, truncated) = await StreamingResponseWriter.WriteAsync(
                    clientStream, session.MutableResponse!, origin.BodyStream!, keepAlive, accumulateCap, innerCt)
                    .ConfigureAwait(false);

                // Hand the captured stream to AfterResponse inspectors. When the stream
                // exceeded the cap, the body is flagged as not captured so that inspectors
                // can tell it apart from an empty body.
                if (truncated)
                {
                    session.MutableResponse!.MarkBodyNotCaptured();
                }
                else if (!accumulated.IsEmpty)
                {
                    session.MutableResponse!.SetBody(accumulated);
                }
            }, ct).ConfigureAwait(false);
        }
        else
        {
            // NotWatched: incremental passthrough, no plugins, no need to accumulate.
            await StreamingResponseWriter.WriteAsync(
                clientStream, origin.Response, origin.BodyStream!, keepAlive, accumulateCap: 0, ct)
                .ConfigureAwait(false);
        }

        return keepAlive;
    }

    /// <summary>
    /// Decides whether the connection may serve another request after this one.
    /// Persistent by default on HTTP/1.1 (RFC 9112 §9.3), opt-in on HTTP/1.0, and
    /// forced closed by <c>Connection: close</c>. Chunked bodies and
    /// <c>Expect: 100-continue</c> are now read/handled before this runs (the body is
    /// re-framed with <c>Content-Length</c> on forward), so they no longer force a close.
    /// </summary>
    internal static bool ShouldKeepAlive(ParsedRequestHead head)
    {
        string? connection = null;
        foreach (var (name, value) in head.Headers)
        {
            if (string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase))
            {
                connection = value;
                break;
            }
        }

        var isHttp10 = head.Version.EndsWith("1.0", StringComparison.Ordinal);
        if (connection is not null)
        {
            if (connection.Contains("close", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (isHttp10 && connection.Contains("keep-alive", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return !isHttp10;
    }

    private static Version ParseHttpVersion(string token)
    {
        // token like "HTTP/1.1"
        var slash = token.IndexOf('/', StringComparison.Ordinal);
        if (slash >= 0 && Version.TryParse(token[(slash + 1)..], out var version))
        {
            return version;
        }
        return HttpVersion.Version11;
    }

    private static async Task WriteErrorAsync(Stream clientStream, HttpStatusCode status, string message, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var head = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {(int)status} {ReasonPhrase(status)}\r\n")
            .Append("Content-Type: text/plain; charset=utf-8\r\n")
            .Append(CultureInfo.InvariantCulture, $"Content-Length: {body.Length}\r\n")
            .Append("Connection: close\r\n\r\n")
            .ToString();

        try
        {
            await clientStream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
            await clientStream.WriteAsync(body, ct).ConfigureAwait(false);
            await clientStream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ConnectionTeardown.IsExpected(ex))
        {
            // Client already gone.
        }
    }

    private static string ReasonPhrase(HttpStatusCode status) => status switch
    {
        HttpStatusCode.BadRequest => "Bad Request",
        HttpStatusCode.BadGateway => "Bad Gateway",
        HttpStatusCode.GatewayTimeout => "Gateway Timeout",
        _ => status.ToString(),
    };

    // The client's source port — the remote end of the connection the proxy accepted.
    // Used to resolve the owning process for the --watch-pids/--watch-process-names filter.
    private static int GetClientPort(ConnectionContext connection) =>
        connection.RemoteEndPoint is IPEndPoint endpoint ? endpoint.Port : 0;

    private static Task WriteAsciiAsync(Stream stream, string text, CancellationToken ct) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct).AsTask();

    /// <summary>
    /// Runs a per-message interceptor loop without an origin connection. Used as a
    /// fallback when the origin is unreachable but a plugin registered an interceptor.
    /// The proxy becomes the WebSocket server (via <see cref="WebSocketMockResponder"/>)
    /// and dispatches each client message through the interceptor; unmatched messages
    /// are silently dropped since there is no origin to forward them to.
    /// When <paramref name="onMessage"/> is set, both incoming client messages and
    /// interceptor/onConnected responses are captured so HAR output is complete.
    /// </summary>
    private static async Task RunInterceptorOnlyAsync(
        Func<WebSocketMessage, IWebSocketConnection, CancellationToken, Task<bool>> interceptor,
        Func<IWebSocketConnection, CancellationToken, Task>? onConnected,
        IWebSocketConnection connection,
        Action<WebSocketMessageRecord>? onMessage,
        CancellationToken ct)
    {
        // Wrap so interceptor/onConnected sends to the client are captured as "receive".
        var scriptedConnection = onMessage is not null
            ? new CapturingWebSocketConnection(connection, onMessage)
            : connection;

        if (onConnected is not null)
        {
            await onConnected(scriptedConnection, ct).ConfigureAwait(false);
        }

        while (!ct.IsCancellationRequested)
        {
            var msg = await connection.ReceiveAsync(ct).ConfigureAwait(false);
            if (msg is null)
            {
                break;
            }

            if (msg.Type == WebSocketMessageType.Close)
            {
                // Record the client→proxy close (a "send" from the client) before ending.
                onMessage?.Invoke(new WebSocketMessageRecord(
                    WebSocketMessageDirection.Send,
                    WebSocketMessageType.Close,
                    ReadOnlyMemory<byte>.Empty,
                    DateTimeOffset.UtcNow));
                break;
            }

            // Record the incoming client message.
            onMessage?.Invoke(new WebSocketMessageRecord(
                WebSocketMessageDirection.Send,
                msg.Type,
                msg.Data,
                DateTimeOffset.UtcNow));

            // Offer to the interceptor. If not handled, drop — no origin to forward to.
            _ = await interceptor(msg, scriptedConnection, ct).ConfigureAwait(false);
        }
    }
}
