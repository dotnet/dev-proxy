// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using DevProxy.Commands;
using DevProxy.Proxy;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace DevProxy.Tests;

public sealed class ConfigValidateTests : IDisposable
{
    private const string SectionSchemaUrl = "https://example.com/schemas/v0.0.0/plugin.schema.json";
    private const string RootSchemaUrl = "https://example.com/schemas/v0.0.0/rc.schema.json";
    // a project's config schema that's stricter than the plugin's schema
    private const string RootSchema = """
        {
          "type": "object",
          "properties": {
            "plugins": {
              "type": "array",
              "items": { "properties": { "config": { "properties": { "rate": { "type": "integer", "maximum": 5 } } } } }
            }
          }
        }
        """;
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
    // the plugin locks the file on Windows. Uses ~appFolder, which is portable,
    // so that tests don't report the plugin path as machine-specific.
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
    public async Task AcceptsInlinePluginConfig()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "$schema": "{{SectionSchemaUrl}}", "rate": 1 } }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
        // the test schema's version doesn't match Dev Proxy's
        Assert.Equal(["plugins[0].config.$schema"], GetPaths(result, "warnings").Where(p => p.StartsWith("plugins", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ValidatesInlineConfigOfBuiltInPluginWithoutSchema()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "GenericRandomErrorPlugin", "pluginPath": {{RealPluginPath}}, "config": { "errorsFile": "errors.json", "rate": "high" } }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.Contains("plugins[0].config", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ValidatesInlineConfigOfBuiltInPluginWithConfigSchema()
    {
        var schemaUrl = $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{ProxyUtils.NormalizeVersion(ProxyUtils.ProductVersion)}/rc.schema.json";
        var result = await ValidateAsync($$"""
            {
              "$schema": "{{schemaUrl}}",
              "plugins": [
                { "name": "GenericRandomErrorPlugin", "config": { "errorsFile": "errors.json", "rate": "high" } }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        var errors = GetMessages(result, "errors");
        Assert.Contains(errors, e => e.Path == "schema" && e.Message.Contains("plugins[0].config.rate", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Path == "plugins[0].config");
    }

    [Fact]
    public async Task ReportsConfigSchemaErrorsInInlineConfigThatThePluginSchemaDoesNotReport()
    {
        var result = await ValidateAsync($$"""
            {
              "$schema": "{{RootSchemaUrl}}",
              "plugins": [
                { "name": "GenericRandomErrorPlugin", "pluginPath": {{RealPluginPath}}, "config": { "errorsFile": "errors.json", "rate": 50 } },
                { "name": "GenericRandomErrorPlugin", "pluginPath": {{RealPluginPath}}, "config": { "errorsFile": "errors.json", "rate": "high" } }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        var errors = GetMessages(result, "errors");
        // only the project's schema limits the rate to 5
        Assert.Contains(errors, e => e.Path == "schema" && e.Message.Contains("plugins[0].config.rate", StringComparison.Ordinal));
        // both schemas report the invalid type, which is reported once
        Assert.Single(errors, e => e.Path == "plugins[1].config" || e.Message.Contains("plugins[1].config", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcceptsPlaceholderForNonStringValueInInlinePluginConfig()
    {
        var schemaUrl = $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{ProxyUtils.NormalizeVersion(ProxyUtils.ProductVersion)}/rc.schema.json";
        var result = await ValidateAsync($$"""
            {
              "$schema": "{{schemaUrl}}",
              "plugins": [
                { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "minMs": "${MIN_DELAY}", "maxMs": 100 } }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.DoesNotContain(GetMessages(result, "errors"), e => e.Path == "schema" || e.Path.StartsWith("plugins", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SkipsInlinePluginConfigChecksOfConfigSchemaWhenSchemaValidationIsDisabled()
    {
        var schemaUrl = $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{ProxyUtils.NormalizeVersion(ProxyUtils.ProductVersion)}/rc.schema.json";
        var result = await ValidateAsync($$"""
            {
              "$schema": "{{schemaUrl}}",
              "validateSchemas": false,
              "plugins": [
                { "name": "GenericRandomErrorPlugin", "config": { "errorsFile": "errors.json", "rate": "high" } }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.DoesNotContain(GetMessages(result, "errors"), e => e.Message.Contains("plugins[0].config", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\"high\"", "String")]
    [InlineData("[]", "Array")]
    [InlineData("null", "Null")]
    public async Task ReportsInlinePluginConfigThatIsNotAnObject(string config, string kind)
    {
        var schemaUrl = $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{ProxyUtils.NormalizeVersion(ProxyUtils.ProductVersion)}/rc.schema.json";
        var result = await ValidateAsync($$"""
            {
              "$schema": "{{schemaUrl}}",
              "plugins": [
                { "name": "Plugin", "pluginPath": "plugin.dll", "enabled": false, "config": {{config}} }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        // reported once, not also by the config schema
        var error = Assert.Single(GetMessages(result, "errors"), e => e.Path == "plugins[0].config" || e.Message.Contains("plugins[0].config", StringComparison.Ordinal));
        Assert.Equal("plugins[0].config", error.Path);
        Assert.Equal($"Expected an object but got {kind}", error.Message);
    }

    [Theory]
    [InlineData(false, "{}", "Object")]
    [InlineData(true, "{}", "Object")]
    [InlineData(false, "null", "Null")]
    [InlineData(true, "null", "Null")]
    public async Task ReportsPluginPathThatIsNotAString(bool withSchema, string pluginPath, string kind)
    {
        var schemaUrl = $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{ProxyUtils.NormalizeVersion(ProxyUtils.ProductVersion)}/rc.schema.json";
        var result = await ValidateAsync($$"""
            {
              {{(withSchema ? $"\"$schema\": \"{schemaUrl}\"," : "")}}
              "plugins": [
                { "name": "LatencyPlugin", "pluginPath": {{pluginPath}} }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        // reported once, not also by the config schema
        var error = Assert.Single(GetMessages(result, "errors"), e => e.Path == "plugins[0].pluginPath" || e.Message.Contains("pluginPath", StringComparison.Ordinal));
        Assert.Equal("plugins[0].pluginPath", error.Path);
        Assert.Equal($"Expected a string but got {kind}", error.Message);
    }

    [Fact]
    public async Task ReportsInvalidInlinePluginConfig()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "Plugin", "pluginPath": "plugin.dll", "config": { "$schema": "{{SectionSchemaUrl}}", "rate": "high" } }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.Contains("plugins[0].config", GetPaths(result, "errors"));
    }

    [Theory]
    [InlineData("\"mySection\"", true, false)]
    [InlineData("\"\"", true, false)]
    [InlineData("null", true, false)]
    [InlineData("\"mySection\"", false, false)]
    [InlineData("\"\"", true, true)]
    [InlineData("\"mySection\"", false, true)]
    public async Task ReportsPluginWithBothConfigAndConfigSection(string configSection, bool enabled, bool withConfigSchema)
    {
        var schema = withConfigSchema
            ? $"\"$schema\": \"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{ProxyUtils.NormalizeVersion(ProxyUtils.ProductVersion)}/rc.schema.json\","
            : string.Empty;
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              {{schema}}
              "plugins": [
                { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "enabled": {{(enabled ? "true" : "false")}}, "config": {}, "configSection": {{configSection}} }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": {}
            }
            """);

        Assert.Equal(2, exitCode);
        var error = Assert.Single(GetMessages(result, "errors"));
        Assert.Equal("plugins[0]", error.Path);
        Assert.Contains("'config' and 'configSection'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsPluginWithConfigAndConfigSectionFromRootKey()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": {} }
              ],
              "plugins:0:configSection": "mySection",
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": {}
            }
            """);

        var error = Assert.Single(GetMessages(result, "errors"));
        Assert.Equal("plugins[0]", error.Path);
        Assert.Contains("'config' and 'configSection'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidatesInlinePluginConfigFromRootKey()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}} }
              ],
              "plugins:0:config": { "minMs": -1 },
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.Contains("plugins[0].config", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ValidatesInlinePluginConfigCombinedFromNestedAndRootKeys()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "maxMs": 10 } }
              ],
              "plugins:0:config:minMs": -1,
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.Contains(GetMessages(result, "errors"), e => e.Path == "plugins[0].config" && e.Message.Contains("minMs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UsesBuiltInPluginsAssemblyWhenPluginPathIsOmitted()
    {
        var result = await ValidateAsync("""
            {
              "plugins": [ { "name": "LatencyPlugin" } ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        // the tests don't ship the built-in plugins assembly
        var error = Assert.Single(GetMessages(result, "errors"));
        Assert.Equal("plugins[0].pluginPath", error.Path);
        Assert.EndsWith($"plugins{Path.DirectorySeparatorChar}DevProxy.Plugins.dll' not found", error.Message, StringComparison.Ordinal);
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
    public async Task ValidatesConfigSectionCombinedWithRootKeysLikeTheBoundSection()
    {
        // like IConfiguration, which binds the empty array and the $schema key as an object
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

        Assert.DoesNotContain(GetMessages(result, "errors"), e => e.Path == "mySection" && e.Message.Contains("Array", StringComparison.Ordinal));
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

    [Fact]
    public async Task MergesInlinePluginConfigFromYamlMergeKeysLikeStartup()
    {
        var result = await ValidateAsync($$"""
            x-base: &base
              name: GenericRandomErrorPlugin
              pluginPath: {{RealPluginPath}}
              config:
                errorsFile: errors.json
            plugins:
              - <<: *base
                config:
                  rate: 50
            urlsToWatch:
              - https://api.example.com/*
            """, "devproxyrc.yaml");

        Assert.DoesNotContain(GetMessages(result, "errors"), e => e.Path.StartsWith("plugins", StringComparison.Ordinal) || e.Message.Contains("errorsFile", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadsYamlYesAndNoShorthandsInInlinePluginConfigAsBooleansLikeStartup()
    {
        var result = await ValidateAsync($$"""
            plugins:
              - name: MockResponsePlugin
                pluginPath: {{RealPluginPath}}
                config:
                  blockUnmockedRequests: y
            urlsToWatch:
              - https://api.example.com/*
            """, "devproxyrc.yaml");

        Assert.DoesNotContain(GetMessages(result, "errors"), e => e.Message.Contains("Boolean", StringComparison.Ordinal));
    }

    [Theory]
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
        var parseResult = ConfigCommand.ParseValidateArgs(args, out var configFileOptions, out _, out _);

        Assert.Empty(parseResult.Errors);
        Assert.Contains(expectedConfigFile, configFileOptions.Select(o => parseResult.GetValue(o)));
    }

    [Fact]
    public void ReportsParseErrorForMissingConfigFileValue()
    {
        var parseResult = ConfigCommand.ParseValidateArgs(["validate", "-c"], out _, out _, out _);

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
    public async Task ValidatesInlineConfigOfIncludedPlugins()
    {
        var includedConfig = WriteIncludedConfig("api/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "$schema": "{{SectionSchemaUrl}}", "rate": "fast" } },
                { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": {}, "configSection": "latency" }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""{ "include": ["api/devproxyrc.json"] }""");

        Assert.Equal(2, exitCode);
        var errors = result.GetProperty("errors").EnumerateArray()
            .Select(e => (Path: e.GetProperty("path").GetString()!, Source: e.GetProperty("source").GetString()))
            .ToList();
        Assert.Contains(errors, e => e.Path == "plugins[0].config" && e.Source == includedConfig);
        Assert.Contains(errors, e => e.Path == "plugins[1]" && e.Source == includedConfig);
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

    [Fact]
    public async Task WarnsAboutIncludedReporterBeforeRootReportingPlugin()
    {
        var includedConfigFile = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} },
                { "name": "JsonReporter", "enabled": true, "pluginPath": {{RealPluginPath}} }
              ],
              "urlsToWatch": ["https://api.contoso.com/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "include": ["a/devproxyrc.json"],
              "plugins": [{ "name": "ExecutionSummaryPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://api.fabrikam.com/*"]
            }
            """);

        Assert.Equal(0, exitCode);
        var warning = Assert.Single(result.GetProperty("warnings").EnumerateArray(),
            w => w.GetProperty("message").GetString()!.Contains("comes before", StringComparison.Ordinal));
        Assert.Equal("plugins[1]", warning.GetProperty("path").GetString());
        Assert.Equal(includedConfigFile, warning.GetProperty("source").GetString());
        Assert.Contains("ExecutionSummaryPlugin in the root config file", warning.GetProperty("message").GetString(), StringComparison.Ordinal);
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
    public async Task IgnoresLegacyRequiredVersionSettingInIncludedConfig()
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "requiredVersion": ">=99.0.0",
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://a.example.com/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""{ "include": ["a/devproxyrc.json"] }""", portable: true);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("requiredVersion", GetPaths(result, "errors"));
        Assert.DoesNotContain("requiredVersion", GetPaths(result, "warnings"));
    }

    [Fact]
    public async Task ReportsAbsoluteIncludePathAsMachineDependent()
    {
        var included = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://a.example.com/*"]
            }
            """);
        var config = $$"""{ "include": [{{JsonSerializer.Serialize(included)}}] }""";

        var (exitCode, result) = await ValidateWithExitCodeAsync(config);
        var (portableExitCode, portableResult) = await ValidateWithExitCodeAsync(config, portable: true);

        Assert.Equal(0, exitCode);
        Assert.Contains("include[0]", GetPaths(result, "warnings"));
        Assert.Equal(2, portableExitCode);
        Assert.Equal(["include[0]"], GetPaths(portableResult, "errors"));
    }

    [Fact]
    public async Task DoesNotReportIncludedGlobalSettingsThatRootOverrides()
    {
        _ = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "watchPids": [1234],
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://a.example.com/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync(
            """{ "include": ["a/devproxyrc.json"], "watchPids": [] }""", portable: true);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("watchPids", GetPaths(result, "warnings"));
    }

    [Fact]
    public async Task ReportsGlobalSettingsThatOnlyAnIncludeSetsWithTheirSource()
    {
        var included = WriteIncludedConfig("a/devproxyrc.json", $$"""
            {
              "watchPids": [1234],
              "plugins": [{ "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}} }],
              "urlsToWatch": ["https://a.example.com/*"]
            }
            """);

        var (exitCode, result) = await ValidateWithExitCodeAsync("""{ "include": ["a/devproxyrc.json"] }""", portable: true);

        Assert.Equal(2, exitCode);
        var error = Assert.Single(result.GetProperty("errors").EnumerateArray(), e => e.GetProperty("path").GetString() == "watchPids");
        Assert.Equal(included, error.GetProperty("source").GetString());
    }

    [Theory]
    [InlineData(new[] { "validate" }, false)]
    [InlineData(new[] { "validate", "--portable" }, true)]
    [InlineData(new[] { "config", "validate", "--portable", "-c", "my.json" }, true)]
    public void ParsesValidatePortableOption(string[] args, bool expected)
    {
        var parseResult = ConfigCommand.ParseValidateArgs(args, out _, out var portableOptions, out _);

        Assert.Empty(parseResult.Errors);
        Assert.Equal(expected, portableOptions.Any(parseResult.GetValue));
    }

    [Fact]
    public async Task AcceptsPortableProjectCopiedToAnotherFolder()
    {
        var project = CreatePortableProject(Path.Combine(_tempDir, "original"), "../specs/api.json");
        var copy = Path.Combine(_tempDir, "elsewhere", "copy");
        CopyDirectory(project, copy);

        var (exitCode, result) = await ValidateFileAsync(Path.Combine(copy, ".devproxy", "devproxyrc.json"), portable: true);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
        Assert.DoesNotContain(GetPaths(result, "warnings"), p => p.StartsWith("mySection", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsFileOutsideProject(bool portable)
    {
        var project = CreatePortableProject(Path.Combine(_tempDir, "project"), "../../outside/api.json");
        await WriteFileAsync(Path.Combine(_tempDir, "outside", "api.json"), "{}");

        var (exitCode, result) = await ValidateFileAsync(Path.Combine(project, ".devproxy", "devproxyrc.json"), portable);

        Assert.Equal(portable ? 2 : 0, exitCode);
        Assert.Contains("mySection.specFile", GetPaths(result, portable ? "errors" : "warnings"));
        Assert.DoesNotContain("mySection.specFile", GetPaths(result, portable ? "warnings" : "errors"));
    }

    [Fact]
    public async Task UsesFolderThatContainsDevProxyFolderAsProjectRoot()
    {
        var project = Path.Combine(_tempDir, "nogit");
        await WriteFileAsync(Path.Combine(project, "specs", "api.json"), "{}");
        await WriteFileAsync(Path.Combine(project, ".devproxy", "devproxyrc.json"), $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": { "specFile": "../specs/api.json" }
            }
            """);

        var (_, result) = await ValidateFileAsync(Path.Combine(project, ".devproxy", "devproxyrc.json"), portable: true);

        Assert.DoesNotContain("mySection.specFile", GetPaths(result, "errors"));
    }

    [Theory]
    [InlineData("~/mocks.json")]
    [InlineData("~dataFolder/mocks.json")]
    [InlineData("C:\\mocks\\mocks.json")]
    [InlineData("\\\\server\\share\\mocks.json")]
    [InlineData("missing.json")]
    public async Task ReportsMachineSpecificPath(string path)
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync(GetPluginConfig($$"""{ "mocksFile": {{JsonSerializer.Serialize(path)}} }"""), portable: true);

        Assert.Equal(2, exitCode);
        Assert.Contains("mySection.mocksFile", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsAbsolutePath()
    {
        var mocksFile = Path.Combine(_tempDir, "mocks.json");
        await WriteFileAsync(mocksFile, "{}");

        var (exitCode, result) = await ValidateWithExitCodeAsync(GetPluginConfig($$"""{ "mocksFile": {{JsonSerializer.Serialize(mocksFile)}} }"""), portable: true);

        Assert.Equal(2, exitCode);
        var error = Assert.Single(result.GetProperty("errors").EnumerateArray());
        Assert.Equal("mySection.mocksFile", error.GetProperty("path").GetString());
        Assert.Contains("absolute path", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsMissingFileInList()
    {
        await WriteFileAsync(Path.Combine(_tempDir, "api.json"), "{}");

        var (_, result) = await ValidateWithExitCodeAsync(GetPluginConfig("""{ "specFiles": ["api.json", "missing.json"] }"""), portable: true);

        Assert.Equal(["mySection.specFiles[1]"], GetPaths(result, "errors"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsRelativePathWithBackslashes(bool portable)
    {
        await WriteFileAsync(Path.Combine(_tempDir, "mocks", "mocks.json"), "{}");

        var (exitCode, result) = await ValidateWithExitCodeAsync(GetPluginConfig("""{ "mocksFile": "mocks\\mocks.json" }"""), portable: portable);

        var messages = GetMessages(result, portable ? "errors" : "warnings")
            .Where(m => m.Path == "mySection.mocksFile")
            .Select(m => m.Message)
            .ToList();
        Assert.Equal(portable ? 2 : 0, exitCode);
        Assert.Contains(messages, m => m.Contains("forward slashes", StringComparison.Ordinal));
        // Plugins don't treat a backslash as a separator outside Windows, so the file isn't found there
        Assert.Equal(!OperatingSystem.IsWindows(), messages.Any(m => m.Contains("not found", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("MockResponsePlugin", null, "plugins[0]")]
    [InlineData("MockResponsePlugin", """{ "noMocks": false }""", "mySection.mocksFile")]
    [InlineData("RateLimitingPlugin", """{ "whenLimitExceeded": "Custom" }""", "mySection.customResponseFile")]
    public async Task ReportsMissingDefaultInputFile(string pluginName, string? section, string expectedPath)
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync(GetDefaultInputConfig(pluginName, section), portable: true);

        Assert.Equal(2, exitCode);
        Assert.Equal([expectedPath], GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsMissingDefaultInputFileOfInlinePluginConfig()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "plugins": [{ "name": "MockResponsePlugin", "pluginPath": {{RealPluginPath}}, "config": {} }],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """, portable: true);

        Assert.Equal(2, exitCode);
        Assert.Contains("plugins[0].config.mocksFile", GetPaths(result, "errors"));
    }

    [Theory]
    [InlineData("MockResponsePlugin", """{ "noMocks": true }""", null)]
    [InlineData("RateLimitingPlugin", """{ "whenLimitExceeded": "Throttle" }""", null)]
    [InlineData("RateLimitingPlugin", null, null)]
    [InlineData("MockResponsePlugin", null, "mocks.json")]
    [InlineData("MockResponsePlugin", """{ "mocksFile": "my-mocks.json" }""", "my-mocks.json")]
    public async Task AcceptsUnusedOrExistingDefaultInputFile(string pluginName, string? section, string? existingFile)
    {
        if (existingFile is not null)
        {
            await WriteFileAsync(Path.Combine(_tempDir, existingFile), """{ "mocks": [] }""");
        }

        var (exitCode, result) = await ValidateWithExitCodeAsync(GetDefaultInputConfig(pluginName, section), portable: true);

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

    [Fact]
    public async Task ReportsPathWithSurroundingSpacesAsMissing()
    {
        await WriteFileAsync(Path.Combine(_tempDir, "mocks.json"), """{ "mocks": [] }""");

        var (exitCode, result) = await ValidateWithExitCodeAsync(
            GetDefaultInputConfig("MockResponsePlugin", """{ "mocksFile": " mocks.json " }"""), portable: true);

        Assert.Equal(2, exitCode);
        Assert.All(GetPaths(result, "errors"), p => Assert.Equal("mySection.mocksFile", p));
        Assert.Contains(GetMessages(result, "errors"), m => m.Message.Contains("not found", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportsInvalidPathWithoutFailing()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync(
            GetDefaultInputConfig("MockResponsePlugin", """{ "mocksFile": "mocks\u0000.json" }"""), portable: true);

        Assert.Equal(2, exitCode);
        Assert.Equal(["mySection.mocksFile"], GetPaths(result, "errors"));
        Assert.Contains(GetMessages(result, "errors"), m => m.Message.Contains("isn't a valid path", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false, """{ "mocksFile": "mocks.json" }""", "mySection.mocksFile")]
    [InlineData(false, false, null, "plugins[0]")]
    [InlineData(true, false, """{ "mocksFile": "shared/mocks.json" }""", "mySection.mocksFile")]
    [InlineData(false, true, """{ "mocksFile": "mocks.json" }""", "mySection.mocksFile")]
    [InlineData(false, true, null, "plugins[0]")]
    public async Task ReportsSymbolicLinkToOutsideOrMissingTarget(bool linkFolder, bool broken, string? section, string expectedPath)
    {
        var outsideDir = Directory.CreateTempSubdirectory("devproxy-validate-outside").FullName;
        try
        {
            var target = Path.Combine(outsideDir, "mocks.json");
            if (!broken)
            {
                await WriteFileAsync(target, """{ "mocks": [] }""");
            }

            if (linkFolder)
            {
                _ = Directory.CreateSymbolicLink(Path.Combine(_tempDir, "shared"), outsideDir);
            }
            else
            {
                _ = File.CreateSymbolicLink(Path.Combine(_tempDir, "mocks.json"), target);
            }

            var (exitCode, result) = await ValidateWithExitCodeAsync(GetDefaultInputConfig("MockResponsePlugin", section), portable: true);

            Assert.Equal(2, exitCode);
            Assert.Equal([expectedPath], GetPaths(result, "errors"));
            Assert.Contains(GetMessages(result, "errors"), m => m.Message.Contains(broken ? "doesn't exist" : "outside the project", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(outsideDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("mocks:latest.json", false)]
    [InlineData("reports?/mocks.json", false)]
    [InlineData("mocks\u0001.json", false)]
    [InlineData("nul.json", false)]
    [InlineData("data/Com1/mocks.json", false)]
    [InlineData("mocks.json.", false)]
    [InlineData("data /mocks.json", false)]
    [InlineData("mocks:latest.json", true)]
    public async Task ReportsNamesThatWindowsDoesNotAllow(string mocksFile, bool portable)
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync(
            GetDefaultInputConfig("MockResponsePlugin", JsonSerializer.Serialize(new { mocksFile })), portable: portable);

        Assert.Equal(portable ? 2 : 0, exitCode);
        Assert.Contains(GetMessages(result, portable ? "errors" : "warnings"),
            m => m.Path == "mySection.mocksFile" &&
                // Windows already rejects control characters as invalid path characters
                (m.Message.Contains("Windows doesn't allow", StringComparison.Ordinal) || m.Message.Contains("isn't a valid path", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("console.json")]
    [InlineData("data/nul-mocks.json")]
    [InlineData("../project/mocks.json")]
    public async Task AcceptsNamesThatOnlyResembleReservedWindowsNames(string mocksFile)
    {
        var projectDir = Path.Combine(_tempDir, "project");
        await WriteFileAsync(Path.Combine(projectDir, ".git", "HEAD"), "ref: refs/heads/main");
        await WriteFileAsync(Path.GetFullPath(mocksFile, projectDir), """{ "mocks": [] }""");
        var configFile = Path.Combine(projectDir, "devproxyrc.json");
        await WriteFileAsync(configFile, GetDefaultInputConfig("MockResponsePlugin", JsonSerializer.Serialize(new { mocksFile })));

        var (exitCode, result) = await ValidateFileAsync(configFile, portable: true);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain(GetMessages(result, "warnings"), m => m.Message.Contains("Windows doesn't allow", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("file link", true)]
    [InlineData("file link", false)]
    [InlineData("folder link", true)]
    [InlineData("folder link", false)]
    [InlineData("parent segments", true)]
    [InlineData("parent segments", false)]
    public async Task ReportsSymbolicLinkChainThatLeavesTheProjectAndReturns(string form, bool explicitMocksFile)
    {
        var projectDir = Path.Combine(_tempDir, "project");
        var devProxyDir = Path.Combine(projectDir, ".devproxy");
        var outsideDir = Path.Combine(_tempDir, "outside");
        await WriteFileAsync(Path.Combine(projectDir, ".git", "HEAD"), "ref: refs/heads/main");
        await WriteFileAsync(Path.Combine(devProxyDir, "data", "mocks.json"), """{ "mocks": [] }""");
        _ = Directory.CreateDirectory(outsideDir);
        var mocksLink = Path.Combine(devProxyDir, "mocks.json");
        switch (form)
        {
            case "file link":
                _ = File.CreateSymbolicLink(mocksLink, Path.Combine("..", "..", "outside", "return.json"));
                _ = File.CreateSymbolicLink(Path.Combine(outsideDir, "return.json"), Path.Combine("..", "project", ".devproxy", "data", "mocks.json"));
                break;
            case "folder link":
                _ = File.CreateSymbolicLink(mocksLink, Path.Combine("..", "..", "outside", "back", "mocks.json"));
                _ = Directory.CreateSymbolicLink(Path.Combine(outsideDir, "back"), Path.Combine("..", "project", ".devproxy", "data"));
                break;
            default:
                _ = Directory.CreateDirectory(Path.Combine(outsideDir, "needed"));
                _ = File.CreateSymbolicLink(mocksLink, Path.Combine("..", "..", "outside", "needed", "..", "..", "project", ".devproxy", "data", "mocks.json"));
                break;
        }
        var configFile = Path.Combine(devProxyDir, "devproxyrc.json");
        await WriteFileAsync(configFile,
            GetDefaultInputConfig("MockResponsePlugin", explicitMocksFile ? """{ "mocksFile": "mocks.json" }""" : null));

        var (exitCode, result) = await ValidateFileAsync(configFile, portable: true);

        Assert.Equal(2, exitCode);
        Assert.Contains(GetMessages(result, "errors"), m => m.Message.Contains("outside the project", StringComparison.Ordinal));

        var (_, warningsResult) = await ValidateFileAsync(configFile, portable: false);
        Assert.Contains(GetMessages(warningsResult, "warnings"), m => m.Message.Contains("outside the project", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolvesParentFolderInSymbolicLinkTargetAfterPrecedingLinks()
    {
        // Windows applies .. in link targets to the target text, so the link resolves inside the project
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var outsideDir = Directory.CreateTempSubdirectory("devproxy-validate-outside").FullName;
        try
        {
            await WriteFileAsync(Path.Combine(outsideDir, "mocks.json"), """{ "mocks": [] }""");
            _ = Directory.CreateDirectory(Path.Combine(outsideDir, "subdir"));
            await WriteFileAsync(Path.Combine(_tempDir, "mocks.json"), """{ "mocks": [] }""");
            _ = Directory.CreateSymbolicLink(Path.Combine(_tempDir, "dir"), Path.GetRelativePath(_tempDir, Path.Combine(outsideDir, "subdir")));
            _ = File.CreateSymbolicLink(Path.Combine(_tempDir, "entry.json"), Path.Combine("dir", "..", "mocks.json"));

            var (exitCode, result) = await ValidateWithExitCodeAsync(
                GetDefaultInputConfig("MockResponsePlugin", """{ "mocksFile": "entry.json" }"""), portable: true);

            Assert.Equal(2, exitCode);
            Assert.Equal(["mySection.mocksFile"], GetPaths(result, "errors"));
            Assert.Contains(GetMessages(result, "errors"), m => m.Message.Contains("outside the project", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(outsideDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, null, "plugins[0]")]
    [InlineData(true, """{ "mocksFile": "shared/mocks.json" }""", "mySection.mocksFile")]
    public async Task ReportsSymbolicLinkWithAbsoluteTargetInsideProject(bool linkFolder, string? section, string expectedPath)
    {
        await WriteFileAsync(Path.Combine(_tempDir, "data", "mocks.json"), """{ "mocks": [] }""");
        if (linkFolder)
        {
            _ = Directory.CreateSymbolicLink(Path.Combine(_tempDir, "shared"), Path.Combine(_tempDir, "data"));
        }
        else
        {
            _ = File.CreateSymbolicLink(Path.Combine(_tempDir, "mocks.json"), Path.Combine(_tempDir, "data", "mocks.json"));
        }

        var (exitCode, result) = await ValidateWithExitCodeAsync(GetDefaultInputConfig("MockResponsePlugin", section), portable: true);

        Assert.Equal(2, exitCode);
        Assert.Equal([expectedPath], GetPaths(result, "errors"));
        Assert.Contains(GetMessages(result, "errors"), m => m.Message.Contains("absolute target", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OpenApiValidationPlugin", "specsFolder", "broken", "doesn't exist")]
    [InlineData("MinimalPermissionsPlugin", "apiSpecsFolderPath", "absolute", "absolute target")]
    [InlineData("MinimalPermissionsGuidancePlugin", "apiSpecsFolderPath", "outside", "outside the project")]
    [InlineData("OpenApiValidationPlugin", "specsFolder", "reentry", "outside the project")]
    [InlineData("OpenApiValidationPlugin", "specsFolder", "chain", "outside the project")]
    public async Task ReportsNonPortableLinksInConfiguredFolders(string plugin, string setting, string targetKind, string expectedMessage)
    {
        var project = Path.Combine(_tempDir, "project");
        _ = Directory.CreateDirectory(Path.Combine(project, ".git"));
        var configFile = Path.Combine(project, "devproxyrc.json");
        var nested = Directory.CreateDirectory(Path.Combine(project, "specs", "nested")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_tempDir, "outside")).FullName;
        var spec = Path.Combine(project, "shared", "spec.json");
        await WriteFileAsync(spec, "{}");
        await WriteFileAsync(configFile, GetDefaultInputConfig(plugin, $$"""{"{{setting}}":"specs"}"""));
        var link = Path.Combine(nested, "entry");
        switch (targetKind)
        {
            case "outside":
                _ = Directory.CreateSymbolicLink(link, Path.GetRelativePath(nested, outside));
                break;
            case "chain":
                _ = Directory.CreateSymbolicLink(Path.Combine(outside, "return"), Path.GetRelativePath(outside, Path.GetDirectoryName(spec)!));
                _ = Directory.CreateSymbolicLink(link, Path.GetRelativePath(nested, Path.Combine(outside, "return")));
                break;
            case "absolute":
                _ = File.CreateSymbolicLink(link, spec);
                break;
            case "reentry":
                _ = File.CreateSymbolicLink(link, Path.Combine("..", "..", "..", "project", "shared", "spec.json"));
                break;
            default:
                _ = File.CreateSymbolicLink(link, "missing.json");
                break;
        }

        foreach (var portable in new[] { false, true })
        {
            var (exitCode, result) = await ValidateFileAsync(configFile, portable);

            Assert.Equal(portable ? 2 : 0, exitCode);
            var message = Assert.Single(GetMessages(result, portable ? "errors" : "warnings"),
                m => m.Path == $"mySection.{setting}");
            Assert.Contains(Path.Combine("specs", "nested", "entry"), message.Message, StringComparison.Ordinal);
            Assert.Contains(expectedMessage, message.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsNestedFolderLinkRelativeToIncludedConfig(bool portable)
    {
        var rootConfig = Path.Combine(_tempDir, "devproxyrc.json");
        var includedConfig = Path.Combine(_tempDir, "api", "devproxyrc.json");
        var nestedFolder = Directory.CreateDirectory(Path.Combine(_tempDir, "api", "specs", "nested")).FullName;
        // A folder with the same name next to the root config must not be checked instead.
        _ = Directory.CreateDirectory(Path.Combine(_tempDir, "specs"));
        _ = File.CreateSymbolicLink(Path.Combine(nestedFolder, "entry.json"), "missing.json");
        await WriteFileAsync(rootConfig, """{"include":["api/devproxyrc.json"]}""");
        await WriteFileAsync(includedConfig,
            GetDefaultInputConfig("OpenApiValidationPlugin", """{"specsFolder":"specs"}"""));

        var (exitCode, result) = await ValidateFileAsync(rootConfig, portable);

        Assert.Equal(portable ? 2 : 0, exitCode);
        var finding = Assert.Single(result.GetProperty(portable ? "errors" : "warnings").EnumerateArray(),
            entry => entry.GetProperty("path").GetString() == "mySection.specsFolder");
        Assert.Equal(includedConfig, finding.GetProperty("source").GetString());
        var message = finding.GetProperty("message").GetString();
        Assert.Contains(Path.Combine("specs", "nested", "entry.json"), message, StringComparison.Ordinal);
        Assert.Contains("doesn't exist", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChecksEntriesReachedThroughPortableDirectoryLink(bool broken)
    {
        var specs = Directory.CreateDirectory(Path.Combine(_tempDir, "specs")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(_tempDir, "shared")).FullName;
        await WriteFileAsync(Path.Combine(shared, "spec.json"), "{}");
        _ = Directory.CreateSymbolicLink(Path.Combine(specs, "alias"), Path.Combine("..", "shared"));
        _ = File.CreateSymbolicLink(Path.Combine(shared, "entry.json"), broken ? "missing.json" : "spec.json");

        var (exitCode, result) = await ValidateWithExitCodeAsync(
            GetDefaultInputConfig("OpenApiValidationPlugin", """{"specsFolder":"specs"}"""), portable: true);

        Assert.Equal(broken ? 2 : 0, exitCode);
        if (broken)
        {
            var message = Assert.Single(GetMessages(result, "errors"));
            Assert.Equal("mySection.specsFolder", message.Path);
            Assert.Contains(Path.Combine("specs", "alias", "entry.json"), message.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(GetMessages(result, "errors"));
        }
    }

    [Theory]
    [InlineData("MockResponsePlugin", """{ "mocksFile": "" }""", "mySection.mocksFile")]
    [InlineData("CrudApiPlugin", """{ "apiFile": "  " }""", "mySection.apiFile")]
    [InlineData("RateLimitingPlugin", """{ "whenLimitExceeded": "Custom", "customResponseFile": "" }""", "mySection.customResponseFile")]
    public async Task ReportsBlankDefaultInputFileAsMissing(string plugin, string section, string expectedPath)
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync(GetDefaultInputConfig(plugin, section), portable: true);

        Assert.Equal(2, exitCode);
        Assert.Equal([expectedPath], GetPaths(result, "errors"));
        Assert.Contains(GetMessages(result, "errors"), m => m.Message.Contains("blank", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("RateLimitingPlugin", """{ "customResponseFile": "" }""")]
    [InlineData("MockResponsePlugin", """{ "noMocks": true, "mocksFile": "" }""")]
    public async Task IgnoresBlankInputFileWhenNotUsed(string plugin, string section)
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync(GetDefaultInputConfig(plugin, section), portable: true);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportsSymbolicLinkWhoseTargetReentersTheProjectByFolderName(bool explicitMocksFile)
    {
        var projectDir = Path.Combine(_tempDir, "original");
        await WriteFileAsync(Path.Combine(projectDir, ".git", "HEAD"), "ref: refs/heads/main");
        await WriteFileAsync(Path.Combine(projectDir, "data", "mocks.json"), """{ "mocks": [] }""");
        _ = File.CreateSymbolicLink(Path.Combine(projectDir, "mocks.json"), Path.Combine("..", "original", "data", "mocks.json"));
        var configFile = Path.Combine(projectDir, "devproxyrc.json");
        await WriteFileAsync(configFile,
            GetDefaultInputConfig("MockResponsePlugin", explicitMocksFile ? """{ "mocksFile": "mocks.json" }""" : null));

        var (exitCode, result) = await ValidateFileAsync(configFile, portable: true);

        Assert.Equal(2, exitCode);
        Assert.Contains(GetMessages(result, "errors"), m => m.Message.Contains("outside the project", StringComparison.Ordinal));

        var (_, warningsResult) = await ValidateFileAsync(configFile, portable: false);
        Assert.Contains(GetMessages(warningsResult, "warnings"), m => m.Message.Contains("outside the project", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcceptsProjectReachedThroughAbsoluteSymbolicLink()
    {
        // a temp folder that goes through a system link, like /var on macOS, would hide the alias
        var tempDir = GetCanonicalPath(_tempDir);
        var projectDir = Path.Combine(tempDir, "project");
        await WriteFileAsync(Path.Combine(projectDir, ".git", "HEAD"), "ref: refs/heads/main");
        await WriteFileAsync(Path.Combine(projectDir, ".devproxy", "data", "mocks.json"), """{ "mocks": [] }""");
        await WriteFileAsync(Path.Combine(projectDir, ".devproxy", "devproxyrc.json"),
            GetDefaultInputConfig("MockResponsePlugin", """{ "mocksFile": "data/mocks.json" }"""));
        var aliasDir = Path.Combine(tempDir, "alias");
        _ = Directory.CreateSymbolicLink(aliasDir, projectDir);

        var (exitCode, result) = await ValidateFileAsync(Path.Combine(aliasDir, ".devproxy", "devproxyrc.json"), portable: true);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
        Assert.DoesNotContain("mySection.mocksFile", GetPaths(result, "warnings"));
    }

    [Fact]
    public async Task AcceptsSymbolicLinkWithParentSegmentsThatStaysInsideProject()
    {
        var devProxyDir = Path.Combine(_tempDir, ".devproxy");
        await WriteFileAsync(Path.Combine(_tempDir, ".git", "HEAD"), "ref: refs/heads/main");
        await WriteFileAsync(Path.Combine(_tempDir, "data", "mocks.json"), """{ "mocks": [] }""");
        var configFile = Path.Combine(devProxyDir, "devproxyrc.json");
        await WriteFileAsync(configFile, GetDefaultInputConfig("MockResponsePlugin", null));
        _ = File.CreateSymbolicLink(Path.Combine(devProxyDir, "mocks.json"), Path.Combine("..", "data", "mocks.json"));

        var (exitCode, result) = await ValidateFileAsync(configFile, portable: true);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
    }

    [Fact]
    public async Task AcceptsRelativeSymbolicLinkInsideProject()
    {
        await WriteFileAsync(Path.Combine(_tempDir, "data", "mocks.json"), """{ "mocks": [] }""");
        _ = File.CreateSymbolicLink(Path.Combine(_tempDir, "mocks.json"), Path.Combine("data", "mocks.json"));

        var (exitCode, result) = await ValidateWithExitCodeAsync(GetDefaultInputConfig("MockResponsePlugin", null), portable: true);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
    }

    [Fact]
    public async Task AcceptsPortablePaths()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "reportsFolder": "reports",
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": {
                "specFile": "https://example.com/api.json",
                "rewritesFile": "~appFolder/rewrites.json",
                "signingKeyFile": "keys/signing.key",
                "unrelatedFile": "/not/checked.json"
              }
            }
            """, portable: true);

        Assert.Equal(0, exitCode);
        Assert.Empty(GetPaths(result, "errors"));
        Assert.DoesNotContain(GetPaths(result, "warnings"), p => p.StartsWith("mySection", StringComparison.Ordinal) || p == "reportsFolder");
    }

    [Theory]
    [InlineData("""{ "watchPids": [1234] }""", "watchPids")]
    [InlineData("""{ "mySection": { "preferredBrowserPath": "/Applications/Edge.app" } }""", "mySection.preferredBrowserPath")]
    public async Task ReportsMachineSpecificSettings(string settings, string path)
    {
        using var settingsDoc = JsonDocument.Parse(settings);
        var config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(GetPluginConfig("{}"))!;
        foreach (var setting in settingsDoc.RootElement.EnumerateObject())
        {
            config[setting.Name] = setting.Value.Clone();
        }

        var (nonPortableExitCode, nonPortableResult) = await ValidateWithExitCodeAsync(JsonSerializer.Serialize(config));
        var (portableExitCode, portableResult) = await ValidateWithExitCodeAsync(JsonSerializer.Serialize(config), portable: true);

        Assert.Equal(0, nonPortableExitCode);
        Assert.Contains(path, GetPaths(nonPortableResult, "warnings"));
        Assert.Equal(2, portableExitCode);
        Assert.Contains(path, GetPaths(portableResult, "errors"));
    }

    [Fact]
    public async Task ReportsFixedPortsAndAddressesAsWarningsOnly()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            {
              "port": 3000,
              "apiPort": 3001,
              "ipAddress": "192.168.1.10",
              "urlsToWatch": []
            }
            """, portable: true);

        Assert.Equal(0, exitCode);
        var warnings = GetPaths(result, "warnings");
        Assert.Contains("port", warnings);
        Assert.Contains("apiPort", warnings);
        Assert.Contains("ipAddress", warnings);
    }

    [Fact]
    public async Task DoesNotReportDefaultPortsAndAddresses()
    {
        var (_, result) = await ValidateWithExitCodeAsync("""
            { "port": 0, "apiPort": 8897, "ipAddress": "127.0.0.1", "urlsToWatch": [] }
            """, portable: true);

        var warnings = GetPaths(result, "warnings");
        Assert.DoesNotContain("port", warnings);
        Assert.DoesNotContain("apiPort", warnings);
        Assert.DoesNotContain("ipAddress", warnings);
    }

    [Theory]
    [InlineData("4.2.0", "4.2.0", false)]
    [InlineData("4.2.0", "4.2.1", false)]
    [InlineData("4.2.1", "4.2.0", true)]
    [InlineData("4.1.0", "4.2.0", true)]
    [InlineData("4.2.0", "5.0.0", true)]
    [InlineData("4.2.0", "3.9.9", true)]
    [InlineData("4.2.0", "4.2.0-beta.1", false)]
    [InlineData("4.2.0", "4.2.0+build.1", false)]
    [InlineData("4.2.0-beta.1", "4.2.0", false)]
    public void WarnsWhenSchemaVersionIsNotCompatible(string schemaVersion, string installedVersion, bool warns)
    {
        var schemaUrl = $"https://example.com/schemas/v{schemaVersion}/rc.schema.json";

        var warning = ProxyUtils.GetSchemaVersionMismatchWarning(schemaUrl, installedVersion);

        if (warns)
        {
            Assert.Equal(
                $"This configuration targets Dev Proxy {schemaVersion}, but version {installedVersion} is installed. Some settings might not work. Use a matching Dev Proxy version.",
                warning);
        }
        else
        {
            Assert.Null(warning);
        }
    }

    [Theory]
    [InlineData("https://contoso.com/devproxy/rc.schema.json")]
    [InlineData("https://contoso.com/schemas/latest/rc.schema.json")]
    [InlineData("https://contoso.com/rc.schema.json")]
    public void SkipsVersionCheckForUnversionedSchema(string schemaUrl)
    {
        Assert.False(ProxyUtils.IsVersionedSchemaUrl(schemaUrl));
        Assert.Null(ProxyUtils.GetSchemaVersionMismatchWarning(schemaUrl, "4.2.0"));
    }

    [Fact]
    public void StillWarnsAboutInvalidSchemaUrl() =>
        Assert.Equal(
            "The $schema value 'not a url' is not a valid URL. Schema version could not be validated.",
            ProxyUtils.GetSchemaVersionMismatchWarning("not a url", "4.2.0"));

    [Fact]
    public async Task IgnoresLegacyRequiredVersionSetting()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            {
              "requiredVersion": ">=99.0.0",
              "urlsToWatch": []
            }
            """);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("requiredVersion", GetPaths(result, "errors"));
    }

    [Fact]
    public async Task ReportsSchemaVersionMismatchAsWarningEvenWhenPortable()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync($$"""
            {
              "$schema": "https://example.com/schemas/v0.0.1/rc.schema.json",
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": { "$schema": "{{SectionSchemaUrl}}", "rate": 1 }
            }
            """, portable: true);

        Assert.Equal(0, exitCode);
        var warnings = GetMessages(result, "warnings");
        Assert.Contains(warnings, m => m.Path == "$schema" && m.Message.Contains("Some settings might not work", StringComparison.Ordinal));
        Assert.Contains(warnings, m => m.Path == "mySection.$schema" && m.Message.Contains("Some settings might not work", StringComparison.Ordinal));
        Assert.Empty(GetPaths(result, "errors"));
    }

    [Theory]
    [InlineData("<0.0.1", "errors")]
    [InlineData(">=0.0.1", null)]
    [InlineData("latest", "warnings")]
    public async Task ChecksDevProxyNpmPackageVersion(string version, string? expectedIn)
    {
        await WriteFileAsync(Path.Combine(_tempDir, "package.json"), $$"""
            { "devDependencies": { "@devproxy/cli": "{{version}}" } }
            """);

        var (_, result) = await ValidateWithExitCodeAsync("""{ "urlsToWatch": [] }""");

        foreach (var property in new[] { "errors", "warnings" })
        {
            Assert.Equal(property == expectedIn, GetPaths(result, property).Contains("package.json"));
        }
        if (expectedIn == "errors")
        {
            var error = Assert.Single(GetMessages(result, "errors"), m => m.Path == "package.json");
            Assert.Contains("npx devproxy config validate -c \"devproxyrc.json\"", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ReportsWhichSchemasWereValidated()
    {
        var result = await ValidateAsync($$"""
            {
              "$schema": "{{RootSchemaUrl}}",
              "plugins": [
                { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "$schema": "{{SectionSchemaUrl}}" } }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        var schemas = result.GetProperty("schemas").EnumerateArray().ToList();
        Assert.Equal(["$schema", "plugins[0].config"], schemas.Select(s => s.GetProperty("path").GetString()));
        Assert.All(schemas, s =>
        {
            Assert.Equal("validated", s.GetProperty("status").GetString());
            Assert.Equal("downloaded", s.GetProperty("copy").GetString());
            Assert.Equal(JsonValueKind.String, s.GetProperty("date").ValueKind);
        });
    }

    [Fact]
    public async Task ReportsSchemasThatAreNotDownloadedAsUntrusted()
    {
        var (exitCode, result) = await ValidateWithExitCodeAsync("""
            {
              "$schema": "http://example.com/schemas/rc.schema.json",
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.Equal(0, exitCode);
        var schema = Assert.Single(result.GetProperty("schemas").EnumerateArray());
        Assert.Equal("untrusted", schema.GetProperty("status").GetString());
        Assert.False(schema.TryGetProperty("copy", out _));
        Assert.Contains("isn't an HTTPS URL", schema.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Contains(result.GetProperty("warnings").EnumerateArray(), w =>
            w.GetProperty("path").GetString() == "$schema" &&
            w.GetProperty("message").GetString()!.StartsWith("Skipping schema validation", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcceptsInlineConfigThatOverridesOneSettingWithoutRestatingDefaultFiles()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins": [
                { "name": "MockResponsePlugin", "pluginPath": {{RealPluginPath}}, "config": { "blockUnmockedRequests": true } },
                { "name": "GenericRandomErrorPlugin", "pluginPath": {{RealPluginPath}}, "config": { "rate": 50 } }
              ],
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.DoesNotContain(GetMessages(result, "errors"), e => e.Message.Contains("Required properties", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportsInvalidLocalSchemaPathAsSkipped()
    {
        var result = await ValidateAsync("""
            {
              "$schema": "schemas/\u0000.json",
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        var schema = Assert.Single(result.GetProperty("schemas").EnumerateArray());
        Assert.Equal("skipped", schema.GetProperty("status").GetString());
    }

    [Fact]
    public async Task DoesNotReportCredentialsOfSchemaUrls()
    {
        var result = await ValidateAsync("""
            {
              "$schema": "https://user:secret@example.org/rc.schema.json",
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """);

        Assert.DoesNotContain("secret", result.GetProperty("schemas").GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsPluginDefinedWithRootKeysWithConfigAndConfigSection()
    {
        var result = await ValidateAsync($$"""
            {
              "plugins:0:name": "LatencyPlugin",
              "plugins:0:pluginPath": {{RealPluginPath}},
              "plugins:0:config": {},
              "plugins:0:configSection": "mySection",
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": {}
            }
            """);

        var error = Assert.Single(GetMessages(result, "errors"), e => e.Path == "plugins[0]");
        Assert.Contains("'config' and 'configSection'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoesNotWarnAboutRelativeSchemaPathOfPluginSection()
    {
        var schemasFolder = Directory.CreateDirectory(Path.Combine(_tempDir, "schemas")).FullName;
        await File.WriteAllTextAsync(Path.Combine(schemasFolder, "latency.schema.json"), """{ "type": "object" }""");
        var config = $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "latency" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "latency": { "$schema": "schemas/latency.schema.json", "minMs": 10 }
            }
            """;

        var result = await ValidateAsync(config);

        Assert.DoesNotContain(GetMessages(result, "warnings"), w => w.Message.Contains("not a valid URL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidatesAgainstLocalSchemaRelativeToConfigFile()
    {
        var schemasFolder = Directory.CreateDirectory(Path.Combine(_tempDir, "schemas")).FullName;
        await File.WriteAllTextAsync(Path.Combine(schemasFolder, "base.schema.json"), """{ "type": "object", "required": ["urlsToWatch"] }""");
        var projectSchema = Path.Combine(schemasFolder, "project.schema.json");
        await File.WriteAllTextAsync(projectSchema, """{ "allOf": [{ "$ref": "base.schema.json" }], "required": ["customSetting"] }""");
        const string config = """
            {
              "$schema": "schemas/project.schema.json",
              "urlsToWatch": ["https://api.example.com/*"]
            }
            """;

        var result = await ValidateAsync(config);
        // a local schema isn't cached, so a change applies right away
        await File.WriteAllTextAsync(projectSchema, """{ "allOf": [{ "$ref": "base.schema.json" }] }""");
        var resultAfterChange = await ValidateAsync(config);

        Assert.Contains(GetMessages(result, "errors"), e => e.Message.Contains("customSetting", StringComparison.Ordinal));
        var schema = Assert.Single(result.GetProperty("schemas").EnumerateArray());
        Assert.Equal("validated", schema.GetProperty("status").GetString());
        Assert.Equal("local", schema.GetProperty("copy").GetString());
        Assert.Equal(new Uri(projectSchema).AbsoluteUri, schema.GetProperty("url").GetString());
        Assert.DoesNotContain(GetMessages(resultAfterChange, "errors"), e => e.Message.Contains("customSetting", StringComparison.Ordinal));
    }

    private async Task<JsonElement> ValidateAsync(string config, string fileName = "devproxyrc.json") =>
        (await ValidateWithExitCodeAsync(config, fileName)).Result;

    private async Task<(int ExitCode, JsonElement Result)> ValidateWithExitCodeAsync(string config, string fileName = "devproxyrc.json", bool portable = false)
    {
        var configFile = Path.Combine(_tempDir, fileName);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
        await File.WriteAllTextAsync(configFile, config);
        return await ValidateFileAsync(configFile, portable);
    }

    private static async Task<(int ExitCode, JsonElement Result)> ValidateFileAsync(string configFile, bool portable)
    {
        var logger = new CapturingLogger();
        using var httpClient = new HttpClient(new SchemaHandler());
        var exitCode = await ConfigCommand.ValidateConfigCoreAsync(configFile, portable, true, httpClient, logger, CancellationToken.None);

        var json = Assert.Single(logger.Messages);
        using var doc = JsonDocument.Parse(json);
        return (exitCode, doc.RootElement.Clone());
    }

    private static string GetPluginConfig(string section) => $$"""
        {
          "plugins": [
            { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "mySection" }
          ],
          "urlsToWatch": ["https://api.example.com/*"],
          "mySection": {{section}}
        }
        """;

    // A project with a git repository and Dev Proxy files in .devproxy that
    // reference a mock in .devproxy and a spec file at specFile.
    private static string CreatePortableProject(string folder, string specFile)
    {
        _ = Directory.CreateDirectory(Path.Combine(folder, ".git"));
        File.WriteAllText(Path.Combine(folder, "specs", "api.json").EnsureFolder(), "{}");
        File.WriteAllText(Path.Combine(folder, ".devproxy", "mocks", "mocks.json").EnsureFolder(), """{ "mocks": [] }""");
        File.WriteAllText(Path.Combine(folder, ".devproxy", "devproxyrc.json"), $$"""
            {
              "plugins": [
                { "name": "LatencyPlugin", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "mySection" }
              ],
              "urlsToWatch": ["https://api.example.com/*"],
              "mySection": {
                "mocksFile": "mocks/mocks.json",
                "specFile": {{JsonSerializer.Serialize(specFile)}}
              }
            }
            """);
        return folder;
    }

    private static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)).EnsureFolder());
        }
        _ = Directory.CreateDirectory(Path.Combine(target, ".git"));
    }

    private static string GetDefaultInputConfig(string pluginName, string? section) =>
        section is null
            ? $$"""
                {
                  "plugins": [{ "name": "{{pluginName}}", "enabled": true, "pluginPath": {{RealPluginPath}} }],
                  "urlsToWatch": ["https://api.example.com/*"]
                }
                """
            : $$"""
                {
                  "plugins": [{ "name": "{{pluginName}}", "enabled": true, "pluginPath": {{RealPluginPath}}, "configSection": "mySection" }],
                  "urlsToWatch": ["https://api.example.com/*"],
                  "mySection": {{section}}
                }
                """;

    private static string GetCanonicalPath(string path)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        foreach (var segment in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            current = Directory.ResolveLinkTarget(current, returnFinalTarget: true)?.FullName ?? current;
        }
        return current;
    }

    private static Task WriteFileAsync(string path, string contents) =>
        File.WriteAllTextAsync(path.EnsureFolder(), contents);

    private static List<(string Path, string Message)> GetMessages(JsonElement result, string property) =>
        [.. result.GetProperty(property).EnumerateArray().Select(e => (e.GetProperty("path").GetString()!, e.GetProperty("message").GetString()!))];

    private static string CopyPluginAssembly()
    {
        var pluginAssembly = typeof(DevProxy.Plugins.Behavior.LatencyPlugin).Assembly.Location;
        var pluginsDir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "validate-test-plugins")).FullName;
        var pluginPath = Path.Combine(pluginsDir, Path.GetFileName(pluginAssembly));
        File.Copy(pluginAssembly, pluginPath, overwrite: true);
        return $"~appFolder/validate-test-plugins/{Path.GetFileName(pluginAssembly)}";
    }

    private static List<string> GetPaths(JsonElement result, string property) =>
        [.. result.GetProperty(property).EnumerateArray().Select(e => e.GetProperty("path").GetString()!)];

    private sealed class SchemaHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri?.ToString() switch
            {
                SectionSchemaUrl => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SectionSchema, Encoding.UTF8, "application/json") },
                RootSchemaUrl => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RootSchema, Encoding.UTF8, "application/json") },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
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

file static class PathExtensions
{
    public static string EnsureFolder(this string path)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }
}
