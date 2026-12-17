// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Commands;
using DevProxy.Proxy;
using Microsoft.Extensions.Logging.Abstractions;
using System.CommandLine;
using Xunit;

namespace DevProxy.Tests;

public class RunCommandTests
{
    [Fact]
    public void SplitArgs_SplitsAtFirstSeparator()
    {
        var (devProxyArgs, childArgs) = RunCommand.SplitArgs(["-c", "rc.json", "--", "node", "app.js", "--", "--port", "1"]);

        Assert.Equal(["-c", "rc.json"], devProxyArgs);
        Assert.Equal(["node", "app.js", "--", "--port", "1"], childArgs);
    }

    [Fact]
    public void SplitArgs_WithoutSeparator_HasNoCommand()
    {
        var (devProxyArgs, childArgs) = RunCommand.SplitArgs(["-c", "rc.json", "node"]);

        Assert.Equal(["-c", "rc.json", "node"], devProxyArgs);
        Assert.Empty(childArgs);
    }

    [Fact]
    public void CreateStartInfo_PassesArgumentsUnchangedAndSetsEnvironment()
    {
        var startInfo = RunCommand.CreateStartInfo(
            ["node", "app.js", "a b", "--port", "\"q\""],
            new Dictionary<string, string> { ["HTTPS_PROXY"] = "http://127.0.0.1:1234" });

        Assert.Equal("node", startInfo.FileName);
        Assert.Equal(["app.js", "a b", "--port", "\"q\""], startInfo.ArgumentList);
        Assert.False(startInfo.UseShellExecute);
        Assert.False(startInfo.RedirectStandardOutput);
        Assert.Equal("http://127.0.0.1:1234", startInfo.Environment["HTTPS_PROXY"]);
    }

    [Theory]
    [InlineData(new string[] { }, new[] { "node" }, null)]
    [InlineData(new[] { "node" }, new string[] { }, "Put the command after '--'")]
    [InlineData(new string[] { }, new string[] { }, "Specify the command to run")]
    public void Validator_RequiresCommandAfterSeparator(string[] devProxyArgs, string[] childArgs, string? expectedError)
    {
        var command = new RunCommand(NullLogger<RunCommand>.Instance, []) { ChildArgs = childArgs };
        var root = new RootCommand { command };

        var result = root.Parse(["run", .. devProxyArgs]);

        if (expectedError is null)
        {
            Assert.Empty(result.Errors);
        }
        else
        {
            Assert.Contains(result.Errors, e => e.Message.Contains(expectedError, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(true, new string[] { }, FailOn.Violations | FailOn.NoTraffic)]
    [InlineData(true, new[] { "--fail-on", "violations" }, FailOn.Violations)]
    [InlineData(true, new[] { "--fail-on", "not-verified" }, FailOn.NotVerified)]
    [InlineData(false, new string[] { }, FailOn.None)]
    [InlineData(false, new[] { "--fail-on", "no-traffic" }, FailOn.NoTraffic)]
    public void ResolveFailOn_RunDefaultsUnlessFailOnIsSpecified(bool isRun, string[] args, FailOn expected)
    {
        var root = new RootCommand { new Option<string[]>(DevProxyCommand.FailOnOptionName) };

        var failOn = DevProxyCommand.ResolveFailOn(root.Parse(args), isRun);

        Assert.Equal(expected, failOn);
    }

    [Theory]
    [InlineData(true, "run", "--", "node")]
    [InlineData(true, "run")]
    [InlineData(false)]
    [InlineData(false, "-c", "rc.json", "run")]
    [InlineData(false, "stdio", "run")]
    public void IsRunSubcommand_DetectsSubcommandOnlyAsFirstArgument(bool expected, params string[] args) =>
        Assert.Equal(expected, DevProxyCommand.IsRunSubcommand(args));

    [Fact]
    public void ApplyRunCommandSettings_StartsOwnedInstanceWithoutMachineWideChanges()
    {
        var config = new FakeProxyConfiguration
        {
            AsSystemProxy = true,
            InstallCert = true,
            NoFirstRun = false,
            NoWatch = false,
            Port = 8000,
            ApiPort = 8897
        };

        DevProxyCommand.ApplyRunCommandSettings(config);

        Assert.False(config.AsSystemProxy);
        Assert.False(config.InstallCert);
        Assert.True(config.NoFirstRun);
        Assert.True(config.NoWatch);
        Assert.Equal(0, config.Port);
        Assert.Equal(0, config.ApiPort);
    }
}
