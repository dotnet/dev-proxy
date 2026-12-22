// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace DevProxy.Abstractions.Utils;

/// <summary>
/// Utility class for YAML operations including conversion to JSON.
/// </summary>
public static class ProxyYaml
{
    /// <summary>
    /// Determines if a file path is a YAML file based on its extension.
    /// </summary>
    /// <param name="filePath">The file path to check.</param>
    /// <returns>True if the file is a YAML file, false otherwise.</returns>
    public static bool IsYamlFile(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return false;
        }

        var extension = Path.GetExtension(filePath);
        return extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".yml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Converts YAML content to JSON.
    /// </summary>
    /// <param name="yamlContent">The YAML content to convert.</param>
    /// <returns>The JSON representation of the YAML content.</returns>
    /// <exception cref="YamlException">Thrown when the YAML is invalid.</exception>
    public static string ConvertYamlToJson(string yamlContent) => ConvertYamlToJson(yamlContent, mergeRecursively: false);

    /// <summary>
    /// Converts a YAML config file to JSON, merging the mappings of merge
    /// keys (<c>&lt;&lt;</c>) recursively like the YAML configuration provider
    /// does, so that validation sees the settings that Dev Proxy uses.
    /// </summary>
    /// <exception cref="YamlException">Thrown when the YAML is invalid.</exception>
    internal static string ConvertConfigYamlToJson(string yamlContent) => ConvertYamlToJson(yamlContent, mergeRecursively: true);

    /// <inheritdoc cref="TryConvertYamlToJson(string, out string?, out string?)"/>
    internal static bool TryConvertConfigYamlToJson(string yamlContent, out string? jsonContent, out string? error) =>
        TryConvertYamlToJson(() => ConvertConfigYamlToJson(yamlContent), out jsonContent, out error);

    private static string ConvertYamlToJson(string yamlContent, bool mergeRecursively)
    {
        ArgumentNullException.ThrowIfNull(yamlContent);

        // Parse the YAML using RepresentationModel which handles anchors/aliases natively
        var yaml = new YamlStream();
        using var reader = new StringReader(yamlContent);
        yaml.Load(reader);

        if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is null)
        {
            return "{}";
        }

        var root = yaml.Documents[0].RootNode;
        var jsonObject = ConvertNode(root, mergeRecursively);

