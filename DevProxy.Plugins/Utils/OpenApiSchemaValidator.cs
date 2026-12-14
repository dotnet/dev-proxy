// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.OpenApi;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DevProxy.Plugins.Utils;

internal enum SchemaValidationDirection
{
    Request,
    Response
}

/// <param name="UndefinedProperty">Name of the property when the error is
/// about a property that isn't allowed by the schema.</param>
internal sealed record SchemaValidationError(string Path, string Message, string? UndefinedProperty = null);

/// <summary>
/// Lightweight validator of JSON values against OpenAPI schemas
/// (Microsoft.OpenApi object model). Supports: type (incl. nullable / type null),
/// required, properties, additionalProperties, items, enum, allOf, anyOf, oneOf
/// (incl. discriminator) and $ref. Other keywords (format, min/max, pattern, etc.) are ignored.
/// </summary>
internal static partial class OpenApiSchemaValidator
{
    private const int MaxDepth = 64;
    // bounds total work, e.g. for schemas that reference the same subschema repeatedly
    private const int MaxEvaluations = 1_000_000;

    private sealed class ValidationState
    {
        public int Evaluations { get; set; }
        public bool BudgetExceeded { get; set; }
        public bool StrictNullableEnums { get; init; }
        public Uri? DocumentUri { get; init; }
        public bool OneOfAsAnyOf { get; init; }
        public Dictionary<(IOpenApiSchema Schema, string Path, int Depth), List<SchemaValidationError>> Memo { get; set; } = [];
    }

    public static List<SchemaValidationError> Validate(
        JsonElement value,
        IOpenApiSchema? schema,
        SchemaValidationDirection direction,
        string path = "$",
        bool strictNullableEnums = false,
        Uri? documentUri = null,
        bool oneOfAsAnyOf = false)
    {
        var errors = new List<SchemaValidationError>();
        var state = new ValidationState { StrictNullableEnums = strictNullableEnums, DocumentUri = documentUri, OneOfAsAnyOf = oneOfAsAnyOf };
        ValidateCore(value, schema, direction, path, errors, state, 0);
        if (state.BudgetExceeded)
        {
            errors.Add(new(path, $"Validation stopped after {MaxEvaluations} schema evaluations, so the value couldn't be fully validated"));
        }
        return errors;
    }

    public static List<SchemaValidationError> Validate(
        JsonNode? value,
        IOpenApiSchema? schema,
        SchemaValidationDirection direction,
        string path = "$",
        bool strictNullableEnums = false,
        Uri? documentUri = null,
        bool oneOfAsAnyOf = false)
    {
        using var doc = JsonDocument.Parse(value?.ToJsonString() ?? "null");
        return Validate(doc.RootElement.Clone(), schema, direction, path, strictNullableEnums, documentUri, oneOfAsAnyOf);
    }

