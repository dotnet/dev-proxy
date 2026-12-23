// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Plugins.Behavior;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Xunit;
using Xunit.Abstractions;

namespace DevProxy.Tests;

/// <summary>
/// Guards that each plugin's JSON schema in the current schema version folder matches
/// the plugin's configuration class, so configs that validate also work at runtime.
/// </summary>
public class PluginSchemaConsistencyTests(ITestOutputHelper output)
{
    private const string FileOnly = "Populated from a separate file the plugin loads, not from plugin configuration";

    /// <summary>
    /// Plugins that don't inherit <see cref="BasePlugin{TConfiguration}"/> and so have no configuration schema.
    /// </summary>
    private static readonly HashSet<string> _pluginsWithoutConfiguration =
    [
        "GraphBetaSupportGuidancePlugin",
        "GraphClientRequestIdGuidancePlugin",
        "GraphConnectorGuidancePlugin",
        "GraphMissingPermissionsGuidancePlugin",
        "GraphSdkGuidancePlugin",
        "GraphSelectGuidancePlugin",
        "JsonReporter",
        "MarkdownReporter",
        "ODataPagingGuidancePlugin",
        "ODSPSearchGuidancePlugin",
        "OpenAIMockResponsePlugin",
        "OpenAIUsageDebuggingPlugin",
        "PlainTextReporter",
        "RetryAfterPlugin",
        "UrlDiscoveryPlugin",
    ];

    /// <summary>
    /// Plugins that reuse another plugin's configuration class and schema. They're
    /// covered by the comparison of the plugin they share with.
    /// </summary>
    private static readonly Dictionary<string, string> _pluginsSharingSchema = new()
    {
        ["EntraMockResponsePlugin"] = "MockResponsePlugin",
        ["GraphMockResponsePlugin"] = "MockResponsePlugin",
    };

