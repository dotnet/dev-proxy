// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Commands;
using DevProxy.Plugins;
using DevProxy.Plugins.Behavior;
using DevProxy.Plugins.Reporters;
using DevProxy.Plugins.Reporting;
using DevProxy.Proxy;
using System.Reflection;
using Xunit;

namespace DevProxy.Tests;

public sealed class RunRecorderTests
{
    [Fact]
    public void GetSummary_SameTrafficWithAndWithoutChecks_DistinguishesPassedFromNotVerified()
    {
        var verified = new RunRecorder();
        var unverified = new RunRecorder();
        foreach (var recorder in new[] { verified, unverified })
        {
            recorder.RecordWatchedRequest();
            recorder.RecordWatchedRequest();
            recorder.RecordFault("GenericRandomErrorPlugin");
        }
        verified.RecordCheck("RetryAfterPlugin");

        Assert.Equal("passed", verified.GetSummary().Verdict);
        Assert.Equal("not-verified", unverified.GetSummary().Verdict);
    }

    [Fact]
    public void GetSummary_NoWatchedRequests_ReturnsNoTraffic()
    {
        var summary = new RunRecorder().GetSummary();

        Assert.Equal("no-traffic", summary.Verdict);
        Assert.Equal(0, summary.WatchedRequests);
    }

    [Fact]
    public void GetSummary_Violation_CountsAsFailedCheckAndWinsOverOtherVerdicts()
    {
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        recorder.RecordFault("RateLimitingPlugin");
        recorder.RecordViolation("RetryAfterPlugin");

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
        recorder.ExpectCheck("RetryAfterPlugin", expectation, () => DateTime.Now.AddSeconds(-1));
        recorder.ExpectCheck("RetryAfterPlugin", expectation, () => DateTime.Now.AddSeconds(-1));

        Assert.Equal("passed", recorder.GetSummary().Verdict);
        Assert.Equal(1, recorder.GetSummary().Checks);
    }

    [Fact]
    public void ExpectCheck_DeadlineNotPassed_IsNotCountedYet()
    {
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        recorder.ExpectCheck("RetryAfterPlugin", new object(), () => DateTime.Now.AddMinutes(1));

        Assert.Equal("not-verified", recorder.GetSummary().Verdict);
    }

    [Fact]
    public void ExpectCheck_Violated_DoesNotCountAsPassedCheck()
    {
        var recorder = new RunRecorder();
        recorder.RecordWatchedRequest();
        var expectation = new object();
        var deadline = DateTime.Now.AddMinutes(1);
        recorder.ExpectCheck("RetryAfterPlugin", expectation, () => deadline);
        recorder.RecordViolation("RetryAfterPlugin", expectation);
        deadline = DateTime.Now.AddSeconds(-1);
        recorder.ExpectCheck("RetryAfterPlugin", expectation, () => deadline);

        var summary = recorder.GetSummary();

        Assert.Equal(1, summary.Checks);
        Assert.Equal(1, summary.Violations);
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

    [Fact]
    public void PluginOrderLint_RetryAfterAfterRespondingPlugin_Warns()
    {
        var warning = Assert.Single(PluginOrderLint.GetWarnings(
        [
            new(0, "GenericRandomErrorPlugin", null),
            new(1, "RetryAfterPlugin", typeof(RetryAfterPlugin))
        ]));

        Assert.Equal(1, warning.Index);
        Assert.Contains("GenericRandomErrorPlugin", warning.Message, StringComparison.Ordinal);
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
    public void PluginOrderLint_RecommendedOrder_DoesNotWarn() =>
        Assert.Empty(PluginOrderLint.GetWarnings(
        [
            new(0, "RetryAfterPlugin", typeof(RetryAfterPlugin)),
            new(1, "GenericRandomErrorPlugin", null),
            new(2, "ExecutionSummaryPlugin", typeof(ExecutionSummaryPlugin)),
            new(3, "JsonReporter", typeof(JsonReporter)),
            new(4, "MarkdownReporter", typeof(MarkdownReporter))
        ]));

    private static string JsonNamingPolicyCamelCase(string name) =>
        System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name);
}