    /// <summary>
    /// Gets the possible interpretations of raw (string) parameter values as JSON
    /// values, decoding them according to the parameter's serialization style, so that
    /// they can be validated with <see cref="Validate(JsonNode?, IOpenApiSchema?, SchemaValidationDirection, string, bool)"/>.
    /// Serialized values are ambiguous, so the parameter is valid if any of the
    /// interpretations is valid. The first interpretation is the most likely one:
    /// values coerced to the primitive type declared by the schema when possible.
    /// When the schema declares multiple items schemas (e.g. in anyOf
    /// branches), items are coerced using each of them. Other interpretations keep
    /// values as strings, treat values as scalars when the
    /// schema allows both arrays and scalars, and when <paramref name="decode"/> is set,
    /// decode values before splitting arrays (array items are first decoded after splitting,
    /// so that encoded delimiters are kept in items, except for space- and pipe-delimited
    /// arrays, whose delimiters are typically encoded), and interpret each array item on its
    /// own as the first interpretation allowed by the items schema.
    /// </summary>
    /// <param name="values">Raw values; when <paramref name="decode"/> is set, they're still encoded.</param>
    /// <param name="decode">Function to decode (e.g. URI-unescape) values, or null if they aren't encoded.</param>
    public static IEnumerable<JsonNode?> GetParameterValueCandidates(
        IReadOnlyList<string> values,
        IOpenApiSchema? schema,
        string name,
        ParameterStyle style,
        bool explode,
        Func<string, string>? decode = null,
        SchemaValidationDirection direction = SchemaValidationDirection.Request,
        bool strictNullableEnums = false)
    {
        var type = GetEffectiveType(schema);
        var isArray = type is not null && type.Value.HasFlag(JsonSchemaType.Array);
        IReadOnlyList<string> decodedValues = decode is null ? values : [.. values.Select(decode)];

        if (isArray)
        {
            // e.g. anyOf: [{ type: array, items: { type: integer } }, { type: array, items: { type: boolean } }]
            var itemsSchemas = GetItemsSchemas(schema);
            // splitting before decoding keeps encoded delimiters in items, so it's the most likely
            // interpretation, except for space and pipe delimiters, which are typically sent encoded
            var splits = new List<Func<IEnumerable<string>>>();
            var decodeFirst = style is ParameterStyle.SpaceDelimited or ParameterStyle.PipeDelimited;
            if (decodeFirst)
            {
                splits.Add(() => SplitArrayValues(decodedValues, name, style, explode));
            }
            if (decode is not null)
            {
                splits.Add(() => SplitArrayValues(values, name, style, explode).Select(decode));
            }
            if (!decodeFirst)
            {
                splits.Add(() => SplitArrayValues(decodedValues, name, style, explode));
            }

            foreach (var split in splits)
            {
                foreach (var itemsSchema in itemsSchemas)
                {
                    yield return new JsonArray([.. split().Select(item => CoercePrimitive(item, itemsSchema))]);
                }
                yield return new JsonArray([.. split().Select(item => (JsonNode?)JsonValue.Create(item))]);

                // items can have different types, e.g. items: { anyOf: [{ type: integer }, { type: string }] },
                // so also interpret each item on its own, as the first interpretation allowed by all
                // items schemas that apply together (e.g. the schema's items and its allOf items)
                foreach (var conjunction in GetItemsSchemaConjunctions(schema!))
                {
                    yield return new JsonArray([.. split().Select(item => ResolveItem(item, conjunction, direction, strictNullableEnums))]);
                }
            }
        }

        // e.g. anyOf: [{ type: array }, { type: string }]
        if (!isArray || (type!.Value & ~JsonSchemaType.Array) != 0)
        {
            var value = decodedValues.Count > 0 ? decodedValues[0] : string.Empty;
            var stripped = StripStylePrefix(value, name, style);
            yield return CoercePrimitive(stripped, schema);
            yield return JsonValue.Create(stripped);
        }
    }

    private static IEnumerable<string> SplitArrayValues(IReadOnlyList<string> values, string name, ParameterStyle style, bool explode)
    {
        switch (style)
        {
            case ParameterStyle.Form:
            case ParameterStyle.SpaceDelimited:
            case ParameterStyle.PipeDelimited:
                // exploded arrays are sent as repeated parameters, e.g. ids=1&ids=2
                if (explode)
                {
                    return values;
                }
                var delimiter = style switch
                {
                    ParameterStyle.SpaceDelimited => ' ',
                    ParameterStyle.PipeDelimited => '|',
                    _ => ','
                };
                return values.SelectMany(v => v.Split(delimiter));
            case ParameterStyle.Label:
                return values.SelectMany(v => StripStylePrefix(v, name, style).Split(explode ? '.' : ','));
            case ParameterStyle.Matrix:
                if (explode)
                {
                    // ;id=1;id=2
                    var prefix = $";{name}=";
                    return values.SelectMany(v => v.Split(prefix, StringSplitOptions.RemoveEmptyEntries));
                }
                return values.SelectMany(v => StripStylePrefix(v, name, style).Split(','));
            case ParameterStyle.Simple:
            default:
                return values.SelectMany(v => v.Split(',').Select(i => i.Trim()));
        }
    }

    private static string StripStylePrefix(string value, string name, ParameterStyle style) => style switch
    {
        ParameterStyle.Label when value.StartsWith('.', StringComparison.Ordinal) => value[1..],
        ParameterStyle.Matrix when value.StartsWith($";{name}=", StringComparison.Ordinal) => value[(name.Length + 2)..],
        ParameterStyle.Matrix when value == $";{name}" => string.Empty,
        _ => value
    };

    /// <summary>
    /// Gets the type declared by the schema, or when the schema doesn't declare
    /// a type, the types declared by its allOf/anyOf/oneOf subschemas.
    /// </summary>
    public static JsonSchemaType? GetEffectiveType(IOpenApiSchema? schema)
    {
        JsonSchemaType? type = null;
        foreach (var s in EnumerateComposition(schema, s => s.Type is null))
        {
            if (s.Type is not null)
            {
                type = (type ?? 0) | s.Type.Value;
            }
        }
        return type;
    }

