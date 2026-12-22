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
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DevProxy.Plugins.Behavior;

public sealed class RetryAfterPlugin(
    ILogger<RetryAfterPlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    IRunRecorder? runRecorder = null) : BasePlugin(logger, urlsToWatch)
{
    public static readonly string ThrottledRequestsKey = RetryAfterReloadState.ThrottledRequestsKey;
    // URL of the request when this plugin saw it, before later plugins could rewrite it
    private readonly string _requestUrlKey = SessionDataKey.ForInstance(nameof(RetryAfterPlugin), "RequestUrl");
    // Throttlers that existed when this plugin saw the request
    private readonly string _knownThrottlersKey = SessionDataKey.ForInstance(nameof(RetryAfterPlugin), "KnownThrottlers");
    // Throttler whose window this plugin extended when it throttled the request
    private readonly string _extendedThrottlerKey = SessionDataKey.ForInstance(nameof(RetryAfterPlugin), "ExtendedThrottler");
    // How long to keep a Retry-After period after it ended, so that requests
    // that arrived during it, but that a plugin delayed, are still checked
    private static readonly TimeSpan _expiredRetryAfterRetention = TimeSpan.FromMinutes(5);

    private readonly RetryAfterReloadState _localState = new();
    private RetryAfterReloadState State => PluginReloadIdentity.Instances.TryGetValue(this, out var identity)
        ? identity.GetRetryAfterState()
        : _localState;

    public override string Name => nameof(RetryAfterPlugin);

    internal static void RegisterThrottler(Dictionary<string, object> globalData, IPlugin plugin, ThrottlerInfo throttler)
    {
        if (!globalData.TryGetValue(ThrottledRequestsKey, out var value))
        {
            value = new List<ThrottlerInfo>();
            globalData.Add(ThrottledRequestsKey, value);
        }

        if (value is List<ThrottlerInfo> throttlers)
        {
            _ = PluginReloadIdentity.Instances.TryGetValue(plugin, out var owner);
            throttler.Owner = owner;
            throttlers.Add(throttler);
        }
    }

    internal static ThrottlerInfo CreateRateLimitThrottler(
        string key, DateTime resetTime, string headerName,
        Func<IHttpRequest, string, ThrottlingInfo> liveCallback,
        Func<IHttpRequest, string, bool> matches)
    {
        var throttler = new ThrottlerInfo(key, liveCallback, resetTime) { MatchesRequest = matches };
        // After reload use the captured deadline, even when early retries update ResetTime.
        throttler.ReloadCallback = (request, throttleKey) => new(
            matches(request, throttleKey) ? (int)(resetTime - DateTime.Now).TotalSeconds : 0,
            headerName);
        return throttler;
    }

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
        e.SessionData[_requestUrlKey] = e.ProxySession.Request.Url;
        // Includes removed throttlers, so that this request's response
        // doesn't register them again
        e.SessionData[_knownThrottlersKey] = new HashSet<ThrottlerInfo>(
            GetThrottlers(e.GlobalData).Concat(GetRemovedThrottlers()), ReferenceEqualityComparer.Instance);

        // Whether the client sent the request during a Retry-After period it
        // was told about. Decided by when the request arrived, because a
        // plugin earlier in the pipeline might have delayed it.
        var violatedPeriod = FindViolatedPeriod(e);
        if (e.ResponseState.HasBeenSet)
        {
            // A plugin earlier in the pipeline already answered the request
            if (violatedPeriod is not null)
            {
                RecordEarlyRetry(e, violatedPeriod, "");
            }
            Logger.LogRequest("Response already set", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }

        if (!ThrottleIfNecessary(e, violatedPeriod) && violatedPeriod is not null)
        {
            // The Retry-After period ended while the request was delayed
            RecordEarlyRetry(e, violatedPeriod, "");
        }

        Logger.LogTrace("Left {Name}", nameof(BeforeRequestAsync));
        return Task.CompletedTask;
    }

    public override Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);

        PruneExpiredPeriods();

        // Only requests this plugin checked before they were sent
        if (!e.SessionData.TryGetValue(_requestUrlKey, out var requestUrl) ||
            requestUrl is not string originalUrl ||
            !e.SessionData.TryGetValue(_knownThrottlersKey, out var known) ||
            known is not HashSet<ThrottlerInfo> knownThrottlers)
        {
            return Task.CompletedTask;
        }

        // The response tells the client about the throttling that plugins
        // applied to this request. The Retry-After period starts now, when
        // the client received it, not when the plugin throttled the request,
        // and lasts as long as the response says.
        var deliveredAt = DateTime.UtcNow;
        var responseHeaders = e.ProxySession.Response?.Headers;
        if (responseHeaders is null)
        {
            return Task.CompletedTask;
        }
        var extendedThrottler = e.SessionData.TryGetValue(_extendedThrottlerKey, out var extended)
            ? extended as ThrottlerInfo
            : null;
        // Expect the client to honor Retry-After only for throttling that
        // applies to requests as this plugin sees them. Otherwise, the
        // client's retries bypass this plugin, for example because a later
        // plugin rewrote the URL, and it can't verify them.
        var request = string.Equals(originalUrl, e.ProxySession.Request.Url, StringComparison.Ordinal)
            ? e.ProxySession.Request
            : new RequestWithUrl(e.ProxySession.Request, originalUrl);
        foreach (var throttler in GetThrottlers(e.GlobalData).Concat(GetRemovedThrottlers()).Distinct(ReferenceEqualityComparer.Instance).Cast<ThrottlerInfo>())
        {
            // Only throttling that this response announces. Other throttlers
            // might have been created meanwhile by concurrent requests.
            if ((knownThrottlers.Contains(throttler) && throttler != extendedThrottler) ||
                !Matches(throttler, request))
            {
                continue;
            }
            var headerName = throttler.ShouldThrottle(request, throttler.ThrottlingKey).RetryAfterHeaderName;
            var deadline = GetRetryAfterDeadline(responseHeaders.GetFirst(headerName)?.Value, deliveredAt);
            if (deadline is null || deadline <= deliveredAt)
            {
                continue;
            }

            var period = AddRetryAfterPeriod(throttler, deliveredAt, deadline.Value);
            runRecorder?.ExpectCheck(Name, period, period.DeliveredAt, () => period.Deadline);
        }

        return Task.CompletedTask;
    }

    private static ThrottlerInfo[] GetThrottlers(Dictionary<string, object> globalData) =>
        globalData.TryGetValue(ThrottledRequestsKey, out var value) && value is List<ThrottlerInfo> throttledRequests
            ? [.. throttledRequests]
            : [];

    // Whether the request matches the throttler's key, also after its
    // throttling window reset
    private static bool Matches(ThrottlerInfo throttler, IHttpRequest request) =>
        throttler.MatchesRequest?.Invoke(request, throttler.ThrottlingKey) ??
        throttler.ShouldThrottle(request, throttler.ThrottlingKey).ThrottleForSeconds > 0;

    // Retry-After is either a number of seconds or an HTTP date (RFC 9110 §10.2.3)
    private static DateTime? GetRetryAfterDeadline(string? retryAfter, DateTime deliveredAt)
    {
        if (string.IsNullOrWhiteSpace(retryAfter))
        {
            return null;
        }
        retryAfter = retryAfter.Trim();
        if (int.TryParse(retryAfter, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return deliveredAt.AddSeconds(seconds);
        }
        return DateTimeOffset.TryParseExact(retryAfter, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.UtcDateTime
            : null;
    }

    private RetryAfterPeriod AddRetryAfterPeriod(ThrottlerInfo throttler, DateTime deliveredAt, DateTime deadline)
    {
        var state = State;
        lock (state.Sync)
        {
            // A period that this plugin extended started when the client
            // received the first throttling response. A period that ended
            // before this response was delivered stays separate, so that
            // requests sent between the periods don't count as early retries.
            // A period the client violated stays separate too, so that the
            // run verdict checks the new Retry-After on its own.
            var period = state.Periods.Find(p => p.Throttler == throttler && !p.Violated && p.Deadline > deliveredAt);
            if (period is null)
            {
                period = new(throttler, deliveredAt, deadline);
                state.Periods.Add(period);
            }
            else
            {
                period.ExtendDeadline(deadline);
            }
            return period;
        }
    }

    private void PruneExpiredPeriods()
    {
        var retainAfter = DateTime.UtcNow - _expiredRetryAfterRetention;
        var state = State;
        lock (state.Sync)
        {
            _ = state.Periods.RemoveAll(p => p.Deadline < retainAfter);
            _ = state.RemovedThrottlers.RemoveAll(t => t.RemovedAt < retainAfter);
        }
    }

    private ThrottlerInfo[] GetRemovedThrottlers()
    {
        var state = State;
        lock (state.Sync)
        {
            return [.. state.RemovedThrottlers.Select(t => t.Throttler)];
        }
    }

    private RetryAfterPeriod? FindViolatedPeriod(ProxyRequestArgs e)
    {
        PruneExpiredPeriods();
        var receivedAt = e.RequestReceivedAt;
        var request = e.ProxySession.Request;
        RetryAfterPeriod[] periods;
        var state = State;
        lock (state.Sync)
        {
            periods = [.. state.Periods];
        }
        // Requests that arrived before the client received the throttling
        // response were already in flight, so they don't count. Prefer a
        // period the client hasn't violated yet, so that the violation also
        // cancels that period's pending check.
        return periods
            .Where(p => p.DeliveredAt <= receivedAt && receivedAt < p.Deadline && Matches(p.Throttler, request))
            .OrderBy(p => p.Violated)
            .FirstOrDefault();
    }

    private void RecordEarlyRetry(ProxyRequestArgs e, RetryAfterPeriod period, string action)
    {
        Logger.LogRequest(
            $"Calling {e.ProxySession.Request.Url} before waiting for the Retry-After period.{action} Throttling on {period.Throttler.ThrottlingKey}.",
            MessageType.Violation,
            new LoggingContext(e.ProxySession));
        runRecorder?.RecordViolation(Name, "retried before the Retry-After period", e.ProxySession.Request.OriginalUrl, period);
        // Keep the period, so that other retries sent during it count as
        // violations too
        period.Violated = true;
    }

    private bool ThrottleIfNecessary(ProxyRequestArgs e, RetryAfterPeriod? violatedPeriod)
    {
        var request = e.ProxySession.Request;
        if (!e.GlobalData.TryGetValue(ThrottledRequestsKey, out var value))
        {
            Logger.LogRequest("Request not throttled", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return false;
        }

        if (value is not List<ThrottlerInfo> throttledRequests)
        {
            Logger.LogRequest("Request not throttled", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return false;
        }

        var now = DateTime.Now;
        var expiredThrottlers = throttledRequests.Where(t => t.ResetTime < now).ToArray();
        foreach (var throttler in expiredThrottlers)
        {
            _ = throttledRequests.Remove(throttler);
        }
        if (expiredThrottlers.Length > 0)
        {
            var state = State;
            lock (state.Sync)
            {
                state.RemovedThrottlers.AddRange(expiredThrottlers.Select(t => (t, DateTime.UtcNow)));
            }
        }

        if (throttledRequests.Count == 0)
        {
            Logger.LogRequest("Request not throttled", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return false;
        }

        foreach (var throttler in throttledRequests)
        {
            var throttleInfo = throttler.ShouldThrottle(request, throttler.ThrottlingKey);
            if (throttleInfo.ThrottleForSeconds > 0)
            {
                string message;
                if (violatedPeriod is not null)
                {
                    RecordEarlyRetry(e, violatedPeriod, " Request will be throttled.");
                    message = $"Calling {request.Url} before waiting for the Retry-After period. Request will be throttled. Throttling on {violatedPeriod.Throttler.ThrottlingKey}.";
                }
                else
                {
                    // The request was sent before the client received the
                    // throttling response, so it's throttled, but it isn't
                    // a violation
                    message = $"Request to {request.Url} was sent before the client received the Retry-After period. Request will be throttled. Throttling on {throttler.ThrottlingKey}.";
                    Logger.LogRequest(message, MessageType.Chaos, new LoggingContext(e.ProxySession));
                    runRecorder?.RecordFault(Name, "throttled request sent before Retry-After was delivered", request.OriginalUrl);
                }

                throttler.ResetTime = DateTime.Now.AddSeconds(throttleInfo.ThrottleForSeconds);
                e.SessionData[_extendedThrottlerKey] = throttler;
                UpdateProxyResponse(e, throttleInfo, message);
                return true;
            }
        }

        Logger.LogRequest("Request not throttled", MessageType.Skipped, new LoggingContext(e.ProxySession));
        return false;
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

    // Request as it was before a later plugin rewrote its URL
    private sealed class RequestWithUrl(IHttpRequest request, string url) : IHttpRequest
    {
        public Uri RequestUri { get; private set; } = new(url);
        public string Url
        {
            get => RequestUri.AbsoluteUri;
            set => RequestUri = new(value);
        }
        public string Method => request.Method;
        public Version HttpVersion => request.HttpVersion;
        public bool IsWebSocketRequest => request.IsWebSocketRequest;
        public IHeaderCollection Headers => request.Headers;
        public string? ContentType => request.ContentType;
        public bool HasBody => request.HasBody;
        public bool IsBodyCaptured => request.IsBodyCaptured;
        public ReadOnlyMemory<byte> Body => request.Body;
        public string BodyString => request.BodyString;
        public void SetBody(ReadOnlyMemory<byte> body, string? contentType = null) => throw new NotSupportedException();
        public void SetBodyString(string body, string? contentType = null) => throw new NotSupportedException();
    }

    private static string BuildApiErrorMessage(IHttpRequest r, string message) => $"{message} {(ProxyUtils.IsGraphRequest(r) ? ProxyUtils.IsSdkRequest(r) ? "" : string.Join(' ', MessageUtils.BuildUseSdkForErrorsMessage()) : "")}";
}
