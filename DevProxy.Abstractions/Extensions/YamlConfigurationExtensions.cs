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

    private void FlattenMappingNode(YamlMappingNode mappingNode, string prefix)
    {
        // First, collect all merge key values
        var mergedValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in mappingNode.Children)
        {
            var key = GetScalarValue(entry.Key);
            if (key is null)
            {
                continue;
            }

            // Handle YAML merge key (<<)
            if (key == "<<")
            {
                if (entry.Value is YamlMappingNode mergeMapping)
                {
                    CollectMergedValues(mergeMapping, string.Empty, mergedValues);
                }
                else if (entry.Value is YamlSequenceNode mergeSequence)
                {
                    foreach (var item in mergeSequence.Children)
                    {
                        if (item is YamlMappingNode itemMapping)
                        {
                            CollectMergedValues(itemMapping, string.Empty, mergedValues);
                        }
                    }
                }
            }
        }

        // Add merged values first (they can be overridden by explicit values)
        foreach (var kvp in mergedValues)
        {
            var fullKey = string.IsNullOrEmpty(prefix)
                ? kvp.Key
                : $"{prefix}{ConfigurationPath.KeyDelimiter}{kvp.Key}";
            Data[fullKey] = kvp.Value;
        }

        // Then process regular keys (they override merged values)
        foreach (var entry in mappingNode.Children)
        {
            var key = GetScalarValue(entry.Key);
            if (key is null)
            {
                continue;
            }

            // Skip merge key
            if (key == "<<")
            {
                continue;
            }

            var newPrefix = string.IsNullOrEmpty(prefix)
                ? key
                : $"{prefix}{ConfigurationPath.KeyDelimiter}{key}";

            // An explicit sequence or scalar replaces the merged value, so remove
            // what the merge added for this key, such as the marker of an empty
            // sequence or items beyond the length of the explicit sequence
            if (entry.Value is not YamlMappingNode && mergedValues.Count > 0)
            {
                var childPrefix = newPrefix + ConfigurationPath.KeyDelimiter;
                foreach (var mergedKey in mergedValues.Keys)
                {
                    var fullKey = string.IsNullOrEmpty(prefix)
                        ? mergedKey
                        : $"{prefix}{ConfigurationPath.KeyDelimiter}{mergedKey}";
                    if (fullKey.Equals(newPrefix, StringComparison.OrdinalIgnoreCase) ||
                        fullKey.StartsWith(childPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        _ = Data.Remove(fullKey);
                    }
                }
            }

            FlattenYamlNode(entry.Value, newPrefix);
        }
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

    private void CollectMergedValues(YamlMappingNode mappingNode, string prefix, Dictionary<string, string?> values)
    {
        foreach (var entry in mappingNode.Children)
        {
            var key = GetScalarValue(entry.Key);
            if (key is null)
            {
                continue;
            }

            // Handle nested merge keys recursively
            if (key == "<<")
            {
                switch (entry.Value)
                {
                    case YamlMappingNode mergeMapping:
                        CollectMergedValues(mergeMapping, prefix, values);
                        break;
                    case YamlSequenceNode mergeSequence:
                        foreach (var child in mergeSequence.Children)
                        {
                            if (child is YamlMappingNode childMapping)
                            {
                                CollectMergedValues(childMapping, prefix, values);
                            }
                        }
                        break;
                }
                continue;
            }

            var newPrefix = string.IsNullOrEmpty(prefix)
                ? key
                : $"{prefix}{ConfigurationPath.KeyDelimiter}{key}";

            CollectMergedValuesFromNode(entry.Value, newPrefix, values);
        }
    }

    private void CollectMergedValuesFromNode(YamlNode node, string prefix, Dictionary<string, string?> values)
    {
        switch (node)
        {
            case YamlMappingNode mappingNode:
                CollectMergedValues(mappingNode, prefix, values);
                break;
            case YamlSequenceNode sequenceNode:
                if (sequenceNode.Children.Count == 0)
                {
                    values[prefix] = string.Empty;
                    break;
                }

                for (int i = 0; i < sequenceNode.Children.Count; i++)
                {
                    var newPrefix = $"{prefix}{ConfigurationPath.KeyDelimiter}{i}";
                    CollectMergedValuesFromNode(sequenceNode.Children[i], newPrefix, values);
                }
                break;
            case YamlScalarNode scalarNode:
                // Later values override earlier values within merged content
                values[prefix] = scalarNode.Value;
                break;
        }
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
