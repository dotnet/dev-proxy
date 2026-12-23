// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Commands;
using DevProxy.Logging;
using DevProxy.Plugins;
using DevProxy.Plugins.Behavior;
using DevProxy.Plugins.Mocking;
using DevProxy.Plugins.Reporters;
using DevProxy.Plugins.Reporting;
using DevProxy.Proxy;
using DevProxy.Proxy.Kestrel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace DevProxy.Tests;

public sealed class RunRecorderTests
{
    [Fact]
    public void GetSummary_CapsFailureGroupsWithoutLosingCounts()
    {
        var recorder = new RunRecorder();
        IProxyFailureRecorder failures = recorder;
        const string diagnostic = "Could not resolve the upstream host";
        for (var i = 0; i < 100; i++)
        {
            Assert.True(failures.RecordProxyFailure($"host{i.ToString(CultureInfo.InvariantCulture)}.example.test", diagnostic));
        }

        Assert.False(failures.RecordProxyFailure("overflow.example.test", diagnostic));
        Assert.False(failures.RecordProxyFailure("overflow.example.test", diagnostic));
        Assert.False(failures.RecordProxyFailure("host0.example.test", diagnostic));

        var summary = recorder.GetSummary();
        Assert.Equal(100, summary.ProxyFailures.Count);
        Assert.Equal(2, Assert.Single(summary.ProxyFailures, f => f.Host == "host0.example.test").Count);
        Assert.Equal(2, summary.AdditionalProxyFailures);
        Assert.Contains("without a host breakdown: 2", RunSummaryFormatter.FormatText(summary), StringComparison.Ordinal);
    }

    [Fact]
    public void GetSummary_CountsDistinctDiagnosticsForSameHostSeparately()
    {
        var recorder = new RunRecorder();
        IProxyFailureRecorder failures = recorder;
        const string host = "api.example.test";
        const string dns = "Could not resolve the upstream host";
        const string refused = "The upstream host refused the connection";

        Assert.True(failures.RecordProxyFailure(host, dns));
        Assert.True(failures.RecordProxyFailure(host, refused));
        Assert.False(failures.RecordProxyFailure(host, dns));

        var summary = recorder.GetSummary();
        Assert.Equal(2, summary.ProxyFailures.Count);
        Assert.Equal(2, Assert.Single(summary.ProxyFailures, f => f.Diagnostic == dns).Count);
        Assert.Equal(1, Assert.Single(summary.ProxyFailures, f => f.Diagnostic == refused).Count);
        Assert.Equal(0, summary.AdditionalProxyFailures);
    }

    [Fact]
    public void GetSummary_SameTrafficWithAndWithoutChecks_DistinguishesPassedFromNotVerified()
    {
        var verified = new RunRecorder();
        var unverified = new RunRecorder();
        foreach (var recorder in new[] { verified, unverified })
        {
            recorder.RecordWatchedRequest();
            recorder.RecordWatchedRequest();
            recorder.RecordFault("GenericRandomErrorPlugin", "500 InternalServerError", "https://api.contoso.com/items");
        }
        verified.RecordCheck("RetryAfterPlugin");

        Assert.Equal("passed", verified.GetSummary().Verdict);
        Assert.Equal("not-verified", unverified.GetSummary().Verdict);
    }

