// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Commands;
using DevProxy.Proxy;
using Microsoft.Extensions.Configuration;
using System.CommandLine;
using Xunit;

namespace DevProxy.Tests;

public class ProxyConfigurationUnattendedDefaultsTests
{
    private static ProxyConfiguration Create(bool isUnattended, Dictionary<string, string?>? settings = null)
    {
        var configurationRoot = new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? [])
            .Build();
        return new ProxyConfiguration(configurationRoot, isUnattended);
    }

    [Fact]
    public void Attended_KeepsDefaults()
    {
        var config = Create(isUnattended: false);

        Assert.True(config.AsSystemProxy);
        Assert.True(config.InstallCert);
        Assert.False(config.AsSystemProxyDefaultedForUnattended);
        Assert.False(config.InstallCertDefaultedForUnattended);
    }

    [Fact]
    public void Unattended_NotSetInConfig_DisablesSystemProxyAndCertInstall()
    {
        var config = Create(isUnattended: true);

        Assert.False(config.AsSystemProxy);
        Assert.False(config.InstallCert);
        Assert.True(config.AsSystemProxyDefaultedForUnattended);
        Assert.True(config.InstallCertDefaultedForUnattended);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Unattended_SetInConfig_KeepsConfiguredValues(string value, bool expected)
    {
        var config = Create(isUnattended: true, new()
        {
            ["asSystemProxy"] = value,
            ["installCert"] = value,
        });

        Assert.Equal(expected, config.AsSystemProxy);
        Assert.Equal(expected, config.InstallCert);
        Assert.False(config.AsSystemProxyDefaultedForUnattended);
        Assert.False(config.InstallCertDefaultedForUnattended);
    }

    [Fact]
    public void Unattended_OnlyAsSystemProxyInConfig_DefaultsInstallCertOnly()
    {
        var config = Create(isUnattended: true, new() { ["asSystemProxy"] = "true" });

        Assert.True(config.AsSystemProxy);
        Assert.False(config.InstallCert);
        Assert.False(config.AsSystemProxyDefaultedForUnattended);
        Assert.True(config.InstallCertDefaultedForUnattended);
    }

    [Fact]
    public void ShouldLogUnattendedDefaults_Attended_ReturnsFalse()
    {
        Assert.False(DevProxyCommand.ShouldLogUnattendedDefaults(Create(isUnattended: false), null, null));
    }

    [Fact]
    public void ShouldLogUnattendedDefaults_UnattendedDefaultsApplied_ReturnsTrue()
    {
        Assert.True(DevProxyCommand.ShouldLogUnattendedDefaults(Create(isUnattended: true), null, null));
    }

    [Fact]
    public void ShouldLogUnattendedDefaults_OneOverriddenOnCommandLine_ReturnsTrue()
    {
        Assert.True(DevProxyCommand.ShouldLogUnattendedDefaults(Create(isUnattended: true), true, null));
    }

    [Fact]
    public void ShouldLogUnattendedDefaults_BothOverriddenOnCommandLine_ReturnsFalse()
    {
        Assert.False(DevProxyCommand.ShouldLogUnattendedDefaults(Create(isUnattended: true), true, true));
    }

    private static ParseResult ParseInstallCert(ProxyConfiguration config, params string[] args)
    {
        var asSystemProxyOption = new Option<bool?>(DevProxyCommand.AsSystemProxyOptionName);
        var command = new RootCommand
        {
            asSystemProxyOption,
            DevProxyCommand.CreateInstallCertOption(asSystemProxyOption, config),
        };
        return command.Parse(args);
    }

    [Fact]
    public void InstallCertFalse_Unattended_WithoutAsSystemProxy_IsAccepted()
    {
        var result = ParseInstallCert(Create(isUnattended: true), "--install-cert", "false");

        Assert.Empty(result.Errors);
    }

    [Fact]
    public void InstallCertFalse_AsSystemProxyFalseInConfig_WithoutAsSystemProxy_IsAccepted()
    {
        var config = Create(isUnattended: false, new() { ["asSystemProxy"] = "false" });

        var result = ParseInstallCert(config, "--install-cert", "false");

        Assert.Empty(result.Errors);
    }

    [Fact]
    public void InstallCertFalse_AsSystemProxyTrueInConfig_IsRejected()
    {
        var config = Create(isUnattended: true, new() { ["asSystemProxy"] = "true" });

        var result = ParseInstallCert(config, "--install-cert", "false");

        Assert.Contains(result.Errors, e => e.Message.Contains(DevProxyCommand.AsSystemProxyOptionName, StringComparison.Ordinal));
    }

    [Fact]
    public void InstallCertFalse_AsSystemProxyTrueOnCommandLine_IsRejected()
    {
        var result = ParseInstallCert(Create(isUnattended: true), "--install-cert", "false", "--as-system-proxy", "true");

        Assert.NotEmpty(result.Errors);
    }

    [Theory]
    // Foreground: decided by the process's own stdin.
    [InlineData(false, false, false, false, false)]
    [InlineData(false, false, false, true, true)]
    // Detached daemon: its stdin is always redirected, so the launcher decides.
    [InlineData(false, true, false, true, false)]
    [InlineData(false, true, true, true, true)]
    // CI always counts as unattended.
    [InlineData(true, false, false, false, true)]
    [InlineData(true, true, false, true, true)]
    public void GetIsUnattended_ReturnsExpected(bool isCi, bool isInternalDaemon, bool launcherWasUnattended, bool isInputRedirected, bool expected)
    {
        Assert.Equal(expected, ProxyConfiguration.GetIsUnattended(isCi, isInternalDaemon, launcherWasUnattended, isInputRedirected));
    }

    [Fact]
    public void BuildDaemonArgs_FromTerminal_PrependsDaemonOptionOnly()
    {
        var result = DevProxyCommand.BuildDaemonArgs(["--detach", "--port", "0"], isInputRedirected: false);

        Assert.Equal([DevProxyCommand.InternalDaemonOptionName, "--port", "0"], result);
    }

    [Fact]
    public void BuildDaemonArgs_InputRedirected_AddsUnattendedOption()
    {
        var result = DevProxyCommand.BuildDaemonArgs(["-d", "--report-dir"], isInputRedirected: true);

        Assert.Equal([DevProxyCommand.InternalDaemonOptionName, DevProxyCommand.InternalUnattendedOptionName, "--report-dir"], result);
    }

    [Fact]
    public void BuildDaemonArgs_FromTerminal_StripsUserPassedUnattendedOption()
    {
        var result = DevProxyCommand.BuildDaemonArgs(["--detach", DevProxyCommand.InternalUnattendedOptionName], isInputRedirected: false);

        Assert.Equal([DevProxyCommand.InternalDaemonOptionName], result);
    }
}
