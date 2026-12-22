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
    public static readonly string ThrottledRequestsKey = "ThrottledRequests";
    private const string EarlyRetryFinding = "retried before the Retry-After period";
    // URL of the request when this plugin saw it, before later plugins could rewrite it
    private readonly string _requestUrlKey = SessionDataKey.ForInstance(nameof(RetryAfterPlugin), "RequestUrl");
    // Throttlers that existed when this plugin saw the request
    private readonly string _knownThrottlersKey = SessionDataKey.ForInstance(nameof(RetryAfterPlugin), "KnownThrottlers");
    // Throttler whose window this plugin extended when it throttled the request
    private readonly string _extendedThrottlerKey = SessionDataKey.ForInstance(nameof(RetryAfterPlugin), "ExtendedThrottler");
    // Requests in a Microsoft Graph batch request by their ID
    private readonly string _batchRequestsKey = SessionDataKey.ForInstance(nameof(RetryAfterPlugin), "BatchRequests");
    // How long to keep a Retry-After period after it ended, so that requests
    // that arrived during it, but that a plugin delayed, are still checked
    private static readonly TimeSpan _expiredRetryAfterRetention = TimeSpan.FromMinutes(5);

    // Retry-After periods that the client received
    private readonly List<RetryAfterPeriod> _retryAfterPeriods = [];
    // Throttlers this plugin removed from the global list after their reset.
    // A response delayed past the reset still announces them.
    private readonly List<(ThrottlerInfo Throttler, DateTime RemovedAt)> _removedThrottlers = [];
    private readonly Lock _retryAfterPeriodsLock = new();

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
        e.SessionData[_requestUrlKey] = e.ProxySession.Request.Url;
        // Includes removed throttlers, so that this request's response
        // doesn't register them again
        e.SessionData[_knownThrottlersKey] = new HashSet<ThrottlerInfo>(
            GetThrottlers(e.GlobalData).Concat(GetRemovedThrottlers()), ReferenceEqualityComparer.Instance);
        var batchRequests = GetGraphBatchRequests(e.ProxySession.Request);
        if (batchRequests.Count > 0)
        {
            e.SessionData[_batchRequestsKey] = batchRequests;
        }

        // Whether the client sent the request during a Retry-After period it
        // was told about. Decided by when the request arrived, because a
        // plugin earlier in the pipeline might have delayed it.
        PruneExpiredPeriods();
        var violatedPeriod = FindViolatedPeriod(e.ProxySession.Request, e.RequestReceivedAt);
        if (e.ResponseState.HasBeenSet)
        {
            // A plugin earlier in the pipeline already answered the request
            if (violatedPeriod is not null)
            {
                RecordEarlyRetry(e, violatedPeriod, "");
            }
            RecordEarlyBatchedRetries(e, batchRequests.Values, violatedPeriod);
            Logger.LogRequest("Response already set", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }

        if (!ThrottleIfNecessary(e, violatedPeriod) && violatedPeriod is not null)
        {
            // The Retry-After period ended while the request was delayed
            RecordEarlyRetry(e, violatedPeriod, "");
        }
        RecordEarlyBatchedRetries(e, batchRequests.Values, violatedPeriod);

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
        var response = e.ProxySession.Response;
        if (response is null)
        {
            return Task.CompletedTask;
        }
        var extendedThrottler = e.SessionData.TryGetValue(_extendedThrottlerKey, out var extended)
            ? extended as ThrottlerInfo
            : null;
        // Only throttling that this response announces. Other throttlers
        // might have been created meanwhile by concurrent requests.
        var announcedThrottlers = GetThrottlers(e.GlobalData)
            .Concat(GetRemovedThrottlers())
            .Distinct(ReferenceEqualityComparer.Instance)
            .Cast<ThrottlerInfo>()
            .Where(t => !knownThrottlers.Contains(t) || t == extendedThrottler)
            .ToArray();
        // Expect the client to honor Retry-After only for throttling that
        // applies to requests as this plugin sees them. Otherwise, the
        // client's retries bypass this plugin, for example because a later
        // plugin rewrote the URL, and it can't verify them.
        var request = string.Equals(originalUrl, e.ProxySession.Request.Url, StringComparison.Ordinal)
            ? e.ProxySession.Request
            : new RequestWithUrl(e.ProxySession.Request, originalUrl);
        RegisterRetryAfterPeriods(request, announcedThrottlers, headerName => response.Headers.GetFirst(headerName)?.Value, deliveredAt);

        // A Microsoft Graph batch response announces throttling of individual
        // requests in the batch in their own responses in the body
        if (e.SessionData.TryGetValue(_batchRequestsKey, out var batch) &&
            batch is Dictionary<string, IHttpRequest> batchRequests)
        {
            foreach (var batchResponse in GetGraphBatchResponses(response))
            {
                if (batchResponse.Id is null ||
                    batchResponse.Headers is null ||
                    !batchRequests.TryGetValue(batchResponse.Id, out var batchRequest))
                {
                    continue;
                }
                RegisterRetryAfterPeriods(batchRequest, announcedThrottlers, headerName => batchResponse.Headers
                    .FirstOrDefault(h => string.Equals(h.Key, headerName, StringComparison.OrdinalIgnoreCase)).Value, deliveredAt);
            }
        }

        return Task.CompletedTask;
    }

    private void RegisterRetryAfterPeriods(IHttpRequest request, IEnumerable<ThrottlerInfo> announcedThrottlers, Func<string, string?> getResponseHeader, DateTime deliveredAt)
    {
        foreach (var throttler in announcedThrottlers)
        {
            if (!Matches(throttler, request))
            {
                continue;
            }
            var headerName = throttler.ShouldThrottle(request, throttler.ThrottlingKey).RetryAfterHeaderName;
            var deadline = GetRetryAfterDeadline(getResponseHeader(headerName), deliveredAt);
            if (deadline is null || deadline <= deliveredAt)
            {
                continue;
            }

            var period = AddRetryAfterPeriod(throttler, deliveredAt, deadline.Value);
            runRecorder?.ExpectCheck(Name, period, period.DeliveredAt, () => period.Deadline);
        }
    }

    // Requests in a Microsoft Graph batch request by their ID
    private static Dictionary<string, IHttpRequest> GetGraphBatchRequests(IHttpRequest request)
    {
        var batchRequests = new Dictionary<string, IHttpRequest>(StringComparer.Ordinal);
        if (!Uri.TryCreate(request.OriginalUrl, UriKind.Absolute, out var batchUri) ||
            !ProxyUtils.IsGraphBatchUrl(batchUri) ||
            batchUri.Segments.Length < 2)
        {
            return batchRequests;
        }

        GraphBatchRequestPayload? batch;
        try
        {
            batch = JsonSerializer.Deserialize<GraphBatchRequestPayload>(request.BodyString, ProxyUtils.JsonSerializerOptions);
        }
        catch (JsonException)
        {
            return batchRequests;
        }

        foreach (var batchRequest in batch?.Requests ?? [])
        {
            if (batchRequest?.Id is null || string.IsNullOrEmpty(batchRequest.Url))
            {
                continue;
            }
            try
            {
                var url = ProxyUtils.GetAbsoluteRequestUrlFromBatch(batchUri, batchRequest.Url);
                _ = batchRequests.TryAdd(batchRequest.Id, new BatchedRequest(request, url, batchRequest.Method));
            }
            catch (UriFormatException)
            {
            }
        }
        return batchRequests;
    }

    private static IEnumerable<GraphBatchResponsePayloadResponse> GetGraphBatchResponses(IHttpResponse response)
    {
        try
        {
            return JsonSerializer.Deserialize<GraphBatchResponsePayload>(response.BodyString, ProxyUtils.JsonSerializerOptions)?.Responses?
                .Where(r => r is not null) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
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
        lock (_retryAfterPeriodsLock)
        {
            // A period that this plugin extended started when the client
            // received the first throttling response. A period that ended
            // before this response was delivered stays separate, so that
            // requests sent between the periods don't count as early retries.
            // A period the client violated stays separate too, so that the
            // run verdict checks the new Retry-After on its own.
            var period = _retryAfterPeriods.Find(p => p.Throttler == throttler && !p.Violated && p.Deadline > deliveredAt);
            if (period is null)
            {
                period = new(throttler, deliveredAt, deadline);
                _retryAfterPeriods.Add(period);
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
        lock (_retryAfterPeriodsLock)
        {
            _ = _retryAfterPeriods.RemoveAll(p => p.Deadline < retainAfter);
            _ = _removedThrottlers.RemoveAll(t => t.RemovedAt < retainAfter);
        }
    }

    private ThrottlerInfo[] GetRemovedThrottlers()
    {
        lock (_retryAfterPeriodsLock)
        {
            return [.. _removedThrottlers.Select(t => t.Throttler)];
        }
    }

    private RetryAfterPeriod? FindViolatedPeriod(IHttpRequest request, DateTime receivedAt)
    {
        RetryAfterPeriod[] periods;
        lock (_retryAfterPeriodsLock)
        {
            periods = [.. _retryAfterPeriods];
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

    private void RecordEarlyRetry(ProxyRequestArgs e, RetryAfterPeriod period, string action) =>
        RecordEarlyRetry(e, period, e.ProxySession.Request.Url, e.ProxySession.Request.OriginalUrl, action);

    private void RecordEarlyRetry(ProxyRequestArgs e, RetryAfterPeriod period, string url, string originalUrl, string action)
    {
        Logger.LogRequest(
            $"Calling {url} before waiting for the Retry-After period.{action} Throttling on {period.Throttler.ThrottlingKey}.",
            MessageType.Violation,
            new LoggingContext(e.ProxySession),
            RequestLogEvent.CreateViolation(EarlyRetryFinding));
        // Recorded explicitly, because the violation resolves the period's
        // expectation. It replaces the violation derived from the log.
        runRecorder?.RecordViolation(Name, EarlyRetryFinding, originalUrl, period);
        // Keep the period, so that other retries sent during it count as
        // violations too
        period.Violated = true;
    }

    // Requests in a Microsoft Graph batch that the client sent during a
    // Retry-After period. A period that the batch request itself violated
    // is already recorded.
    private void RecordEarlyBatchedRetries(ProxyRequestArgs e, IEnumerable<IHttpRequest> batchRequests, RetryAfterPeriod? batchViolatedPeriod)
    {
        foreach (var batchRequest in batchRequests)
        {
            var period = FindViolatedPeriod(batchRequest, e.RequestReceivedAt);
            if (period is not null && period != batchViolatedPeriod)
            {
                RecordEarlyRetry(e, period, batchRequest.Url, batchRequest.Url, " Request is part of a batch.");
            }
        }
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
            lock (_retryAfterPeriodsLock)
            {
                _removedThrottlers.AddRange(expiredThrottlers.Select(t => (t, DateTime.UtcNow)));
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
                    Logger.LogRequest(message, MessageType.Chaos, new LoggingContext(e.ProxySession), RequestLogEvent.CreateFault("throttled request sent before Retry-After was delivered"));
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

    // Time between when the client received a Retry-After response and when
    // the response told it to retry
    private sealed class RetryAfterPeriod(ThrottlerInfo throttler, DateTime deliveredAt, DateTime deadline)
    {
        private long _deadlineTicks = deadline.Ticks;

        public ThrottlerInfo Throttler { get; } = throttler;
        public DateTime DeliveredAt { get; } = deliveredAt;
        public DateTime Deadline => new(Interlocked.Read(ref _deadlineTicks), DateTimeKind.Utc);
        public volatile bool Violated;

        public void ExtendDeadline(DateTime deadline)
        {
            long current;
            do
            {
                current = Interlocked.Read(ref _deadlineTicks);
                if (deadline.Ticks <= current)
                {
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref _deadlineTicks, deadline.Ticks, current) != current);
        }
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

    // Request in a Microsoft Graph batch request
    private sealed class BatchedRequest(IHttpRequest batchRequest, Uri url, string method) : IHttpRequest
    {
        public Uri RequestUri { get; private set; } = url;
        public string Url
        {
            get => RequestUri.AbsoluteUri;
            set => RequestUri = new(value);
        }
        public string Method => method;
        public Version HttpVersion => batchRequest.HttpVersion;
        public bool IsWebSocketRequest => false;
        public IHeaderCollection Headers => batchRequest.Headers;
        public string? ContentType => null;
        public bool HasBody => false;
        public bool IsBodyCaptured => true;
        public ReadOnlyMemory<byte> Body => ReadOnlyMemory<byte>.Empty;
        public string BodyString => string.Empty;
        public void SetBody(ReadOnlyMemory<byte> body, string? contentType = null) => throw new NotSupportedException();
        public void SetBodyString(string body, string? contentType = null) => throw new NotSupportedException();
    }

    private static string BuildApiErrorMessage(IHttpRequest r, string message) => $"{message} {(ProxyUtils.IsGraphRequest(r) ? ProxyUtils.IsSdkRequest(r) ? "" : string.Join(' ', MessageUtils.BuildUseSdkForErrorsMessage()) : "")}";
}
