// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Globalization;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Proxy.Kestrel.Http;
using Microsoft.Extensions.Logging;

namespace DevProxy.Proxy.Kestrel.Internal;

/// <summary>Outcome of the request phase, telling the engine how to proceed.</summary>
internal enum RequestPhase
{
    /// <summary>URL/headers not watched: forward upstream untouched, no response-phase plugins.</summary>
    NotWatched,

    /// <summary>Watched and no plugin produced a response: forward upstream, then run response plugins.</summary>
    Watched,

    /// <summary>A plugin produced a mock response: skip upstream, write the response directly.</summary>
    Mocked,
}

/// <summary>
/// Runs the Dev Proxy plugin lifecycle (<c>BeforeRequest</c> → <c>BeforeResponse</c>
/// → <c>AfterResponse</c>) against the canonical model for the Kestrel engine.
/// This mirrors the request/response handling that the Titanium-bound
/// <c>ProxyEngine</c> performs today; at cut-over it becomes the single pipeline.
///
/// <para>
/// Per-exchange plugin state is keyed on <see cref="Abstractions.Proxy.Http.IProxySession.SessionId"/>
/// (stable across request and response phases of the same exchange) — never on
/// object identity — so reusing a connection cannot leak state between exchanges.
/// </para>
/// </summary>
internal sealed class PluginPipeline
{
    private readonly IEnumerable<IHttpPlugin> _plugins;
    private readonly ISet<UrlToWatch> _urlsToWatch;
    private readonly IProxyConfiguration _config;
    private readonly ILogger _logger;
    private readonly Dictionary<string, object> _globalData;
    private readonly HostWatchList _hosts;
    private readonly IRunRecorder? _runRecorder;
    private readonly ConcurrentDictionary<string, Dictionary<string, object>> _sessionData = new(StringComparer.Ordinal);

    public PluginPipeline(
        IEnumerable<IHttpPlugin> plugins,
        ISet<UrlToWatch> urlsToWatch,
        IProxyConfiguration config,
        Dictionary<string, object> globalData,
        ILogger logger,
        IRunRecorder? runRecorder = null)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        ArgumentNullException.ThrowIfNull(urlsToWatch);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(globalData);
        ArgumentNullException.ThrowIfNull(logger);

