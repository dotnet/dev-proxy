// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using YamlDotNet.RepresentationModel;

#pragma warning disable IDE0130
namespace Microsoft.Extensions.Configuration;
#pragma warning restore IDE0130

/// <summary>
/// A YAML file configuration source.
/// </summary>
public sealed class YamlConfigurationSource : FileConfigurationSource
{
    /// <summary>
    /// Variables used to resolve environment variable placeholders. They take precedence over
    /// the <c>env</c> configuration section and process environment variables.
    /// </summary>
    public IReadOnlyDictionary<string, string>? EnvironmentVariables { get; set; }

    /// <inheritdoc/>
    public override IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        EnsureDefaults(builder);
        return new YamlConfigurationProvider(this);
    }
}

/// <summary>
/// A YAML file configuration provider that supports anchors and merge keys.
/// </summary>
public sealed class YamlConfigurationProvider : FileConfigurationProvider, IEnvironmentVariablePlaceholderProvider
{
    /// <inheritdoc/>
    public string? Path => Source.Path;

    /// <inheritdoc/>
    public IReadOnlyCollection<string> UnresolvedEnvironmentVariables { get; private set; } = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="YamlConfigurationProvider"/> class.
    /// </summary>
    /// <param name="source">The configuration source.</param>
    public YamlConfigurationProvider(YamlConfigurationSource source) : base(source)
    {
    }

    /// <inheritdoc/>
    public override void Load(Stream stream)
    {
        using var reader = new StreamReader(stream);
        var yamlContent = reader.ReadToEnd();

        // Parse the YAML using RepresentationModel which handles anchors/aliases natively
        var yaml = new YamlStream();
        using var stringReader = new StringReader(yamlContent);
        yaml.Load(stringReader);

        Data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is null)
        {
            return;
        }

        if (yaml.Documents[0].RootNode is YamlMappingNode mappingNode)
        {
            FlattenYamlNode(mappingNode, string.Empty);
        }

        UnresolvedEnvironmentVariables = ConfigurationPlaceholderResolver.Resolve(Data, ((YamlConfigurationSource)Source).EnvironmentVariables);
    }

    private void FlattenYamlNode(YamlNode node, string prefix)
    {
        switch (node)
        {
            case YamlMappingNode mappingNode:
                FlattenMappingNode(mappingNode, prefix);
                break;
            case YamlSequenceNode sequenceNode:
                FlattenSequenceNode(sequenceNode, prefix);
                break;
            case YamlScalarNode scalarNode:
                Data[prefix] = NormalizeScalar(scalarNode);
                break;
        }
    }

    private void FlattenMappingNode(YamlMappingNode mappingNode, string prefix) =>
        FlattenResolvedMapping(ResolveMapping(mappingNode), prefix);

    private void FlattenResolvedMapping(Dictionary<string, object> mapping, string prefix)
    {
        // Represent empty mappings like the JSON provider does for empty
        // objects, so that the key exists
        if (mapping.Count == 0 && !string.IsNullOrEmpty(prefix))
        {
            Data[prefix] = null;
            return;
        }

        foreach (var (key, value) in mapping)
        {
            var newPrefix = string.IsNullOrEmpty(prefix)
                ? key
                : $"{prefix}{ConfigurationPath.KeyDelimiter}{key}";
            if (value is Dictionary<string, object> childMapping)
            {
                FlattenResolvedMapping(childMapping, newPrefix);
            }
            else
            {
                FlattenYamlNode((YamlNode)value, newPrefix);
            }
        }
    }

    // Resolves the merge keys (<<) of a mapping, including nested ones, into
    // a tree of mappings with the other nodes as leaves. Explicit keys override
    // merged keys, and earlier mappings in a merge sequence override later ones.
    // Mappings are merged recursively, while a sequence or scalar replaces
    // the value it overrides as a whole, so no items of the overridden
    // sequence remain.
    private static Dictionary<string, object> ResolveMapping(YamlMappingNode mappingNode)
    {
        var resolved = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in mappingNode.Children)
        {
            if (GetScalarValue(entry.Key) != "<<")
            {
                continue;
            }

            var mergedMappings = entry.Value switch
            {
                YamlMappingNode mergeMapping => [mergeMapping],
                YamlSequenceNode mergeSequence => mergeSequence.Children.OfType<YamlMappingNode>().Reverse(),
                _ => []
            };
            foreach (var mergedMapping in mergedMappings)
            {
                foreach (var (key, value) in ResolveMapping(mergedMapping))
                {
                    SetValue(resolved, key, value);
                }
            }
        }

        foreach (var entry in mappingNode.Children)
        {
            var key = GetScalarValue(entry.Key);
            if (key is null || key == "<<")
            {
                continue;
            }

            SetValue(resolved, key, entry.Value is YamlMappingNode childMapping ? ResolveMapping(childMapping) : entry.Value);
        }

        return resolved;
    }

    private static void SetValue(Dictionary<string, object> mapping, string key, object value)
    {
        if (value is Dictionary<string, object> overridingMapping &&
            mapping.TryGetValue(key, out var existing) &&
            existing is Dictionary<string, object> existingMapping)
        {
            foreach (var (childKey, childValue) in overridingMapping)
            {
                SetValue(existingMapping, childKey, childValue);
            }
            return;
        }

        mapping[key] = value;
    }

    private static string? GetScalarValue(YamlNode node)
    {
        return node is YamlScalarNode scalarNode ? scalarNode.Value : null;
    }

    private static string? NormalizeScalar(YamlScalarNode scalarNode)
    {
        var value = scalarNode.Value;
        if (value is null)
        {
            return null;
        }

        // Only normalize plain (unquoted) scalars
        if (scalarNode.Style != YamlDotNet.Core.ScalarStyle.Plain)
        {
            return value;
        }

        return value.ToLowerInvariant() switch
        {
            "y" or "yes" or "true" or "on" => "true",
            "n" or "no" or "false" or "off" => "false",
            "~" or "null" or "" => null,
            _ => value
        };
    }

    private void FlattenSequenceNode(YamlSequenceNode sequenceNode, string prefix)
    {
        // Represent empty sequences like the JSON provider does for empty
        // arrays, so that they can clear values from other config sources
        if (sequenceNode.Children.Count == 0)
        {
            Data[prefix] = string.Empty;
            return;
        }

        for (int i = 0; i < sequenceNode.Children.Count; i++)
        {
            var newPrefix = $"{prefix}{ConfigurationPath.KeyDelimiter}{i}";
            FlattenYamlNode(sequenceNode.Children[i], newPrefix);
        }
    }
}