    // Gets the distinct items schemas declared by the schema and its allOf/anyOf/oneOf subschemas.
    // Composed subschemas can declare items schemas that further constrain the schema's own items.
    private static List<IOpenApiSchema?> GetItemsSchemas(IOpenApiSchema? schema)
    {
        List<IOpenApiSchema?> itemsSchemas = [.. EnumerateComposition(schema, _ => true)
            .Where(s => s.Items is not null)
            .Select(s => s.Items)
            .Distinct(ReferenceEqualityComparer.Instance)
            .Cast<IOpenApiSchema?>()];
        return itemsSchemas.Count > 0 ? itemsSchemas : [null];
    }

    /// <summary>
    /// Gets the names of the properties declared by the schema and its allOf/anyOf/oneOf subschemas.
    /// </summary>
    public static IEnumerable<string> GetPropertyNames(IOpenApiSchema? schema) =>
        EnumerateComposition(schema, _ => true)
            .SelectMany(s => s.Properties?.Keys ?? Enumerable.Empty<string>())
            .Distinct(StringComparer.Ordinal);

    /// <summary>
    /// Gets whether the schema describes a dictionary, i.e. an object whose property
    /// names aren't known in advance: it (or one of its allOf/anyOf/oneOf subschemas)
    /// declares an additionalProperties schema, or it's a free-form object that doesn't
    /// declare any properties and doesn't disallow additional properties.
    /// </summary>
    public static bool AllowsDynamicProperties(IOpenApiSchema? schema)
    {
        var schemas = EnumerateComposition(schema, _ => true).ToArray();
        return schemas.Any(s => s.AdditionalProperties is not null) ||
            (schemas.Length > 0 &&
                !schemas.Any(s => s.Properties is { Count: > 0 }) &&
                schemas.All(s => s.AdditionalPropertiesAllowed));
    }

    // Gets the primitive types of the values allowed by the enums of the schema and
    // its allOf/anyOf/oneOf subschemas, for schemas that constrain values only by enum
    private static JsonSchemaType? GetEnumType(IOpenApiSchema? schema)
    {
        JsonSchemaType? type = null;
        foreach (var value in EnumerateComposition(schema, s => s.Type is null).SelectMany(s => s.Enum ?? []))
        {
            type = (type ?? 0) | (value?.GetValueKind() switch
            {
                JsonValueKind.Number => JsonSchemaType.Integer | JsonSchemaType.Number,
                JsonValueKind.True or JsonValueKind.False => JsonSchemaType.Boolean,
                JsonValueKind.Null or null => JsonSchemaType.Null,
                _ => JsonSchemaType.String
            });
        }
        return type;
    }

    // Enumerates the schema and its allOf/anyOf/oneOf subschemas depth-first
    private static IEnumerable<IOpenApiSchema> EnumerateComposition(IOpenApiSchema? schema, Func<IOpenApiSchema, bool> descend) =>
        schema is null
            ? []
            : Traverse(schema, s => descend(s) ? GetComposedSchemas(s) : []);

    // Enumerates the schema and its descendants depth-first, yielding each
    // (resolved) schema once so that repeated references and cycles don't cause
    // exponential work. A schema first reached at the depth limit is revisited
    // when it's reached again at a shallower depth, so that its descendants
    // aren't skipped depending on the order of the branches.
    private static IEnumerable<IOpenApiSchema> Traverse(IOpenApiSchema schema, Func<IOpenApiSchema, IEnumerable<IOpenApiSchema>> getChildren)
    {
        var shallowestDepths = new Dictionary<IOpenApiSchema, int>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<(IOpenApiSchema Schema, int Depth)>();
        stack.Push((schema, 0));
        while (stack.Count > 0)
        {
            var (current, depth) = stack.Pop();
            var target = ResolveTarget(current);
            if (shallowestDepths.TryGetValue(target, out var shallowestDepth))
            {
                if (depth >= shallowestDepth)
                {
                    continue;
                }
                shallowestDepths[target] = depth;
            }
            else
            {
                shallowestDepths[target] = depth;
                yield return current;
            }

            if (depth < MaxDepth)
            {
                foreach (var child in getChildren(current).Reverse())
                {
                    stack.Push((child, depth + 1));
                }
            }
        }
    }

    private static IOpenApiSchema ResolveTarget(IOpenApiSchema schema) =>
        schema is OpenApiSchemaReference reference ? (IOpenApiSchema?)reference.Target ?? schema : schema;

    // Finds the declarations of the property in the schema and its allOf
    // subschemas (incl. references), which all apply to the value
    private static IEnumerable<IOpenApiSchema> FindAllOfPropertySchemas(IOpenApiSchema schema, string propertyName)
    {
        foreach (var current in Traverse(schema, s => s.AllOf ?? []))
        {
            if (current.Properties?.TryGetValue(propertyName, out var propertySchema) == true)
            {
                yield return propertySchema;
            }
        }
    }

