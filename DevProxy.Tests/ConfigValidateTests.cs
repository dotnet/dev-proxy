// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Commands;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace DevProxy.Tests;

public sealed class ConfigValidateTests : IDisposable
{
    private const string SectionSchemaUrl = "https://example.com/schemas/v0.0.0/plugin.schema.json";
    private const string SectionSchema = """
        {
          "type": "object",
          "properties": {
            "rate": { "type": "integer" }
          }
        }
        """;

    // JSON string with the path to a plugin assembly copied without its
    // deps.json so that, like in Dev Proxy, shared assemblies resolve from the
    // default context. Kept outside the per-test directory because loading
    // the plugin locks the file on Windows.
    private static readonly string RealPluginPath = JsonSerializer.Serialize(CopyPluginAssembly());

    private readonly string _tempDir = Directory.CreateTempSubdirectory("devproxy-validate-tests").FullName;

    public void Dispose() => Directory.Delete(_tempDir, true);

    [Fact]
    public async Task AcceptsValidConfiguration()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": { "$schema": "{{SectionSchemaUrl}}", "rate": 1 }
            }
            """);

        Assert.Equal(0, exitCode);
        Assert.True(result.GetProperty("valid").GetBoolean());
        Assert.Empty(GetPaths(result, "errors"));
        Assert.DoesNotContain(GetPaths(result, "warnings"), p => p.StartsWith("plugins", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "urlsToWatch": [] }""")]
    [InlineData("""{ "plugins": [], "urlsToWatch": [] }""")]
    [InlineData("""{ "plugins": [ { "name": "LatencyPlugin", "enabled": false, "pluginPath": "missing.dll" } ], "urlsToWatch": [] }""")]
    public async Task AcceptsConfigurationWithoutEnabledPlugins(string config)
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync(config);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
        Assert.Contains("plugins", GetPaths(result, "warnings"));
    }

    [Fact]
    public async Task RejectsPluginsThatAreNotAnArray()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync("""{ "plugins": {}, "urlsToWatch": [] }""");

        Assert.Equal(2, exitCode);
        Assert.Contains("plugins", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsPluginWithoutUrlsToWatch()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "urlsToWatch": ["https://api.example.com/*"] },
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} },
                { "name": "Disabled", "enabled": false, "pluginPath": "plugin.dll" }
              ]
            }
            """);

        var warningPaths = GetPaths(result, "warnings");
        Assert.DoesNotContain("plugins[0].urlsToWatch", warningPaths);
        Assert.Contains("plugins[1].urlsToWatch", warningPaths);
        Assert.DoesNotContain("plugins[2].urlsToWatch", warningPaths);
        Assert.Equal(0, exitCode);
        Assert.True(result.GetProperty("valid").GetBoolean());
    }

    [Fact]
    public async Task WarnsWhenRetryAfterPluginIsNotFirst()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "plugins": [
                { "name": "RetryAfterPlugin", "enabled": false, "pluginPath": {{RealPluginPath}} },
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} },
                { "name": "RetryAfterPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        var warning = Assert.Single(result.GetProperty("warnings").EnumerateArray(),
            w => w.GetProperty("path").GetString() == "plugins[2]");
        Assert.Contains("RetryAfterPlugin comes after LatencyPlugin", warning.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, exitCode);
        Assert.True(result.GetProperty("valid").GetBoolean());
    }

    [Fact]
    public async Task DoesNotReportPluginUrlsWhenGlobalUrlsConfigured()
    {
        var result = await ValidateAsync("""
            {
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll" }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.DoesNotContain("plugins[0].urlsToWatch", GetPaths(result, "warnings"));
    }

    [Theory]
    [InlineData("0.0.1")]
    [InlineData("latest")]
    public async Task ReportsUnsatisfiedOrInvalidRequiredVersion(string requiredVersion)
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "requiredVersion": "{{requiredVersion}}",
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.Contains("requiredVersion", GetPaths(result, "errors"));
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public async Task AcceptsSatisfiedRequiredVersion()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "requiredVersion": ">=0.0.1",
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.DoesNotContain("requiredVersion", GetPaths(result, "errors"));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task ReportsMissingConfigSection()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "missing" }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.Contains("plugins[0].configSection", GetPaths(result, "warnings"));
        Assert.Equal(0, exitCode);
        Assert.True(result.GetProperty("valid").GetBoolean());
    }

    [Fact]
    public async Task ResolvesConfigSectionWithColonInPropertyName()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "parent:settings" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "parent:settings": { "$schema": "{{SectionSchemaUrl}}", "rate": "high" }
            }
            """);

        Assert.DoesNotContain("plugins[0].configSection", GetPaths(result, "warnings"));
        Assert.Contains("parent:settings", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ValidatesConfigSectionWithSchemaFromRootColonKey()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection:$schema": "{{SectionSchemaUrl}}",
              "mySection": { "rate": "high" }
            }
            """);

        Assert.Contains("mySection", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsNonObjectConfigSectionRejectedBySchema()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": [],
              "mySection:$schema": "{{SectionSchemaUrl}}"
            }
            """);

        Assert.False(result.GetProperty("valid").GetBoolean());
        Assert.Contains("mySection", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ResolvesEnvironmentPlaceholdersInPluginSettings()
    {
        var result = await ValidateAsync($$"""
            {
              "env": { "SECTION": "mySection", "SCHEMA_URL": "{{SectionSchemaUrl}}" },
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "${SECTION}" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": { "$schema": "${SCHEMA_URL}", "rate": "high" }
            }
            """);

        Assert.DoesNotContain("plugins[0].configSection", GetPaths(result, "warnings"));
        Assert.Contains("mySection", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ResolvesEnvironmentPlaceholderInValidateSchemas()
    {
        var result = await ValidateAsync($$"""
            {
              "env": { "SCHEMA_CHECKS": "false" },
              "validateSchemas": "${SCHEMA_CHECKS}",
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": { "$schema": "{{SectionSchemaUrl}}", "rate": "high" }
            }
            """);

        Assert.DoesNotContain("mySection", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsInvalidPluginConfigSection()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": { "$schema": "{{SectionSchemaUrl}}", "rate": "high" }
            }
            """);

        Assert.Contains("mySection", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task WarnsWhenPluginConfigSectionSchemaUnavailable()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": { "$schema": "https://example.com/missing.schema.json", "rate": "high" }
            }
            """);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
        Assert.Contains("mySection.$schema", GetPaths(result, "warnings"));
    }

    [Fact]
    public async Task SkipsPluginConfigSectionValidationWhenSchemaValidationDisabled()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "ValidateSchemas": "False",
              "mySection": { "$schema": "{{SectionSchemaUrl}}", "rate": "high" }
            }
            """);

        Assert.DoesNotContain("mySection", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ResolvesConfigSectionCaseInsensitivelyWithColonPath()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "Name": "Plugin", "Enabled": true, "pluginPath": "plugin.dll", "ConfigSection": "Parent:MySection", "UrlsToWatch": ["https://api.example.com/*"] }
              ],
              "parent": { "mysection": { "$Schema": "{{SectionSchemaUrl}}", "rate": "high" } }
            }
            """);

        Assert.DoesNotContain("plugins[0].configSection", GetPaths(result, "warnings"));
        Assert.DoesNotContain("plugins[0].urlsToWatch", GetPaths(result, "warnings"));
        Assert.Contains("Parent:MySection", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ResolvesConfigSectionWithArrayIndex()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "profiles:1:settings" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "profiles": [{}, { "settings": { "$schema": "{{SectionSchemaUrl}}", "rate": "high" } }]
            }
            """);

        Assert.DoesNotContain("plugins[0].configSection", GetPaths(result, "warnings"));
        Assert.Contains("profiles:1:settings", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsNonStringConfigSectionSchema()
    {
        var result = await ValidateAsync("""
            {
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": { "$schema": 42 }
            }
            """);

        Assert.Contains("mySection.$schema", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsNonObjectRoot()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync("[]");

        Assert.Equal(2, exitCode);
        Assert.Contains("configFile", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsNonStringSchema()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            {
              "$schema": 42,
              "plugins": [{ "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll" }],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.Equal(2, exitCode);
        Assert.Contains("$schema", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task TreatsNullSchemaAsAbsent()
    {
        var result = await ValidateAsync("""
            {
              "$schema": null,
              "plugins": [{ "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll" }],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.DoesNotContain("$schema", GetPaths(result, "errors"));
        Assert.Contains("$schema", GetPaths(result, "warnings"));
    }

    [Fact]
    public async Task TreatsWhitespaceConfigSectionSchemaAsAbsent()
    {
        var result = await ValidateAsync("""
            {
              "plugins": [
                { "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll", "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": { "$schema": "  " }
            }
            """);

        Assert.DoesNotContain(GetPaths(result, "errors"), p => p.StartsWith("mySection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportsDuplicateConfigurationKeys()
    {
        var result = await ValidateAsync("""
            {
              "plugins": [{ "name": "Plugin", "enabled": true, "pluginPath": "plugin.dll" }],
              "urlsToWatch": ["https://a.example.com/*"],
              "UrlsToWatch": ["https://b.example.com/*"]
            }
            """);

        Assert.Contains("configFile", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task AcceptsCaseInsensitiveKeyCollisionsInYaml()
    {
        var result = await ValidateAsync("""
            plugins:
              - name: Plugin
                enabled: true
                pluginPath: plugin.dll
            urlsToWatch:
              - https://api.example.com/*
            rate: 1
            Rate: 2
            """, "devproxyrc.yaml");

        Assert.DoesNotContain("configFile", GetPaths(result, "errors"));
    }

    [Theory]
    [InlineData(new[] { "validate" }, true)]
    [InlineData(new[] { "config", "validate" }, true)]
    [InlineData(new[] { "validate", "--output", "json" }, true)]
    [InlineData(new[] { "config", "validate", "--output=json" }, true)]
    [InlineData(new[] { "--output", "json", "validate" }, false)]
    [InlineData(new[] { "validate", "--help" }, false)]
    [InlineData(new[] { "config", "get", "validate" }, false)]
    [InlineData(new[] { "--config-file", "validate" }, false)]
    [InlineData(new[] { "config", "--output", "json", "validate" }, true)]
    [InlineData(new[] { "config", "--no-color", "--log-level:Warning", "validate" }, true)]
    [InlineData(new[] { "config", "--output", "validate" }, false)]
    public void DetectsValidateInvocation(string[] args, bool expected) =>
        Assert.Equal(expected, DevProxyCommand.IsValidateInvocation(args));

    [Theory]
    [InlineData(new[] { "validate", "--config-file=my.json" }, "my.json")]
    [InlineData(new[] { "config", "validate", "--output", "json", "-c", "my.json" }, "my.json")]
    [InlineData(new[] { "config", "--output", "json", "validate", "-c", "my.json" }, "my.json")]
    public void ParsesValidateArgs(string[] args, string expectedConfigFile)
    {
        var parseResult = ConfigCommand.ParseValidateArgs(args, out var configFileOptions, out _);

        Assert.Empty(parseResult.Errors);
        Assert.Contains(expectedConfigFile, configFileOptions.Select(o => parseResult.GetValue(o)));
    }

    [Fact]
    public void ReportsParseErrorForMissingConfigFileValue()
    {
        var parseResult = ConfigCommand.ParseValidateArgs(["validate", "-c"], out _, out _);

        Assert.NotEmpty(parseResult.Errors);
    }

    [Fact]
    public async Task AcceptsComposedConfiguration()
    {
        WriteIncludedConfig("github/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "latency" }
              ],
              "urlsToWatch": ["https://api.github.com/*"],
              "latency": { "$schema": "{{SectionSchemaUrl}}", "rate": 1 }
            }
            """);
        WriteIncludedConfig("stripe/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "latency" }
              ],
              "urlsToWatch": ["https://api.stripe.com/*"],
              "latency": { "$schema": "{{SectionSchemaUrl}}", "rate": 2 }
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            {
              "include": ["github/devproxyrc.json", "stripe/devproxyrc.json"]
            }
            """);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
        Assert.DoesNotContain(GetPaths(result, "warnings"), p => !p.EndsWith("$schema", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportsIncludedConfigErrorsWithTheirSource()
    {
        var includedConfig = WriteIncludedConfig("api/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "latency" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "latency": { "$schema": "{{SectionSchemaUrl}}", "rate": "fast" }
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""{ "include": ["api/devproxyrc.json"] }""");

        Assert.Equal(2, exitCode);
        var error = Assert.Single(result.GetProperty("errors").EnumerateArray());
        Assert.StartsWith("latency", error.GetProperty("path").GetString(), StringComparison.Ordinal);
        Assert.Equal(includedConfig, error.GetProperty("source").GetString());
    }

    [Fact]
    public async Task ResolvesIncludedPluginPathsWithRootEnv()
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", """
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": "${DEVPROXY_TEST_PLUGIN_PATH}" }],
              "urlsToWatch": ["https://api.contoso.com/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            { "include": ["a/devproxyrc.json"], "env": { "DEVPROXY_TEST_PLUGIN_PATH": {{RealPluginPath}} } }
            """);

        Assert.Equal(0, exitCode);
        Assert.Empty(result.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public async Task DoesNotResolveIncludedPluginPathsWithEnvFromOtherIncludes()
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", $$"""
            { "env": { "DEVPROXY_TEST_PLUGIN_PATH": {{RealPluginPath}} } }
            """);
        _ = WriteIncludedConfig("b/devproxyrc.json", """
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": "${DEVPROXY_TEST_PLUGIN_PATH}" }],
              "urlsToWatch": ["https://api.contoso.com/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""");

        Assert.NotEqual(0, exitCode);
        Assert.NotEmpty(result.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public async Task WarnsAboutUnresolvedPlaceholdersInRootAndIncludedConfigs()
    {
        var includedConfigFile = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://${DEVPROXY_TEST_UNSET_INCLUDE_HOST}/*", "https://${DEVPROXY_TEST_ROOT_HOST}/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            {
              "include": ["a/devproxyrc.json"],
              "env": { "DEVPROXY_TEST_ROOT_HOST": "api.contoso.com" },
              "urlsToWatch": ["https://${DEVPROXY_TEST_UNSET_ROOT_HOST}/*"]
            }
            """);

        Assert.Equal(0, exitCode);
        var warnings = result.GetProperty("warnings").EnumerateArray()
            .Where(w => w.GetProperty("path").GetString() == "env")
            .Select(w => (Source: w.TryGetProperty("source", out var source) ? source.GetString() : null, Message: w.GetProperty("message").GetString()!))
            .ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Source is null && w.Message.Contains("DEVPROXY_TEST_UNSET_ROOT_HOST", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Source == includedConfigFile && w.Message.Contains("DEVPROXY_TEST_UNSET_INCLUDE_HOST", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://b.example/*")]
    [InlineData("http://b.example/items/*")]
    [InlineData("ws://b.example/*")]
    public async Task DoesNotWarnAboutExcludedUrlsThatAnEarlierEntryWatches(string rootUrl)
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["!http://b.example/*", "http://a.example/*"]
            }
            """);
        _ = WriteIncludedConfig("b/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["http://b.example/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            { "include": ["a/devproxyrc.json", "b/devproxyrc.json"], "urlsToWatch": ["{{rootUrl}}"] }
            """);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain(result.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("path").GetString() == "urlsToWatch");
    }

    [Fact]
    public async Task DoesNotWarnAboutExcludedUrlsThatOverlapWithAnEarlierWildcardEntry()
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["!http://b.example/*", "http://a.example/*"]
            }
            """);
        _ = WriteIncludedConfig("b/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["http://b.example/*/items"]
            }
            """);

        // http://b.example/private/items matches the root entry and the second include
        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            { "include": ["a/devproxyrc.json", "b/devproxyrc.json"], "urlsToWatch": ["http://*.example/private/*"] }
            """);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain(result.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("path").GetString() == "urlsToWatch");
    }

    [Theory]
    [InlineData("!ws://b.example/*", "http://b.example/*")]
    [InlineData("!https://b.example/*", "wss://b.example/*")]
    public async Task WarnsAboutUrlsShadowedByAnExclusionWithAnotherWebSocketScheme(string exclusion, string url)
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["{{exclusion}}", "http://a.example/*"]
            }
            """);
        var second = WriteIncludedConfig("b/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["{{url}}"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            { "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }
            """);

        Assert.Equal(0, exitCode);
        var warning = Assert.Single(result.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("path").GetString() == "urlsToWatch");
        Assert.Equal(second, warning.GetProperty("source").GetString());
        Assert.Contains(exclusion, warning.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsStackedUrlsAndWarnsAboutUrlsShadowedByAnotherFile()
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["!https://api.stripe.com/*", "https://api.contoso.com/*"]
            }
            """);
        var second = WriteIncludedConfig("b/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://api.stripe.com/v1/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            { "include": ["a/devproxyrc.json", "b/devproxyrc.json"], "urlsToWatch": ["https://api.fabrikam.com/*"] }
            """);

        Assert.Equal(0, exitCode);
        Assert.Equal(
            ["https://api.fabrikam.com/*", "!https://api.stripe.com/*", "https://api.contoso.com/*", "https://api.stripe.com/v1/*"],
            result.GetProperty("urlsToWatch").EnumerateArray().Select(u => u.GetString()));
        var warning = Assert.Single(result.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("path").GetString() == "urlsToWatch");
        Assert.Equal(second, warning.GetProperty("source").GetString());
        Assert.Contains("!https://api.stripe.com/*", warning.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolvesEnvironmentPlaceholdersWhenWarningAboutShadowedUrls()
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["!https://${API_HOST}/*", "https://api.contoso.com/*"]
            }
            """);
        var second = WriteIncludedConfig("b/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://api.stripe.com/v1/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            { "include": ["a/devproxyrc.json", "b/devproxyrc.json"], "env": { "API_HOST": "api.stripe.com" } }
            """);

        Assert.Equal(0, exitCode);
        Assert.Contains("!https://api.stripe.com/*", result.GetProperty("urlsToWatch").EnumerateArray().Select(u => u.GetString()));
        var warning = Assert.Single(result.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("path").GetString() == "urlsToWatch");
        Assert.Equal(second, warning.GetProperty("source").GetString());
    }

    [Fact]
    public async Task ChecksIncludedRequiredVersionUnlessRootOverridesIt()
    {
        var included = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "requiredVersion": "0.0.1",
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://a.example.com/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""{ "include": ["a/devproxyrc.json"] }""");

        Assert.Equal(2, exitCode);
        var error = Assert.Single(result.GetProperty("errors").EnumerateArray());
        Assert.Equal("requiredVersion", error.GetProperty("path").GetString());
        Assert.Equal(included, error.GetProperty("source").GetString());

        (exitCode, result) = await ValidateWithExitCodeAsync("""
            { "include": ["a/devproxyrc.json"], "requiredVersion": ">=0.0.1" }
            """);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
    }

    [Fact]
    public async Task StacksUrlsOfEnabledPluginsAfterTheUrlsOfTheirConfigFile()
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "urlsToWatch": ["https://api.fabrikam.com/*"] },
                { "name": "LatencyPlugin", "enabled": false, "pluginPath": {{RealPluginPath}}, "urlsToWatch": ["https://api.northwind.com/*"] }
              ],
              "urlsToWatch": ["!https://api.stripe.com/*"]
            }
            """);
        _ = WriteIncludedConfig("b/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://api.stripe.com/v1/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "include": ["a/devproxyrc.json", "b/devproxyrc.json"],
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "urlsToWatch": ["https://api.stripe.com/*"] }],
              "urlsToWatch": ["https://api.contoso.com/*"]
            }
            """);

        Assert.Equal(0, exitCode);
        Assert.Equal(
            ["https://api.contoso.com/*", "https://api.stripe.com/*", "!https://api.stripe.com/*", "https://api.fabrikam.com/*", "https://api.stripe.com/v1/*"],
            result.GetProperty("urlsToWatch").EnumerateArray().Select(u => u.GetString()));
        Assert.DoesNotContain(result.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("path").GetString() == "urlsToWatch");
    }

    [Fact]
    public async Task ValidatesIncludedPluginSettingsWithRootValidateSchemas()
    {
        WriteIncludedConfig("api/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "latency" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "latency": { "$schema": "{{SectionSchemaUrl}}", "rate": "fast" }
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""{ "include": ["api/devproxyrc.json"], "validateSchemas": false }""");

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsConflictingIncludedSettingsUnlessRootSetsThem()
    {
        var first = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://a.example.com/*"],
              "logLevel": "debug"
            }
            """);
        var second = WriteIncludedConfig("b/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://b.example.com/*"],
              "logLevel": "error"
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""{ "include": ["a/devproxyrc.json", "b/devproxyrc.json"] }""");

        Assert.Equal(2, exitCode);
        var error = Assert.Single(result.GetProperty("errors").EnumerateArray());
        Assert.Equal("logLevel", error.GetProperty("path").GetString());
        Assert.Contains(first, error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains(second, error.GetProperty("message").GetString(), StringComparison.Ordinal);

        (exitCode, result) = await ValidateWithExitCodeAsync("""
            { "include": ["a/devproxyrc.json", "b/devproxyrc.json"], "logLevel": "information" }
            """);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
    }

    [Theory]
    [InlineData("""{ "include": ["missing.json"] }""")]
    [InlineData("""{ "include": ["nested/devproxyrc.json"] }""")]
    public async Task ReportsInvalidIncludes(string config)
    {
        WriteIncludedConfig("nested/devproxyrc.json", """{ "include": ["../other.json"], "plugins": [] }""");

        var (exitCode, result) = await ValidateWithExitCodeAsync(config);

        Assert.Equal(2, exitCode);
        Assert.Contains(GetPaths(result, "errors"), p => p.StartsWith("include", StringComparison.Ordinal));
    }

    private string WriteIncludedConfig(string relativePath, string config)
    {
        var path = Path.GetFullPath(Path.Combine(_tempDir, relativePath));
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, config);
        return path;
    }

    private async Task<JsonElement> ValidateAsync(string config, string fileName = "devproxyrc.json") =>
        (await ValidateWithExitCodeAsync(config, fileName)).Result;

    private async Task<(int ExitCode, JsonElement Result)> ValidateWithExitCodeAsync(string config, string fileName = "devproxyrc.json")
    {
        var configFile = Path.Combine(_tempDir, fileName);
        await File.WriteAllTextAsync(configFile, config);

        var logger = new CapturingLogger();
        using var httpClient = new HttpClient(new SchemaHandler());
        var exitCode = await ConfigCommand.ValidateConfigCoreAsync(configFile, true, httpClient, logger, CancellationToken.None);

        var json = Assert.Single(logger.Messages);
        using var doc = JsonDocument.Parse(json);
        return (exitCode, doc.RootElement.Clone());
    }

    private static string CopyPluginAssembly()
    {
        var pluginAssembly = typeof(DevProxy.Plugins.Behavior.LatencyPlugin).Assembly.Location;
        var pluginsDir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "validate-test-plugins")).FullName;
        var pluginPath = Path.Combine(pluginsDir, Path.GetFileName(pluginAssembly));
        File.Copy(pluginAssembly, pluginPath, overwrite: true);
        return pluginPath;
    }

    private static List<string> GetPaths(JsonElement result, string property) =>
        [.. result.GetProperty(property).EnumerateArray().Select(e => e.GetProperty("path").GetString()!)];

    private sealed class SchemaHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri?.ToString() == SectionSchemaUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SectionSchema, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Information)
            {
                Messages.Add(formatter(state, exception));
            }
        }
    }
}
