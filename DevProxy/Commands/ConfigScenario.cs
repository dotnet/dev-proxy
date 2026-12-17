// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using DevProxy.Proxy;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Serialization;

namespace DevProxy.Commands;

internal enum ConfigScenario
{
    Mock,
    Errors,
    RateLimit
}

internal sealed record GeneratedConfigFile(string Path, string Content);

internal sealed record GeneratedConfig(
    GeneratedConfigFile Config,
    IReadOnlyList<GeneratedConfigFile> SupportingFiles,
    string Command,
    string Instruction);

/// <summary>
/// Builds a ready-to-run config for a scenario, such as mocking an API, from
/// the config template.
/// </summary>
internal static class ConfigScenarioGenerator
{
    internal const string MockMessage = "Hello from Dev Proxy mock";
    internal const int ErrorRate = 50;

    private const string PluginPath = "~appFolder/plugins/DevProxy.Plugins.dll";
    private const string RcSchemaFileName = "rc.schema.json";

    internal static readonly IReadOnlyDictionary<string, ConfigScenario> Names = new Dictionary<string, ConfigScenario>(StringComparer.Ordinal)
    {
        ["errors"] = ConfigScenario.Errors,
        ["mock"] = ConfigScenario.Mock,
        ["rate-limit"] = ConfigScenario.RateLimit
    };