    private static bool IsDeclaredInSibling(IList<IOpenApiSchema> allOf, int index, string propertyName) =>
        allOf.Where((_, i) => i != index)
            .Any(s => GetPropertyNames(s).Contains(propertyName, StringComparer.Ordinal));

    private static IEnumerable<IOpenApiSchema> GetComposedSchemas(IOpenApiSchema schema) =>
        (schema.AllOf ?? []).Concat(schema.AnyOf ?? []).Concat(schema.OneOf ?? []);

    private const int MaxItemsSchemaConjunctions = 32;

    // Gets the sets of items schemas that apply to array items together: the items of
    // the schema and of its allOf subschemas all apply, while the subschemas of each anyOf/oneOf
    // are alternatives, each combined with the items schemas that apply regardless of them
    private static List<List<IOpenApiSchema>> GetItemsSchemaConjunctions(IOpenApiSchema schema)
    {
        List<List<IOpenApiSchema>> Combine(List<List<IOpenApiSchema>> left, List<List<IOpenApiSchema>> right) =>
            [.. left.SelectMany(l => right.Select(r => l.Concat(r).Distinct(ReferenceEqualityComparer.Instance).Cast<IOpenApiSchema>().ToList()))
                .Take(MaxItemsSchemaConjunctions)];

        var memo = new Dictionary<IOpenApiSchema, List<List<IOpenApiSchema>>>(ReferenceEqualityComparer.Instance);
        var inProgress = new HashSet<IOpenApiSchema>(ReferenceEqualityComparer.Instance);

        List<List<IOpenApiSchema>> Get(IOpenApiSchema current)
        {
            var target = ResolveTarget(current);
            if (memo.TryGetValue(target, out var cached))
            {
                return cached;
            }
            List<List<IOpenApiSchema>> result = [current.Items is null ? [] : [current.Items]];
            // recursive schemas don't add other items schemas
            if (!inProgress.Add(target))
            {
                return result;
            }

            foreach (var allOf in current.AllOf ?? [])
            {
                result = Combine(result, Get(allOf));
            }

            // anyOf and oneOf both apply, so each keyword's alternatives are combined separately
            foreach (var alternatives in (IList<IOpenApiSchema>?[])[current.AnyOf, current.OneOf])
            {
                if (alternatives is { Count: > 0 })
                {
                    result = Combine(result, [.. alternatives.SelectMany(Get)]);
                }
            }

            _ = inProgress.Remove(target);
            memo[target] = result;
            return result;
        }

        return [.. Get(schema).Where(c => c.Count > 0)];
    }

    private static JsonNode? ResolveItem(string item, List<IOpenApiSchema> itemsSchemas, SchemaValidationDirection direction, bool strictNullableEnums)
    {
        JsonNode? first = null;
        var candidates = itemsSchemas
            .SelectMany(s => GetPrimitiveInterpretations(item, s))
            .DistinctBy(c => c?.ToJsonString());
        foreach (var candidate in candidates)
        {
            if (itemsSchemas.All(s => Validate(candidate, s, direction, strictNullableEnums: strictNullableEnums).Count == 0))
            {
                return candidate;
            }
            first ??= candidate;
        }
        return first;
    }

    // Gets the interpretations of a raw value as each of the primitive types allowed by
    // the schema, starting with the most likely one, and ending with the value as a string
    private static IEnumerable<JsonNode?> GetPrimitiveInterpretations(string value, IOpenApiSchema schema)
    {
        var type = GetEffectiveType(schema) ?? GetEnumType(schema);
        yield return CoercePrimitive(value, type);
        if (type is not null)
        {
            foreach (var primitiveType in (JsonSchemaType[])[JsonSchemaType.Integer, JsonSchemaType.Number, JsonSchemaType.Boolean, JsonSchemaType.Null])
            {
                if (type.Value.HasFlag(primitiveType))
                {
                    yield return CoercePrimitive(value, primitiveType);
                }
            }
        }
        yield return JsonValue.Create(value);
    }

    // schemas without a type, e.g. { enum: [1, 2] }, are interpreted using the types of their enum values
    private static JsonValue? CoercePrimitive(string value, IOpenApiSchema? schema) =>
        CoercePrimitive(value, GetEffectiveType(schema) ?? GetEnumType(schema));

