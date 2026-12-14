// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Plugins.Utils;
using Microsoft.OpenApi;
using System.Text.Json.Nodes;

namespace DevProxy.Plugins.Mocking;

/// <summary>
/// A path or query parameter from the request.
/// </summary>
/// <param name="Values">Decoded raw values of the parameter.</param>
internal sealed record ReflectedParameter(string Name, IReadOnlyList<string> Values, ParameterStyle Style, bool Explode);

/// <summary>
/// Reflects request values in generated response bodies, so that mocked
/// responses are consistent with the request.
/// </summary>
internal static class OpenApiRequestReflector
{
    /// <summary>
    /// Sets properties of the response body to matching request values. First
    /// copies top-level request body fields to response properties with the same
    /// name, except read-only and write-only properties. Then sets response
    /// properties to the values of path and query parameters with the same name,
    /// or at the JSON pointer mapped to the parameter's name in <paramref name="mappings"/>.
    /// Values are converted to the type of the response property and only set
    /// when they're valid for its schema.
    /// </summary>
    /// <returns><c>true</c> when the body changed.</returns>
    public static bool Reflect(
        JsonObject body,
        IOpenApiSchema schema,
        IEnumerable<ReflectedParameter> parameters,
        JsonObject? requestBody,
        IReadOnlyDictionary<string, string>? mappings,
        bool strictNullableEnums = false,
        Uri? documentUri = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(parameters);

        var changed = false;

        foreach (var (name, value) in requestBody ?? Enumerable.Empty<KeyValuePair<string, JsonNode?>>())
        {
            var propertySchema = OpenApiSchemaSampleGenerator.FindPropertySchema(schema, name);
            if (propertySchema is null || propertySchema.ReadOnly || propertySchema.WriteOnly ||
                !IsValid(value, propertySchema, strictNullableEnums, documentUri))
            {
                continue;
            }

            body[name] = value?.DeepClone();
            changed = true;
        }

        foreach (var parameter in parameters)
        {
            if (parameter.Values.Count == 0)
            {
                continue;
            }

            var pointer = mappings is not null && mappings.TryGetValue(parameter.Name, out var mapped) ?
                mapped : "/" + EscapePointerSegment(parameter.Name);
            if (!TryResolve(body, schema, pointer, out var parent, out var propertyName, out var propertySchema) ||
                propertySchema.WriteOnly)
            {
                continue;
            }

            var candidates = OpenApiSchemaValidator.GetParameterValueCandidates(
                parameter.Values, propertySchema, parameter.Name, parameter.Style, parameter.Explode,
                direction: SchemaValidationDirection.Response, strictNullableEnums: strictNullableEnums);
            var value = candidates.FirstOrDefault(c => IsValid(c, propertySchema, strictNullableEnums, documentUri));
            if (value is null)
            {
                continue;
            }

            parent[propertyName] = value;
            changed = true;
        }

        return changed;
    }

    private static bool IsValid(JsonNode? value, IOpenApiSchema schema, bool strictNullableEnums, Uri? documentUri) =>
        OpenApiSchemaValidator.Validate(value, schema, SchemaValidationDirection.Response,
            strictNullableEnums: strictNullableEnums, documentUri: documentUri).Count == 0;

    // resolves the JSON pointer to the object that contains the property and
    // to the property's schema. Doesn't create missing parent objects, because
    // they might need other required properties
    private static bool TryResolve(
        JsonObject body,
        IOpenApiSchema schema,
        string pointer,
        out JsonObject parent,
        out string propertyName,
        out IOpenApiSchema propertySchema)
    {
        parent = body;
        propertyName = string.Empty;
        propertySchema = schema;

        if (!pointer.StartsWith('/', StringComparison.Ordinal))
        {
            return false;
        }

        var segments = pointer[1..].Split('/').Select(UnescapePointerSegment).ToArray();
        for (var i = 0; i < segments.Length; i++)
        {
            var segmentSchema = OpenApiSchemaSampleGenerator.FindPropertySchema(propertySchema, segments[i]);
            if (segmentSchema is null)
            {
                return false;
            }
            propertySchema = segmentSchema;

            if (i < segments.Length - 1)
            {
                if (parent[segments[i]] is not JsonObject child)
                {
                    return false;
                }
                parent = child;
            }
        }

        propertyName = segments[^1];
        return true;
    }

    private static string EscapePointerSegment(string segment) =>
        segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string UnescapePointerSegment(string segment) =>
        segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
}
