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

        var merger = new SectionMerger();
        JsonNode? merged = null;
        var found = false;
        CollectSection(element, [], path.Split(':'), merger, ref merged, ref found);
        section = found ? JsonSerializer.SerializeToElement(merger.Complete(merged)) : default;
        return found;
    }

    private static void CollectSection(JsonElement element, List<string> elementPath, string[] target, SectionMerger merger, ref JsonNode? merged, ref bool found)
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
            merged = merger.Set(merged, elementPath, target.Length, element);
            found = true;
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var childPath = new List<string>(elementPath);
                childPath.AddRange(property.Name.Split(':'));
                CollectSection(property.Value, childPath, target, merger, ref merged, ref found);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
            {
                var childPath = new List<string>(elementPath) { index++.ToString(CultureInfo.InvariantCulture) };
                CollectSection(item, childPath, target, merger, ref merged, ref found);
            }
        }
    }

    /// <summary>
    /// Merges values like IConfiguration: keys are case-insensitive, keys
    /// with ':' set nested values, later values override earlier ones and
    /// arrays are merged by index. Arrays are kept as objects keyed by
    /// index while merging and become arrays, ordered by index without
    /// gaps like the configuration binder, when merging is complete.
    /// </summary>
    private sealed class SectionMerger
    {
        private readonly HashSet<JsonObject> _arrays = new(ReferenceEqualityComparer.Instance);

        public JsonNode? Set(JsonNode? node, List<string> path, int start, JsonElement value)
        {
            if (start == path.Count)
            {
                return Merge(node, value);
            }

            if (node is not JsonObject obj)
            {
                // like the configuration binder, a section that only has
                // numeric keys, like "items:0", is read as an array
                obj = [];
                _ = _arrays.Add(obj);
            }
            var key = FindKey(obj, path[start]);
            var existing = obj[key];
            var updated = Set(existing, path, start + 1, value);
            // an explicit null is kept so that validation sees it
            if (!ReferenceEquals(existing, updated) || !obj.ContainsKey(key))
            {
                obj[key] = updated;
            }
            return obj;
        }

        private JsonNode? Merge(JsonNode? node, JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    {
                        // an empty object doesn't remove the values that IConfiguration combines
                        if (node is not null && !value.EnumerateObject().Any())
                        {
                            return node;
                        }
                        var obj = node as JsonObject ?? [];
                        foreach (var property in value.EnumerateObject())
                        {
                            _ = Set(obj, [.. property.Name.Split(':')], 0, property.Value);
                        }
                        return obj;
                    }
                case JsonValueKind.Array:
                    {
                        if (node is not null && value.GetArrayLength() == 0)
                        {
                            return node;
                        }
                        if (node is not JsonObject obj)
                        {
                            obj = [];
                            _ = _arrays.Add(obj);
                        }
                        var index = 0;
                        foreach (var item in value.EnumerateArray())
                        {
                            _ = Set(obj, [index++.ToString(CultureInfo.InvariantCulture)], 0, item);
                        }
                        return obj;
                    }
                default:
                    return JsonNode.Parse(value.GetRawText(), documentOptions: DevProxy.Abstractions.Utils.ProxyUtils.JsonDocumentOptions);
            }
        }

        private static string FindKey(JsonObject obj, string key) =>
            obj.Select(property => property.Key).LastOrDefault(name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) ?? key;

        public JsonNode? Complete(JsonNode? node)
        {
            if (node is not JsonObject obj)
            {
                return node;
            }

            var children = obj.ToList();
            obj.Clear();
            var completed = children.Select(child => (child.Key, Value: Complete(child.Value))).ToList();
            if (_arrays.Contains(obj) && completed.All(child => int.TryParse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            {
                return new JsonArray([.. completed
                    .OrderBy(child => int.Parse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture))
                    .Select(child => child.Value)]);
            }

            foreach (var (key, value) in completed)
            {
                obj[key] = value;
            }
            return obj;
        }
    }
}