/// <summary>
/// Extension methods for adding YAML configuration.
/// </summary>
public static class YamlConfigurationExtensions
{
    /// <summary>
    /// Adds a YAML configuration source to the configuration builder.
    /// </summary>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="path">The path to the YAML file.</param>
    /// <param name="optional">Whether the file is optional.</param>
    /// <param name="reloadOnChange">Whether to reload on change.</param>
    /// <param name="environmentVariables">Variables used to resolve <c>${NAME}</c> placeholders before the <c>env</c> section and process environment variables.</param>
    /// <returns>The configuration builder.</returns>
    public static IConfigurationBuilder AddYamlFile(
        this IConfigurationBuilder builder,
        string path,
        bool optional = false,
        bool reloadOnChange = false,
        IReadOnlyDictionary<string, string>? environmentVariables = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(path);

        return builder.Add<YamlConfigurationSource>(s =>
        {
            s.FileProvider = null;
            s.Path = path;
            s.Optional = optional;
            s.ReloadOnChange = reloadOnChange;
            s.EnvironmentVariables = environmentVariables;
            s.ResolveFileProvider();
        });
    }

    /// <summary>
    /// Adds a configuration file (JSON or YAML based on extension).
    /// </summary>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="path">The path to the configuration file.</param>
    /// <param name="optional">Whether the file is optional.</param>
    /// <param name="reloadOnChange">Whether to reload on change.</param>
    /// <param name="environmentVariables">Variables used to resolve <c>${NAME}</c> placeholders before the <c>env</c> section and process environment variables.</param>
    /// <returns>The configuration builder.</returns>
    /// <remarks>Environment variable placeholders (<c>${NAME}</c>, <c>${env:NAME}</c>) in configuration values are resolved when the file is loaded.</remarks>
    public static IConfigurationBuilder AddConfigFile(
        this IConfigurationBuilder builder,
        string path,
        bool optional = false,
        bool reloadOnChange = false,
        IReadOnlyDictionary<string, string>? environmentVariables = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (ProxyYaml.IsYamlFile(path))
        {
            return builder.AddYamlFile(path, optional, reloadOnChange, environmentVariables);
        }

        return builder.Add<EnvironmentVariableJsonConfigurationSource>(s =>
        {
            s.FileProvider = null;
            s.Path = path;
            s.Optional = optional;
            s.ReloadOnChange = reloadOnChange;
            s.EnvironmentVariables = environmentVariables;
            s.ResolveFileProvider();
        });
    }
}
