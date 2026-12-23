// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy.Kestrel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace DevProxy.Proxy;

/// <summary>
/// Conditions that make Dev Proxy exit with a non-zero exit code when it stops.
/// </summary>
[Flags]
#pragma warning disable CA1515 // required for the API controller
public enum FailOn
#pragma warning restore CA1515
{
    None = 0,
    Violations = 1,
    NoTraffic = 2,
    NotVerified = 4
}

static class RunVerdict
{
    public const string Passed = "passed";
    public const string Violations = "violations";
    public const string NoTraffic = "no-traffic";
    public const string NotVerified = "not-verified";
}

static class RunExitCodes
{
    public const int Violations = 3;
    public const int NoTraffic = 4;
    public const int NotVerified = 5;
}

#pragma warning disable CA1515 // required for the API controller
public sealed class PluginRunSummary
#pragma warning restore CA1515
{
    public long Faults { get; init; }
    public long Checks { get; init; }
    public long Violations { get; init; }
}

/// <summary>
/// Faults or violations with the same plugin and finding, reported as one
/// line in summary mode.
/// </summary>
#pragma warning disable CA1515 // required for the API controller
public sealed class RunFinding
#pragma warning restore CA1515
{
    /// <summary>
    /// <c>fault</c> or <c>violation</c>.
    /// </summary>
    public required string Type { get; init; }
    public required string Plugin { get; init; }
    public required string Finding { get; init; }
    public long Count { get; init; }
    /// <summary>
    /// URL of the first affected request, without its query string and fragment.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExampleUrl { get; init; }
}

static class RunFindingType
{
    public const string Fault = "fault";
    public const string Violation = "violation";
}

#pragma warning disable CA1515 // required for the API controller
public sealed record RunProxyFailure(string Host, string Diagnostic, long Count);
#pragma warning restore CA1515

#pragma warning disable CA1515 // required for the API controller
public sealed class RunSummary
#pragma warning restore CA1515
{
    public required string Verdict { get; init; }
    public long WatchedRequests { get; init; }
    public long Faults { get; init; }
    public long Checks { get; init; }
    public long Violations { get; init; }
    public Dictionary<string, PluginRunSummary> Plugins { get; init; } = [];
    /// <summary>
    /// Faults and violations grouped by plugin and finding, in the order
    /// they first occurred.
    /// </summary>
    public IReadOnlyList<RunFinding> Findings { get; init; } = [];
    public IReadOnlyList<RunProxyFailure> ProxyFailures { get; init; } = [];
    public long AdditionalProxyFailures { get; init; }
    /// <summary>
    /// The exit code Dev Proxy exits with for this verdict, given --fail-on.
    /// 0 when --fail-on isn't set or the verdict doesn't match it.
    /// </summary>
    public int ExitCode { get; init; }
}

