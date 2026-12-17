// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Commands;

using Xunit;

namespace DevProxy.Tests;

public class DevProxyConfigOptionsTests
{
    [Theory]
    [InlineData(new string[] { }, false)]
    [InlineData(new[] { "--discover" }, true)]
    [InlineData(new[] { "--discover", "true" }, true)]
    [InlineData(new[] { "--discover", "false" }, false)]
    [InlineData(new[] { "--discover", "false", "--port", "0" }, false)]
    public void Discover_ParsesOptionalValue(string[] args, bool expected)
    {
        var options = new DevProxyConfigOptions();
        options.ParseOptions(args);

        Assert.Equal(expected, options.Discover);
    }

    [Fact]
    public void ParseOptions_ReadsConfigFileAfterPluginSubcommand()
    {
        var options = new DevProxyConfigOptions();
        options.ParseOptions(["mocks", "from-http-responses", "r.http", "--mocks-file", "out.json", "-c", "mocks.json"]);

        Assert.Equal(Path.GetFullPath("mocks.json"), options.ConfigFile);
    }

    [Fact]
    public void ParseOptions_RunCommand_ParsesOptionsBeforeSeparatorAndForcesOwnedInstance()
    {
        var options = new DevProxyConfigOptions();
        options.ParseOptions(["run", "-c", "rc.json", "--port", "8000", "--", "node", "-c", "other.json", "--api-port", "1"]);

        Assert.True(options.IsRunMode);
        Assert.Equal(Path.GetFullPath("rc.json"), options.ConfigFile);
        Assert.Equal(0, options.Port);
        Assert.Equal(0, options.ApiPort);
        Assert.False(options.AsSystemProxy);
    }
}
