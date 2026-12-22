// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Commands;
using Microsoft.Extensions.Logging.Abstractions;
using System.CommandLine;

using Xunit;

namespace DevProxy.Tests;

public class DevProxyCommandTests
{
    [Theory]
    [InlineData(0, 0, 0, false)]
    [InlineData(1, 0, 0, true)]
    [InlineData(1, 0, 1, true)]
    [InlineData(1, 1, 1, false)]
    public void GetPluginStartupError_RequiresUrlsAndLoadedPluginsOnlyWhenPluginsAreEnabled(int enabledPluginDeclarations, int registeredPlugins, int urlsToWatch, bool fails)
    {
        var error = DevProxyCommand.GetPluginStartupError(enabledPluginDeclarations, registeredPlugins, urlsToWatch);

        Assert.Equal(fails, error is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(true, "--port", "1")]
    [InlineData(true, "run")]
    [InlineData(true, "mocks", "from-http-responses", "r.http")]
    [InlineData(false, "status")]
    [InlineData(false, "jwt", "create")]
    [InlineData(false, "--help")]
    [InlineData(false, "mocks", "from-http-responses", "r.http", "--help")]
    [InlineData(false, "mocks", "from-http-responses")]
    [InlineData(false, "--port", "x")]
    public void RunsPlugins_OnlyForCommandsThatRunPlugins(bool expected, params string[] args)
    {
        var fromHttpResponsesCommand = new Command("from-http-responses") { new Argument<string[]>("files") { Arity = ArgumentArity.OneOrMore } };
        var runCommand = new RunCommand(NullLogger<RunCommand>.Instance, []) { ChildArgs = ["node", "app.js"] };
        var statusCommand = new Command("status");
        var jwtCreateCommand = new Command("create");
        var rootCommand = new RootCommand
        {
            new Option<int>(DevProxyCommand.PortOptionName),
            statusCommand,
            new Command("jwt") { jwtCreateCommand },
            runCommand,
            new Command("mocks") { fromHttpResponsesCommand }
        };
        foreach (var command in new Command[] { rootCommand, fromHttpResponsesCommand, runCommand, statusCommand, jwtCreateCommand })
        {
            command.SetAction(_ => 0);
        }

        var parseResult = rootCommand.Parse(args);
        var isPluginCommand = parseResult.CommandResult.Command == fromHttpResponsesCommand;

        Assert.Equal(expected, DevProxyCommand.RunsPlugins(parseResult, isPluginCommand));
    }

    [Fact]
    public void GetPluginStartupError_EnabledPluginWithoutUrls_ReportsUrls()
    {
        var error = DevProxyCommand.GetPluginStartupError(1, 0, 0);

        Assert.Contains("URLs to watch", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyDiscoverOption_True_EnablesRecording()
    {
        var config = new FakeProxyConfiguration { Record = false };

        DevProxyCommand.ApplyDiscoverOption(config, true);

        Assert.True(config.Record);
    }

    [Fact]
    public void ApplyDiscoverOption_False_DoesNotEnableRecording()
    {
        var config = new FakeProxyConfiguration { Record = false };

        DevProxyCommand.ApplyDiscoverOption(config, false);

        Assert.False(config.Record);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ApplyDiscoverOption_NotSpecified_LeavesRecordingUnchanged(bool record)
    {
        var config = new FakeProxyConfiguration { Record = record };

        DevProxyCommand.ApplyDiscoverOption(config, null);

        Assert.Equal(record, config.Record);
    }

    [Fact]
    public void ApplyDiscoverOption_False_KeepsRecordingEnabledFromOtherSources()
    {
        var config = new FakeProxyConfiguration { Record = true };

        DevProxyCommand.ApplyDiscoverOption(config, false);

        Assert.True(config.Record);
    }

    [Theory]
    [InlineData(-1, 8897, "port")]
    [InlineData(70000, 8897, "port")]
    [InlineData(8000, -1, "apiPort")]
    [InlineData(8000, 70000, "apiPort")]
    public void GetInvalidConfigPortMessage_OutOfRange_NamesSettingAndRange(int port, int apiPort, string setting)
    {
        var message = DevProxyCommand.GetInvalidConfigPortMessage(port, apiPort);

        Assert.NotNull(message);
        Assert.Contains($"'{setting}'", message, StringComparison.Ordinal);
        Assert.Contains("between 0 and 65535", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(8000, 8897)]
    [InlineData(65535, 65535)]
    public void GetInvalidConfigPortMessage_InRange_ReturnsNull(int port, int apiPort)
    {
        Assert.Null(DevProxyCommand.GetInvalidConfigPortMessage(port, apiPort));
    }

    [Theory]
    [InlineData(true, "stdio", "npx", "@devproxy/mcp")]
    [InlineData(true, "stdio", "-c", "myconfig.json", "node", "app.js")]
    [InlineData(false, "--log-level", "debug", "stdio", "npx")]
    [InlineData(false, "jwt", "create", "--name", "stdio", "--output", "json")]
    [InlineData(false, "config", "get", "stdio")]
    [InlineData(false)]
    public void IsStdioSubcommand_DetectsSubcommandOnlyAsFirstArgument(bool expected, params string[] args) =>
        Assert.Equal(expected, DevProxyCommand.IsStdioSubcommand(args));

    [Theory]
    [InlineData(null)]
    [InlineData(null, "--port", "0")]
    [InlineData(null, "--help")]
    [InlineData(null, "api", "show", "--log-level", "debug")]
    [InlineData("api show", "--log-level", "debug", "api", "show")]
    [InlineData("api show", "--port", "1", "api", "show")]
    [InlineData("api", "--output", "json", "api")]
    public void GetLeadingOptionsError_RejectsOptionsBeforeSubcommand(string? expectedCommandPath, params string[] args)
    {
        var logLevelOption = new Option<string>(DevProxyCommand.LogLevelOptionName) { Recursive = true };
        var outputOption = new Option<string>(DevProxyCommand.OutputOptionName) { Recursive = true };
        var portOption = new Option<int?>(DevProxyCommand.PortOptionName);
        var apiCommand = new Command("api") { new Command("show") };
        var rootCommand = new RootCommand { logLevelOption, outputOption, portOption, apiCommand };

        var error = DevProxyCommand.GetLeadingOptionsError(rootCommand.Parse(args), args);

        if (expectedCommandPath is null)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.Contains($"devproxy {expectedCommandPath} [options]", error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("mocks", "from-http-responses", "r.http", "-c", "{0}")]
    [InlineData("mocks", "--config-file", "{0}", "from-http-responses", "r.http")]
    public void AddConfigFileOption_AcceptsConfigFileAfterPluginSubcommand(params string[] args)
    {
        var configFile = Path.GetTempFileName();
        try
        {
            var mocksCommand = new Command("mocks") { new Command("from-http-responses") { new Argument<string[]>("files") } };
            DevProxyCommand.AddConfigFileOption(mocksCommand, resolvedConfigFile: null);
            var rootCommand = new RootCommand { mocksCommand };

            var parseResult = rootCommand.Parse([.. args.Select(a => a == "{0}" ? configFile : a)]);

            Assert.Empty(parseResult.Errors);
            Assert.Equal(configFile, parseResult.GetValue<string?>(DevProxyCommand.ConfigFileOptionName));
        }
        finally
        {
            File.Delete(configFile);
        }
    }

    [Fact]
    public void AddConfigFileOption_RejectsMissingConfigFile()
    {
        var command = new Command("open");
        DevProxyCommand.AddConfigFileOption(command, resolvedConfigFile: null);
        var rootCommand = new RootCommand { new Command("config") { command } };

        var parseResult = rootCommand.Parse(["config", "open", "-c", "missing-devproxyrc.json"]);

        Assert.Contains(parseResult.Errors, e => e.Message.Contains("does not exist", StringComparison.Ordinal));
    }

    [Fact]
    public void AddConfigFileOption_ValidatesResolvedConfigFile()
    {
        // --env can change what a token such as ~dataFolder expands to after the
        // config file was resolved and loaded, so validate the resolved path.
        var configFile = Path.GetTempFileName();
        try
        {
            var command = new Command("open");
            DevProxyCommand.AddConfigFileOption(command, configFile);
            var rootCommand = new RootCommand { new Command("config") { command } };

            var parseResult = rootCommand.Parse(["config", "open", "-c", "missing-devproxyrc.json"]);

            Assert.Empty(parseResult.Errors);
        }
        finally
        {
            File.Delete(configFile);
        }
    }

    [Fact]
    public void AddConfigFileOption_KeepsPluginDeclaredOption()
    {
        var pluginOption = new Option<string>("--count", "-c");
        var mocksCommand = new Command("mocks") { new Command("from-http-responses") { pluginOption } };
        DevProxyCommand.AddConfigFileOption(mocksCommand, resolvedConfigFile: null);

        Assert.Empty(mocksCommand.Options);
    }
}