/// <summary>
/// Process-wide record of the run. Survives hot reloads, so the summary covers
/// the whole time Dev Proxy ran.
/// </summary>
#pragma warning disable CA1515 // required for the API controller
public sealed class RunRecorder : IRunRecorder, IProxyFailureRecorder
#pragma warning restore CA1515
{
    private const int MaxProxyFailureGroups = 100;

    // Counters are updated and read together, so that a summary never
    // shows a violation's check without the violation
    private readonly Lock _countersLock = new();
    private long _watchedRequests;
    private readonly Dictionary<string, PluginCounters> _plugins = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Type, string Plugin, string Finding), FindingCounter> _findings = [];
    private readonly Dictionary<(string Host, string Diagnostic), long> _proxyFailures = [];
    private long _additionalProxyFailures;
    private volatile bool _stopRequested;
    private volatile bool _recordingStarted;
    // Registering, violating and resolving an expectation are synchronized,
    // so that each expectation counts once, as either passed or failed
    private readonly Lock _expectationsLock = new();
    private readonly Dictionary<object, PendingCheck> _pendingChecks = new(ReferenceEqualityComparer.Instance);
    // Expectations that were registered or violated
    private readonly ConditionalWeakTable<object, object> _seenExpectations = [];
    // Requests that plugins are still checking
    // Expectations counted as passed, with the plugin that registered them
    private readonly ConditionalWeakTable<object, string> _passedExpectations = [];
    private readonly HashSet<RequestChecks> _requestsInCheck = new(ReferenceEqualityComparer.Instance);
    // The request whose plugins are running in the current asynchronous flow,
    // so that faults and violations derived from logs can be attributed to it
    private readonly AsyncLocal<RequestScope?> _currentRequest = new();
    private DateTime? _monitoringStoppedAt;

    public FailOn FailOn { get; set; }

    /// <summary>
    /// True once the proxy started listening. A run that failed to start
    /// doesn't have a summary.
    /// </summary>
    public bool Started { get; private set; }

    /// <summary>
    /// True once a client asked Dev Proxy to stop through the API, so that
    /// Dev Proxy stores its final summary for that client to read.
    /// </summary>
    public bool StopRequested => _stopRequested;

    public void MarkStopRequested() => _stopRequested = true;

    /// <summary>
    /// True once recording started, in any run since Dev Proxy started.
    /// Reporting plugins only produce reports for recorded requests.
    /// </summary>
    public bool RecordingStarted => _recordingStarted;

    public void MarkRecordingStarted() => _recordingStarted = true;

    /// <summary>
    /// Marks when Dev Proxy stopped accepting requests, for example on
    /// shutdown or hot reload. Expectations whose deadline is later than this
    /// time don't count as passed, but requests that Dev Proxy is still
    /// handling can still violate them.
    /// </summary>
    public void StopMonitoring()
    {
        lock (_expectationsLock)
        {
            _monitoringStoppedAt ??= DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Output format of the run, so that the summary printed when Dev Proxy
    /// exits matches the rest of the output.
    /// </summary>
    public OutputFormat Output { get; private set; }

    public void MarkStarted(OutputFormat output)
    {
        Output = output;
        Started = true;
    }

    public void RecordWatchedRequest()
    {
        lock (_countersLock)
        {
            _watchedRequests++;
        }
    }

    bool IProxyFailureRecorder.RecordProxyFailure(string host, string diagnostic)
    {
        lock (_countersLock)
        {
            var key = (host, diagnostic);
            if (_proxyFailures.TryGetValue(key, out var count))
            {
                _proxyFailures[key] = count + 1;
                return false;
            }
            if (_proxyFailures.Count >= MaxProxyFailureGroups)
            {
                _additionalProxyFailures++;
                return false;
            }
            _proxyFailures.Add(key, 1);
            return true;
        }
    }

    public void RecordFault(string pluginName, string finding, string? url)
    {
        _currentRequest.Value?.MarkRecordedExplicitly(RunFindingType.Fault, pluginName);
        RecordFaultCore(pluginName, finding, url);
    }

    private void RecordFaultCore(string pluginName, string finding, string? url)
    {
        lock (_countersLock)
        {
            GetCounters(pluginName).Faults++;
            RecordFinding(RunFindingType.Fault, pluginName, finding, url);
        }
    }

    /// <summary>
    /// Gets the fault or violation that a request log describes: the
    /// <see cref="RequestLogEvent"/> in its data, or, for a log without
    /// structured data, its message type.
    /// </summary>
    internal static bool TryGetFinding(RequestLog requestLog, [NotNullWhen(true)] out string? type, [NotNullWhen(true)] out string? finding)
    {
        ArgumentNullException.ThrowIfNull(requestLog);

        type = null;
        finding = null;
        if (requestLog.Data is not null)
        {
            if (!requestLog.TryGetEvent(out var requestLogEvent))
            {
                return false;
            }
            type = requestLogEvent.Kind switch
            {
                RequestLogEventKind.Fault => RunFindingType.Fault,
                RequestLogEventKind.Violation => RunFindingType.Violation,
                _ => null
            };
            finding = requestLogEvent.Finding;
        }
        else
        {
            // Plugins that don't log structured data
            type = requestLog.MessageType switch
            {
                MessageType.Chaos => RunFindingType.Fault,
                MessageType.Violation => RunFindingType.Violation,
                _ => null
            };
        }

        if (type is null)
        {
            return false;
        }
        finding ??= requestLog.Message;
        return true;
    }

    /// <summary>
    /// Records the fault or violation that a plugin's request log describes.
    /// During a request, it's recorded when plugins finished checking the
    /// request, unless the plugin recorded a fault or violation, respectively,
    /// explicitly for that request. The same finding counts once per request.
    /// </summary>
    internal void RecordRequestLog(string pluginName, RequestLog requestLog)
    {
        if (TryGetFinding(requestLog, out var type, out var finding))
        {
            RecordLoggedFinding(pluginName, type, finding, requestLog.Url);
        }
    }

    internal void RecordLoggedFinding(string pluginName, string type, string finding, string? url)
    {
        var loggedFinding = new LoggedFinding(type, pluginName, finding, url);
        // After the request ended, for example while a WebSocket relays
        // messages, findings are recorded right away
        if (_currentRequest.Value?.TryAddLoggedFinding(loggedFinding) != true)
        {
            RecordLoggedFindingCore(loggedFinding);
        }
    }

    private void RecordLoggedFindingCore(LoggedFinding loggedFinding)
    {
        if (loggedFinding.Type == RunFindingType.Fault)
        {
            RecordFaultCore(loggedFinding.PluginName, loggedFinding.Finding, loggedFinding.Url);
        }
        else
        {
            RecordViolationCore(loggedFinding.PluginName, loggedFinding.Finding, loggedFinding.Url);
        }
    }

    public void RecordCheck(string pluginName)
    {
        lock (_countersLock)
        {
            GetCounters(pluginName).Checks++;
        }
    }

    public void ExpectCheck(string pluginName, object expectation, DateTime monitoredFrom, Func<DateTime> deadline)
    {
        ArgumentNullException.ThrowIfNull(expectation);
        ArgumentNullException.ThrowIfNull(deadline);

        lock (_expectationsLock)
        {
            if (_seenExpectations.TryAdd(expectation, expectation))
            {
                _pendingChecks[expectation] = new(pluginName, ToUtc(monitoredFrom), () => ToUtc(deadline()));
            }
            ResolvePendingChecks();
        }
    }

    public IDisposable BeginRequestChecks(DateTime requestReceivedAt)
    {
        var requestChecks = new RequestChecks(this, ToUtc(requestReceivedAt));
        lock (_expectationsLock)
        {
            _ = _requestsInCheck.Add(requestChecks);
        }
        return requestChecks;
    }

    private void EndRequestChecks(RequestChecks requestChecks)
    {
        lock (_expectationsLock)
        {
            _ = _requestsInCheck.Remove(requestChecks);
        }
    }

    public IDisposable BeginRequest()
    {
        var request = new RequestScope(this, _currentRequest.Value);
        // Set in a synchronous method, so that it flows to the caller and the
        // plugins it runs for this request
        _currentRequest.Value = request;
        return request;
    }

    private void EndRequest(RequestScope request)
    {
        if (ReferenceEquals(_currentRequest.Value, request))
        {
            _currentRequest.Value = request.Previous;
        }

        foreach (var loggedFinding in request.TakeLoggedFindings())
        {
            RecordLoggedFindingCore(loggedFinding);
        }
    }

    public void RecordViolation(string pluginName, string finding, string? url, object? expectation = null)
    {
        _currentRequest.Value?.MarkRecordedExplicitly(RunFindingType.Violation, pluginName);

        if (expectation is not null)
        {
            lock (_expectationsLock)
            {
                _ = _seenExpectations.TryAdd(expectation, expectation);
                _ = _pendingChecks.Remove(expectation);
                // A request that was buffered before plugins started checking
                // it can violate an expectation already counted as passed
                if (_passedExpectations.TryGetValue(expectation, out var passedPluginName))
                {
                    _ = _passedExpectations.Remove(expectation);
                    lock (_countersLock)
                    {
                        GetCounters(passedPluginName).Checks--;
                    }
                }
            }
        }

        RecordViolationCore(pluginName, finding, url);
    }

    private void RecordViolationCore(string pluginName, string finding, string? url)
    {
        lock (_countersLock)
        {
            var counters = GetCounters(pluginName);
            // A violation is a check the client failed
            counters.Checks++;
            counters.Violations++;
            RecordFinding(RunFindingType.Violation, pluginName, finding, url);
        }
    }

    // Call while holding _countersLock
    private void RecordFinding(string type, string pluginName, string finding, string? url)
    {
        var key = (type, pluginName, finding);
        if (!_findings.TryGetValue(key, out var counter))
        {
            counter = new() { Order = _findings.Count, ExampleUrl = StripQuery(url) };
            _findings[key] = counter;
        }
        counter.Count++;
    }

    /// <summary>
    /// Removes the query string and fragment, which can contain secrets or
    /// request-specific values.
    /// </summary>
    internal static string? StripQuery(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var end = url.IndexOfAny(['?', '#']);
        return end < 0 ? url : url[..end];
    }

    public RunSummary GetSummary()
    {
        lock (_expectationsLock)
        {
            ResolvePendingChecks();
        }

        Dictionary<string, PluginRunSummary> plugins;
        RunFinding[] findings;
        RunProxyFailure[] proxyFailures;
        long additionalProxyFailures;
        long watchedRequests;
        lock (_countersLock)
        {
            plugins = _plugins
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .ToDictionary(
                    p => p.Key,
                    p => new PluginRunSummary
                    {
                        Faults = p.Value.Faults,
                        Checks = p.Value.Checks,
                        Violations = p.Value.Violations
                    },
                    StringComparer.Ordinal);
            findings = [.. _findings
                .OrderBy(f => f.Value.Order)
                .Select(f => new RunFinding
                {
                    Type = f.Key.Type,
                    Plugin = f.Key.Plugin,
                    Finding = f.Key.Finding,
                    Count = f.Value.Count,
                    ExampleUrl = f.Value.ExampleUrl
                })];
            watchedRequests = _watchedRequests;
            proxyFailures = [.. _proxyFailures.Select(f => new RunProxyFailure(f.Key.Host, f.Key.Diagnostic, f.Value))];
            additionalProxyFailures = _additionalProxyFailures;
        }
        var checks = plugins.Values.Sum(p => p.Checks);
        var violations = plugins.Values.Sum(p => p.Violations);
        var verdict = GetVerdict(watchedRequests, checks, violations);

        return new()
        {
            Verdict = verdict,
            WatchedRequests = watchedRequests,
            Faults = plugins.Values.Sum(p => p.Faults),
            Checks = checks,
            Violations = violations,
            Plugins = plugins,
            Findings = findings,
            ProxyFailures = proxyFailures,
            AdditionalProxyFailures = additionalProxyFailures,
            ExitCode = GetExitCode(verdict, FailOn)
        };
    }

    internal static string GetVerdict(long watchedRequests, long checks, long violations) =>
        violations > 0 ? RunVerdict.Violations
        : watchedRequests == 0 ? RunVerdict.NoTraffic
        : checks == 0 ? RunVerdict.NotVerified
        : RunVerdict.Passed;

    internal static int GetExitCode(string verdict, FailOn failOn) => verdict switch
    {
        RunVerdict.Violations when failOn.HasFlag(FailOn.Violations) => RunExitCodes.Violations,
        RunVerdict.NoTraffic when failOn.HasFlag(FailOn.NoTraffic) => RunExitCodes.NoTraffic,
        RunVerdict.NotVerified when failOn.HasFlag(FailOn.NotVerified) => RunExitCodes.NotVerified,
        _ => 0
    };

    /// <summary>
    /// Drops expectations that weren't resolved yet, without counting them as
    /// passed or failed, for example because the state needed to verify them
    /// was lost on restart.
    /// </summary>
    public void DiscardPendingChecks()
        => ResumeAfterReload(retainedChecks: null);

    internal void ResumeAfterReload(IReadOnlySet<object>? retainedChecks)
    {
        lock (_expectationsLock)
        {
            ResolvePendingChecks();
            var now = DateTime.UtcNow;
            foreach (var (expectation, pending) in _pendingChecks)
            {
                // A deadline that elapsed while the proxy was stopped was not monitored.
                if (retainedChecks?.Contains(expectation) != true || pending.Deadline() <= now)
                {
                    _ = _pendingChecks.Remove(expectation);
                }
            }
            _monitoringStoppedAt = null;
        }
    }

    // Call while holding _expectationsLock
    private void ResolvePendingChecks()
    {
        var now = DateTime.UtcNow;
        if (_monitoringStoppedAt < now)
        {
            now = _monitoringStoppedAt.Value;
        }
        // A request that arrived during the monitored interval can still
        // violate the expectation until plugins checked it
        var requestsReceivedAt = _requestsInCheck.Select(r => r.RequestReceivedAt).ToArray();
        foreach (var (expectation, pending) in _pendingChecks
            .Where(p => p.Value.Deadline() is var deadline && deadline <= now &&
                !requestsReceivedAt.Any(receivedAt => receivedAt >= p.Value.MonitoredFrom && receivedAt < deadline))
            .ToArray())
        {
            _ = _pendingChecks.Remove(expectation);
            _passedExpectations.AddOrUpdate(expectation, pending.PluginName);
            RecordCheck(pending.PluginName);
        }
    }

    private sealed record PendingCheck(string PluginName, DateTime MonitoredFrom, Func<DateTime> Deadline);

    // Times are compared as UTC. Convert local times that plugins pass.
    private static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;

    private sealed class RequestChecks(RunRecorder recorder, DateTime requestReceivedAt) : IDisposable
    {
        public DateTime RequestReceivedAt { get; } = requestReceivedAt;

        public void Dispose() => recorder.EndRequestChecks(this);
    }

    private sealed class RequestScope(RunRecorder recorder, RequestScope? previous) : IDisposable
    {
        private readonly Lock _lock = new();
        // Plugins that recorded a fault or violation explicitly for this request
        private readonly HashSet<(string Type, string PluginName)> _recordedExplicitly = [];
        private readonly List<LoggedFinding> _loggedFindings = [];

        public RequestScope? Previous { get; } = previous;

        public void MarkRecordedExplicitly(string type, string pluginName)
        {
            lock (_lock)
            {
                _ = _recordedExplicitly.Add((type, pluginName));
            }
        }

        private bool _ended;

        public bool TryAddLoggedFinding(LoggedFinding loggedFinding)
        {
            lock (_lock)
            {
                if (_ended)
                {
                    return false;
                }
                // A request counts once for each finding, for example when a
                // plugin logs each issue it found in the request
                if (!_loggedFindings.Any(f => f.Type == loggedFinding.Type &&
                    f.PluginName == loggedFinding.PluginName &&
                    f.Finding == loggedFinding.Finding))
                {
                    _loggedFindings.Add(loggedFinding);
                }
                return true;
            }
        }

        public LoggedFinding[] TakeLoggedFindings()
        {
            lock (_lock)
            {
                _ended = true;
                LoggedFinding[] loggedFindings = [.. _loggedFindings
                    .Where(f => !_recordedExplicitly.Contains((f.Type, f.PluginName)))];
                _loggedFindings.Clear();
                return loggedFindings;
            }
        }

        public void Dispose() => recorder.EndRequest(this);
    }

    private sealed record LoggedFinding(string Type, string PluginName, string Finding, string? Url);

    // Call while holding _countersLock
    private PluginCounters GetCounters(string pluginName)
    {
        if (!_plugins.TryGetValue(pluginName, out var counters))
        {
            counters = new();
            _plugins[pluginName] = counters;
        }
        return counters;
    }

    private sealed class FindingCounter
    {
        public int Order;
        public long Count;
        public string? ExampleUrl;
    }

    private sealed class PluginCounters
    {
        public long Faults;
        public long Checks;
        public long Violations;
    }
}

static class RunSummaryFormatter
{
    private const string NoTrafficHint = "No requests matched the URLs to watch. Check that your app uses Dev Proxy and that urlsToWatch matches the URLs it calls.";
    private const string ProxyFailuresReference = "See also the proxy connection failures above.";
    private const string NoTrafficCommandHint = """
        None of the command's requests matched the URLs to watch. Likely causes:
          - urlsToWatch doesn't match the URLs that the command calls
          - the command's HTTP client ignores the proxy environment variables, for example browsers, or Java apps that set their own proxy
          - the hosts that the command calls are in NO_PROXY, which always includes localhost, 127.0.0.1 and ::1
          - the command mocks HTTP in-process, so it doesn't send requests over the network
        """;

    /// <param name="forCommand">
    /// <see langword="true"/> when Dev Proxy ran a command with <c>devproxy run</c>,
    /// so that hints name the causes that apply to the command.
    /// </param>
    public static string FormatText(RunSummary summary, bool forCommand = false)
    {
        ArgumentNullException.ThrowIfNull(summary);

        var sb = new System.Text.StringBuilder();
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Run verdict: {summary.Verdict}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Watched requests: {summary.WatchedRequests}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Injected faults:  {summary.Faults}");
        _ = sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"  Checks:           {summary.Checks}");
        _ = sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"  Violations:       {summary.Violations}");
        foreach (var failure in summary.ProxyFailures)
        {
            _ = sb.AppendLine().Append(System.Globalization.CultureInfo.InvariantCulture,
                $"  Proxy connection to {failure.Host}: {failure.Diagnostic} ({failure.Count}x)");
        }
        if (summary.AdditionalProxyFailures > 0)
        {
            _ = sb.AppendLine().Append(System.Globalization.CultureInfo.InvariantCulture,
                $"  Additional proxy connection failures without a host breakdown: {summary.AdditionalProxyFailures}");
        }
        var hint = GetHint(summary, forCommand);
        if (hint is not null)
        {
            foreach (var line in hint.AsSpan().EnumerateLines())
            {
                _ = sb.AppendLine().Append("  ").Append(line);
            }
        }
        return sb.ToString();
    }

    private static string? GetHint(RunSummary summary, bool forCommand) => summary.Verdict switch
    {
        RunVerdict.NoTraffic when forCommand && summary.ProxyFailures.Count > 0 =>
            $"{NoTrafficCommandHint}\n{ProxyFailuresReference}",
        RunVerdict.NoTraffic when forCommand => NoTrafficCommandHint,
        RunVerdict.NoTraffic when summary.ProxyFailures.Count > 0 => $"{NoTrafficHint} {ProxyFailuresReference}",
        RunVerdict.NoTraffic => NoTrafficHint,
        RunVerdict.NotVerified => "Dev Proxy intercepted requests but no plugin verified how your app handled them. Injected faults alone don't prove that your app handles them correctly.",
        _ => null
    };
}
