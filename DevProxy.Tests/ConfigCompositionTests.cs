// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Commands;
using DevProxy.Plugins;
using DevProxy.Proxy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace DevProxy.Tests;

public sealed class ConfigCompositionTests : IDisposable
{
    // Copied without deps.json so that, like in Dev Proxy, shared assemblies
    // resolve from the default context. Kept outside the per-test directory
    // because loading the plugin locks the file on Windows.
    private static readonly string PluginPath = JsonSerializer.Serialize(CopyPluginAssembly());

    private readonly string _tempDir = Directory.CreateTempSubdirectory("devproxy-composition-tests").FullName;

    public void Dispose() => Directory.Delete(_tempDir, true);

    [Fact]
    public async Task ScopesIncludedPluginsToTheirOwnUrlsSectionsAndPaths()
    {
        WriteFile("github/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{PluginPath}}, "configSection": "latency" }
              ],
              "urlsToWatch": ["https://api.github.com/*"],
              "latency": { "minMs": 1, "maxMs": 2 }
            }
            """);
        WriteFile("stripe/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{PluginPath}}, "configSection": "latency" },
                { "name": "GenericRandomErrorPlugin", "enabled": true, "pluginPath": {{PluginPath}}, "configSection": "errors" }
              ],
              "urlsToWatch": ["https://api.stripe.com/*"],
              "latency": { "minMs": 200, "maxMs": 1500 },
              "errors": { "errorsFile": "stripe-errors.json", "rate": 50 }
            }
            """);
        WriteFile("stripe/stripe-errors.json", """
            {
              "errors": [
                { "request": { "url": "https://api.stripe.com/*" }, "responses": [ { "statusCode": 500 } ] }
              ]
            }
            """);
        var rootConfigFile = WriteFile("devproxyrc.json", """
            {
              "include": ["./github/devproxyrc.json", "./stripe/devproxyrc.json"]
            }
            """);

        using var provider = BuildPlugins(rootConfigFile);
        // Plugins resolve relative paths in their settings when they're initialized
        await provider.GetRequiredService<PluginInitializer>().InitializeAsync(CancellationToken.None);
        var plugins = provider.GetServices<IPlugin>().ToList();

        Assert.Equal(["LatencyPlugin", "LatencyPlugin", "GenericRandomErrorPlugin"], plugins.Select(p => p.Name));

        var githubLatency = plugins[0];
        Assert.Equal(1, GetConfigurationValue<int>(githubLatency, "MinMs"));
        Assert.True(Watches(githubLatency, "https://api.github.com/repos"));
        Assert.False(Watches(githubLatency, "https://api.stripe.com/v1/charges"));

        var stripeLatency = plugins[1];
        Assert.Equal(200, GetConfigurationValue<int>(stripeLatency, "MinMs"));
        Assert.True(Watches(stripeLatency, "https://api.stripe.com/v1/charges"));
        Assert.False(Watches(stripeLatency, "https://api.github.com/repos"));

        var stripeErrors = plugins[2];
        Assert.False(Watches(stripeErrors, "https://api.github.com/repos"));
        Assert.Equal(
            Path.Combine(_tempDir, "stripe", "stripe-errors.json"),
            GetConfigurationValue<string>(stripeErrors, "ErrorsFile"));

        var globalUrls = provider.GetRequiredService<ISet<UrlToWatch>>();
        Assert.Contains(globalUrls, u => u.Url.IsMatch("https://api.github.com/repos"));
        Assert.Contains(globalUrls, u => u.Url.IsMatch("https://api.stripe.com/v1/charges"));
    }

    [Fact]
    public async Task LoadsInlineConfigOfIncludedPlugins()
    {
        WriteFile("stripe/devproxyrc.yaml", $$"""
            plugins:
              - name: LatencyPlugin
                pluginPath: {{PluginPath}}
                config:
                  minMs: 3
                configSection: latency
              - name: GenericRandomErrorPlugin
                pluginPath: {{PluginPath}}
                config:
                  errorsFile: stripe-errors.json
                  rate: 50
            urlsToWatch:
              - https://api.stripe.com/*
            """);
        WriteFile("stripe/stripe-errors.json", """
            {
              "errors": [
                { "request": { "url": "https://api.stripe.com/*" }, "responses": [ { "statusCode": 500 } ] }
              ]
            }
            """);
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["stripe/devproxyrc.yaml"] }""");

        using var provider = BuildPlugins(rootConfigFile);
        // Plugins resolve relative paths in their settings when they're initialized
        await provider.GetRequiredService<PluginInitializer>().InitializeAsync(CancellationToken.None);
        var plugin = Assert.Single(provider.GetServices<IPlugin>());

        // the plugin with both config and configSection isn't loaded
        Assert.Equal("GenericRandomErrorPlugin", plugin.Name);
        Assert.Equal(50, GetConfigurationValue<int>(plugin, "Rate"));
        Assert.Equal(
            Path.Combine(_tempDir, "stripe", "stripe-errors.json"),
            GetConfigurationValue<string>(plugin, "ErrorsFile"));
    }

    [Fact]
    public void RunsIncludedPluginsBeforeRootPlugins()
    {
        WriteFile("api/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{PluginPath}}, "configSection": "latency" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "latency": { "minMs": 5, "maxMs": 10 }
            }
            """);
        var rootConfigFile = WriteFile("devproxyrc.json", $$"""
            {
              "include": ["api/devproxyrc.json"],
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{PluginPath}}, "configSection": "latency" }
              ],
              "urlsToWatch": ["https://root.example.com/*"],
              "latency": { "minMs": 7, "maxMs": 10 }
            }
            """);

        using var provider = BuildPlugins(rootConfigFile);
        var plugins = provider.GetServices<IPlugin>().ToList();

        Assert.Equal([5, 7], plugins.Select(p => GetConfigurationValue<int>(p, "MinMs")));
        Assert.False(Watches(plugins[1], "https://api.example.com/items"));
        Assert.True(Watches(plugins[1], "https://root.example.com/items"));
    }

    [Fact]
    public async Task KeepsReportsOfReportingPluginInstancesFromDifferentIncludedConfigs()
    {
        foreach (var api in new[] { "a", "b" })
        {
            WriteFile($"{api}/devproxyrc.json", $$"""
                {
                  "plugins": [
                    { "name": "ExecutionSummaryPlugin", "enabled": true, "pluginPath": {{PluginPath}}, "configSection": "executionSummary" }
                  ],
                  "urlsToWatch": ["https://{{api}}.example.com/*"],
                  "executionSummary": { "groupBy": "url" }
                }
                """);
        }
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""");

        using var provider = BuildPlugins(rootConfigFile);
        var reports = new Dictionary<string, object>();
        var args = new RecordingArgs([new RequestLog("GET https://a.example.com/", MessageType.InterceptedRequest, "GET", "https://a.example.com/")])
        {
            GlobalData = { [ProxyUtils.ReportsKey] = reports }
        };
        foreach (var plugin in provider.GetServices<IPlugin>())
        {
            await plugin.AfterRecordingStopAsync(args, CancellationToken.None);
        }

        Assert.Equal(["ExecutionSummaryPlugin-1", "ExecutionSummaryPlugin-2"], reports.Keys.Order());
    }

    [Theory]
    [InlineData("""{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""", false)]
    [InlineData("""{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"], "urlsToWatch": ["https://api.stripe.com/*"] }""", true)]
    public void StacksUrlsToWatchWithRootFirstThenIncludesInOrder(string rootConfig, bool interceptsStripe)
    {
        WriteFile("a/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{PluginPath}} }
              ],
              "urlsToWatch": ["!https://api.stripe.com/*", "https://api.contoso.com/*"]
            }
            """);
        WriteFile("b/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{PluginPath}} }
              ],
              "urlsToWatch": ["https://api.stripe.com/*"]
            }
            """);
        var rootConfigFile = WriteFile("devproxyrc.json", rootConfig);

        using var provider = BuildPlugins(rootConfigFile);
        var globalUrls = provider.GetRequiredService<ISet<UrlToWatch>>();

        Assert.Equal(interceptsStripe, ProxyUtils.MatchesUrlToWatch(globalUrls, "https://api.stripe.com/v1/charges"));
        Assert.True(ProxyUtils.MatchesUrlToWatch(globalUrls, "https://api.contoso.com/items"));
        // plugins still use the URLs of their own config file
        Assert.True(Watches(provider.GetServices<IPlugin>().Last(), "https://api.stripe.com/v1/charges"));
    }

    [Fact]
    public void ForwardsReportsFolderToIncludedPlugins()
    {
        var configuration = new ConfigurationBuilder().Build();
        var proxyConfiguration = new ProxyConfiguration(configuration) { ReportsFolder = _tempDir };

        var includedConfiguration = new IncludedProxyConfiguration(proxyConfiguration, Path.Combine(_tempDir, "a.json"));

        Assert.Equal(_tempDir, Assert.IsAssignableFrom<IReportsProxyConfiguration>(includedConfiguration).ReportsFolder);
    }

    [Fact]
    public void MergesIncludedGlobalSettingsAndLetsRootOverrideThem()
    {
        WriteFile("a/devproxyrc.json", """
            {
              "plugins": [],
              "logLevel": "debug",
              "showSkipMessages": false,
              "reportsFolder": "reports"
            }
            """);
        WriteFile("b/devproxyrc.json", """
            {
              "plugins": [],
              "logLevel": "debug",
              "port": 9000
            }
            """);
        var rootConfigFile = WriteFile("devproxyrc.json", """
            {
              "include": ["a/devproxyrc.json", "b/devproxyrc.json"],
              "port": 8001
            }
            """);

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Equal("debug", configuration["logLevel"]);
        Assert.Equal("False", configuration["showSkipMessages"], ignoreCase: true);
        Assert.Equal("8001", configuration["port"]);
        Assert.Equal(Path.Combine(_tempDir, "a", "reports"), configuration["reportsFolder"]);
        Assert.Equal(rootConfigFile, ProxyConfiguration.GetConfigFilePath(configuration));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void KeepsBlankIncludedReportsFolderUnset(string reportsFolder)
    {
        WriteFile("a/devproxyrc.json", $$"""
            { "plugins": [], "reportsFolder": "{{reportsFolder}}" }
            """);
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json"] }""");

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Null(ProxyConfiguration.ResolveReportsFolder(configuration["reportsFolder"], configuration));
    }

    [Fact]
    public void KeepsNestedPluginSectionsOutOfGlobalSettings()
    {
        WriteFile("a/devproxyrc.json", """
            {
              "plugins": [{ "name": "LatencyPlugin", "pluginPath": "plugin.dll", "configSection": "settings:latency" }],
              "settings": { "latency": { "minMs": 1 }, "shared": "value" }
            }
            """);
        WriteFile("b/devproxyrc.json", """
            {
              "plugins": [{ "name": "LatencyPlugin", "pluginPath": "plugin.dll", "configSection": "settings:latency" }],
              "settings": { "latency": { "minMs": 2 }, "shared": "value" }
            }
            """);
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""");

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Equal("value", configuration["settings:shared"]);
        Assert.Null(configuration["settings:latency:minMs"]);
    }

    [Fact]
    public void FailsWhenIncludedConfigsSetAnEmptyAndANonEmptyValue()
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [], "watchPids": [] }""");
        _ = WriteFile("b/devproxyrc.yaml", "plugins: []\nwatchPids:\n  - 1234\n");
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.yaml"] }""");

        var ex = Assert.Throws<InvalidOperationException>(() => BuildConfiguration(rootConfigFile));

        Assert.Contains("watchPids", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public void IgnoresIncludedPluginsAndUrlsThatAreNull(string extension)
    {
        if (extension == "yaml")
        {
            _ = WriteFile("a/devproxyrc.yaml", "plugins:\nurlsToWatch:\n  - https://a.example/*\n");
            _ = WriteFile("b/devproxyrc.yaml", $"plugins:\n  - name: LatencyPlugin\n    enabled: true\n    pluginPath: {PluginPath}\nurlsToWatch:\n");
        }
        else
        {
            _ = WriteFile("a/devproxyrc.json", """{ "plugins": null, "urlsToWatch": ["https://a.example/*"] }""");
            _ = WriteFile("b/devproxyrc.json", $$"""{ "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{PluginPath}} }], "urlsToWatch": null }""");
        }
        var rootConfigFile = WriteFile("devproxyrc.json", $$"""
            {
              "include": ["a/devproxyrc.{{extension}}", "b/devproxyrc.{{extension}}"],
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{PluginPath}} }],
              "urlsToWatch": ["https://root.example/*"]
            }
            """);

        using var provider = BuildPlugins(rootConfigFile);

        // the plugin from b has no URLs to watch, so it isn't loaded
        var plugin = Assert.Single(provider.GetServices<IPlugin>());
        Assert.True(Watches(plugin, "https://root.example/items"));
        var globalUrls = provider.GetRequiredService<ISet<UrlToWatch>>();
        Assert.Equal(2, globalUrls.Count);
        Assert.Contains(globalUrls, u => u.Url.IsMatch("https://a.example/items"));
    }

    [Theory]
    [InlineData("a/devproxyrc.json", """{ "plugins": [], "logLevel": null }""")]
    [InlineData("a/devproxyrc.yaml", "plugins: []\nlogLevel:\n")]
    public void FailsWhenIncludedConfigsSetANullAndANonNullValue(string firstPath, string firstConfig)
    {
        _ = WriteFile(firstPath, firstConfig);
        _ = WriteFile("b/devproxyrc.json", """{ "plugins": [], "logLevel": "debug" }""");
        var rootConfigFile = WriteFile("devproxyrc.json", $$"""{ "include": ["{{firstPath}}", "b/devproxyrc.json"] }""");

        var ex = Assert.Throws<InvalidOperationException>(() => BuildConfiguration(rootConfigFile));

        Assert.Contains("logLevel", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TreatsEmptyJsonAndYamlArraysAsEqual()
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [], "watchPids": [] }""");
        _ = WriteFile("b/devproxyrc.yaml", "plugins: []\nwatchPids: []\n");
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.yaml"] }""");

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Null(configuration["watchPids:0"]);
    }

    [Theory]
    [InlineData("devproxyrc.json", """{ "include": [] }""")]
    [InlineData("devproxyrc.yaml", "include: []\n")]
    [InlineData("devproxyrc.json", """{ "include": null }""")]
    [InlineData("devproxyrc.yaml", "include:\n")]
    public void AcceptsEmptyIncludeList(string rootFileName, string rootConfig)
    {
        var rootConfigFile = WriteFile(rootFileName, rootConfig);

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Empty(ConfigComposition.GetIncludePaths(configuration, rootConfigFile));
    }

    [Fact]
    public void ResolvesPlaceholdersInIncludesWithRootEnv()
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [], "logLevel": "${DEVPROXY_TEST_INCLUDE_LOG_LEVEL}" }""");
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json"], "env": { "DEVPROXY_TEST_INCLUDE_LOG_LEVEL": "debug" } }""");

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Equal("debug", configuration["logLevel"]);
    }

    [Fact]
    public void FailsWhenIncludedConfigsConflict()
    {
        var first = WriteFile("a/devproxyrc.json", """{ "plugins": [], "logLevel": "debug" }""");
        var second = WriteFile("b/devproxyrc.json", """{ "plugins": [], "logLevel": "error" }""");
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""");

        var ex = Assert.Throws<InvalidOperationException>(() => BuildConfiguration(rootConfigFile));

        Assert.Contains("logLevel", ex.Message, StringComparison.Ordinal);
        Assert.Contains(first, ex.Message, StringComparison.Ordinal);
        Assert.Contains(second, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IgnoresDifferentLegacyRequiredVersionsInIncludedConfigs()
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [], "requiredVersion": ">=4.0.0" }""");
        _ = WriteFile("b/devproxyrc.json", """{ "plugins": [], "requiredVersion": ">=99.0.0" }""");
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""");

        _ = BuildConfiguration(rootConfigFile);
    }

    [Fact]
    public void ScopesIncludedEnvToItsOwnFile()
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [], "env": { "DEVPROXY_TEST_INCLUDE_PORT": "9001" }, "port": "${DEVPROXY_TEST_INCLUDE_PORT}" }""");
        _ = WriteFile("b/devproxyrc.json", """{ "plugins": [], "env": { "DEVPROXY_TEST_INCLUDE_PORT": "9002" }, "apiPort": "${DEVPROXY_TEST_INCLUDE_PORT}" }""");
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""");

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Equal("9001", configuration["port"]);
        Assert.Equal("9002", configuration["apiPort"]);
        // the proxy process gets only the root config's env
        Assert.Null(configuration["env:DEVPROXY_TEST_INCLUDE_PORT"]);
    }

    [Fact]
    public void DoesNotResolveIncludedGlobalSettingsWithEnvFromOtherIncludes()
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [], "env": { "DEVPROXY_TEST_OTHER_INCLUDE_PORT": "9001" } }""");
        _ = WriteFile("b/devproxyrc.json", """{ "plugins": [], "port": "${DEVPROXY_TEST_OTHER_INCLUDE_PORT}" }""");
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""");

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Equal("${DEVPROXY_TEST_OTHER_INCLUDE_PORT}", configuration["port"]);
    }

    [Fact]
    public void ReportsUnresolvedPlaceholdersInIncludesWithTheIncludedFile()
    {
        var includedConfigFile = WriteFile("a/devproxyrc.json", """
            {
              "plugins": [],
              "urlsToWatch": ["https://${DEVPROXY_TEST_UNSET_INCLUDE_HOST}/*", "https://${DEVPROXY_TEST_ROOT_HOST}/*"],
              "port": "${DEVPROXY_TEST_UNSET_INCLUDE_HOST}"
            }
            """);
        var rootConfigFile = WriteFile("devproxyrc.json", """
            { "include": ["a/devproxyrc.json"], "env": { "DEVPROXY_TEST_ROOT_HOST": "api.contoso.com" } }
            """);

        var configuration = BuildConfiguration(rootConfigFile);

        var provider = Assert.Single(
            ((IConfigurationRoot)configuration).Providers.OfType<IEnvironmentVariablePlaceholderProvider>(),
            p => p.Path == includedConfigFile);
        Assert.Equal(["DEVPROXY_TEST_UNSET_INCLUDE_HOST"], provider.UnresolvedEnvironmentVariables);
    }

    [Theory]
    [InlineData("b")]
    [InlineData("a")]
    public void ResolvesIncludedPluginSettingsOnlyWithEnvFromTheSameFile(string envFile)
    {
        var env = $$"""{ "DEVPROXY_TEST_SCOPED_PLUGIN_PATH": {{PluginPath}} }""";
        _ = WriteFile("a/devproxyrc.json", $$"""{ "plugins": [], "env": {{(envFile == "a" ? env : "{}")}} }""");
        _ = WriteFile("b/devproxyrc.json", $$"""
            {
              "env": {{(envFile == "b" ? env : "{}")}},
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": "${DEVPROXY_TEST_SCOPED_PLUGIN_PATH}" }],
              "urlsToWatch": ["https://api.contoso.com/*"]
            }
            """);
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""");

        if (envFile == "b")
        {
            using var provider = BuildPlugins(rootConfigFile);
            _ = Assert.Single(provider.GetServices<IPlugin>());
        }
        else
        {
            var ex = Assert.ThrowsAny<Exception>(() => BuildPlugins(rootConfigFile));
            Assert.Contains("${DEVPROXY_TEST_SCOPED_PLUGIN_PATH}", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TreatsEquivalentJsonAndYamlBooleansAsEqual()
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [], "asSystemProxy": false }""");
        _ = WriteFile("b/devproxyrc.yaml", "plugins: []\nasSystemProxy: false\n");
        var rootConfigFile = WriteFile("devproxyrc.json", """{ "include": ["a/devproxyrc.json", "b/devproxyrc.yaml"] }""");

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.False(configuration.GetValue<bool>("asSystemProxy"));
    }

    [Theory]
    [InlineData("defaults: &defaults\n  include: []\n<<: *defaults\ninclude:\n  - a/devproxyrc.json\n")]
    [InlineData("defaults: &defaults\n  include:\n    - a/devproxyrc.json\n    - b/devproxyrc.json\n<<: *defaults\ninclude:\n  - a/devproxyrc.json\n")]
    // nested merges
    [InlineData("base: &base\n  include:\n    - a/devproxyrc.json\n    - b/devproxyrc.json\nmid: &mid\n  <<: *base\n  include:\n    - a/devproxyrc.json\n<<: *mid\n")]
    [InlineData("base: &base\n  include: []\nmid: &mid\n  <<: *base\n  include:\n    - a/devproxyrc.json\n<<: *mid\n")]
    [InlineData("base: &base\n  include:\n    - a/devproxyrc.json\n    - b/devproxyrc.json\nmid: &mid\n  include:\n    - a/devproxyrc.json\n  <<: *base\n<<: *mid\n")]
    // merging multiple mappings, of which later ones override earlier ones
    [InlineData("x: &x\n  include:\n    - b/devproxyrc.json\n    - b/devproxyrc.json\ny: &y\n  include:\n    - a/devproxyrc.json\n<<: [*x, *y]\n")]
    [InlineData("x: &x\n  include: []\ny: &y\n  include:\n    - a/devproxyrc.json\nmid: &mid\n  <<: [*x, *y]\n<<: *mid\n")]
    public void ExplicitYamlSequenceReplacesMergedSequence(string rootConfig)
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [] }""");
        _ = WriteFile("b/devproxyrc.json", """{ "plugins": [] }""");
        var rootConfigFile = WriteFile("devproxyrc.yaml", rootConfig);

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Equal([Path.Combine(_tempDir, "a", "devproxyrc.json")],
            ConfigComposition.GetIncludePaths(configuration, rootConfigFile).Select(Path.GetFullPath));
    }

    [Theory]
    [InlineData("devproxyrc.json", """{ "include": ["a/devproxyrc.json"], "watchPids": [] }""")]
    [InlineData("devproxyrc.json", """{ "include": ["a/devproxyrc.json"], "watchPids": null }""")]
    [InlineData("devproxyrc.yaml", "include:\n  - a/devproxyrc.json\nwatchPids: []\n")]
    [InlineData("devproxyrc.yaml", "defaults: &defaults\n  watchPids: []\n<<: *defaults\ninclude:\n  - a/devproxyrc.json\n")]
    [InlineData("devproxyrc.json", """{ "include": ["a/devproxyrc.json"], "watchPids": {} }""")]
    [InlineData("devproxyrc.yaml", "include:\n  - a/devproxyrc.json\nwatchPids: {}\n")]
    public void LetsRootClearIncludedSettings(string rootFileName, string rootConfig)
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [], "watchPids": [1234] }""");
        var rootConfigFile = WriteFile(rootFileName, rootConfig);

        var configuration = BuildConfiguration(rootConfigFile);

        Assert.Null(configuration["watchPids:0"]);
    }

    [Theory]
    [InlineData("""{ "include": ["missing.json"] }""", "not found")]
    [InlineData("""{ "include": ["a/devproxyrc.json", "a/../a/devproxyrc.json"] }""", "more than once")]
    [InlineData("""{ "include": ["nested/devproxyrc.json"] }""", "can't include other config files")]
    [InlineData("""{ "include": "a/devproxyrc.json" }""", "must be an array")]
    public void RejectsInvalidIncludes(string rootConfig, string expectedMessage)
    {
        _ = WriteFile("a/devproxyrc.json", """{ "plugins": [] }""");
        _ = WriteFile("nested/devproxyrc.json", """{ "include": ["../a/devproxyrc.json"], "plugins": [] }""");
        var rootConfigFile = WriteFile("devproxyrc.json", rootConfig);

        var ex = Assert.Throws<InvalidOperationException>(() => BuildConfiguration(rootConfigFile));

        Assert.Contains(expectedMessage, ex.Message, StringComparison.Ordinal);
    }

    private string WriteFile(string relativePath, string contents)
    {
        var path = Path.GetFullPath(Path.Combine(_tempDir, relativePath));
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }

    private static DevProxyConfigOptions GetOptions(string configFile)
    {
        var options = new DevProxyConfigOptions();
        options.ParseOptions(["--config-file", configFile]);
        return options;
    }

    private static ConfigurationManager BuildConfiguration(string configFile)
    {
        var configuration = new ConfigurationManager();
        _ = configuration.ConfigureDevProxyConfig(GetOptions(configFile));
        return configuration;
    }

    private static ServiceProvider BuildPlugins(string configFile)
    {
        var configuration = BuildConfiguration(configFile);
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(new HttpClient())
            .AddSingleton<IConfigurationRoot>(configuration)
            .AddSingleton<IProxyConfiguration>(new ProxyConfiguration(configuration));
        _ = services.AddPlugins(configuration, GetOptions(configFile));
        return services.BuildServiceProvider();
    }

    private static bool Watches(IPlugin plugin, string url)
    {
        var urlsToWatch = (ISet<UrlToWatch>)typeof(BasePlugin)
            .GetProperty("UrlsToWatch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(plugin)!;
        return urlsToWatch.Any(u => !u.Exclude && u.Url.IsMatch(url));
    }

    // plugins are loaded in their own load context, so their types can only
    // be accessed through reflection
    private static T GetConfigurationValue<T>(IPlugin plugin, string propertyName)
    {
        var configuration = plugin.GetType().GetProperty("Configuration")!.GetValue(plugin)!;
        return (T)configuration.GetType().GetProperty(propertyName)!.GetValue(configuration)!;
    }

    private static string CopyPluginAssembly()
    {
        var pluginAssembly = typeof(DevProxy.Plugins.Behavior.LatencyPlugin).Assembly.Location;
        var pluginsDir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "composition-test-plugins")).FullName;
        var pluginPath = Path.Combine(pluginsDir, Path.GetFileName(pluginAssembly));
        File.Copy(pluginAssembly, pluginPath, overwrite: true);
        return pluginPath;
    }
}
