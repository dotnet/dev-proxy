// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Web;

namespace DevProxy.Plugins.Mocking;

/// <summary>
/// Applies the resource rules from a CRUD API definition (generated values,
/// defaults, required properties, update rules and pagination) to items.
/// </summary>
internal static class CrudApiResourceRules
{
    internal const string SequenceToken = "@sequence";
    internal const string UuidToken = "@uuid";
    internal const string NowToken = "@now";

    internal static bool IsGeneratorToken(string value) =>
        value is SequenceToken or UuidToken or NowToken;

    internal static JToken ToJToken(System.Text.Json.JsonElement element)
    {
        using var stringReader = new StringReader(element.GetRawText());
        using var jsonReader = new JsonTextReader(stringReader) { DateParseHandling = DateParseHandling.None };
        return JToken.Load(jsonReader);
    }

    /// <summary>
    /// Resolves a generator token (<c>@sequence</c>, <c>@uuid</c>, <c>@now</c>)
    /// for the given property. Returns <c>null</c> for unknown tokens.
    /// </summary>
    internal static JToken? Generate(string token, string property, JArray? data) => token switch
    {
        SequenceToken => new JValue(GetNextSequence(property, data)),
        UuidToken => new JValue(Guid.NewGuid().ToString()),
        NowToken => new JValue(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
        _ => null
    };

    /// <summary>
    /// Resolves a configured value. Strings that are generator tokens are
    /// generated; all other values are used as-is.
    /// </summary>
    internal static JToken ResolveValue(System.Text.Json.JsonElement value, string property, JArray? data)
    {
        if (value.ValueKind == System.Text.Json.JsonValueKind.String &&
            value.GetString() is string s &&
            Generate(s, property, data) is JToken generated)
        {
            return generated;
        }
        return ToJToken(value);
    }

    private static long GetNextSequence(string property, JArray? data)
    {
        long max = 0;
        if (data is null)
        {
            return 1;
        }

        foreach (var item in data.OfType<JObject>())
        {
            var value = item[property];
            if (value is null)
            {
                continue;
            }

            long current;
            if (value.Type == JTokenType.Integer)
            {
                current = value.Value<long>();
            }
            else if (value.Type == JTokenType.String &&
                long.TryParse(value.Value<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                current = parsed;
            }
            else
            {
                continue;
            }

            max = Math.Max(max, current);
        }

        return max + 1;
    }

    internal static void ApplyGenerated(JObject item, IReadOnlyDictionary<string, string>? generated, JArray? data)
    {
        if (generated is null)
        {
            return;
        }

        foreach (var (property, token) in generated)
        {
            if (Generate(token, property, data) is JToken value)
            {
                item[property] = value;
            }
        }
    }

    /// <summary>
    /// Server-generated properties can't be set by clients. Replaces them in
    /// <paramref name="update"/> with the values from <paramref name="existing"/>.
    /// </summary>
    internal static void PreserveGenerated(JObject update, JObject existing, IReadOnlyDictionary<string, string>? generated)
    {
        if (generated is null)
        {
            return;
        }

        foreach (var property in generated.Keys)
        {
            if (existing.TryGetValue(property, StringComparison.Ordinal, out var value))
            {
                update[property] = value.DeepClone();
            }
            else
            {
                _ = update.Remove(property);
            }
        }
    }

    internal static void ApplyDefaults(JObject item, IReadOnlyDictionary<string, System.Text.Json.JsonElement>? defaults, JArray? data)
    {
        if (defaults is null)
        {
            return;
        }

        foreach (var (property, value) in defaults)
        {
            if (!item.ContainsKey(property))
            {
                item[property] = ResolveValue(value, property, data);
            }
        }
    }

    internal static string[] GetMissingRequired(JObject item, IEnumerable<string> required) =>
        [.. required.Where(property =>
            !item.TryGetValue(property, StringComparison.Ordinal, out var value) ||
            value.Type is JTokenType.Null or JTokenType.Undefined)];

    /// <summary>
    /// Applies update rules to <paramref name="item"/>. A rule without
    /// conditions always applies. A rule with conditions applies when all its
    /// conditions are met after the update but weren't all met before it.
    /// </summary>
    internal static void ApplyUpdateRules(JObject item, JObject before, IEnumerable<CrudApiUpdateRule> rules, JArray? data)
    {
        foreach (var rule in rules)
        {
            if (rule.When is { Count: > 0 } when &&
                (!MatchesConditions(item, when) || MatchesConditions(before, when)))
            {
                continue;
            }

            foreach (var (property, value) in rule.Set)
            {
                item[property] = ResolveValue(value, property, data);
            }
        }
    }

    private static bool MatchesConditions(JObject item, IReadOnlyDictionary<string, System.Text.Json.JsonElement> conditions) =>
        conditions.All(c =>
        {
            var expected = ToJToken(c.Value);
            var actual = item[c.Key];
            if (actual is null)
            {
                return expected.Type == JTokenType.Null;
            }
            // Request bodies and seed data parse timestamps as dates, while
            // generated values and values set by rules are strings
            return JToken.DeepEquals(actual, expected) ||
                (actual.Type == JTokenType.Date && JToken.DeepEquals(actual, JToken.Parse(c.Value.GetRawText())));
        });

    internal static (int page, int perPage) GetPage(Uri requestUri, CrudApiPagination pagination)
    {
        var query = HttpUtility.ParseQueryString(requestUri.Query);
        var page = int.TryParse(query[pagination.PageParam], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p > 0 ? p : 1;
        var perPage = int.TryParse(query[pagination.PerPageParam], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pp) && pp > 0 ? pp : pagination.PageSize;
        return (page, perPage);
    }

    /// <summary>
    /// Builds an RFC 8288 <c>Link</c> header value with <c>first</c>, <c>prev</c>,
    /// <c>next</c> and <c>last</c> relations. Returns <c>null</c> when all items
    /// fit on a single page.
    /// </summary>
    internal static string? BuildLinkHeader(Uri requestUri, CrudApiPagination pagination, int page, int perPage, int totalCount)
    {
        var lastPage = Math.Max(1, (int)Math.Ceiling(totalCount / (double)perPage));
        if (lastPage == 1 && page == 1)
        {
            return null;
        }

        var links = new List<string>();
        if (page > 1)
        {
            links.Add($"<{GetPageUrl(requestUri, pagination, Math.Min(page - 1, lastPage))}>; rel=\"prev\"");
        }
        if (page < lastPage)
        {
            links.Add($"<{GetPageUrl(requestUri, pagination, page + 1)}>; rel=\"next\"");
            links.Add($"<{GetPageUrl(requestUri, pagination, lastPage)}>; rel=\"last\"");
        }
        if (page > 1)
        {
            links.Add($"<{GetPageUrl(requestUri, pagination, 1)}>; rel=\"first\"");
        }

        return string.Join(", ", links);
    }

    private static string GetPageUrl(Uri requestUri, CrudApiPagination pagination, int page)
    {
        var query = HttpUtility.ParseQueryString(requestUri.Query);
        query[pagination.PageParam] = page.ToString(CultureInfo.InvariantCulture);
        var builder = new UriBuilder(requestUri) { Query = query.ToString() };
        return builder.Uri.AbsoluteUri;
    }
}
