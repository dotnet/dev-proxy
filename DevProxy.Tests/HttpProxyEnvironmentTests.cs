// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using DevProxy.Proxy;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DevProxy.Tests;

[Collection("management-environment")]
public class HttpProxyEnvironmentTests
{
    [Theory]
    [InlineData("http://[::1]:8000", true)]
    [InlineData("https://127.0.0.2", true)]
    [InlineData("https://Sub.Internal.Example", true)]
    [InlineData("https://notinternal.example", false)]
    [InlineData("http://127.0.1.1", false)]
    public void OutboundProxy_UsesSchemeAndNoProxyWithoutResolvingHostnames(string url, bool bypassed)
    {
        var settings = new Dictionary<string, string>
        {
            ["HTTP_PROXY"] = "127.0.0.1:8080",
            ["HTTPS_PROXY"] = "https://127.0.0.1:8443",
            ["NO_PROXY"] = "[::1], 127.0.0.0/24, .internal.example",
        };
        var outbound = Assert.IsAssignableFrom<IWebProxy>(OutboundEnvironmentProxy.Create(settings.GetValueOrDefault));
        var destination = new Uri(url);
        Assert.Equal(bypassed, outbound.IsBypassed(destination));
        Assert.Equal(destination.Scheme == "https" ? 8443 : 8080, outbound.GetProxy(destination)?.Port);
    }

    [Fact]
    public void OutboundProxy_SnapshotsStartupConfiguration()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var environment = new ProcessEnvironment();
        environment.Apply(configuration, new Dictionary<string, string>
        {
            ["HTTPS_PROXY"] = "http://127.0.0.1:8080",
            ["https_proxy"] = "http://127.0.0.1:8080",
            ["NO_PROXY"] = "",
            ["no_proxy"] = "",
        });
        var monitor = new HttpProxyEnvironment();
        Assert.Empty(monitor.GetChangedVariables());
        Environment.SetEnvironmentVariable("https_proxy", "http://127.0.0.1:9000");
        Environment.SetEnvironmentVariable("no_proxy", "*");

        var outbound = Assert.IsAssignableFrom<IWebProxy>(monitor.CreateOutboundProxy());
        var destination = new Uri("https://127.0.0.1");
        Assert.False(outbound.IsBypassed(destination));
        Assert.Equal(8080, outbound.GetProxy(destination)?.Port);
    }

    [Fact]
    public void OutboundProxy_RejectsInvalidConfigurationWithoutEchoingTheValue()
    {
        const string invalid = "socks5://user:sample-password@127.0.0.1";
        var ex = Assert.Throws<InvalidOperationException>(() =>
            OutboundEnvironmentProxy.Create(name => name == "HTTPS_PROXY" ? invalid : null));
        Assert.Contains("HTTPS_PROXY", ex.Message);
        Assert.DoesNotContain("sample-password", ex.Message);
    }

    [Theory]
    [InlineData("HTTP_PROXY")]
    [InlineData("HTTPS_PROXY")]
    [InlineData("ALL_PROXY")]
    [InlineData("NO_PROXY")]
    [InlineData("http_proxy")]
    [InlineData("https_proxy")]
    [InlineData("all_proxy")]
    [InlineData("no_proxy")]
    public void GetChangedVariables_ChangedOrRemovedOverride_ReportsNameUntilInitialValueRestored(string name)
    {
        var configuration = new ConfigurationBuilder().Build();
        using var environment = new ProcessEnvironment();
        environment.Apply(configuration, new Dictionary<string, string> { [name] = "initial" });
        var monitor = new HttpProxyEnvironment();
        Assert.Empty(monitor.GetChangedVariables());

        Environment.SetEnvironmentVariable(name, "changed");
        var expectedName = OperatingSystem.IsWindows() ? name.ToUpperInvariant() : name;
        Assert.Equal([expectedName], monitor.GetChangedVariables());
        Assert.Equal([expectedName], monitor.GetChangedVariables());

        Environment.SetEnvironmentVariable(name, null);
        Assert.Equal([expectedName], monitor.GetChangedVariables());

        Environment.SetEnvironmentVariable(name, "initial");
        Assert.Empty(monitor.GetChangedVariables());
    }

    [Fact]
    public void GetChangedVariables_ConfigChangesShadowedByCommandLine_DoesNotReportChange()
    {
        var monitor = new HttpProxyEnvironment();
        var cli = new Dictionary<string, string> { ["HTTPS_PROXY"] = "cli" };
        foreach (var value in new[] { "config", "changed" })
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["env:HTTPS_PROXY"] = value })
                .Build();
            using var environment = new ProcessEnvironment();
            environment.Apply(configuration, cli);
            Assert.Empty(monitor.GetChangedVariables());
        }
    }
}
