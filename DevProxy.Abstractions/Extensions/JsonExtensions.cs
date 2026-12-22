// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Text.Json.Nodes;

#pragma warning disable IDE0130
namespace System.Text.Json;
#pragma warning restore IDE0130

// from https://stackoverflow.com/questions/61553962/getting-nested-properties-with-system-text-json
public static partial class JsonExtensions
{
    public static JsonElement? Get(this JsonElement element, string name) =>
        element.ValueKind != JsonValueKind.Null && element.ValueKind != JsonValueKind.Undefined && element.TryGetProperty(name, out var value)
            ? value : null;

    public static JsonElement? Get(this JsonElement element, int index)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        // Throw if index < 0
        return index < element.GetArrayLength() ? element[index] : null;
    }

    /// <summary>
    /// Gets a property case-insensitively, like IConfiguration does. When keys
    /// differ only by case, the last one wins.
    /// </summary>
    public static bool TryGetPropertyIgnoreCase(this JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                found = true;
            }
        }
        return found;
    }

    /// <summary>
    /// Resolves a configuration path, like <c>mySection</c> or
    /// <c>plugins:0:config</c>, using the same semantics as IConfiguration:
    /// case-insensitive keys, ':' as the path separator, including in keys
    /// like <c>"plugins:0:config:minMs"</c>, and numeric array indices. Like
    /// IConfiguration, the section combines all keys that resolve to the path
    /// or to paths below it, and later keys override earlier ones. Values keep
    /// their JSON types.
    /// </summary>
    public static bool TryGetConfigurationSection(this JsonElement element, string path, out JsonElement section)
    {
        ArgumentNullException.ThrowIfNull(path);

        JsonNode? merged = null;
        var found = false;
        CollectSection(element, [], path.Split(':'), ref merged, ref found);
        section = found ? JsonSerializer.SerializeToElement(merged) : default;
        return found;
    }

    private static void CollectSection(JsonElement element, List<string> elementPath, string[] target, ref JsonNode? merged, ref bool found)
    {
        var compared = Math.Min(elementPath.Count, target.Length);
        for (var i = 0; i < compared; i++)
        {
            if (!string.Equals(elementPath[i], target[i], StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        if (elementPath.Count >= target.Length)
        {
            // the section itself, or a value below it set by a key with ':'
            merged = SetValue(merged, elementPath, target.Length, element);
            found = true;
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var childPath = new List<string>(elementPath);
                childPath.AddRange(property.Name.Split(':'));
                CollectSection(property.Value, childPath, target, ref merged, ref found);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
            {
                var childPath = new List<string>(elementPath) { index++.ToString(CultureInfo.InvariantCulture) };
                CollectSection(item, childPath, target, ref merged, ref found);
            }
        }
    }

    private static JsonNode? SetValue(JsonNode? node, List<string> path, int start, JsonElement value)
    {
        if (start == path.Count)
        {
            return Merge(node, value);
        }

        var key = path[start];
        // like the configuration binder, which puts array elements in the
        // order of their indices without gaps
        if (node is JsonArray array &&
            int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            var child = SetValue(index < array.Count ? array[index] : null, path, start + 1, value);
            if (index < array.Count)
            {
                ReplaceItem(array, index, child);
            }
            else
            {
                array.Add(child);
            }
            return array;
        }

        var obj = node as JsonObject ?? [];
        var existingKey = obj.Select(property => property.Key).LastOrDefault(name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase));
        var updated = SetValue(existingKey is null ? null : obj[existingKey], path, start + 1, value);
        obj[existingKey ?? key] = updated?.Parent is null ? updated : updated.DeepClone();
        return obj;
    }

    // merges the value into the node like IConfiguration: objects and arrays
    // combine their keys and indices, other values replace the node
    private static JsonNode? Merge(JsonNode? node, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object && node is JsonObject obj)
        {
            foreach (var property in value.EnumerateObject())
            {
                obj = (JsonObject)SetValue(obj, [.. property.Name.Split(':')], 0, property.Value)!;
            }
            return obj;
        }

        if (value.ValueKind == JsonValueKind.Array && node is JsonArray array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (index < array.Count)
                {
                    ReplaceItem(array, index, Merge(array[index], item));
                }
                else
                {
                    array.Add(ParseNode(item));
                }
                index++;
            }
            return array;
        }

        // an empty object or array doesn't remove the values that IConfiguration combines
        if ((value.ValueKind == JsonValueKind.Object && node is JsonArray) ||
            (value.ValueKind == JsonValueKind.Array && node is JsonObject))
        {
            if (value.EnumerateObjectOrArrayIsEmpty())
            {
                return node;
            }
        }

        return ParseNode(value);
    }

    // with the options of the config document, which can contain comments and trailing commas
    private static JsonNode? ParseNode(JsonElement value) =>
        JsonNode.Parse(value.GetRawText(), documentOptions: DevProxy.Abstractions.Utils.ProxyUtils.JsonDocumentOptions);

    private static bool EnumerateObjectOrArrayIsEmpty(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Object ? !value.EnumerateObject().Any() : value.GetArrayLength() == 0;

    private static void ReplaceItem(JsonArray array, int index, JsonNode? item)
    {
        if (ReferenceEquals(array[index], item))
        {
            return;
        }
        array[index] = item?.Parent is null ? item : item.DeepClone();
    }
}