        return JsonSerializer.Serialize(jsonObject, ProxyUtils.JsonSerializerOptions);
    }

    /// <summary>
    /// Tries to convert YAML content to JSON.
    /// </summary>
    /// <param name="yamlContent">The YAML content to convert.</param>
    /// <param name="jsonContent">When successful, contains the JSON content; otherwise, null.</param>
    /// <param name="error">When unsuccessful, contains the error message; otherwise, null.</param>
    /// <returns>True if conversion was successful, false otherwise.</returns>
    public static bool TryConvertYamlToJson(string yamlContent, out string? jsonContent, out string? error) =>
        TryConvertYamlToJson(() => ConvertYamlToJson(yamlContent), out jsonContent, out error);

    private static bool TryConvertYamlToJson(Func<string> convert, out string? jsonContent, out string? error)
    {
        try
        {
            jsonContent = convert();
            error = null;
            return true;
        }
        catch (YamlException ex)
        {
            jsonContent = null;
            error = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            jsonContent = null;
            error = ex.Message;
            return false;
        }
    }

    private static object? ConvertNode(YamlNode node, bool mergeRecursively)
    {
        return node switch
        {
            YamlMappingNode mappingNode => ConvertMappingNode(mappingNode, mergeRecursively),
            YamlSequenceNode sequenceNode => ConvertSequenceNode(sequenceNode, mergeRecursively),
            // the YAML configuration provider also reads y and n as booleans
            YamlScalarNode scalarNode => ConvertScalarNode(scalarNode, isConfig: mergeRecursively),
            _ => null
        };
    }

    private static Dictionary<string, object?> ConvertMappingNode(YamlMappingNode mappingNode, bool mergeRecursively)
    {
        // like configuration keys, the keys that are merged recursively are case-insensitive
        var comparer = mergeRecursively ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var result = new Dictionary<string, object?>(comparer);

        // First, process all merge keys to get merged values
        var mergedValues = new Dictionary<string, object?>(comparer);
        foreach (var entry in mappingNode.Children)
        {
            var key = GetScalarValue(entry.Key);
            if (key is null)
            {
                continue;
            }

            if (key == "<<")
            {
                if (entry.Value is YamlMappingNode mergeMapping)
                {
                    var mergeDict = ConvertMappingNode(mergeMapping, mergeRecursively);
                    foreach (var kvp in mergeDict)
                    {
                        // Later merges override earlier merges
                        SetValue(mergedValues, kvp.Key, kvp.Value, mergeRecursively);
                    }
                }
                else if (entry.Value is YamlSequenceNode mergeSequence)
                {
                    // Handle merging multiple mappings
                    foreach (var item in mergeSequence.Children)
                    {
                        if (item is YamlMappingNode itemMapping)
                        {
                            var mergeDict = ConvertMappingNode(itemMapping, mergeRecursively);
                            foreach (var kvp in mergeDict)
                            {
                                SetValue(mergedValues, kvp.Key, kvp.Value, mergeRecursively);
                            }
                        }
                    }
                }
            }
        }

        // Add merged values to result first
        foreach (var kvp in mergedValues)
        {
            result[kvp.Key] = kvp.Value;
        }

        // Then, process explicit keys (they override merged values)
        foreach (var entry in mappingNode.Children)
        {
            var key = GetScalarValue(entry.Key);
            if (key is null)
            {
                continue;
            }

            // Skip merge keys
            if (key == "<<")
            {
                continue;
            }

            // Explicit keys always override merged values
            SetValue(result, key, ConvertNode(entry.Value, mergeRecursively), mergeRecursively);
        }

        return result;
    }

    // When merging recursively, a mapping that overrides another mapping
    // overrides only its keys. Other values replace the value as a whole.
    private static void SetValue(Dictionary<string, object?> mapping, string key, object? value, bool mergeRecursively)
    {
        if (mergeRecursively &&
            value is Dictionary<string, object?> overridingMapping &&
            mapping.TryGetValue(key, out var existing) &&
            existing is Dictionary<string, object?> existingMapping)
        {
            // copied, so that a mapping merged in several places isn't changed
            var merged = new Dictionary<string, object?>(existingMapping, existingMapping.Comparer);
            foreach (var (childKey, childValue) in overridingMapping)
            {
                SetValue(merged, childKey, childValue, mergeRecursively);
            }
            mapping[key] = merged;
            return;
        }

        mapping[key] = value;
    }

    private static string? GetScalarValue(YamlNode node)
    {
        return node is YamlScalarNode scalarNode ? scalarNode.Value : null;
    }

    private static List<object?> ConvertSequenceNode(YamlSequenceNode sequenceNode, bool mergeRecursively)
    {
        var result = new List<object?>();
        foreach (var item in sequenceNode.Children)
        {
            result.Add(ConvertNode(item, mergeRecursively));
        }
        return result;
    }

    private static object? ConvertScalarNode(YamlScalarNode scalarNode, bool isConfig)
    {
        var value = scalarNode.Value;
        
        if (value is null)
        {
            return null;
        }

        // Only apply type inference to plain (unquoted) scalars.
        // Quoted scalars are always strings.
        if (scalarNode.Style != ScalarStyle.Plain)
        {
            return value;
        }

        // Check for null values (YAML 1.1 and 1.2 spec)
        if (IsNullValue(value))
        {
            return null;
        }

        // Check for boolean values (YAML 1.1 spec - commonly used)
        if (IsTrueValue(value) || (isConfig && value.Equals("y", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (IsFalseValue(value) || (isConfig && value.Equals("n", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // Check for integer values
        if (long.TryParse(value, out var longValue))
        {
            // Return int if it fits, otherwise long
            if (longValue >= int.MinValue && longValue <= int.MaxValue)
            {
                return (int)longValue;
            }
            return longValue;
        }

        // Check for floating point values
        // like the YAML configuration provider, values like Infinity and NaN, which JSON can't represent, stay strings
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue) && double.IsFinite(doubleValue))
        {
            return doubleValue;
        }

        // Return as string
        return value;
    }

    // YAML 1.1 boolean true values
    private static bool IsTrueValue(string value) =>
        value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("on", StringComparison.OrdinalIgnoreCase);

    // YAML 1.1 boolean false values
    private static bool IsFalseValue(string value) =>
        value.Equals("false", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("no", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("off", StringComparison.OrdinalIgnoreCase);

    // YAML 1.1 and 1.2 null values
    private static bool IsNullValue(string value) =>
        value.Length == 0 ||
        value.Equals("~", StringComparison.Ordinal) ||
        value.Equals("null", StringComparison.OrdinalIgnoreCase);
}
