// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text.RegularExpressions;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Plugins.Behavior;
using DevProxy.Proxy;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DevProxy.Tests;

public sealed class ProxyReloadStateTests
{
    [Theory]
    [InlineData("configuration")]
    [InlineData("urls")]
    [InlineData("disabled")]
    [InlineData("configFile")]
    public void ResumeFrom_KeepsOnlyUnchangedPluginsRegistrationsAndPendingChecks(string edit)
    {
        var previous = new ProxyReloadState();
        var next = new ProxyReloadState();
        var recorder = new RunRecorder();
        var firstState = new ProxyState();
        var nextState = new ProxyState();
        var previousConfig = GetConfiguration("30", "1");
        var nextConfig = GetConfiguration(edit == "configuration" ? "60" : "30", "2");
        UrlToWatch[] urls = [new(new Regex(".*"))];
        var retained = previous.AddPlugin(typeof(GraphRandomErrorPlugin), null, previousConfig, urls);
        var removed = previous.AddPlugin(typeof(GenericRandomErrorPlugin), null, previousConfig, urls);
        var monitor = previous.AddPlugin(typeof(RetryAfterPlugin), null, null, urls);
        var nextMonitor = next.AddPlugin(typeof(RetryAfterPlugin), null, null, urls);
        var nextRetained = next.AddPlugin(typeof(GraphRandomErrorPlugin), null, GetConfiguration("30", "2"), urls);
        if (edit != "disabled")
        {
            _ = next.AddPlugin(typeof(GenericRandomErrorPlugin),
                edit == "configFile" ? Path.Combine(Path.GetTempPath(), "included.json") : null,
                nextConfig,
                edit == "urls" ? [new(new Regex("other"))] : urls);
        }

        var now = DateTime.UtcNow;
        var deadline = now.AddMinutes(1);
        var retainedRegistration = new ThrottlerInfo("retained", (_, _) => throw new InvalidOperationException(), deadline.ToLocalTime())
        {
            Owner = retained.Identity,
            ReloadCallback = (_, _) => new(30, "Retry-After")
        };
        var removedRegistration = new ThrottlerInfo("removed", (_, _) => new(30, "Retry-After"), deadline.ToLocalTime())
        {
            Owner = removed.Identity
        };
        firstState.GlobalData[RetryAfterPlugin.ThrottledRequestsKey] = new List<ThrottlerInfo> { retainedRegistration, removedRegistration };
        var oldVerifier = monitor.Identity.GetRetryAfterState();
        var retainedPeriod = new RetryAfterPeriod(retainedRegistration, now, deadline);
        var removedPeriod = new RetryAfterPeriod(removedRegistration, now, deadline);
        oldVerifier.Periods.AddRange([retainedPeriod, removedPeriod]);
        recorder.ExpectCheck("RetryAfterPlugin", retainedPeriod, now, () => deadline);
        recorder.ExpectCheck("RetryAfterPlugin", removedPeriod, now, () => deadline);
        recorder.StopMonitoring();
        previous.Capture(firstState, wasRecording: true);

        next.ResumeFrom(previous, nextState, recorder);
        var surviving = Assert.Single(Assert.IsType<List<ThrottlerInfo>>(nextState.GlobalData[RetryAfterPlugin.ThrottledRequestsKey]));
        Assert.Same(retainedRegistration, surviving);
        Assert.Same(nextRetained.Identity, surviving.Owner);
        Assert.Equal(30, surviving.ShouldThrottle(null!, surviving.ThrottlingKey).ThrottleForSeconds);
        Assert.Same(retainedPeriod, Assert.Single(nextMonitor.Identity.GetRetryAfterState().Periods));

        deadline = now.AddMilliseconds(-1);
        Assert.Equal(1, recorder.GetSummary().Checks);
        Assert.Equal(0, recorder.GetSummary().Violations);
    }

    private static IConfigurationSection GetConfiguration(string retryAfter, string unrelated) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["errors:retryAfterInSeconds"] = retryAfter,
            ["unrelated"] = unrelated
        }).Build().GetSection("errors");
}
