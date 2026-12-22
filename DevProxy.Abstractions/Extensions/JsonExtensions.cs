// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;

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
    /// case-insensitive keys, ':' as the path separator (including literal
    /// keys that contain ':') and numeric array indices.
    /// </summary>
    public static bool TryGetConfigurationSection(this JsonElement element, string path, out JsonElement section)
    {
        ArgumentNullException.ThrowIfNull(path);
        return TryGetConfigurationSection(element, path.Split(':'), 0, out section);
    }

    private static bool TryGetConfigurationSection(JsonElement element, string[] segments, int start, out JsonElement section)
    {
        if (start == segments.Length)
        {
            section = element;
            return true;
        }

        for (var end = segments.Length; end > start; end--)
        {
            var key = string.Join(':', segments, start, end - start);
            if (element.TryGetPropertyIgnoreCase(key, out var child) &&
                TryGetConfigurationSection(child, segments, end, out section))
            {
                return true;
            }
        }

        if (element.ValueKind == JsonValueKind.Array &&
            int.TryParse(segments[start], NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
            index < element.GetArrayLength() &&
            TryGetConfigurationSection(element[index], segments, start + 1, out section))
        {
            return true;
        }

        section = default;
        return false;
    }
}