    private static JsonValue? CoercePrimitive(string value, JsonSchemaType? type)
    {
        if (type is null)
        {
            return JsonValue.Create(value);
        }

        if (type.Value.HasFlag(JsonSchemaType.Integer))
        {
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
            {
                return JsonValue.Create(l);
            }
            // integers without a range can exceed 64 bits, so keep them lossless
            if (BigInteger.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var big))
            {
                return JsonNode.Parse(big.ToString(CultureInfo.InvariantCulture))!.AsValue();
            }
        }
        if (type.Value.HasFlag(JsonSchemaType.Number) &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) &&
            double.IsFinite(d))
        {
            // keep the number as written, because converting it to double can round it,
            // e.g. 9007199254740993 to 9007199254740992, which could match a different enum value
            var trimmed = value.Trim();
            if (JsonNumberRegex().IsMatch(trimmed))
            {
                return JsonNode.Parse(trimmed)!.AsValue();
            }
            return decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var m)
                ? JsonValue.Create(m)
                : JsonValue.Create(d);
        }
        if (type.Value.HasFlag(JsonSchemaType.Boolean) && bool.TryParse(value, out var b))
        {
            return JsonValue.Create(b);
        }
        if (type.Value.HasFlag(JsonSchemaType.Null) && value.Length == 0)
        {
            return null;
        }

        return JsonValue.Create(value);
    }

    private static void ValidateCore(
        JsonElement value,
        IOpenApiSchema? schema,
        SchemaValidationDirection direction,
        string path,
        List<SchemaValidationError> errors,
        ValidationState state,
        int depth)
    {
        if (schema is null || state.BudgetExceeded)
        {
            return;
        }
        if (++state.Evaluations > MaxEvaluations)
        {
            state.BudgetExceeded = true;
            return;
        }
        if (depth > MaxDepth)
        {
            errors.Add(new(path, $"Schema is nested deeper than the supported maximum of {MaxDepth} levels, so the value couldn't be validated"));
            return;
        }

        // errors reported for this value start here; earlier errors belong to
        // other values, so they don't need to be considered for deduplication
        var firstError = errors.Count;
        if (!ValidateType(value, schema, path, errors))
        {
            // no point validating further if the type doesn't match
            return;
        }

        ValidateEnum(value, schema, path, errors, state.StrictNullableEnums);

        if (value.ValueKind == JsonValueKind.Object)
        {
            ValidateObject(value, schema, direction, path, errors, state, depth);
        }
        else if (value.ValueKind == JsonValueKind.Array && schema.Items is not null)
        {
            var i = 0;
            foreach (var item in value.EnumerateArray())
            {
                ValidateCore(item, schema.Items, direction, $"{path}[{i}]", errors, state, depth + 1);
                i++;
            }
        }

        if (schema.AllOf is { Count: > 0 })
        {
            var seen = new HashSet<SchemaValidationError>(errors.Skip(firstError));
            for (var i = 0; i < schema.AllOf.Count; i++)
            {
                foreach (var subError in ValidateComposed(value, schema.AllOf[i], direction, path, state, depth + 1))
                {
                    var error = subError;
                    if (error.UndefinedProperty is not null &&
                        error.Path == GetPropertyPath(path, error.UndefinedProperty) &&
                        IsDeclaredInSibling(schema.AllOf, i, error.UndefinedProperty))
                    {
                        // additionalProperties: false applies to each subschema on its own,
                        // which is spec-compliant but often unexpected
                        error = error with
                        {
                            Message = $"{error.Message}. The property is declared in a sibling allOf schema; additionalProperties: false applies per subschema",
                            UndefinedProperty = null
                        };
                    }

                    // subschemas can report the same error, e.g. when they reference the same schema
                    if (seen.Add(error))
                    {
                        errors.Add(error);
                    }
                }
            }
        }

        if (schema.AnyOf is { Count: > 0 } &&
            !schema.AnyOf.Any(s => IsValid(value, s, direction, path, state, depth)))
        {
            errors.Add(new(path, "Value doesn't match any of the schemas in 'anyOf'"));
        }

        if (schema.OneOf is { Count: > 0 } &&
            schema.Discriminator?.PropertyName is { Length: > 0 } &&
            value.ValueKind == JsonValueKind.Object)
        {
            ValidateDiscriminatedOneOf(value, schema, schema.Discriminator, direction, path, errors, firstError, state, depth);
        }
        else if (schema.OneOf is { Count: > 0 })
        {
            var matches = schema.OneOf.Count(s => IsValid(value, s, direction, path, state, depth));
            if (matches == 0)
            {
                errors.Add(new(path, "Value doesn't match any of the schemas in 'oneOf'"));
            }
            else if (matches > 1 && !state.OneOfAsAnyOf)
            {
                errors.Add(new(path, $"Value matches {matches} schemas in 'oneOf' but must match exactly one"));
            }
        }
    }

    // Validates the value only against the oneOf branch selected by the
    // discriminator, so that overlapping branches don't cause false positives
    private static void ValidateDiscriminatedOneOf(
        JsonElement value,
        IOpenApiSchema schema,
        OpenApiDiscriminator discriminator,
        SchemaValidationDirection direction,
        string path,
        List<SchemaValidationError> errors,
        int firstError,
        ValidationState state,
        int depth)
    {
        var propertyName = discriminator.PropertyName!;
        var oneOf = schema.OneOf!;
        var errorPath = path;
        IOpenApiSchema? candidate;
        string source;
        if (!value.TryGetProperty(propertyName, out var discriminatorValue))
        {
            if (discriminator.DefaultMapping is null)
            {
                errors.Add(new(path, $"Missing discriminator property '{propertyName}' required to select a schema in 'oneOf'"));
                return;
            }
            candidate = discriminator.DefaultMapping;
            source = "Discriminator default mapping";
        }
        else if (discriminatorValue.ValueKind != JsonValueKind.String)
        {
            errors.Add(new(GetPropertyPath(path, propertyName), $"Discriminator property '{propertyName}' must be a string but got {DescribeValueKind(discriminatorValue)}"));
            return;
        }
        else
        {
            var discriminatorName = discriminatorValue.GetString()!;
            errorPath = GetPropertyPath(path, propertyName);
            source = $"Discriminator value '{discriminatorName}'";
            // explicit mappings take precedence over implicit ones, which use
            // the name of the referenced component schema
            candidate = discriminator.Mapping is not null &&
                discriminator.Mapping.TryGetValue(discriminatorName, out var mapped)
                ? mapped
                : oneOf.FirstOrDefault(s => GetSchemaName(s) == discriminatorName);
            if (candidate is null && discriminator.DefaultMapping is not null)
            {
                candidate = discriminator.DefaultMapping;
                source = "Discriminator default mapping";
            }
            if (candidate is null)
            {
                var allowed = GetDiscriminatorValues(oneOf, discriminator, state.DocumentUri);
                var allowedMessage = allowed.Count > 0
                    ? $". Allowed values: {string.Join(", ", allowed.Select(v => $"'{v}'"))}"
                    : string.Empty;
                errors.Add(new(errorPath, $"Discriminator value '{discriminatorName}' doesn't map to any schema in 'oneOf'{allowedMessage}"));
                return;
            }
        }

        // mappings must not select a schema outside the declared alternatives,
        // otherwise the value could bypass oneOf validation
        var selected = FindOneOfBranch(oneOf, candidate, state.DocumentUri);
        if (selected is null)
        {
            var schemaName = GetSchemaName(candidate) is { } name ? $"schema '{name}'" : "a schema";
            errors.Add(new(errorPath, $"{source} maps to {schemaName}, which isn't one of the schemas in 'oneOf'"));
            return;
        }

        var seen = new HashSet<SchemaValidationError>(errors.Skip(firstError));
        foreach (var error in ValidateComposed(value, selected, direction, path, state, depth + 1))
        {
            if (seen.Add(error))
            {
                errors.Add(error);
            }
        }
    }

    /// <summary>
    /// Gets the oneOf branch selected by the schema's discriminator for the value,
    /// or null if the schema has no discriminator or the value doesn't select a branch.
    /// </summary>
    public static IOpenApiSchema? GetDiscriminatedBranch(JsonNode? value, IOpenApiSchema schema, Uri? documentUri)
    {
        if (schema.OneOf is not { Count: > 0 } oneOf ||
            schema.Discriminator is not { PropertyName: { Length: > 0 } propertyName } discriminator ||
            value is not JsonObject obj)
        {
            return null;
        }

        IOpenApiSchema? candidate;
        if (!obj.TryGetPropertyValue(propertyName, out var discriminatorValue))
        {
            candidate = discriminator.DefaultMapping;
        }
        else if (discriminatorValue is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var discriminatorName))
        {
            candidate = (discriminator.Mapping is not null &&
                discriminator.Mapping.TryGetValue(discriminatorName, out var mapped)
                ? mapped
                : oneOf.FirstOrDefault(s => GetSchemaName(s) == discriminatorName)) ?? discriminator.DefaultMapping;
        }
        else
        {
            return null;
        }

        return candidate is null ? null : FindOneOfBranch(oneOf, candidate, documentUri);
    }

    // References are compared by their complete reference, including the
    // document, because Microsoft.OpenApi resolves references to schemas in
    // other documents to same-named local schemas, which would otherwise make
    // same-named schemas from different documents match
    private static IOpenApiSchema? FindOneOfBranch(IList<IOpenApiSchema> oneOf, IOpenApiSchema candidate, Uri? documentUri)
    {
        var target = ResolveTarget(candidate);
        var reference = GetFullReference(candidate, documentUri);
        return oneOf.FirstOrDefault(s =>
            reference is not null && GetFullReference(s, documentUri) is { } branchReference
                ? string.Equals(branchReference, reference, StringComparison.Ordinal)
                : ReferenceEquals(ResolveTarget(s), target));
    }

    // Self-relative references, like 'pets.yaml#/components/schemas/Cat' in
    // pets.yaml, are resolved against the URI of the spec, so that they match
    // fragment-only references to the same schema
    private static string? GetFullReference(IOpenApiSchema schema, Uri? documentUri)
    {
        if (schema is not OpenApiSchemaReference { Reference.ReferenceV3: { } reference })
        {
            return null;
        }

        var fragmentIndex = reference.IndexOf('#', StringComparison.Ordinal);
        if (documentUri is null || fragmentIndex < 0)
        {
            return reference;
        }

        var document = reference[..fragmentIndex];
        if (document.Length > 0)
        {
            if (!Uri.TryCreate(documentUri, document, out var resolved))
            {
                return reference;
            }
            documentUri = resolved;
        }
        return documentUri.GetLeftPart(UriPartial.Query) + reference[fragmentIndex..];
    }

    // explicit mappings take precedence over implicit names, so implicit names
    // that are remapped are only allowed if their mapping stays within oneOf
    private static List<string> GetDiscriminatorValues(IList<IOpenApiSchema> oneOf, OpenApiDiscriminator discriminator, Uri? documentUri)
    {
        var mapping = discriminator.Mapping ?? new Dictionary<string, OpenApiSchemaReference>();
        return [.. mapping
            .Where(m => FindOneOfBranch(oneOf, m.Value, documentUri) is not null)
            .Select(m => m.Key)
            .Concat(oneOf.Select(GetSchemaName).OfType<string>().Where(n => !mapping.ContainsKey(n)))
            .Distinct(StringComparer.Ordinal)];
    }

    private static string? GetSchemaName(IOpenApiSchema schema) =>
        schema is OpenApiSchemaReference reference ? reference.Reference?.Id : null;

    private static bool IsValid(JsonElement value, IOpenApiSchema schema, SchemaValidationDirection direction, string path, ValidationState state, int depth) =>
        ValidateComposed(value, schema, direction, path, state, depth + 1).Count == 0;

    // Composition keywords can reference the same subschema many times for the
    // same value. Within a single validation, a path identifies a value, so
    // results are memoized per (resolved schema, path, depth) to avoid exponential
    // work. Depth is part of the key, because results near the depth limit differ.
    private static List<SchemaValidationError> ValidateComposed(JsonElement value, IOpenApiSchema schema, SchemaValidationDirection direction, string path, ValidationState state, int depth)
    {
        var target = ResolveTarget(schema);
        if (state.Memo.TryGetValue((target, path, depth), out var cached))
        {
            return cached;
        }

        var subErrors = new List<SchemaValidationError>();
        ValidateCore(value, schema, direction, path, subErrors, state, depth);
        state.Memo[(target, path, depth)] = subErrors;
        return subErrors;
    }

    private static bool ValidateType(JsonElement value, IOpenApiSchema schema, string path, List<SchemaValidationError> errors)
    {
        if (schema.Type is not { } type || type == 0)
        {
            return true;
        }

        var matches = value.ValueKind switch
        {
            JsonValueKind.Null => type.HasFlag(JsonSchemaType.Null),
            JsonValueKind.True or JsonValueKind.False => type.HasFlag(JsonSchemaType.Boolean),
            JsonValueKind.String => type.HasFlag(JsonSchemaType.String),
            JsonValueKind.Object => type.HasFlag(JsonSchemaType.Object),
            JsonValueKind.Array => type.HasFlag(JsonSchemaType.Array),
            JsonValueKind.Number => type.HasFlag(JsonSchemaType.Number) ||
                (type.HasFlag(JsonSchemaType.Integer) && IsInteger(value)),
            JsonValueKind.Undefined => true,
            _ => true
        };

        if (!matches)
        {
            errors.Add(new(path, $"Expected {DescribeType(type)} but got {DescribeValueKind(value)}"));
        }

        return matches;
    }

    // checks the raw JSON number exactly: integers can exceed the range of long
    // and decimal, and conversions round away fractions such as 1.00000000000000000000000000001
    private static bool IsInteger(JsonElement value) =>
        value.TryGetInt64(out _) || IsIntegralJsonNumber(value.GetRawText());

    private static bool IsIntegralJsonNumber(string number)
    {
        var text = number.AsSpan().TrimStart('-');
        var exponentIndex = text.IndexOfAny('e', 'E');
        var exponent = BigInteger.Zero;
        if (exponentIndex >= 0)
        {
            if (!BigInteger.TryParse(text[(exponentIndex + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
            {
                return false;
            }
            text = text[..exponentIndex];
        }

        var dotIndex = text.IndexOf('.');
        var integerPart = dotIndex >= 0 ? text[..dotIndex] : text;
        var fraction = dotIndex >= 0 ? text[(dotIndex + 1)..] : [];
        var digits = string.Concat(integerPart, fraction);
        var significant = digits.TrimEnd('0');
        if (significant.TrimStart('0').Length == 0)
        {
            return true;
        }

        // value = significant digits * 10^(exponent - fraction digits + trailing zeros)
        return exponent - fraction.Length + (digits.Length - significant.Length) >= 0;
    }

    private static void ValidateEnum(JsonElement value, IOpenApiSchema schema, string path, List<SchemaValidationError> errors, bool strictNullableEnums)
    {
        if (schema.Enum is not { Count: > 0 })
        {
            return;
        }

        var node = JsonNode.Parse(value.GetRawText());
        if (schema.Enum.Any(e => JsonNode.DeepEquals(e, node)))
        {
            return;
        }

        // OAS 3.0 nullable enums: null is allowed if the schema allows null.
        // Microsoft.OpenApi maps 'nullable' to the null type, so this can't be
        // distinguished from OAS 3.1, where null must be listed in the enum
        if (!strictNullableEnums && node is null && schema.Type is { } type && type.HasFlag(JsonSchemaType.Null))
        {
            return;
        }

        var allowed = string.Join(", ", schema.Enum.Select(e => e?.ToJsonString() ?? "null"));
        errors.Add(new(path, $"Value {value.GetRawText()} isn't one of the allowed values: {allowed}"));
    }

    private static void ValidateObject(
        JsonElement value,
        IOpenApiSchema schema,
        SchemaValidationDirection direction,
        string path,
        List<SchemaValidationError> errors,
        ValidationState state,
        int depth)
    {
        if (schema.Required is { Count: > 0 })
        {
            foreach (var requiredProperty in schema.Required)
            {
                if (value.TryGetProperty(requiredProperty, out _))
                {
                    continue;
                }

                // readOnly properties aren't sent in requests, writeOnly
                // properties aren't returned in responses
                if (FindAllOfPropertySchemas(schema, requiredProperty).Any(propertySchema =>
                    (direction == SchemaValidationDirection.Request && propertySchema.ReadOnly) ||
                    (direction == SchemaValidationDirection.Response && propertySchema.WriteOnly)))
                {
                    continue;
                }

                errors.Add(new(path, $"Missing required property '{requiredProperty}'"));
            }
        }

        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            var propertyPath = GetPropertyPath(path, property.Name);
            var propertySchema = schema.Properties?.TryGetValue(property.Name, out var declaredSchema) == true
                ? declaredSchema
                : schema.AdditionalProperties;
            if (propertySchema is null)
            {
                if (!schema.AdditionalPropertiesAllowed)
                {
                    errors.Add(new(propertyPath, $"Property '{property.Name}' isn't defined in the schema", property.Name));
                }
                continue;
            }

            if (propertyNames.Add(property.Name))
            {
                ValidateCore(property.Value, propertySchema, direction, propertyPath, errors, state, depth + 1);
                continue;
            }

            // duplicate property names share paths, which are used as memo keys,
            // so validate each repeated value without the memoized results of the others
            var memo = state.Memo;
            state.Memo = [];
            try
            {
                ValidateCore(property.Value, propertySchema, direction, propertyPath, errors, state, depth + 1);
            }
            finally
            {
                state.Memo = memo;
            }
        }
    }

    // Use bracket notation for property names that would make the path
    // ambiguous (e.g. 'a.b' vs. 'a' -> 'b'), because paths are also used as memo keys
    private static string GetPropertyPath(string path, string propertyName) =>
        propertyName.Length == 0 || propertyName.IndexOfAny(['.', '[', ']', '"']) >= 0
            ? $"{path}[{JsonSerializer.Serialize(propertyName)}]"
            : $"{path}.{propertyName}";

    private static string DescribeType(JsonSchemaType type)
    {
        var names = Enum.GetValues<JsonSchemaType>()
            .Where(t => type.HasFlag(t))
            .OrderBy(t => t == JsonSchemaType.Null)
            .Select(t => t.ToString().ToLowerInvariant());
        return string.Join(" or ", names);
    }

    private static string DescribeValueKind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.String => "string",
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.Number => IsInteger(value) ? "integer" : "number",
        _ => value.ValueKind.ToString().ToLowerInvariant()
    };

    [GeneratedRegex(@"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex JsonNumberRegex();
}
