// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using DevProxy.Plugins.Models;
using DevProxy.Plugins.Utils;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DevProxy.Plugins.Behavior;

public sealed class RetryAfterPlugin(
    ILogger<RetryAfterPlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    IRunRecorder? runRecorder = null) : BasePlugin(logger, urlsToWatch)
{
    public static readonly string ThrottledRequestsKey = "ThrottledRequests";

    // Throttlers whose Retry-After period this plugin expects the client to honor
    private readonly ConcurrentDictionary<ThrottlerInfo, byte> _expectedThrottlers = new();

    public override string Name => nameof(RetryAfterPlugin);

    public override Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(BeforeRequestAsync));

        ArgumentNullException.ThrowIfNull(e);

        if (!e.HasRequestUrlMatch(UrlsToWatch))
        {
            Logger.LogRequest("URL not matched", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }
        if (string.Equals(e.ProxySession.Request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            Logger.LogRequest("Skipping OPTIONS request", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }
        if (e.ResponseState.HasBeenSet)
        {
            // A plugin earlier in the pipeline already answered the request,
            // but the client still didn't wait for the Retry-After period
            RecordEarlyRetry(e);
            Logger.LogRequest("Response already set", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }

        ThrottleIfNecessary(e);

        Logger.LogTrace("Left {Name}", nameof(BeforeRequestAsync));
        return Task.CompletedTask;
    }

    public override Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);

        PruneExpiredThrottlers();

        if (runRecorder is null ||
            !e.HasRequestUrlMatch(UrlsToWatch) ||
            string.Equals(e.ProxySession.Request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase) ||
            !e.GlobalData.TryGetValue(ThrottledRequestsKey, out var value) ||
            value is not List<ThrottlerInfo> throttledRequests)
        {
            return Task.CompletedTask;
        }

        // Expect the client to honor Retry-After only for throttling that
        // applies to requests this plugin watches. Otherwise, the client's
        // retries bypass this plugin and it can't verify them.
        foreach (var throttler in throttledRequests.ToArray())
        {
            if (throttler.ResetTime > DateTime.Now &&
                throttler.ShouldThrottle(e.ProxySession.Request, throttler.ThrottlingKey).ThrottleForSeconds > 0)
            {
                runRecorder.ExpectCheck(Name, throttler, () => throttler.ResetTime);
                _ = _expectedThrottlers.TryAdd(throttler, 0);
            }
        }

        return Task.CompletedTask;
    }

    private void PruneExpiredThrottlers()
    {
        var now = DateTime.Now;
        foreach (var throttler in _expectedThrottlers.Keys)
        {
            if (throttler.ResetTime < now)
            {
                _ = _expectedThrottlers.TryRemove(throttler, out _);
            }
        }
    }

    private void RecordEarlyRetry(ProxyRequestArgs e)
    {
        var request = e.ProxySession.Request;
        // Only throttlers from earlier responses, because a plugin that
        // throttled this request already added its throttler
        PruneExpiredThrottlers();
        foreach (var throttler in _expectedThrottlers.Keys)
        {
            if (throttler.ShouldThrottle(request, throttler.ThrottlingKey).ThrottleForSeconds > 0)
            {
                Logger.LogRequest(
                    $"Calling {request.Url} before waiting for the Retry-After period. Throttling on {throttler.ThrottlingKey}.",
                    MessageType.Violation,
                    new LoggingContext(e.ProxySession));
                runRecorder?.RecordViolation(Name, throttler);
                _ = _expectedThrottlers.TryRemove(throttler, out _);
                return;
            }
        }
    }

    private void ThrottleIfNecessary(ProxyRequestArgs e)
    {
        var request = e.ProxySession.Request;
        if (!e.GlobalData.TryGetValue(ThrottledRequestsKey, out var value))
        {
            Logger.LogRequest("Request not throttled", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return;
        }

        if (value is not List<ThrottlerInfo> throttledRequests)
        {
            Logger.LogRequest("Request not throttled", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return;
        }

        var expiredThrottlers = throttledRequests.Where(t => t.ResetTime < DateTime.Now).ToArray();
        foreach (var throttler in expiredThrottlers)
        {
            _ = throttledRequests.Remove(throttler);
        }

        if (throttledRequests.Count == 0)
        {
            Logger.LogRequest("Request not throttled", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return;
        }

        foreach (var throttler in throttledRequests)
        {
            var throttleInfo = throttler.ShouldThrottle(request, throttler.ThrottlingKey);
            if (throttleInfo.ThrottleForSeconds > 0)
            {
                var message = $"Calling {request.Url} before waiting for the Retry-After period. Request will be throttled. Throttling on {throttler.ThrottlingKey}.";
                Logger.LogRequest(message, MessageType.Violation, new LoggingContext(e.ProxySession));
                runRecorder?.RecordViolation(Name, throttler);

                throttler.ResetTime = DateTime.Now.AddSeconds(throttleInfo.ThrottleForSeconds);
                UpdateProxyResponse(e, throttleInfo, string.Join(' ', message));
                return;
            }
        }

        Logger.LogRequest("Request not throttled", MessageType.Skipped, new LoggingContext(e.ProxySession));
    }

    private static void UpdateProxyResponse(ProxyRequestArgs e, ThrottlingInfo throttlingInfo, string message)
    {
        var headers = new List<MockResponseHeader>();
        var body = string.Empty;
        var request = e.ProxySession.Request;

        // override the response body and headers for the error response
        if (ProxyUtils.IsGraphRequest(request))
        {
            var requestId = Guid.NewGuid().ToString();
            var now = DateTime.Now;
            var requestDateHeader = now.ToString("r", CultureInfo.InvariantCulture);
            var requestDateInnerError = now.ToString("s", CultureInfo.InvariantCulture);
            headers.AddRange(ProxyUtils.BuildGraphResponseHeaders(request, requestId, requestDateHeader));

            body = JsonSerializer.Serialize(new GraphErrorResponseBody(
                new()
                {
                    Code = new Regex("([A-Z])").Replace(HttpStatusCode.TooManyRequests.ToString(), m => { return $" {m.Groups[1]}"; }).Trim(),
                    Message = BuildApiErrorMessage(request, message),
                    InnerError = new()
                    {
                        RequestId = requestId,
                        Date = requestDateInnerError
                    }
                }),
                ProxyUtils.JsonSerializerOptions
            );
        }
        else
        {
            // ProxyUtils.BuildGraphResponseHeaders already includes CORS headers
            if (request.Headers.Any(h => h.Name.Equals("Origin", StringComparison.OrdinalIgnoreCase)))
            {
                headers.Add(new("Access-Control-Allow-Origin", "*"));
                headers.Add(new("Access-Control-Expose-Headers", throttlingInfo.RetryAfterHeaderName));
            }
        }

        headers.Add(new(throttlingInfo.RetryAfterHeaderName, throttlingInfo.ThrottleForSeconds.ToString(CultureInfo.InvariantCulture)));

        e.ProxySession.Respond(body ?? string.Empty, HttpStatusCode.TooManyRequests, headers.Select(h => new HttpHeader(h.Name, h.Value)));
        e.ResponseState.HasBeenSet = true;
    }

    private static string BuildApiErrorMessage(IHttpRequest r, string message) => $"{message} {(ProxyUtils.IsGraphRequest(r) ? ProxyUtils.IsSdkRequest(r) ? "" : string.Join(' ', MessageUtils.BuildUseSdkForErrorsMessage()) : "")}";
}