    [Fact]
    public void RunFinding_OmitsNullExampleUrlWithDefaultSerializerOptions()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new RunFinding
        {
            Type = "fault",
            Plugin = "P",
            Finding = "F",
            Count = 1
        });

        Assert.DoesNotContain("ExampleUrl", json, StringComparison.Ordinal);
    }

    [Fact]
    public void GetSummary_GroupsFindingsByPluginAndFinding_WithFirstUrlWithoutQuery()
    {
        var recorder = new RunRecorder();
        recorder.RecordFault("GenericRandomErrorPlugin", "429 TooManyRequests", "https://api.contoso.com/items?id=1&key=secret#top");
        recorder.RecordViolation("RetryAfterPlugin", "retried early", "https://api.contoso.com/orders");
        recorder.RecordFault("GenericRandomErrorPlugin", "429 TooManyRequests", "https://api.contoso.com/other");
        recorder.RecordFault("GenericRandomErrorPlugin", "500 InternalServerError", "https://api.contoso.com/items");
        recorder.RecordFault("LatencyPlugin", "delayed request", null);

        var findings = recorder.GetSummary().Findings;

        Assert.Collection(findings,
            f =>
            {
                Assert.Equal(("fault", "GenericRandomErrorPlugin", "429 TooManyRequests", 2L), (f.Type, f.Plugin, f.Finding, f.Count));
                Assert.Equal("https://api.contoso.com/items", f.ExampleUrl);
            },
            f => Assert.Equal(("violation", "RetryAfterPlugin", "retried early", 1L, "https://api.contoso.com/orders"), (f.Type, f.Plugin, f.Finding, f.Count, f.ExampleUrl)),
            f => Assert.Equal(("GenericRandomErrorPlugin", "500 InternalServerError"), (f.Plugin, f.Finding)),
            f => Assert.Equal(("LatencyPlugin", (string?)null), (f.Plugin, f.ExampleUrl)));
    }

    [Fact]
    public void JsonSummaryRecord_IncludesProxyFailuresAndOverflowCount()
    {
        var recorder = new RunRecorder();
        IProxyFailureRecorder failures = recorder;
        const string diagnostic = "Could not resolve the upstream host.";
        for (var i = 0; i < 100; i++)
        {
            _ = failures.RecordProxyFailure($"host{i.ToString(CultureInfo.InvariantCulture)}.example.test", diagnostic);
        }
        _ = failures.RecordProxyFailure("host0.example.test", diagnostic);
        _ = failures.RecordProxyFailure("overflow.example.test", diagnostic);

        using var record = JsonDocument.Parse(JsonOutputRecord.Format("summary", recorder.GetSummary()));

        Assert.Equal("summary", record.RootElement.GetProperty("type").GetString());
        var data = record.RootElement.GetProperty("data");
        var first = data.GetProperty("proxyFailures")[0];
        Assert.Equal("host0.example.test", first.GetProperty("host").GetString());
        Assert.Equal(diagnostic, first.GetProperty("diagnostic").GetString());
        Assert.Equal(2, first.GetProperty("count").GetInt64());
        Assert.Equal(100, data.GetProperty("proxyFailures").GetArrayLength());
        Assert.Equal(1, data.GetProperty("additionalProxyFailures").GetInt64());
    }

    [Fact]
    public void GetSummary_NoWatchedRequests_ReturnsNoTraffic()
    {
        var summary = new RunRecorder().GetSummary();

        Assert.Equal("no-traffic", summary.Verdict);
        Assert.Equal(0, summary.WatchedRequests);
    }

    [Fact]
    public void FormatText_NoTrafficForCommand_NamesLikelyCausesOnSeparateIndentedLines()
    {
        var summary = new RunRecorder().GetSummary();

        var text = RunSummaryFormatter.FormatText(summary, forCommand: true);
        var lines = text.Split(Environment.NewLine);

        Assert.Contains("  None of the command's requests matched the URLs to watch. Likely causes:", lines);
        Assert.Contains(lines, l => l.StartsWith("    - ", StringComparison.Ordinal) && l.Contains("ignores the proxy environment variables", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("    - ", StringComparison.Ordinal) && l.Contains("NO_PROXY", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("    - ", StringComparison.Ordinal) && l.Contains("in-process", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains('\r', StringComparison.Ordinal));
        Assert.DoesNotContain("Check that your app uses Dev Proxy", text, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatText_NoTrafficForCommandWithProxyFailures_KeepsCommandCausesAndReferencesFailures()
    {
        var recorder = new RunRecorder();
        _ = ((IProxyFailureRecorder)recorder).RecordProxyFailure("api.example.test", "Could not resolve the upstream host.");

        var lines = RunSummaryFormatter.FormatText(recorder.GetSummary(), forCommand: true).Split(Environment.NewLine);

        Assert.Contains("  Proxy connection to api.example.test: Could not resolve the upstream host. (1x)", lines);
        Assert.Contains("  None of the command's requests matched the URLs to watch. Likely causes:", lines);
        Assert.Equal("  See also the proxy connection failures above.", lines[^1]);
    }

    [Fact]
    public void GetSummary_Violation_CountsAsFailedCheckAndWinsOverOtherVerdicts()
    {
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        recorder.RecordFault("RateLimitingPlugin", "rate limit exceeded", "https://api.contoso.com/items");
        recorder.RecordViolation("RetryAfterPlugin", "retried early", "https://api.contoso.com/items");

        var summary = recorder.GetSummary();

        Assert.Equal("violations", summary.Verdict);
        Assert.Equal(1, summary.Faults);
        Assert.Equal(1, summary.Checks);
        Assert.Equal(1, summary.Violations);
        Assert.Equal(1, summary.Plugins["RetryAfterPlugin"].Violations);
        Assert.Equal(1, summary.Plugins["RateLimitingPlugin"].Faults);
    }

    [Fact]
    public void ExpectCheck_DeadlinePassedWithoutFurtherRequests_CountsOnePassedCheck()
    {
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        var expectation = new object();
        recorder.ExpectCheck("RetryAfterPlugin", expectation, DateTime.MinValue, () => DateTime.UtcNow.AddSeconds(-1));
        recorder.ExpectCheck("RetryAfterPlugin", expectation, DateTime.MinValue, () => DateTime.UtcNow.AddSeconds(-1));

        Assert.Equal("passed", recorder.GetSummary().Verdict);
        Assert.Equal(1, recorder.GetSummary().Checks);
    }

    [Fact]
    public void ExpectCheck_DeadlineNotPassed_IsNotCountedYet()
    {
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        recorder.ExpectCheck("RetryAfterPlugin", new object(), DateTime.MinValue, () => DateTime.UtcNow.AddMinutes(1));

        Assert.Equal("not-verified", recorder.GetSummary().Verdict);
    }

    [Fact]
    public void ExpectCheck_Violated_DoesNotCountAsPassedCheck()
    {
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        var expectation = new object();
        var deadline = DateTime.UtcNow.AddMinutes(1);
        recorder.ExpectCheck("RetryAfterPlugin", expectation, DateTime.MinValue, () => deadline);
        recorder.RecordViolation("RetryAfterPlugin", "retried early", "https://api.contoso.com/items", expectation);
        deadline = DateTime.UtcNow.AddSeconds(-1);
        recorder.ExpectCheck("RetryAfterPlugin", expectation, DateTime.MinValue, () => deadline);

        var summary = recorder.GetSummary();

        Assert.Equal(1, summary.Checks);
        Assert.Equal(1, summary.Violations);
    }

    [Fact]
    public void RecordViolation_ExpectationAlreadyCountedAsPassed_CountsOnlyTheViolation()
    {
        // A buffered pipelined request is checked after the deadline passed
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        var expectation = new object();
        recorder.ExpectCheck("RetryAfterPlugin", expectation, DateTime.MinValue, () => DateTime.UtcNow.AddSeconds(-1));
        Assert.Equal(1, recorder.GetSummary().Checks);

        recorder.RecordViolation("RetryAfterPlugin", "retried early", "https://api.contoso.com/items", expectation);
        var summary = recorder.GetSummary();

        Assert.Equal(1, summary.Checks);
        Assert.Equal(1, summary.Violations);
        Assert.Equal(1, summary.Plugins["RetryAfterPlugin"].Checks);
    }

    [Fact]
    public void BeginRequestChecks_RequestReceivedBeforeMonitoredInterval_DoesNotKeepExpectationPending()
    {
        // A slow upload that started before the client was throttled
        var recorder = new RunRecorder();
        using var requestChecks = recorder.BeginRequestChecks(DateTime.UtcNow.AddSeconds(-10));
        recorder.ExpectCheck("RetryAfterPlugin", new object(), DateTime.UtcNow.AddSeconds(-5), () => DateTime.UtcNow.AddSeconds(-1));

        Assert.Equal(1, recorder.GetSummary().Checks);
    }

    [Fact]
    public void StopMonitoring_DeadlineAfterStop_DoesNotCountAsPassed()
    {
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        var deadline = DateTime.UtcNow.AddMinutes(1);
        recorder.ExpectCheck("RetryAfterPlugin", new object(), DateTime.MinValue, () => deadline);

        // The Retry-After period ends after Dev Proxy stopped monitoring
        recorder.StopMonitoring();
        Thread.Sleep(10);
        deadline = DateTime.UtcNow;
        var summary = recorder.GetSummary();

        Assert.Equal(0, summary.Checks);
        Assert.Equal(RunVerdict.NotVerified, summary.Verdict);
    }

    [Fact]
    public void StopMonitoring_RequestStillInCheck_CanRecordViolation()
    {
        var recorder = new RunRecorder();
        var expectation = new object();
        recorder.ExpectCheck("RetryAfterPlugin", expectation, DateTime.MinValue, () => DateTime.UtcNow.AddMinutes(1));

        recorder.StopMonitoring();
        recorder.RecordViolation("RetryAfterPlugin", "retried early", "https://api.contoso.com/items", expectation);

        Assert.Equal(1, recorder.GetSummary().Violations);
    }

    [Fact]
    public void DiscardPendingChecks_AfterStopMonitoring_MonitorsNextRun()
    {
        var recorder = new RunRecorder();
        recorder.StopMonitoring();
        recorder.DiscardPendingChecks();
        recorder.ExpectCheck("RetryAfterPlugin", new object(), DateTime.MinValue, () => DateTime.UtcNow.AddMilliseconds(-1));

        Assert.Equal(1, recorder.GetSummary().Checks);
    }

    [Fact]
    public void DiscardPendingChecks_DropsUnresolvedExpectationsOnly()
    {
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        recorder.ExpectCheck("RetryAfterPlugin", new object(), DateTime.MinValue, () => DateTime.UtcNow.AddSeconds(-1));
        var deadline = DateTime.UtcNow.AddMinutes(1);
        recorder.ExpectCheck("RetryAfterPlugin", new object(), DateTime.MinValue, () => deadline);

        recorder.DiscardPendingChecks();
        deadline = DateTime.UtcNow.AddSeconds(-1);

        Assert.Equal(1, recorder.GetSummary().Checks);
    }

    [Fact]
    public async Task ReloadedRateLimitRegistration_UsesOriginalDeadlineWhenResetTimeChanges()
    {
        const string url = "https://api.contoso.com/items";
        using var httpClient = new HttpClient();
        using var plugin = new RateLimitingPlugin(
            httpClient,
            NullLogger<RateLimitingPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            new FakeProxyConfiguration(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["rate:rateLimit"] = "1",
                ["rate:resetTimeWindowSeconds"] = "60"
            }).Build().GetSection("rate"));
        var session = CreateSession(url);
        var args = new ProxyRequestArgs(session, new ResponseState()) { GlobalData = [], SessionData = [] };
        await plugin.BeforeRequestAsync(args, CancellationToken.None);
        var throttler = Assert.Single(Assert.IsType<List<ThrottlerInfo>>(args.GlobalData[RetryAfterPlugin.ThrottledRequestsKey]));

        throttler.DetachFromPlugin();
        // Early retries can rewrite ResetTime; the rate-limit window stays fixed.
        throttler.ResetTime = DateTime.Now.AddSeconds(5);

        Assert.InRange(throttler.ShouldThrottle(session.Request, throttler.ThrottlingKey).ThrottleForSeconds, 50, 60);
    }

    [Fact]
    public async Task RateLimitRegistrationThroughRegistry_IsOwnedByPlugin()
    {
        using var httpClient = new HttpClient();
        var globalData = new Dictionary<string, object>();
        using var plugin = new RateLimitingPlugin(
            httpClient,
            NullLogger<RateLimitingPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            new FakeProxyConfiguration(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["rate:rateLimit"] = "1",
                ["rate:resetTimeWindowSeconds"] = "60"
            }).Build().GetSection("rate"),
            new ThrottlingRegistry(globalData));
        var identity = new PluginReloadIdentity();
        PluginReloadIdentity.Instances.Add(plugin, identity);

        // Registered on the registry, not on the event's global data
        await plugin.BeforeRequestAsync(new(CreateSession("https://api.contoso.com/items"), new ResponseState()) { GlobalData = [], SessionData = [] }, CancellationToken.None);

        var throttler = Assert.Single(Assert.IsType<List<ThrottlerInfo>>(globalData[RetryAfterPlugin.ThrottledRequestsKey]));
        Assert.Same(identity, throttler.Owner);
    }

    [Fact]
    public async Task RetryAfterPlugin_EarlyRetryAnsweredByEarlierPlugin_RecordsViolation()
    {
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("key", (_, _) => new(60, "Retry-After"), DateTime.Now.AddMinutes(1));
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var session = CreateSession("https://api.contoso.com/items", retryAfter: "60");
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        // A later plugin throttles the request
        throttledRequests.Add(throttler);
        // The throttled response registers the expectation
        await plugin.BeforeResponseAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        // A rate limiter earlier in the pipeline answers the early retry
        await plugin.BeforeRequestAsync(new(session, new ResponseState { HasBeenSet = true }) { GlobalData = globalData }, CancellationToken.None);

        var summary = recorder.GetSummary();

        Assert.Equal(1, summary.Checks);
        Assert.Equal(1, summary.Violations);
    }

    [Fact]
    public async Task RetryAfterPlugin_ThrottlingOnRewrittenUrl_IsNotCountedAsCheck()
    {
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        // Throttles requests to the host that a later plugin rewrote the URL to
        var throttler = new ThrottlerInfo(
            "api.fabrikam.com",
            (request, _) => new(request.RequestUri.Host == "api.fabrikam.com" ? 60 : 0, "Retry-After"),
            DateTime.Now.AddMinutes(1));
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(CreateSession("https://api.contoso.com/items"), new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        await plugin.BeforeResponseAsync(new(CreateSession("https://api.fabrikam.com/items", retryAfter: "1"), new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        await Task.Delay(_retryAfterOneSecondElapsed);

        // Retries to the original URL don't match the throttler, so the
        // plugin can't verify that the client honored Retry-After
        Assert.Equal(0, recorder.GetSummary().Checks);
    }

    [Fact]
    public async Task RetryAfterPlugin_RequestSentBeforeThrottlingResponseWasDelivered_IsNotViolation()
    {
        // Rate limiting followed by latency: the rate limiter throttles a
        // request, but latency delays the response, so the client sends
        // another request before it learns about the Retry-After period
        var recorder = new RunRecorder();
        RetryAfterPlugin? plugin = null;
        using var services = CreateRunRecorderServices(recorder, () => plugin!);
        plugin = new RetryAfterPlugin(
            services.GetRequiredService<ILogger<RetryAfterPlugin>>(),
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("key", (_, _) => new(60, "Retry-After"), DateTime.Now.AddMinutes(1));
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var throttledSessionData = new Dictionary<string, object>();
        var throttledSession = CreateSession("https://api.contoso.com/items", retryAfter: "1");

        await plugin.BeforeRequestAsync(new(throttledSession, new ResponseState()) { GlobalData = globalData, SessionData = throttledSessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        // A preceding RewritePlugin routed the request to a local server
        var inFlightRequest = new ProxyRequestArgs(CreateSession("https://api.contoso.com/items", rewrittenUrl: "http://localhost:3000/items"), new ResponseState()) { GlobalData = globalData, SessionData = [] };
        await plugin.BeforeResponseAsync(new(throttledSession, new ResponseState()) { GlobalData = globalData, SessionData = throttledSessionData }, CancellationToken.None);
        await plugin.BeforeRequestAsync(inFlightRequest, CancellationToken.None);
        await Task.Delay(_retryAfterOneSecondElapsed);

        var summary = recorder.GetSummary();

        // Throttled, but not counted against the client
        Assert.True(inFlightRequest.ResponseState.HasBeenSet);
        Assert.Equal(1, summary.Faults);
        Assert.Equal(1, summary.Checks);
        Assert.Equal(0, summary.Violations);
        // Findings report the URL the client called, not the rewritten one
        var finding = Assert.Single(summary.Findings);
        Assert.Equal("https://api.contoso.com/items", finding.ExampleUrl);
        // Derived from the plugin's request log
        Assert.Equal(("fault", "RetryAfterPlugin", "throttled request sent before Retry-After was delivered"), (finding.Type, finding.Plugin, finding.Finding));
    }

    [Fact]
    public async Task RetryAfterPlugin_EarlyRetryDuringRequest_CountsExplicitViolationOnce()
    {
        var recorder = new RunRecorder();
        RetryAfterPlugin? plugin = null;
        using var services = CreateRunRecorderServices(recorder, () => plugin!);
        plugin = new RetryAfterPlugin(
            services.GetRequiredService<ILogger<RetryAfterPlugin>>(),
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("key", (_, _) => new(60, "Retry-After"), DateTime.Now.AddMinutes(1));
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var session = CreateSession("https://api.contoso.com/items", retryAfter: "60");
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        await plugin.BeforeResponseAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        using (recorder.BeginRequest())
        {
            await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = [] }, CancellationToken.None);
        }

        var summary = recorder.GetSummary();

        // The plugin logs the violation and records it explicitly, because it
        // resolves the Retry-After expectation
        Assert.Equal(1, summary.Violations);
        Assert.Equal(1, summary.Checks);
        Assert.Equal("retried before the Retry-After period", Assert.Single(summary.Findings).Finding);
    }

    [Fact]
    public void RecordRequestLog_FaultEvent_RecordsEventFindingInsteadOfMessage()
    {
        var recorder = new RunRecorder();

        recorder.RecordRequestLog("RateLimitingPlugin", CreateRequestLog("Exceeded resource limit when calling https://api.contoso.com/items", MessageType.Chaos, RequestLogEvent.CreateFault("rate limit exceeded")));

        var summary = recorder.GetSummary();
        Assert.Equal(1, summary.Faults);
        var finding = Assert.Single(summary.Findings);
        Assert.Equal(("fault", "RateLimitingPlugin", "rate limit exceeded", "https://api.contoso.com/items"), (finding.Type, finding.Plugin, finding.Finding, finding.ExampleUrl));
    }

    [Theory]
    [InlineData(MessageType.Chaos, 1, 0)]
    [InlineData(MessageType.Violation, 0, 1)]
    [InlineData(MessageType.Warning, 0, 0)]
    public void RecordRequestLog_WithoutStructuredData_UsesMessageType(MessageType messageType, long faults, long violations)
    {
        var recorder = new RunRecorder();

        recorder.RecordRequestLog("CustomPlugin", CreateRequestLog("something happened", messageType));

        var summary = recorder.GetSummary();
        Assert.Equal((faults, violations), (summary.Faults, summary.Violations));
        if (faults + violations > 0)
        {
            Assert.Equal("something happened", Assert.Single(summary.Findings).Finding);
        }
    }

    [Theory]
    [InlineData("""{ "kind": "info" }""")]
    [InlineData("""{ "kind": "custom", "finding": "x" }""")]
    [InlineData("""{ "statusCode": 500 }""")]
    public void RecordRequestLog_StructuredDataWithoutFaultOrViolation_IsNotRecorded(string data)
    {
        var recorder = new RunRecorder();
        var requestLog = new RequestLog("Exceeded resource limit", MessageType.Chaos, "GET", "https://api.contoso.com/items")
        {
            Data = System.Text.Json.JsonElement.Parse(data)
        };

        recorder.RecordRequestLog("CustomPlugin", requestLog);

        var summary = recorder.GetSummary();
        Assert.Equal((0L, 0L), (summary.Faults, summary.Violations));
    }

    [Fact]
    public void RecordFault_DuringRequest_ReplacesLoggedFaultsOfThatPluginOnly()
    {
        var recorder = new RunRecorder();

        using (recorder.BeginRequest())
        {
            recorder.RecordRequestLog("CustomPlugin", CreateRequestLog("Throttling https://api.contoso.com/items", MessageType.Chaos));
            recorder.RecordFault("CustomPlugin", "throttled", "https://api.contoso.com/items");
            recorder.RecordRequestLog("CustomPlugin", CreateRequestLog("client ignored Retry-After", MessageType.Violation));
            recorder.RecordRequestLog("OtherPlugin", CreateRequestLog("delayed", MessageType.Chaos));
        }
        using (recorder.BeginRequest())
        {
            // Explicit call before the log
            recorder.RecordFault("CustomPlugin", "throttled", "https://api.contoso.com/items");
            recorder.RecordRequestLog("CustomPlugin", CreateRequestLog("Throttling https://api.contoso.com/items", MessageType.Chaos));
        }

        var summary = recorder.GetSummary();

        Assert.Equal(2, summary.Plugins["CustomPlugin"].Faults);
        Assert.Equal(1, summary.Plugins["CustomPlugin"].Violations);
        Assert.Equal(1, summary.Plugins["OtherPlugin"].Faults);
        Assert.DoesNotContain(summary.Findings, f => f.Finding.StartsWith("Throttling", StringComparison.Ordinal));
    }

    [Fact]
    public void RecordRequestLog_SameFindingLoggedTwiceForRequest_CountsOncePerRequest()
    {
        var recorder = new RunRecorder();
        var violation = RequestLogEvent.CreateViolation("request doesn't match spec");

        for (var i = 0; i < 2; i++)
        {
            using (recorder.BeginRequest())
            {
                recorder.RecordRequestLog("OpenApiValidationPlugin", CreateRequestLog("missing parameter", MessageType.Violation, violation));
                // Logged without the request context, so without its URL
                recorder.RecordRequestLog("OpenApiValidationPlugin", new RequestLog("invalid body", MessageType.Violation, context: null) { Data = violation.ToJsonElement() });
            }
        }

        var summary = recorder.GetSummary();
        Assert.Equal(2, summary.Violations);
        Assert.Equal(2, Assert.Single(summary.Findings).Count);
    }

    [Fact]
    public void RunRecorderLogger_RecordsPluginLogsRegardlessOfLogLevel()
    {
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(NullLogger<RetryAfterPlugin>.Instance, new HashSet<UrlToWatch>(), recorder);
        using var services = CreateRunRecorderServices(recorder, () => plugin);
        var pluginLogger = services.GetRequiredService<ILogger<RetryAfterPlugin>>();
        var engineLogger = services.GetRequiredService<ILoggerFactory>().CreateLogger("DevProxy.Proxy.Kestrel.KestrelProxyEngine");

        pluginLogger.LogRequest("throttled", MessageType.Chaos, "GET", "https://api.contoso.com/items");
        engineLogger.LogRequest("not from a plugin", MessageType.Chaos, "GET", "https://api.contoso.com/items");

        var finding = Assert.Single(recorder.GetSummary().Findings);
        Assert.Equal(("RetryAfterPlugin", "throttled"), (finding.Plugin, finding.Finding));
    }

    [Fact]
    public void RunRecorderLogger_RecordsLogsOfCapabilityOnlyPlugin()
    {
        var recorder = new RunRecorder();
        using var services = CreateRunRecorderServices(recorder, () => new LoggingHttpPlugin());
        var pluginLogger = services.GetRequiredService<ILogger<LoggingHttpPlugin>>();

        pluginLogger.LogRequest("delayed", MessageType.Chaos, "GET", "https://api.contoso.com/items");

        var finding = Assert.Single(recorder.GetSummary().Findings);
        Assert.Equal((nameof(LoggingHttpPlugin), "delayed"), (finding.Plugin, finding.Finding));
    }

    [Fact]
    public void RunRecorderLogger_PluginWithExplicitIPluginName_RecordsExplicitName()
    {
        var recorder = new RunRecorder();
        using var services = CreateRunRecorderServices(recorder, () => new ExplicitNamePlugin());
        var pluginLogger = services.GetRequiredService<ILogger<ExplicitNamePlugin>>();

        pluginLogger.LogRequest("delayed", MessageType.Chaos, "GET", "https://api.contoso.com/items");

        var finding = Assert.Single(recorder.GetSummary().Findings);
        Assert.Equal("ExplicitName", finding.Plugin);
    }

    public sealed class ExplicitNamePlugin() : BasePlugin(NullLogger.Instance, new HashSet<UrlToWatch>()), IPlugin
    {
        public override string Name => "InheritedName";
        string IPlugin.Name => "ExplicitName";
    }

    public sealed class LoggingHttpPlugin : IHttpPlugin
    {
        public string Name => nameof(LoggingHttpPlugin);
        public bool Enabled => true;
        public Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Logging configured like Dev Proxy with a log level that hides plugin messages
    private static ServiceProvider CreateRunRecorderServices(RunRecorder recorder, Func<IProxyPlugin> getPlugin)
    {
        var services = new ServiceCollection()
            .AddSingleton<IRunRecorder>(recorder)
            .AddSingleton(_ => getPlugin());
        _ = services.AddLogging(builder => builder
            .AddFilter("DevProxy.Plugins.*", LogLevel.None)
            .AddRunRecorderLogger()
            .SetMinimumLevel(LogLevel.Error));
        return services.BuildServiceProvider();
    }

    private static RequestLog CreateRequestLog(string message, MessageType messageType, RequestLogEvent? requestLogEvent = null) =>
        new(message, messageType, "GET", "https://api.contoso.com/items")
        {
            Data = requestLogEvent?.ToJsonElement()
        };

    [Fact]
    public async Task RetryAfterPlugin_EarlyRetryDelayedPastReset_RecordsViolation()
    {
        // Latency followed by Retry-After: the client retries before the
        // Retry-After period ends, but latency delays the retry, so the
        // plugin checks it after the period ended
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        ThrottlerInfo? throttler = null;
        throttler = new ThrottlerInfo(
            "key",
            (_, _) => new((int)(throttler!.ResetTime - DateTime.Now).TotalSeconds, "Retry-After"),
            DateTime.Now.AddMinutes(1))
        {
            MatchesRequest = (_, _) => true
        };
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var session = CreateSession("https://api.contoso.com/items", retryAfter: "1");
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        await plugin.BeforeResponseAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        var earlyRetry = new ProxyRequestArgs(session, new ResponseState()) { GlobalData = globalData, SessionData = [] };
        using (recorder.BeginRequestChecks(earlyRetry.RequestReceivedAt))
        {
            // The Retry-After period ends while the retry is delayed
            throttler.ResetTime = DateTime.Now;
            await Task.Delay(_retryAfterOneSecondElapsed);
            Assert.Equal(0, recorder.GetSummary().Checks);

            await plugin.BeforeRequestAsync(earlyRetry, CancellationToken.None);
        }

        var summary = recorder.GetSummary();

        Assert.Equal(1, summary.Checks);
        Assert.Equal(1, summary.Violations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryAfterPlugin_RetryWithinAdvertisedDelayAfterThrottlerReset_RecordsViolation(bool asHttpDate)
    {
        // The response advertises a longer wait than the throttler's window,
        // for example because latency delayed the response
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("key", (_, _) => new(60, "Retry-After"), DateTime.Now.AddMinutes(1))
        {
            MatchesRequest = (_, _) => true
        };
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var retryAfter = asHttpDate
            ? DateTimeOffset.UtcNow.AddSeconds(60).ToString("r", CultureInfo.InvariantCulture)
            : "60";
        var session = CreateSession("https://api.contoso.com/items", retryAfter);
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        await plugin.BeforeResponseAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttler.ResetTime = DateTime.Now.AddSeconds(-1);
        var retry = new ProxyRequestArgs(CreateSession("https://api.contoso.com/items"), new ResponseState()) { GlobalData = globalData, SessionData = [] };
        await plugin.BeforeRequestAsync(retry, CancellationToken.None);

        var summary = recorder.GetSummary();

        Assert.False(retry.ResponseState.HasBeenSet);
        Assert.Equal(1, summary.Checks);
        Assert.Equal(1, summary.Violations);
    }

    [Fact]
    public async Task RetryAfterPlugin_RequestBetweenSeparatePeriods_IsNotViolation()
    {
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("key", (_, _) => new(0, "Retry-After"), DateTime.Now.AddMinutes(1))
        {
            MatchesRequest = (_, _) => true
        };
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };

        async Task ThrottleAsync(string retryAfter)
        {
            var session = CreateSession("https://api.contoso.com/items", retryAfter);
            var sessionData = new Dictionary<string, object>();
            throttledRequests.Clear();
            await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
            throttledRequests.Add(throttler);
            await plugin.BeforeResponseAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        }

        await ThrottleAsync("1");
        await Task.Delay(_retryAfterOneSecondElapsed);
        // Sent after the first period ended, but checked after the client
        // received the next Retry-After period
        var request = new ProxyRequestArgs(CreateSession("https://api.contoso.com/items"), new ResponseState()) { GlobalData = globalData, SessionData = [] };
        await ThrottleAsync("60");
        await plugin.BeforeRequestAsync(request, CancellationToken.None);

        var summary = recorder.GetSummary();

        Assert.Equal(1, summary.Checks);
        Assert.Equal(0, summary.Violations);
    }

    [Fact]
    public async Task RetryAfterPlugin_ResponseWithoutRetryAfter_DoesNotRegisterConcurrentThrottling()
    {
        // Another request was throttled while this one was in flight, but
        // this response doesn't tell the client to wait
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("key", (_, _) => new(0, "Retry-After"), DateTime.Now.AddMinutes(1))
        {
            MatchesRequest = (_, _) => true
        };
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var session = CreateSession("https://api.contoso.com/items");
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        await plugin.BeforeResponseAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        await plugin.BeforeRequestAsync(new(CreateSession("https://api.contoso.com/items"), new ResponseState()) { GlobalData = globalData, SessionData = [] }, CancellationToken.None);

        var summary = recorder.GetSummary();

        Assert.Equal(0, summary.Checks);
        Assert.Equal(0, summary.Violations);
    }

    [Fact]
    public async Task RetryAfterPlugin_SecondEarlyRetryDuringSamePeriod_RecordsViolation()
    {
        // Two retries sent during the same Retry-After period, the second
        // before the client received the response to the first
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("key", (_, _) => new(60, "Retry-After"), DateTime.Now.AddMinutes(1))
        {
            MatchesRequest = (_, _) => true
        };
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var session = CreateSession("https://api.contoso.com/items", retryAfter: "60");
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        await plugin.BeforeResponseAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        var firstRetry = new ProxyRequestArgs(CreateSession("https://api.contoso.com/items"), new ResponseState()) { GlobalData = globalData, SessionData = [] };
        var secondRetry = new ProxyRequestArgs(CreateSession("https://api.contoso.com/items"), new ResponseState()) { GlobalData = globalData, SessionData = [] };
        await plugin.BeforeRequestAsync(firstRetry, CancellationToken.None);
        await plugin.BeforeRequestAsync(secondRetry, CancellationToken.None);

        var summary = recorder.GetSummary();

        Assert.Equal(2, summary.Checks);
        Assert.Equal(2, summary.Violations);
    }

    [Fact]
    public async Task RetryAfterPlugin_ThrottlerRemovedBeforeDelayedResponseWasDelivered_RegistersPeriod()
    {
        // A later plugin throttles the request and latency delays the
        // response past the throttler's reset. Meanwhile, another request
        // removes the expired throttler.
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("key", (_, _) => new(0, "Retry-After"), DateTime.Now.AddSeconds(-1))
        {
            MatchesRequest = (_, _) => true
        };
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var session = CreateSession("https://api.contoso.com/items", retryAfter: "60");
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        await plugin.BeforeRequestAsync(new(CreateSession("https://api.contoso.com/other"), new ResponseState()) { GlobalData = globalData, SessionData = [] }, CancellationToken.None);
        Assert.Empty(throttledRequests);
        await plugin.BeforeResponseAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        await plugin.BeforeRequestAsync(new(CreateSession("https://api.contoso.com/items"), new ResponseState()) { GlobalData = globalData, SessionData = [] }, CancellationToken.None);

        var summary = recorder.GetSummary();

        Assert.Equal(1, summary.Checks);
        Assert.Equal(1, summary.Violations);
    }

    [Fact]
    public async Task RetryAfterPlugin_RemovedThrottler_NotRegisteredAgainByLaterResponse()
    {
        // Another plugin, such as GenericRandomErrorPlugin, returns
        // Retry-After on a later response after the throttler was removed
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://api\\.contoso\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("key", (_, _) => new(0, "Retry-After"), DateTime.Now.AddSeconds(-1))
        {
            MatchesRequest = (_, _) => true
        };
        var throttledRequests = new List<ThrottlerInfo> { throttler };
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };

        await plugin.BeforeRequestAsync(new(CreateSession("https://api.contoso.com/other"), new ResponseState()) { GlobalData = globalData, SessionData = [] }, CancellationToken.None);
        Assert.Empty(throttledRequests);
        var session = CreateSession("https://api.contoso.com/items", retryAfter: "60");
        var sessionData = new Dictionary<string, object>();
        await plugin.BeforeRequestAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        await plugin.BeforeResponseAsync(new(session, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        await plugin.BeforeRequestAsync(new(CreateSession("https://api.contoso.com/items"), new ResponseState()) { GlobalData = globalData, SessionData = [] }, CancellationToken.None);

        var summary = recorder.GetSummary();

        Assert.Equal(0, summary.Checks);
        Assert.Equal(0, summary.Violations);
    }

    [Theory]
    [InlineData("""{"requests":[{"id":"1","method":"GET","url":"users"}]}""")]
    [InlineData(null)]
    public async Task RetryAfterPlugin_RetryOfRequestThrottledInGraphBatch_RecordsViolation(string? retryBatch)
    {
        // GraphRandomErrorPlugin throttles a request inside a batch: the
        // Retry-After is only on the request's response in the batch body.
        // The client retries the request in another batch or on its own.
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://graph\\.microsoft\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("users", (request, key) => new(new Uri(request.OriginalUrl).Segments[2].Trim('/') == key ? 60 : 0, "Retry-After"), DateTime.Now.AddMinutes(1));
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var batch = CreateSession(
            "https://graph.microsoft.com/v1.0/$batch",
            requestBody: """{"requests":[{"id":"1","method":"GET","url":"/me"},{"id":"2","method":"GET","url":"/users?$top=1"}]}""",
            responseBody: """{"responses":[{"id":null,"status":429,"headers":{"Retry-After":"60"}},{"id":"1","status":200,"body":{}},{"id":"2","status":429,"headers":{"retry-after":"60"},"body":{}}]}""");
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(batch, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        await plugin.BeforeResponseAsync(new(batch, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        var retry = retryBatch is null
            ? CreateSession("https://graph.microsoft.com/v1.0/users")
            : CreateSession("https://graph.microsoft.com/v1.0/$batch", requestBody: retryBatch);
        await plugin.BeforeRequestAsync(new(retry, new ResponseState()) { GlobalData = globalData, SessionData = [] }, CancellationToken.None);

        var summary = recorder.GetSummary();

        Assert.Equal(1, summary.Checks);
        Assert.Equal(1, summary.Violations);
        Assert.Equal("https://graph.microsoft.com/v1.0/users", Assert.Single(summary.Findings).ExampleUrl);
    }

    [Fact]
    public async Task RetryAfterPlugin_GraphBatchWithoutThrottledRequests_DoesNotRegisterThrottling()
    {
        // Another request throttled /users while the batch was in flight,
        // but no response in the batch tells the client to wait
        var recorder = new RunRecorder();
        var plugin = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            new HashSet<UrlToWatch> { new(new Regex("^https://graph\\.microsoft\\.com/.*$")) },
            recorder);
        var throttler = new ThrottlerInfo("users", (request, key) => new(new Uri(request.OriginalUrl).Segments[2].Trim('/') == key ? 60 : 0, "Retry-After"), DateTime.Now.AddMinutes(1));
        var throttledRequests = new List<ThrottlerInfo>();
        var globalData = new Dictionary<string, object>
        {
            [RetryAfterPlugin.ThrottledRequestsKey] = throttledRequests
        };
        var batch = CreateSession(
            "https://graph.microsoft.com/v1.0/$batch",
            requestBody: """{"requests":[{"id":"1","method":"GET","url":"/users"}]}""",
            responseBody: """{"responses":[{"id":"1","status":200,"body":{}}]}""");
        var sessionData = new Dictionary<string, object>();

        await plugin.BeforeRequestAsync(new(batch, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Add(throttler);
        await plugin.BeforeResponseAsync(new(batch, new ResponseState()) { GlobalData = globalData, SessionData = sessionData }, CancellationToken.None);
        throttledRequests.Clear();
        await plugin.BeforeRequestAsync(new(CreateSession("https://graph.microsoft.com/v1.0/users"), new ResponseState()) { GlobalData = globalData, SessionData = [] }, CancellationToken.None);

        var summary = recorder.GetSummary();

        Assert.Equal(0, summary.Checks);
        Assert.Equal(0, summary.Violations);
    }

    [Fact]
    public void BeginRequestChecks_RequestReceivedBeforeDeadline_KeepsExpectationPendingUntilChecked()
    {
        var recorder = new RunRecorder();
        var deadline = DateTime.UtcNow.AddSeconds(-1);
        var requestChecks = recorder.BeginRequestChecks(deadline.AddSeconds(-1));
        recorder.ExpectCheck("RetryAfterPlugin", new object(), DateTime.MinValue, () => deadline);

        Assert.Equal(0, recorder.GetSummary().Checks);

        requestChecks.Dispose();

        Assert.Equal(1, recorder.GetSummary().Checks);
    }

    // Long enough for a Retry-After period of 1 second to end
    private static readonly TimeSpan _retryAfterOneSecondElapsed = TimeSpan.FromMilliseconds(1100);

    private static IProxySession CreateSession(string url, string? retryAfter = null, string? rewrittenUrl = null, string requestBody = "", string responseBody = "")
    {
        var responseHeaders = new HeaderCollection();
        if (retryAfter is not null)
        {
            responseHeaders.Add("Retry-After", retryAfter);
        }
        var response = FakeInterface<IHttpResponse>.Create(new()
        {
            [nameof(IHttpResponse.Headers)] = responseHeaders,
            [nameof(IHttpResponse.BodyString)] = responseBody,
        });
        var request = FakeInterface<IHttpRequest>.Create(new()
        {
            [nameof(IHttpRequest.RequestUri)] = new Uri(rewrittenUrl ?? url),
            [nameof(IHttpRequest.Url)] = rewrittenUrl ?? url,
            [nameof(IHttpRequest.OriginalUrl)] = url,
            [nameof(IHttpRequest.Method)] = "GET",
            [nameof(IHttpRequest.Headers)] = new HeaderCollection(),
            [nameof(IHttpRequest.BodyString)] = requestBody,
        });
        return FakeInterface<IProxySession>.Create(new()
        {
            [nameof(IProxySession.Request)] = request,
            [nameof(IProxySession.Response)] = response,
            [nameof(IProxySession.SessionId)] = "1",
        });
    }

    [Theory]
    [InlineData("violations", FailOn.None, 0)]
    [InlineData("violations", FailOn.Violations, 3)]
    [InlineData("no-traffic", FailOn.NoTraffic, 4)]
    [InlineData("no-traffic", FailOn.NotVerified, 0)]
    [InlineData("not-verified", FailOn.NotVerified, 5)]
    [InlineData("not-verified", FailOn.Violations | FailOn.NoTraffic, 0)]
    [InlineData("passed", FailOn.Violations | FailOn.NoTraffic | FailOn.NotVerified, 0)]
    public void GetExitCode_OnlyFailsOnRequestedVerdicts(string verdict, FailOn failOn, int expected) =>
        Assert.Equal(expected, RunRecorder.GetExitCode(verdict, failOn));

    [Fact]
    public void ParseFailOn_AcceptsRepeatedAndCommaSeparatedValues() =>
        Assert.Equal(
            FailOn.Violations | FailOn.NoTraffic | FailOn.NotVerified,
            DevProxyCommand.ParseFailOn(["violations,No-Traffic", "not-verified"]));

    [Theory]
    [InlineData(",", false)]
    [InlineData(" ", false)]
    [InlineData(" , ", false)]
    [InlineData("bogus", false)]
    [InlineData("violations,", true)]
    public void ValidateFailOn_RejectsValuesWithoutVerdicts(string value, bool valid)
    {
        var option = new System.CommandLine.Option<string[]>(DevProxyCommand.FailOnOptionName)
        {
            AllowMultipleArgumentsPerToken = true,
            Arity = System.CommandLine.ArgumentArity.OneOrMore
        };
        option.Validators.Add(DevProxyCommand.ValidateFailOn);
        var command = new System.CommandLine.RootCommand { option };

        var result = command.Parse([DevProxyCommand.FailOnOptionName, value]);

        Assert.Equal(valid, result.Errors.Count == 0);
    }

    [Fact]
    public void ParseFailOn_NoValues_ReturnsNone() =>
        Assert.Equal(FailOn.None, DevProxyCommand.ParseFailOn(null));

    [Fact]
    public void RunSummarySchema_ListsAllSummaryProperties()
    {
        var expected = typeof(RunSummary).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => JsonNamingPolicyCamelCase(p.Name)).Order(StringComparer.Ordinal);

        var schema = ApiEndpointSchemas.Get("GET", "/proxy/summary")!;
        var properties = schema.Responses["200"]!["content"]![ApiEndpointSchemas.JsonContentType]!["schema"]!["properties"]!
            .AsObject().Select(p => p.Key).Order(StringComparer.Ordinal);

        Assert.Equal(expected, properties);
    }

    [Theory]
    [InlineData("GenericRandomErrorPlugin")]
    [InlineData("LatencyPlugin")]
    [InlineData("LanguageModelFailurePlugin")]
    public void PluginOrderLint_RetryAfterNotFirst_Warns(string firstPlugin)
    {
        var warning = Assert.Single(PluginOrderLint.GetWarnings(
        [
            new(0, firstPlugin, null),
            new(2, "RetryAfterPlugin", typeof(RetryAfterPlugin))
        ]));

        Assert.Equal(2, warning.Index);
        Assert.Contains(firstPlugin, warning.Message, StringComparison.Ordinal);
        Assert.Contains("false pass", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginOrderLint_LogWarnings_LogsEachWarningWithItsIndex()
    {
        var logger = new CapturingLogger();

        PluginOrderLint.LogWarnings(logger,
        [
            new(0, "LatencyPlugin", null),
            new(1, "RetryAfterPlugin", typeof(RetryAfterPlugin))
        ]);

        var (level, message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.StartsWith("plugins[1]: RetryAfterPlugin comes after LatencyPlugin.", message, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginOrderLint_ReporterBeforeReportingPlugin_Warns()
    {
        var warning = Assert.Single(PluginOrderLint.GetWarnings(
        [
            new(0, "JsonReporter", typeof(JsonReporter)),
            new(2, "ExecutionSummaryPlugin", typeof(ExecutionSummaryPlugin))
        ]));

        Assert.Equal(0, warning.Index);
        Assert.Contains("ExecutionSummaryPlugin", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginOrderLint_ReportingPluginWithoutReporter_Warns()
    {
        var warning = Assert.Single(PluginOrderLint.GetWarnings(
        [
            new(0, "ExecutionSummaryPlugin", typeof(ExecutionSummaryPlugin)),
            new(2, "LatencyPlugin", null)
        ]));

        Assert.Equal(0, warning.Index);
        Assert.StartsWith("ExecutionSummaryPlugin produces a report, but no reporter comes after it", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginOrderLint_IncludedReportingPluginWithRootReporter_DoesNotWarn() =>
        Assert.Empty(PluginOrderLint.GetWarnings(
        [
            new(0, "ExecutionSummaryPlugin", typeof(ExecutionSummaryPlugin), ConfigFile: "/configs/a/devproxyrc.json"),
            new(0, "MarkdownReporter", typeof(MarkdownReporter))
        ]));

    [Fact]
    public void PluginOrderLint_IncludedReporterBeforeRootReportingPlugin_WarnsForTheIncludedFile()
    {
        var logger = new CapturingLogger();

        PluginOrderLint.LogWarnings(logger,
        [
            new(1, "JsonReporter", typeof(JsonReporter), ConfigFile: "/configs/a/devproxyrc.json"),
            new(0, "ExecutionSummaryPlugin", typeof(ExecutionSummaryPlugin))
        ]);

        var (_, message) = Assert.Single(logger.Entries);
        Assert.StartsWith("/configs/a/devproxyrc.json: plugins[1]: JsonReporter comes before ExecutionSummaryPlugin in the root config file.", message, StringComparison.Ordinal);
        Assert.Contains("in the order of the includes", message, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginOrderLint_RecommendedOrder_DoesNotWarn() =>
        Assert.Empty(PluginOrderLint.GetWarnings(
        [
            new(0, "RetryAfterPlugin", typeof(RetryAfterPlugin)),
            new(1, "GenericRandomErrorPlugin", null),
            new(2, "ExecutionSummaryPlugin", typeof(ExecutionSummaryPlugin)),
            new(3, "JsonReporter", typeof(JsonReporter)),
            new(4, "MarkdownReporter", typeof(MarkdownReporter))
        ]));

    [Fact]
    public void PluginOrderLint_DisabledPluginBeforeRetryAfter_DoesNotWarn() =>
        Assert.Empty(PluginOrderLint.GetWarnings(
        [
            new(1, "RetryAfterPlugin", typeof(RetryAfterPlugin)),
            new(2, "GenericRandomErrorPlugin", null)
        ]));

    // Keeps OpenApiValidationPlugin's report from being reported as unwritten
    private static readonly PluginOrderLint.PluginInfo Reporter = new(2, "JsonReporter", typeof(JsonReporter));

    private static IConfiguration ValidationConfig(string onInvalidRequest) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["validateRequests"] = "true",
                ["onInvalidRequest"] = onInvalidRequest,
            })
            .Build();

    [Theory]
    [InlineData("MockResponsePlugin")]
    [InlineData("EntraMockResponsePlugin")]
    [InlineData("OpenAIMockResponsePlugin")]
    public void PluginOrderLint_RejectingOpenApiValidationAfterMock_Warns(string mockPlugin)
    {
        var warning = Assert.Single(PluginOrderLint.GetWarnings(
        [
            new(0, mockPlugin, null),
            new(1, "OpenApiValidationPlugin", typeof(OpenApiValidationPlugin), ValidationConfig("Reject")),
            Reporter
        ]));

        Assert.Equal(1, warning.Index);
        Assert.Contains(mockPlugin, warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("report", true)]
    [InlineData("reject", false)]
    public void PluginOrderLint_OpenApiValidationThatCannotRejectOrComesFirst_DoesNotWarn(string onInvalidRequest, bool mockFirst)
    {
        PluginOrderLint.PluginInfo mock = new(mockFirst ? 0 : 1, "MockResponsePlugin", null);
        PluginOrderLint.PluginInfo validation = new(mockFirst ? 1 : 0, "OpenApiValidationPlugin", typeof(OpenApiValidationPlugin), ValidationConfig(onInvalidRequest));

        Assert.Empty(PluginOrderLint.GetWarnings(mockFirst ? [mock, validation, Reporter] : [validation, mock, Reporter]));
    }

    [Fact]
    public void PluginOrderLint_OAuthProviderMockAfterAuth_Warns()
    {
        var warning = Assert.Single(PluginOrderLint.GetWarnings(
        [
            new(0, "AuthPlugin", typeof(AuthPlugin)),
            new(1, "OAuthProviderMockPlugin", typeof(OAuthProviderMockPlugin))
        ]));

        Assert.Equal(1, warning.Index);
        Assert.Contains("can't sign in", warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MockResponsePlugin")]
    [InlineData("CrudApiPlugin")]
    public void PluginOrderLint_AuthAfterMock_Warns(string mockPlugin)
    {
        var warning = Assert.Single(PluginOrderLint.GetWarnings(
        [
            new(0, mockPlugin, null),
            new(1, "AuthPlugin", typeof(AuthPlugin))
        ]));

        Assert.Equal(1, warning.Index);
        Assert.Contains(mockPlugin, warning.Message, StringComparison.Ordinal);
        Assert.Contains("401 Unauthorized", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginOrderLint_LatencyAfterStdioMock_Warns()
    {
        var warning = Assert.Single(PluginOrderLint.GetWarnings(
        [
            new(0, "MockStdioResponsePlugin", null),
            new(1, "LatencyPlugin", typeof(LatencyPlugin))
        ]));

        Assert.Equal(1, warning.Index);
        Assert.Contains("without latency", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginOrderLint_RecommendedAuthAndLatencyOrder_DoesNotWarn() =>
        Assert.Empty(PluginOrderLint.GetWarnings(
        [
            new(0, "RetryAfterPlugin", typeof(RetryAfterPlugin)),
            new(1, "LatencyPlugin", typeof(LatencyPlugin)),
            new(2, "OAuthProviderMockPlugin", typeof(OAuthProviderMockPlugin)),
            new(3, "AuthPlugin", typeof(AuthPlugin)),
            new(4, "MockResponsePlugin", null),
            new(5, "MockStdioResponsePlugin", null),
            new(6, "ExecutionSummaryPlugin", typeof(ExecutionSummaryPlugin)),
            new(7, "MarkdownReporter", typeof(MarkdownReporter))
        ]));

    [Theory]
    [InlineData("AuthPlugin", "OAuthProviderMockPlugin")]
    [InlineData("MockResponsePlugin", "AuthPlugin")]
    [InlineData("MockStdioResponsePlugin", "LatencyPlugin")]
    public void PluginOrderLint_MisorderedPluginsAcrossIncludedFiles_IdentifiesBothFiles(string earlierPlugin, string laterPlugin)
    {
        var warning = Assert.Single(PluginOrderLint.GetWarnings(
        [
            new(2, earlierPlugin, null, ConfigFile: "first.json"),
            new(0, laterPlugin, null, ConfigFile: "second.json")
        ]));

        Assert.Equal(0, warning.Index);
        Assert.Equal("second.json", warning.ConfigFile);
        Assert.StartsWith($"{laterPlugin} comes after {earlierPlugin} in first.json.", warning.Message, StringComparison.Ordinal);
        Assert.Contains("in the order of the includes", warning.Message, StringComparison.Ordinal);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static string JsonNamingPolicyCamelCase(string name) =>
        System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name);
}

#pragma warning disable CA1852 // DispatchProxy requires an unsealed type
internal class FakeInterface<T> : DispatchProxy where T : class
#pragma warning restore CA1852
{
    private Dictionary<string, object?> _values = [];

    public static T Create(Dictionary<string, object?> values)
    {
        var proxy = DispatchProxy.Create<T, FakeInterface<T>>();
        ((FakeInterface<T>)(object)proxy)._values = values;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod?.Name.StartsWith("get_", StringComparison.Ordinal) == true &&
        _values.TryGetValue(targetMethod.Name[4..], out var value)
            ? value
            : targetMethod?.ReturnType.IsValueType == true && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
}