    internal static bool IsValidUrl(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <param name="configPath">Path of the config to create, as returned by <see cref="ConfigCommand.GetNewConfigFilePath"/>.</param>
    /// <param name="jsonTemplate">Contents of the JSON config template, used for the default settings and schema version.</param>
    internal static GeneratedConfig Create(
        ConfigScenario scenario,
        IReadOnlyList<string> urls,
        string configPath,
        ConfigCommand.ConfigFileFormat format,
        string jsonTemplate,
        string workingDirectory)
    {
        var template = JsonNode.Parse(jsonTemplate)?.AsObject() ??
            throw new InvalidOperationException("The config template is empty");
        var rcSchemaUrl = template["$schema"]?.GetValue<string>() ??
            throw new InvalidOperationException("The config template doesn't specify a schema");
        var schemaBaseUrl = rcSchemaUrl[..^RcSchemaFileName.Length];

        var plugins = new JsonArray();
        var pluginSections = new List<KeyValuePair<string, JsonNode?>>();
        var supportingFiles = new List<GeneratedConfigFile>();
        string scenarioDescription;

        switch (scenario)
        {
            case ConfigScenario.Mock:
                {
                    var mocksPath = GetSupportingFilePath(configPath, "mocks", workingDirectory);
                    plugins.Add(CreatePlugin("MockResponsePlugin", "mockResponsePlugin"));
                    pluginSections.Add(new("mockResponsePlugin", new JsonObject
                    {
                        ["$schema"] = $"{schemaBaseUrl}mockresponseplugin.schema.json",
                        ["mocksFile"] = Path.GetFileName(mocksPath)
                    }));
                    supportingFiles.Add(new(mocksPath, Serialize(CreateMocksFile(urls, schemaBaseUrl))));
                    scenarioDescription = $"returns the mock responses from {ToDisplayPath(mocksPath)} instead of calling the real API";
                    break;
                }
            case ConfigScenario.Errors:
                {
                    var errorsPath = GetSupportingFilePath(configPath, "errors", workingDirectory);
                    plugins.Add(CreatePlugin("RetryAfterPlugin"));
                    plugins.Add(CreatePlugin("GenericRandomErrorPlugin", "genericRandomErrorPlugin"));
                    pluginSections.Add(new("genericRandomErrorPlugin", new JsonObject
                    {
                        ["$schema"] = $"{schemaBaseUrl}genericrandomerrorplugin.schema.json",
                        ["errorsFile"] = Path.GetFileName(errorsPath),
                        ["rate"] = ErrorRate
                    }));
                    supportingFiles.Add(new(errorsPath, Serialize(CreateErrorsFile(urls, schemaBaseUrl))));
                    scenarioDescription = string.Create(CultureInfo.InvariantCulture,
                        $"fails about {ErrorRate}% of them with the errors from {ToDisplayPath(errorsPath)}");
                    break;
                }
            case ConfigScenario.RateLimit:
                plugins.Add(CreatePlugin("RetryAfterPlugin"));
                plugins.Add(CreatePlugin("RateLimitingPlugin", "rateLimitingPlugin"));
                pluginSections.Add(new("rateLimitingPlugin", new JsonObject
                {
                    ["$schema"] = $"{schemaBaseUrl}ratelimitingplugin.schema.json"
                }));
                scenarioDescription = "simulates the API's rate limits";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        // plugins first, then URLs to watch, then plugin settings, then the
        // remaining settings from the template
        var config = new JsonObject
        {
            ["$schema"] = rcSchemaUrl,
            ["plugins"] = plugins,
            ["urlsToWatch"] = new JsonArray([.. urls.Select(u => JsonValue.Create(u))])
        };
        foreach (var section in pluginSections)
        {
            config.Add(section);
        }
        foreach (var setting in template.Where(p => p.Key is not ("$schema" or "plugins" or "urlsToWatch")).ToList())
        {
            config[setting.Key] = setting.Value?.DeepClone();
        }

        var configContent = format == ConfigCommand.ConfigFileFormat.Yaml
            ? SerializeYaml(config, rcSchemaUrl)
            : Serialize(config);

        var command = $"devproxy --config-file {ToDisplayPath(configPath)}";
        var instruction = $"To test the app's calls to {string.Join(", ", urls)} with Dev Proxy, run `{command}` " +
            string.Create(CultureInfo.InvariantCulture, $"and send the app's requests through the proxy at http://{ProxyConfiguration.DefaultIPAddress}:{ProxyConfiguration.DefaultPort}. ") +
            $"Dev Proxy {scenarioDescription}.";

        return new(new(configPath, configContent), supportingFiles, command, instruction);
    }

    /// <summary>
    /// Returns the path of a file that belongs to the config, named after it,
    /// like devproxyrc.mocks.json for devproxyrc.json. Existing files are
    /// never overwritten; a numbered name is used instead.
    /// </summary>
    internal static string GetSupportingFilePath(string configPath, string kind, string workingDirectory)
    {
        var folder = Path.GetDirectoryName(configPath) ?? string.Empty;
        var baseName = $"{Path.GetFileNameWithoutExtension(configPath)}.{kind}";
        var path = Path.Combine(folder, $"{baseName}.json");
        var counter = 1;
        while (File.Exists(Path.Combine(workingDirectory, path)))
        {
            path = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{baseName}-{++counter}.json"));
        }
        return path;
    }

    // Use forward slashes so the path works in shells on all platforms and
    // can be shared in repository instructions
    internal static string ToDisplayPath(string path)
    {
        var displayPath = path.Replace('\\', '/');
        return displayPath.Contains(' ', StringComparison.Ordinal) ? $"\"{displayPath}\"" : displayPath;
    }

    private static JsonObject CreatePlugin(string name, string? configSection = null)
    {
        var plugin = new JsonObject
        {
            ["name"] = name,
            ["enabled"] = true,
            ["pluginPath"] = PluginPath
        };
        if (configSection is not null)
        {
            plugin["configSection"] = configSection;
        }
        return plugin;
    }

    private static JsonObject CreateMocksFile(IEnumerable<string> urls, string schemaBaseUrl) => new()
    {
        ["$schema"] = $"{schemaBaseUrl}mockresponseplugin.mocksfile.schema.json",
        ["mocks"] = new JsonArray([.. urls.Select(url => new JsonObject
        {
            ["request"] = new JsonObject
            {
                ["url"] = url,
                ["method"] = "GET"
            },
            ["response"] = new JsonObject
            {
                ["statusCode"] = 200,
                ["headers"] = new JsonArray(new JsonObject
                {
                    ["name"] = "content-type",
                    ["value"] = "application/json"
                }),
                ["body"] = new JsonObject
                {
                    ["message"] = MockMessage
                }
            }
        })])
    };

    private static JsonObject CreateErrorsFile(IEnumerable<string> urls, string schemaBaseUrl) => new()
    {
        ["$schema"] = $"{schemaBaseUrl}genericrandomerrorplugin.errorsfile.schema.json",
        ["errors"] = new JsonArray([.. urls.Select(url => new JsonObject
        {
            ["request"] = new JsonObject
            {
                ["url"] = url
            },
            ["responses"] = new JsonArray(
                CreateErrorResponse(429, "Too Many Requests", new JsonArray(new JsonObject
                {
                    ["name"] = "Retry-After",
                    ["value"] = "@dynamic"
                })),
                CreateErrorResponse(500, "Internal Server Error"),
                CreateErrorResponse(503, "Service Unavailable"))
        })])
    };

    private static JsonObject CreateErrorResponse(int statusCode, string message, JsonArray? headers = null)
    {
        var response = new JsonObject
        {
            ["statusCode"] = statusCode,
            ["body"] = new JsonObject
            {
                ["message"] = message
            }
        };
        if (headers is not null)
        {
            response["headers"] = headers;
        }
        return response;
    }

    private static string Serialize(JsonNode node) =>
        node.ToJsonString(ProxyUtils.JsonSerializerOptions) + Environment.NewLine;

    private static string SerializeYaml(JsonObject config, string rcSchemaUrl)
    {
        var yamlConfig = (Dictionary<string, object?>)ToYamlObject(config)!;
        // YAML configs reference their schema in a comment, like the template
        _ = yamlConfig.Remove("$schema");
        var serializer = new SerializerBuilder().Build();
        return $"# yaml-language-server: $schema={rcSchemaUrl}{Environment.NewLine}{serializer.Serialize(yamlConfig)}";
    }

    private static object? ToYamlObject(JsonNode? node) => node switch
    {
        JsonObject obj => obj.ToDictionary(p => p.Key, p => ToYamlObject(p.Value)),
        JsonArray array => array.Select(ToYamlObject).ToList(),
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetValue<int>(out var i) ? i : value.GetValue<double>(),
            _ => null
        },
        _ => null
    };
}