    /// <summary>
    /// Known, intentional differences. This list may only shrink: fix the schema or
    /// the class and remove the entry, then lower <see cref="MaxAllowlistCount"/>.
    /// </summary>
    private static readonly Dictionary<(string Plugin, string Property, SchemaMismatchKind Kind), string> _allowlist = new()
    {
        [("ApiCenterMinimalPermissionsPlugin", "permissionsToExclude", SchemaMismatchKind.Default)] = "Default applied at runtime so an explicit null/[] can be told apart from a missing value",
        [("GraphMinimalPermissionsGuidancePlugin", "permissionsToExclude", SchemaMismatchKind.Default)] = "Default applied at runtime so an explicit null/[] can be told apart from a missing value",
        [("MinimalPermissionsGuidancePlugin", "permissionsToExclude", SchemaMismatchKind.Default)] = "Default applied at runtime so an explicit null/[] can be told apart from a missing value",
        [("MinimalPermissionsGuidancePlugin", "apiSpecsFolderPath", SchemaMismatchKind.Required)] = "Nullable so the plugin can report a missing value at startup",
        [("MinimalPermissionsPlugin", "apiSpecsFolderPath", SchemaMismatchKind.Required)] = "Nullable so the plugin can report a missing value at startup",
        [("AuthPlugin", "type", SchemaMismatchKind.Required)] = "Nullable so the plugin can report a missing value at startup",
        [("MinimalCsomPermissionsPlugin", "typesDefinitions", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("CrudApiPlugin", "actions", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("CrudApiPlugin", "apiKeyAuthConfig", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("CrudApiPlugin", "auth", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("CrudApiPlugin", "baseUrl", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("CrudApiPlugin", "dataFile", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("CrudApiPlugin", "enableCORS", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("CrudApiPlugin", "entraAuthConfig", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("MockRequestPlugin", "request", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("MockResponsePlugin", "mocks", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("MockResponsePlugin", "noMocks", SchemaMismatchKind.MissingInSchema)] = "Internal flag set by the --no-mocks option",
        [("MockResponsePlugin", "schema", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("MockStdioResponsePlugin", "mocks", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("MockStdioResponsePlugin", "noMocks", SchemaMismatchKind.MissingInSchema)] = "Internal flag set by the --no-mocks option",
        [("MockStdioResponsePlugin", "schema", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("WebSocketMockResponsePlugin", "mocks", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("WebSocketMockResponsePlugin", "noMocks", SchemaMismatchKind.MissingInSchema)] = "Internal flag set by the --no-mocks option",
        [("WebSocketMockResponsePlugin", "schema", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("RewritePlugin", "rewrites", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("OpenAITelemetryPlugin", "prices", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("GenericRandomErrorPlugin", "errors", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("LanguageModelRateLimitingPlugin", "customResponse", SchemaMismatchKind.MissingInSchema)] = FileOnly,
        [("RateLimitingPlugin", "customResponse", SchemaMismatchKind.MissingInSchema)] = FileOnly,
    };

    // Lower this when you remove allowlist entries. Never raise it.
    private const int MaxAllowlistCount = 29;

    private static readonly string _repoRoot = FindRepoRoot();
    private static readonly string _schemaFolder = Path.Combine(_repoRoot, "schemas", $"v{GetCurrentVersion()}");

    [Fact]
    public void Allowlist_OnlyShrinks()
    {
        Assert.True(_allowlist.Count <= MaxAllowlistCount,
            $"The schema mismatch allowlist has {_allowlist.Count} entries but may have at most {MaxAllowlistCount}. Fix the mismatch instead of allowlisting it.");
    }

    [Fact]
    public void PortabilityChecker_KnowsAllPluginPathSettings()
    {
        var unknown = Directory.EnumerateFiles(_schemaFolder, "*plugin.schema.json")
            .SelectMany(file => JsonNode.Parse(File.ReadAllText(file))?["properties"]?.AsObject()
                .Select(p => $"{Path.GetFileName(file)}: {p.Key}")
                .Where(p => PathSettingSuffixes.Any(s => p.EndsWith(s, StringComparison.Ordinal)))
                .Where(p =>
                {
                    var setting = p[(p.IndexOf(": ", StringComparison.Ordinal) + 2)..];
                    return !DevProxy.Commands.ConfigPortabilityChecker.PluginPathSettings.ContainsKey(setting) &&
                        !DevProxy.Commands.ConfigPortabilityChecker.MachineSpecificPluginSettings.Contains(setting);
                }) ?? [])
            .ToArray();

        Assert.True(unknown.Length == 0,
            $"Add these settings to ConfigPortabilityChecker so that 'config validate' checks if they work on other machines: {string.Join(", ", unknown)}");
    }

    private static readonly string[] PathSettingSuffixes = ["File", "Files", "Path", "Folder"];

    [Fact]
    public void PortabilityChecker_KnowsAllPluginDefaultInputFiles()
    {
        var expected = new Dictionary<string, (string Setting, string DefaultValue)>(StringComparer.Ordinal);
        foreach (var plugin in typeof(LatencyPlugin).Assembly.GetTypes()
            .Where(t => t.IsPublic && t.IsClass && !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t)))
        {
            var configurationType = GetConfigurationType(plugin);
            if (configurationType?.GetConstructor(Type.EmptyTypes) is null)
            {
                continue;
            }

            var configuration = Activator.CreateInstance(configurationType);
            foreach (var property in configurationType.GetProperties()
                .Where(p => p.PropertyType == typeof(string) && p.CanWrite && p.Name.EndsWith("File", StringComparison.Ordinal)))
            {
                if (property.GetValue(configuration) is string { Length: > 0 } defaultValue)
                {
                    expected.Add(plugin.Name, (JsonNamingPolicy.CamelCase.ConvertName(property.Name), defaultValue));
                }
            }
        }

        var actual = DevProxy.Commands.ConfigPortabilityChecker.PluginDefaultInputFiles
            .ToDictionary(i => i.Key, i => (i.Value.Setting, i.Value.DefaultValue), StringComparer.Ordinal);

        Assert.NotEmpty(expected);
        Assert.Equal(expected.OrderBy(i => i.Key, StringComparer.Ordinal), actual.OrderBy(i => i.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void PluginSchemas_MatchConfigurationClasses()
    {
        var plugins = typeof(LatencyPlugin).Assembly.GetTypes()
            .Where(t => t.IsPublic && t.IsClass && !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();
        var byName = plugins.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var failures = new List<string>();
        var mismatches = new List<SchemaMismatch>();
        var compared = 0;

        foreach (var plugin in plugins)
        {
            var configurationType = GetConfigurationType(plugin);
            if (configurationType is null)
            {
                if (!_pluginsWithoutConfiguration.Contains(plugin.Name))
                {
                    failures.Add($"{plugin.Name}: doesn't inherit BasePlugin<TConfiguration>. Add it to {nameof(_pluginsWithoutConfiguration)} if it has no configuration.");
                }

                continue;
            }

            if (_pluginsWithoutConfiguration.Contains(plugin.Name))
            {
                failures.Add($"{plugin.Name}: has configuration {configurationType.Name}; remove it from {nameof(_pluginsWithoutConfiguration)}.");
            }

            if (_pluginsSharingSchema.TryGetValue(plugin.Name, out var sharedWith))
            {
                if (!byName.TryGetValue(sharedWith, out var shared) || GetConfigurationType(shared) != configurationType)
                {
                    failures.Add($"{plugin.Name}: no longer shares its configuration class with {sharedWith}; give it its own schema.");
                }

                continue;
            }

            var schemaPath = Path.Combine(_schemaFolder, $"{plugin.Name.ToLowerInvariant()}.schema.json");
            if (!File.Exists(schemaPath))
            {
                failures.Add($"{plugin.Name}: has configuration {configurationType.Name} but no schema at {Path.GetRelativePath(_repoRoot, schemaPath)}.");
                continue;
            }

            var schema = JsonNode.Parse(File.ReadAllText(schemaPath))!.AsObject();
            mismatches.AddRange(PluginSchemaComparer.Compare(plugin.Name, configurationType, schema));
            compared++;
        }

        failures.AddRange(_pluginsWithoutConfiguration.Where(n => !byName.ContainsKey(n))
            .Select(n => $"{n}: listed in {nameof(_pluginsWithoutConfiguration)} but no such plugin exists."));
        failures.AddRange(_pluginsSharingSchema.Keys.Where(n => !byName.ContainsKey(n))
            .Select(n => $"{n}: listed in {nameof(_pluginsSharingSchema)} but no such plugin exists."));

        failures.AddRange(mismatches
            .Where(m => !_allowlist.ContainsKey((m.Plugin, m.Property, m.Kind)))
            .Select(m => m.ToString()));
        failures.AddRange(_allowlist.Keys
            .Where(k => !mismatches.Any(m => (m.Plugin, m.Property, m.Kind) == k))
            .Select(k => $"{k.Plugin}: property '{k.Property}' {k.Kind}: allowlisted but no longer mismatched. Remove it from the allowlist and lower {nameof(MaxAllowlistCount)}."));

        var expected = plugins.Length - _pluginsWithoutConfiguration.Count - _pluginsSharingSchema.Count;
        output.WriteLine($"Compared {compared} plugin/schema pairs in {Path.GetRelativePath(_repoRoot, _schemaFolder)} ({plugins.Length} plugins, {_pluginsWithoutConfiguration.Count} without configuration, {_pluginsSharingSchema.Count} sharing a schema).");

        Assert.True(failures.Count == 0, $"Plugin schemas don't match configuration classes:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
        Assert.NotEqual(0, compared);
        Assert.Equal(expected, compared);
    }

    [Theory]
    [InlineData(typeof(LatencyPlugin), "latencyplugin.schema.json")]
    [InlineData(typeof(DevProxy.Plugins.Mocking.GraphMockResponsePlugin), "mockresponseplugin.schema.json")]
    [InlineData(typeof(RetryAfterPlugin), null)]
    [InlineData(typeof(PluginSchemaConsistencyTests), null)]
    public void GetBuiltInPluginSchemaUrl_ReturnsSchemaOfPluginOrItsBasePlugin(Type pluginType, string? expectedSchemaFile)
    {
        var version = GetCurrentVersion();

        var schemaUrl = DevProxy.Abstractions.Utils.ProxyUtils.GetBuiltInPluginSchemaUrl(pluginType, version, _schemaFolder);

        Assert.Equal(
            expectedSchemaFile is null ? null : $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{version}/{expectedSchemaFile}",
            schemaUrl);
    }

    [Theory]
    [InlineData("""{ "name": "RetryAfterPlugin" }""", true)]
    [InlineData("""{ "name": "GenericRandomErrorPlugin", "config": { "errorsFile": "errors.json", "rate": 50 } }""", true)]
    [InlineData("""{ "name": "GenericRandomErrorPlugin", "config": { "errorsFile": "errors.json", "rate": "high" } }""", false)]
    [InlineData("""{ "name": "GenericRandomErrorPlugin", "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "config": { "rate": "high" } }""", false)]
    [InlineData("""{ "name": "GraphMockResponsePlugin", "config": { "mocksFile": 1 } }""", false)]
    [InlineData("""{ "name": "GenericRandomErrorPlugin", "pluginPath": "./custom.dll", "config": { "rate": "high" } }""", true)]
    [InlineData("""{ "name": "ContosoPlugin", "pluginPath": "./contoso.dll", "config": { "tenant": "dev" } }""", true)]
    [InlineData("""{ "name": "GenericRandomErrorPlugin", "config": { "errorsFile": "errors.json" }, "configSection": "errors" }""", false)]
    public async Task ConfigSchema_ValidatesInlinePluginConfig(string pluginReference, bool expectedValid)
    {
        var version = GetCurrentVersion();
        using var httpClient = new HttpClient(new OfflineHandler());

        var result = await DevProxy.Abstractions.Utils.ProxyUtils.ValidateJsonAgainstSchemaAsync(
            $$"""{ "plugins": [ {{pluginReference}} ], "urlsToWatch": [] }""",
            $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{version}/rc.schema.json",
            httpClient,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            _schemaFolder,
            version,
            TimeSpan.FromSeconds(1),
            CancellationToken.None);

        Assert.Equal(expectedValid ? DevProxy.Abstractions.Utils.SchemaValidationStatus.Valid : DevProxy.Abstractions.Utils.SchemaValidationStatus.Invalid, result.Status);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("offline");
    }

    [Fact]
    public void ConfigSchema_ValidatesInlineConfigOfEveryConfigurablePlugin()
    {
        var expected = typeof(LatencyPlugin).Assembly.GetTypes()
            .Where(t => t.IsPublic && t.IsClass && !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t) && GetConfigurationType(t) is not null)
            .ToDictionary(
                t => t.Name,
                t => $"{(_pluginsSharingSchema.TryGetValue(t.Name, out var sharedWith) ? sharedWith : t.Name).ToLowerInvariant()}.schema.json",
                StringComparer.Ordinal);

        var configSchema = JsonNode.Parse(File.ReadAllText(Path.Combine(_schemaFolder, "rc.schema.json")))!;
        var actual = configSchema["properties"]!["plugins"]!["items"]!["allOf"]!.AsArray()
            .SelectMany(c => c!["then"]!["allOf"]!.AsArray())
            .ToDictionary(
                c => c!["if"]!["properties"]!["name"]!["const"]!.GetValue<string>(),
                c => c!["then"]!["properties"]!["config"]!["$ref"]!.GetValue<string>(),
                StringComparer.Ordinal);

        Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal), actual.OrderBy(e => e.Key, StringComparer.Ordinal));
        Assert.All(actual.Values, schema => Assert.True(File.Exists(Path.Combine(_schemaFolder, schema)), $"{schema} not found"));
    }

    private static Type? GetConfigurationType(Type plugin)
    {
        for (var type = plugin.BaseType; type is not null; type = type.BaseType)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(BasePlugin<>))
            {
                return type.GetGenericArguments()[0];
            }
        }

        return null;
    }

    private static string GetCurrentVersion() =>
        XDocument.Load(Path.Combine(_repoRoot, "DevProxy", "DevProxy.csproj"))
            .Descendants("Version").First().Value;

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DevProxy.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException($"Couldn't find DevProxy.sln above {AppContext.BaseDirectory}");
    }
}