        _plugins = plugins;
        _urlsToWatch = urlsToWatch;
        _config = config;
        _globalData = globalData;
        _logger = logger;
        _runRecorder = runRecorder;
        _hosts = HostWatchList.FromUrls(urlsToWatch);
    }

    /// <summary>
    /// True when a CONNECT to this host should be intercepted (TLS terminated). A
    /// non-watched host is blind-tunnelled byte-for-byte.
    /// </summary>
    public bool IsProxiedHost(string host) => _hosts.IsWatched(host);

    /// <summary>
    /// Keeps expectations pending until plugins checked the request that
    /// arrived at <paramref name="requestReceivedAt"/>. Call it before
    /// buffering the request body, so that a request that arrived before a
    /// deadline can still violate the expectation while its body uploads.
    /// </summary>
    public IDisposable? BeginRequestChecks(Uri requestUri, DateTime requestReceivedAt) =>
        IsProxiedHost(requestUri.Host) ? _runRecorder?.BeginRequestChecks(requestReceivedAt) : null;

    /// <summary>
    /// Groups the faults and violations derived from plugins' request logs by
    /// request. Call it before running the request phase and dispose it after
    /// the response phase, so that both phases count as the same request.
    /// </summary>
    public IDisposable? BeginRequest(Uri requestUri) =>
        IsProxiedHost(requestUri.Host) ? _runRecorder?.BeginRequest() : null;

    public async Task<RequestPhase> RunRequestAsync(CanonicalProxySession session, CancellationToken ct)
    {
        var request = session.Request;
        if (!IsProxiedHost(request.RequestUri.Host) || !IsIncludedByHeaders(request))
        {
            return RequestPhase.NotWatched;
        }

        var responseState = new ResponseState();
        var sessionData = _sessionData.GetOrAdd(session.SessionId, static _ => []);
        var args = new ProxyRequestArgs(session, responseState)
        {
            SessionData = sessionData,
            GlobalData = _globalData,
            RequestReceivedAt = session.RequestReceivedAt,
        };

        if (!args.HasRequestUrlMatch(_urlsToWatch))
        {
            _ = _sessionData.TryRemove(session.SessionId, out _);
            return RequestPhase.NotWatched;
        }

        _runRecorder?.RecordWatchedRequest();
        var loggingContext = new LoggingContext(session);

        // Open the requestId scope for the whole request phase so that plugin logs
        // (emitted under the plugin's own logger category) are grouped/flushed with
        // the engine's request-lifecycle lines by the console formatter — mirroring
        // the Titanium engine's BeforeRequest scope.
        using (BeginRequestScope(session))
        {
            _logger.LogRequest($"{request.Method} {request.OriginalUrl}", MessageType.InterceptedRequest, loggingContext);
            _logger.LogRequest(DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture), MessageType.Timestamp, loggingContext);

            foreach (var plugin in _plugins.Where(p => p.Enabled))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await plugin.BeforeRequestAsync(args, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "An error occurred in a plugin");
                }
            }

            if (responseState.HasBeenSet || session.HasResponse)
            {
                return RequestPhase.Mocked;
            }

            _logger.LogRequest("Passed through", MessageType.PassedThrough, loggingContext);
            AddProxyHeader(request);
        }
        return RequestPhase.Watched;
    }

    // RFC 9110 §7.6.3: a proxy MUST send a Via header in each message it forwards.
    // Appended as a new field so any existing Via value is preserved.
    private static void AddProxyHeader(Abstractions.Proxy.Http.IHttpRequest request) =>
        request.Headers.Add("Via", $"{request.HttpVersion.ToString(2)} dev-proxy/{ProxyUtils.ProductVersion}");

    public Task RunResponseAsync(CanonicalProxySession session, CancellationToken ct)
        => RunResponseCoreAsync(session, betweenPhases: null, ct);

    /// <summary>
    /// Runs the response lifecycle for a response that Dev Proxy writes to the client.
    /// <paramref name="writeResponse"/> — which writes the response to the client — runs
    /// AFTER <c>BeforeResponse</c> (so plugins can mutate status/headers before they go on
    /// the wire) and BEFORE <c>AfterResponse</c> (so read-only inspectors see a streamed
    /// body, and observe the response only after it has been delivered — matching the
    /// Titanium engine's "after the response is sent" semantics).
    /// </summary>
    public Task RunResponseAsync(
        CanonicalProxySession session, Func<CancellationToken, Task> writeResponse, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writeResponse);
        return RunResponseCoreAsync(session, writeResponse, ct);
    }

    private async Task RunResponseCoreAsync(
        CanonicalProxySession session, Func<CancellationToken, Task>? betweenPhases, CancellationToken ct)
    {
        if (!_sessionData.TryGetValue(session.SessionId, out var sessionData))
        {
            sessionData = [];
        }

        var beforeArgs = new ProxyResponseArgs(session, new ResponseState())
        {
            SessionData = sessionData,
            GlobalData = _globalData,
        };

        var loggingContext = new LoggingContext(session);
        var message = $"{session.Request.Method} {session.Request.OriginalUrl}";

        try
        {
            // Single requestId scope across the whole response phase so plugin logs
            // (BeforeResponse/AfterResponse) are grouped with the engine's lines and
            // flushed together on FinishedProcessingRequest.
            using (BeginRequestScope(session))
            {
                try
                {
                    foreach (var plugin in _plugins.Where(p => p.Enabled))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            await plugin.BeforeResponseAsync(beforeArgs, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "An error occurred in a plugin");
                        }
                    }

                    _logger.LogRequest(message, MessageType.InterceptedResponse, loggingContext);

                    if (betweenPhases is not null)
                    {
                        // Write the response to the client now.
                        await betweenPhases(ct).ConfigureAwait(false);
                    }

                    foreach (var plugin in _plugins.Where(p => p.Enabled))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            await plugin.AfterResponseAsync(beforeArgs, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "An error occurred in a plugin");
                        }
                    }
                }
                finally
                {
                    // Also on cancellation or failure, so the console formatter prints
                    // and releases the lines it buffered for this request.
                    _logger.LogRequest(message, MessageType.FinishedProcessingRequest, loggingContext);
                }
            }
        }
        finally
        {
            _ = _sessionData.TryRemove(session.SessionId, out _);
        }
    }

    // The console formatter buffers request-log lines by an integer "requestId" scope
    // and flushes the group on FinishedProcessingRequest. Mirror the Titanium engine by
    // opening that scope (method + url + stable RequestId) around every request-log emit.
    private IDisposable? BeginRequestScope(CanonicalProxySession session) =>
        _logger.BeginScope(new Dictionary<string, object>
        {
            ["method"] = session.Request.Method,
            ["url"] = session.Request.OriginalUrl,
            ["requestId"] = session.RequestId,
        });

    /// <summary>
    /// Ends an exchange that never completes the response phase (pipeline error, upstream
    /// failure, cancellation): drops its per-exchange state and, for a watched request,
    /// emits <see cref="MessageType.FinishedProcessingRequest"/> so the console formatter
    /// prints and releases the lines it buffered for it. Safe to call more than once.
    /// </summary>
    public void Forget(CanonicalProxySession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        // Session data exists only for a watched request that hasn't finished yet, so a
        // non-watched or already-finished request doesn't log a second terminator.
        if (!_sessionData.TryRemove(session.SessionId, out _))
        {
            return;
        }

        using (BeginRequestScope(session))
        {
            _logger.LogRequest(
                $"{session.Request.Method} {session.Request.OriginalUrl}",
                MessageType.FinishedProcessingRequest,
                new LoggingContext(session));
        }
    }

    private bool IsIncludedByHeaders(Abstractions.Proxy.Http.IHttpRequest request)
    {
        if (_config.FilterByHeaders is null)
        {
            return true;
        }

        foreach (var header in _config.FilterByHeaders)
        {
            if (request.Headers.Contains(header.Name))
            {
                if (string.IsNullOrEmpty(header.Value))
                {
                    return true;
                }

                if (request.Headers.GetAll(header.Name)
                    .Any(h => h.Value.Contains(header.Value, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
