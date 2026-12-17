// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Plugins.Utils;
using Microsoft.OpenApi;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DevProxy.Plugins.Mocking;

/// <summary>
/// A path or query parameter from the request.
/// </summary>
/// <param name="Values">Raw values of the parameter. When <paramref name="Decode"/>
/// is set, they're still encoded, so that arrays are split before decoding items.</param>
/// <param name="Decode">Function that decodes values, or null if they aren't encoded.</param>
internal sealed record ReflectedParameter(string Name, IReadOnlyList<string> Values, ParameterStyle Style, bool Explode, Func<string, string>? Decode = null);

/// <summary>
/// Reflects request values in generated response bodies, so that mocked
/// responses are consistent with the request.
/// </summary>
internal static partial class OpenApiRequestReflector
{
    private const int MaxDepth = 32;
    // bounds total work, e.g. for schemas that reference the same subschema
    // repeatedly or large request arrays. Reflection is skipped when exceeded
    private const int MaxEvaluations = 100_000;

    private sealed class Context(bool strictNullableEnums, Uri? documentUri)
    {
        private int _evaluations;

        public bool StrictNullableEnums { get; } = strictNullableEnums;
        public Uri? DocumentUri { get; } = documentUri;
        public Dictionary<(object? Value, IOpenApiSchema Schema), bool> ConstraintResults { get; } = new(ReferencePairComparer.Instance);
        public Dictionary<(object? Value, IOpenApiSchema Schema), bool> StructureResults { get; } = new(ReferencePairComparer.Instance);

        // cached results are stale after values change
        public void ClearCaches()
        {
            ConstraintResults.Clear();
            StructureResults.Clear();
        }

        public void Charge(int work = 1)
        {
            _evaluations += work;
            if (_evaluations > MaxEvaluations)
            {
                throw new BudgetExceededException();
            }
        }
    }

    private sealed class ReferencePairComparer : IEqualityComparer<(object? Value, IOpenApiSchema Schema)>
    {
        public static ReferencePairComparer Instance { get; } = new();

        public bool Equals((object? Value, IOpenApiSchema Schema) x, (object? Value, IOpenApiSchema Schema) y) =>
            ReferenceEquals(x.Value, y.Value) && ReferenceEquals(x.Schema, y.Schema);

        public int GetHashCode((object? Value, IOpenApiSchema Schema) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Value), RuntimeHelpers.GetHashCode(obj.Schema));
    }

#pragma warning disable CA1032, CA1064 // only thrown and caught inside this class
    private sealed class BudgetExceededException : Exception
    {
    }
#pragma warning restore CA1032, CA1064

    /// <summary>
    /// Sets properties of the response body to matching request values. First
    /// copies top-level request body fields to response properties with the same
    /// name. Object values are merged into the existing response value, except
    /// read-only and write-only properties at any level. Then sets response
    /// properties to the values of path and query parameters with the same name,
    /// or at the JSON pointer mapped to the parameter's name in <paramref name="mappings"/>.
    /// Values are converted to the type of the response property and only set
    /// when they're valid for all of its declarations, including value
    /// constraints like bounds, lengths and patterns.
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

        try
        {
            // a generated body with duplicate property names can't be reflected into
            _ = CountNodes(body);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (requestBody is not null)
        {
            try
            {
                // materializes the properties, which throws on duplicate names
                _ = CountNodes(requestBody);
            }
            catch (ArgumentException)
            {
                requestBody = null;
            }
        }

        var context = new Context(strictNullableEnums, documentUri);
        JsonObject result;
        try
        {
            result = Reflect(body, schema, parameters, requestBody, mappings, context);
        }
        catch (BudgetExceededException)
        {
            return false;
        }

        if (JsonNode.DeepEquals(body, result))
        {
            return false;
        }

        body.Clear();
        foreach (var (name, value) in result.ToList())
        {
            _ = result.Remove(name);
            body[name] = value;
        }
        return true;
    }

    private static JsonObject Reflect(
        JsonObject body,
        IOpenApiSchema schema,
        IEnumerable<ReflectedParameter> parameters,
        JsonObject? requestBody,
        IReadOnlyDictionary<string, string>? mappings,
        Context context)
    {
        var working = (JsonObject)body.DeepClone();
        // a change must keep the response valid, including constraints of
        // enclosing objects. When the generated response already isn't valid,
        // eg. an inaccurate example, only the changed value is checked
        var checkResponse = IsValid(working, [schema], context);

        var responseSize = CountNodes(working);

        bool TryApply(Func<JsonObject, bool> apply)
        {
            context.Charge(responseSize);
            var candidate = (JsonObject)working.DeepClone();
            if (!apply(candidate))
            {
                return false;
            }
            // cached results of the candidate's nodes are stale after the change
            context.ClearCaches();
            if (checkResponse && !IsValid(candidate, [schema], context))
            {
                return false;
            }
            working = candidate;
            return true;
        }

        var applied = new List<(string Pointer, List<IOpenApiSchema> Schemas, bool FromBody)>();

        // select oneOf/anyOf branches, eg. by discriminator, using the request
        // body too, regardless of the order of its properties
        JsonObject? lookup = null;
        if (requestBody is not null)
        {
            context.Charge(responseSize + CountNodes(requestBody));
            lookup = (JsonObject)working.DeepClone();
            foreach (var (name, value) in requestBody)
            {
                lookup[name] = value?.DeepClone();
            }
        }

        // check before cloning the response, which is costly for large responses
        var bodyFields = (requestBody ?? [])
            .Select(p => (Name: p.Key, Value: p.Value, Schemas: GetPropertySchemas([schema], lookup, p.Key, context)))
            .Where(f => IsReflectable(f.Schemas))
            .ToList();

        // apply related fields together first, eg. a discriminator and the
        // fields of its branch, which individually might leave the response invalid
        var together = new List<(string Name, List<IOpenApiSchema> Schemas)>();
        if (bodyFields.Count > 1 && TryApply(candidate =>
        {
            foreach (var (name, value, propertySchemas) in bodyFields)
            {
                var merged = Merge(value, candidate[name], propertySchemas, context, 0);
                if (IsValid(merged, propertySchemas, context) && !IsProhibited(merged, propertySchemas, true, context))
                {
                    candidate[name] = merged;
                    together.Add((name, propertySchemas));
                }
            }
            return together.Count > 0;
        }))
        {
            applied.AddRange(together.Select(f => ("/" + EscapePointerSegment(f.Name), f.Schemas, true)));
            bodyFields.Clear();
        }

        foreach (var (name, value, propertySchemas) in bodyFields)
        {
            var pointer = "/" + EscapePointerSegment(name);
            if (TryApply(candidate =>
            {
                var merged = Merge(value, candidate[name], propertySchemas, context, 0);
                if (!IsValid(merged, propertySchemas, context) || IsProhibited(merged, propertySchemas, true, context))
                {
                    return false;
                }

                candidate[name] = merged;
                return true;
            }))
            {
                applied.Add((pointer, propertySchemas, true));
            }
        }

        foreach (var parameter in parameters)
        {
            if (parameter.Values.Count == 0)
            {
                continue;
            }

            var pointer = mappings is not null && mappings.TryGetValue(parameter.Name, out var mapped) ?
                mapped : "/" + EscapePointerSegment(parameter.Name);
            if (!TryResolve(working, schema, pointer, context, out _, out _, out var declarations) ||
                declarations.Any(s => s.WriteOnly))
            {
                continue;
            }
            List<IOpenApiSchema> resolvedSchemas = [];
            if (TryApply(candidate =>
            {
                if (!TryResolve(candidate, schema, pointer, context, out var parent, out var propertyName, out var propertySchemas) ||
                    propertySchemas.Any(s => s.WriteOnly))
                {
                    return false;
                }

                // convert using all declarations, because eg. only one of them might declare the type
                var conversionSchema = propertySchemas.Count == 1 ? propertySchemas[0] : new OpenApiSchema { AllOf = propertySchemas };
                var values = OpenApiSchemaValidator.GetParameterValueCandidates(
                    parameter.Values, conversionSchema, parameter.Name, parameter.Style, parameter.Explode,
                    parameter.Decode, SchemaValidationDirection.Response, context.StrictNullableEnums);
                // null is a valid candidate, eg. for nullable properties
                var match = values.Select(c => (Value: c, Found: true)).FirstOrDefault(c => IsValid(c.Value, propertySchemas, context));
                if (!match.Found)
                {
                    return false;
                }

                parent[propertyName] = match.Value;
                // cached results of the candidate's ancestors are stale after the change
                context.ClearCaches();
                // the value can select a different branch, eg. when it's a discriminator
                if (!TryResolve(candidate, schema, pointer, context, out _, out _, out var appliedSchemas) ||
                    IsProhibited(match.Value, appliedSchemas, false, context) ||
                    !IsValid(match.Value, appliedSchemas, context))
                {
                    return false;
                }
                resolvedSchemas = appliedSchemas;
                return true;
            }))
            {
                // the parameter value replaces earlier values at the pointer
                _ = applied.RemoveAll(a => string.Equals(a.Pointer, pointer, StringComparison.Ordinal));
                applied.Add((pointer, resolvedSchemas, false));
            }
        }

        return Stabilize(body, working, schema, applied, checkResponse, context);
    }

    // later changes can select a different oneOf/anyOf branch, eg. by changing
    // the discriminator, under which earlier values are read-only, write-only or
    // declared differently, so restore their generated values until it's stable
    private static JsonObject Stabilize(
        JsonObject body,
        JsonObject working,
        IOpenApiSchema schema,
        List<(string Pointer, List<IOpenApiSchema> Schemas, bool FromBody)> applied,
        bool checkResponse,
        Context context)
    {
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var entry in applied.ToList())
            {
                // earlier iterations might have changed the response
                context.ClearCaches();
                if (TryResolve(working, schema, entry.Pointer, context, out var parent, out var propertyName, out var declarations) &&
                    !IsProhibited(parent[propertyName], declarations, entry.FromBody, context) &&
                    declarations.Count == entry.Schemas.Count &&
                    declarations.Zip(entry.Schemas).All(p => ReferenceEquals(p.First, p.Second)))
                {
                    // descendants can be in a different branch too, eg. when a
                    // parameter changed a nested discriminator
                    _ = TryGetPointerValue(body, entry.Pointer, out var generatedValue);
                    var parameterPointers = entry.FromBody ?
                        applied.Where(a => !a.FromBody).Select(a => a.Pointer).ToHashSet(StringComparer.Ordinal) : [];
                    changed |= RestoreUnreflectable(parent[propertyName], generatedValue, declarations, entry.Pointer, entry.FromBody, parameterPointers, context, 0);
                    continue;
                }

                _ = applied.Remove(entry);
                changed = true;
                // the new branch might not declare the property, so find it in the JSON
                if (!TryGetPointerParent(working, entry.Pointer, out parent, out propertyName))
                {
                    // the value's parent is gone, so the value is too
                    continue;
                }
                if (TryGetPointerValue(body, entry.Pointer, out var generated))
                {
                    parent[propertyName] = generated?.DeepClone();
                }
                else
                {
                    _ = parent.Remove(propertyName);
                }
            }
        }

        context.ClearCaches();
        return !checkResponse || IsValid(working, [schema], context) ? working : (JsonObject)body.DeepClone();
    }

    // restores generated values of, or removes, request values in the node
    // that are undeclared, write-only or, for body values, read-only in the
    // branches that the node selects. Returns whether anything changed
    private static bool RestoreUnreflectable(
        JsonNode? node,
        JsonNode? generated,
        List<IOpenApiSchema> schemas,
        string pointer,
        bool fromBody,
        HashSet<string> skippedPointers,
        Context context,
        int depth)
    {
        context.Charge();
        if (depth > MaxDepth)
        {
            return false;
        }

        var changed = false;
        switch (node)
        {
            case JsonObject obj:
                var generatedObject = generated as JsonObject;
                foreach (var (name, child) in obj.ToList())
                {
                    var childPointer = pointer + "/" + EscapePointerSegment(name);
                    JsonNode? generatedChild = null;
                    var hasGenerated = generatedObject is not null && generatedObject.TryGetPropertyValue(name, out generatedChild);
                    // generated values and values that other entries own aren't request values of this entry
                    if ((hasGenerated && JsonNode.DeepEquals(child, generatedChild)) || skippedPointers.Contains(childPointer))
                    {
                        continue;
                    }

                    var childSchemas = GetPropertySchemas(schemas, obj, name, context);
                    if (childSchemas.Count == 0 || IsProhibited(child, childSchemas, fromBody, context))
                    {
                        if (hasGenerated)
                        {
                            obj[name] = generatedChild?.DeepClone();
                        }
                        else
                        {
                            _ = obj.Remove(name);
                        }
                        // the change can select different branches for the remaining properties
                        context.ClearCaches();
                        changed = true;
                        continue;
                    }
                    changed |= RestoreUnreflectable(child, generatedChild, childSchemas, childPointer, fromBody, skippedPointers, context, depth + 1);
                }
                break;
            case JsonArray array:
                var itemSchemas = schemas
                    .SelectMany(s => GetApplicableSchemas(s, array, context, 0, new HashSet<IOpenApiSchema>(ReferenceEqualityComparer.Instance)))
                    .Select(s => s.Items)
                    .OfType<IOpenApiSchema>()
                    .ToList();
                var generatedArray = generated as JsonArray;
                for (var i = 0; i < array.Count; i++)
                {
                    var generatedItem = generatedArray is not null && i < generatedArray.Count ? generatedArray[i] : null;
                    changed |= RestoreUnreflectable(array[i], generatedItem, itemSchemas, pointer + "/" + i.ToString(CultureInfo.InvariantCulture), fromBody, skippedPointers, context, depth + 1);
                }
                break;
            default:
                break;
        }
        return changed;
    }

    private static bool TryGetPointerParent(JsonObject body, string pointer, out JsonObject parent, out string propertyName)
    {
        parent = body;
        propertyName = string.Empty;
        var segments = pointer[1..].Split('/').Select(UnescapePointerSegment).ToArray();
        foreach (var segment in segments[..^1])
        {
            if (parent[segment] is not JsonObject child)
            {
                return false;
            }
            parent = child;
        }
        propertyName = segments[^1];
        return parent.ContainsKey(propertyName);
    }

    private static bool TryGetPointerValue(JsonObject body, string pointer, out JsonNode? value)
    {
        value = null;
        JsonNode? current = body;
        foreach (var segment in pointer[1..].Split('/').Select(UnescapePointerSegment))
        {
            if (current is not JsonObject obj || !obj.TryGetPropertyValue(segment, out current))
            {
                return false;
            }
        }
        value = current;
        return true;
    }

    // merges a request value into the existing response value, leaving out
    // read-only and write-only properties and properties that aren't declared
    private static JsonNode? Merge(JsonNode? value, JsonNode? existing, List<IOpenApiSchema> schemas, Context context, int depth)
    {
        // the request value can't be filtered beyond the depth limit, so keep the generated value
        if (depth > MaxDepth)
        {
            return existing?.DeepClone();
        }

        switch (value)
        {
            case JsonObject obj:
                return MergeObject(obj, existing as JsonObject, schemas, context, depth);
            case JsonArray array:
                var itemSchemas = schemas
                    .SelectMany(s => GetApplicableSchemas(s, existing, context, 0, new HashSet<IOpenApiSchema>(ReferenceEqualityComparer.Instance)))
                    .Select(s => s.Items)
                    .OfType<IOpenApiSchema>()
                    .ToList();
                return new JsonArray([.. array.Select(item => Merge(item, null, itemSchemas, context, depth + 1))]);
            default:
                return value?.DeepClone();
        }
    }

    private static JsonObject MergeObject(JsonObject value, JsonObject? existing, List<IOpenApiSchema> schemas, Context context, int depth)
    {
        // select oneOf/anyOf branches, eg. by discriminator, using the request
        // values too, regardless of the order of the request's properties
        context.Charge(CountNodes(existing) + CountNodes(value));
        var lookup = existing is null ? [] : (JsonObject)existing.DeepClone();
        foreach (var (name, child) in value)
        {
            lookup[name] = child?.DeepClone();
        }

        var result = existing is null ? [] : (JsonObject)existing.DeepClone();
        var merged = new Dictionary<string, List<IOpenApiSchema>>(StringComparer.Ordinal);
        foreach (var (name, child) in value)
        {
            var childSchemas = GetPropertySchemas(schemas, lookup, name, context);
            // read-only properties keep their generated values
            if (!IsReflectable(childSchemas))
            {
                continue;
            }
            var mergedChild = Merge(child, result[name], childSchemas, context, depth + 1);
            if (IsProhibited(mergedChild, childSchemas, true, context))
            {
                continue;
            }
            result[name] = mergedChild;
            merged[name] = childSchemas;
        }

        // the result can select a different branch than the lookup, eg. when the
        // request's discriminator is read-only, so check the merged properties
        // against the result's branch and restore generated values until it's stable
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (name, usedSchemas) in merged.ToList())
            {
                var childSchemas = GetPropertySchemas(schemas, result, name, context);
                if (IsReflectable(childSchemas) &&
                    !IsProhibited(result[name], childSchemas, true, context) &&
                    childSchemas.Count == usedSchemas.Count &&
                    childSchemas.Zip(usedSchemas).All(p => ReferenceEquals(p.First, p.Second)))
                {
                    continue;
                }

                _ = merged.Remove(name);
                if (existing is not null && existing.TryGetPropertyValue(name, out var generated))
                {
                    result[name] = generated?.DeepClone();
                }
                else
                {
                    _ = result.Remove(name);
                }
                // the change can select different branches for the remaining properties
                context.ClearCaches();
                changed = true;
            }
        }
        return result;
    }

    private static bool IsReflectable(List<IOpenApiSchema> propertySchemas) =>
        propertySchemas.Count > 0 && !propertySchemas.Any(s => s.ReadOnly || s.WriteOnly);

    // whether the value can't be in the response, because the declarations or
    // the oneOf/anyOf alternatives that the value selects are write-only or,
    // for body values, read-only
    private static bool IsProhibited(JsonNode? value, List<IOpenApiSchema> schemas, bool fromBody, Context context)
    {
        var visited = new HashSet<IOpenApiSchema>(ReferenceEqualityComparer.Instance);
        return schemas
            .SelectMany(s => GetApplicableSchemas(s, value, context, 0, visited))
            .Any(s => s.WriteOnly || (fromBody && s.ReadOnly));
    }

    // gets all declarations of the property in the applicable schemas, which a
    // value must satisfy together. Dynamic properties are declared by additionalProperties
    private static List<IOpenApiSchema> GetPropertySchemas(IEnumerable<IOpenApiSchema> schemas, JsonNode? instance, string name, Context context)
    {
        var applicable = schemas
            .SelectMany(s => GetApplicableSchemas(s, instance, context, 0, new HashSet<IOpenApiSchema>(ReferenceEqualityComparer.Instance)))
            .ToList();
        var declared = applicable
            .Select(s => s.Properties is not null && s.Properties.TryGetValue(name, out var p) ? p : null)
            .OfType<IOpenApiSchema>()
            .ToList();
        if (declared.Count == 0)
        {
            declared = [.. applicable.Select(s => s.AdditionalProperties).OfType<IOpenApiSchema>()];
        }

        // includes the declarations' allOf subschemas, which apply regardless of
        // the value, so that readOnly and writeOnly flags composed there are honored
        var visited = new HashSet<IOpenApiSchema>(ReferenceEqualityComparer.Instance);
        return [.. declared.SelectMany(s => GetAllOfSchemas(s, context, 0, visited))];
    }

    private static IEnumerable<IOpenApiSchema> GetAllOfSchemas(IOpenApiSchema schema, Context context, int depth, HashSet<IOpenApiSchema> visited)
    {
        context.Charge();
        if (!visited.Add(ResolveTarget(schema)))
        {
            yield break;
        }

        yield return schema;
        if (depth > MaxDepth)
        {
            yield break;
        }

        foreach (var subSchema in schema.AllOf ?? [])
        {
            if (subSchema is null)
            {
                continue;
            }
            foreach (var nested in GetAllOfSchemas(subSchema, context, depth + 1, visited))
            {
                yield return nested;
            }
        }
    }

    // the schema and its allOf subschemas, and of oneOf/anyOf alternatives, the
    // one that the instance matches, so that properties are looked up in the
    // alternative that the response body was generated from
    private static IEnumerable<IOpenApiSchema> GetApplicableSchemas(IOpenApiSchema schema, JsonNode? instance, Context context, int depth, HashSet<IOpenApiSchema> visited)
    {
        context.Charge();
        // schemas referenced repeatedly apply only once
        if (!visited.Add(ResolveTarget(schema)))
        {
            yield break;
        }

        yield return schema;
        if (depth > MaxDepth)
        {
            yield break;
        }

        foreach (var subSchema in schema.AllOf ?? [])
        {
            if (subSchema is null)
            {
                continue;
            }
            foreach (var nested in GetApplicableSchemas(subSchema, instance, context, depth + 1, visited))
            {
                yield return nested;
            }
        }

        // oneOf and anyOf both apply when a schema declares both
        IOpenApiSchema?[] alternatives = [
            OpenApiSchemaValidator.GetDiscriminatedBranch(instance, schema, context.DocumentUri) ??
                SelectAlternative(schema.OneOf, instance, context),
            SelectAlternative(schema.AnyOf, instance, context)
        ];
        foreach (var alternative in alternatives.OfType<IOpenApiSchema>())
        {
            foreach (var nested in GetApplicableSchemas(alternative, instance, context, depth + 1, visited))
            {
                yield return nested;
            }
        }
    }

    private static IOpenApiSchema? SelectAlternative(IList<IOpenApiSchema>? alternatives, JsonNode? instance, Context context)
    {
        var candidates = alternatives?.Where(a => a is not null).ToList();
        if (candidates is not { Count: > 0 })
        {
            return null;
        }
        if (instance is null)
        {
            return candidates[0];
        }

        var matching = candidates.Where(a => IsValid(instance, [a], context)).ToList();
        if (instance is JsonObject obj)
        {
            // prefer the alternative that declares all properties of the instance,
            // because alternatives that don't forbid additional properties match too
            var declaring = matching.FirstOrDefault(a =>
            {
                var names = OpenApiSchemaValidator.GetPropertyNames(a).ToHashSet(StringComparer.Ordinal);
                return obj.All(p => names.Contains(p.Key));
            });
            if (declaring is not null)
            {
                return declaring;
            }
        }
        return matching.FirstOrDefault() ?? candidates[0];
    }

    private static bool IsValid(JsonNode? value, List<IOpenApiSchema> schemas, Context context) =>
        schemas.All(schema => MatchesStructure(value, schema, context) && SatisfiesConstraints(value, schema, context, 0));

    private static bool MatchesStructure(JsonNode? value, IOpenApiSchema schema, Context context)
    {
        context.Charge();
        var key = (value, ResolveTarget(schema));
        if (context.StructureResults.TryGetValue(key, out var result))
        {
            return result;
        }

        // validation traverses the whole value
        context.Charge(CountNodes(value));
        // overlapping oneOf branches might be told apart only by value constraints,
        // so SatisfiesConstraints checks that exactly one branch matches
        result = OpenApiSchemaValidator.Validate(value, schema, SchemaValidationDirection.Response,
            strictNullableEnums: context.StrictNullableEnums, documentUri: context.DocumentUri, oneOfAsAnyOf: true).Count == 0;
        context.StructureResults[key] = result;
        return result;
    }

    // OpenApiSchemaValidator ignores value constraints, so check them separately
    // to avoid replacing valid generated values with invalid ones
    private static bool SatisfiesConstraints(JsonNode? value, IOpenApiSchema schema, Context context, int depth)
    {
        context.Charge();
        if (depth > MaxDepth)
        {
            return true;
        }

        // schemas referenced repeatedly are checked once per value
        var key = (value, ResolveTarget(schema));
        if (context.ConstraintResults.TryGetValue(key, out var result))
        {
            return result;
        }
        result = SatisfiesConstraintsCore(value, schema, context, depth);
        context.ConstraintResults[key] = result;
        return result;
    }

    private static bool SatisfiesConstraintsCore(JsonNode? value, IOpenApiSchema schema, Context context, int depth)
    {
        if (!SatisfiesOwnConstraints(value, schema, context, depth))
        {
            return false;
        }

        if ((schema.AllOf ?? []).Any(s => s is not null && !SatisfiesConstraints(value, s, context, depth + 1)))
        {
            return false;
        }

        bool Matches(IOpenApiSchema a) => a is not null &&
            MatchesStructure(value, a, context) && SatisfiesConstraints(value, a, context, depth + 1);

        if (schema.Not is not null && Matches(schema.Not))
        {
            return false;
        }

        if (schema.AnyOf is { Count: > 0 } && !schema.AnyOf.Any(Matches))
        {
            return false;
        }
        if (schema.OneOf is { Count: > 0 } &&
            (schema.Discriminator?.PropertyName is { Length: > 0 } && value is JsonObject ?
                OpenApiSchemaValidator.GetDiscriminatedBranch(value, schema, context.DocumentUri) is not { } branch || !Matches(branch) :
                schema.OneOf.Where(Matches).Take(2).Count() != 1))
        {
            return false;
        }

        return true;
    }

    private static bool SatisfiesOwnConstraints(JsonNode? value, IOpenApiSchema schema, Context context, int depth)
    {
        switch (value)
        {
            case JsonObject obj:
                if ((schema.MinProperties is int minProperties && obj.Count < minProperties) ||
                    (schema.MaxProperties is int maxProperties && obj.Count > maxProperties))
                {
                    return false;
                }
                foreach (var (name, child) in obj)
                {
                    var childSchema = schema.Properties is not null && schema.Properties.TryGetValue(name, out var p) ?
                        p : schema.AdditionalProperties;
                    if (childSchema is not null && !SatisfiesConstraints(child, childSchema, context, depth + 1))
                    {
                        return false;
                    }
                }
                return true;
            case JsonArray array:
                if ((schema.MinItems is int minItems && array.Count < minItems) ||
                    (schema.MaxItems is int maxItems && array.Count > maxItems))
                {
                    return false;
                }
                if (schema.UniqueItems == true && HasDuplicates(array, context))
                {
                    return false;
                }
                return schema.Items is null || array.All(item => SatisfiesConstraints(item, schema.Items, context, depth + 1));
            case JsonValue jsonValue when jsonValue.GetValueKind() == JsonValueKind.Number:
                return SatisfiesNumberConstraints(jsonValue.ToJsonString(), schema);
            case JsonValue jsonValue when jsonValue.GetValueKind() == JsonValueKind.String:
                return SatisfiesStringConstraints(jsonValue.GetValue<string>(), schema);
            default:
                return true;
        }
    }

    // compares only items with the same shape, so that distinct scalars don't
    // need pairwise comparisons
    private static bool HasDuplicates(JsonArray array, Context context)
    {
        var buckets = new Dictionary<string, List<JsonNode?>>(StringComparer.Ordinal);
        foreach (var item in array)
        {
            var key = item switch
            {
                JsonObject obj => "o:" + string.Join(',', obj.Select(p => p.Key).Order(StringComparer.Ordinal)),
                JsonArray items => "a:" + items.Count.ToString(CultureInfo.InvariantCulture),
                // numbers are compared by their exact value, eg. 1 equals 1.0 and 1e30 equals 10e29
                JsonValue value when value.GetValueKind() == JsonValueKind.Number &&
                    GetCanonicalNumber(value.ToJsonString()) is { } number => "n:" + number,
                null => "null",
                _ => "v:" + item.ToJsonString()
            };
            if (!buckets.TryGetValue(key, out var bucket))
            {
                buckets[key] = [item];
                continue;
            }
            context.Charge(bucket.Count);
            // numbers in the same bucket are equal
            if (key.StartsWith("n:", StringComparison.Ordinal) || bucket.Any(other => JsonNode.DeepEquals(item, other)))
            {
                return true;
            }
            bucket.Add(item);
        }
        return false;
    }

    private static int CountNodes(JsonNode? node) => node switch
    {
        JsonObject obj => 1 + obj.Sum(p => CountNodes(p.Value)),
        JsonArray array => 1 + array.Sum(CountNodes),
        _ => 1
    };

    private static IOpenApiSchema ResolveTarget(IOpenApiSchema schema) =>
        schema is OpenApiSchemaReference reference ? (IOpenApiSchema?)reference.Target ?? schema : schema;

    private static bool SatisfiesNumberConstraints(string text, IOpenApiSchema schema)
    {
        if (!TryParseExact(text, out var number))
        {
            // out of decimal range: constraints can't be checked, so the value is
            // accepted only if there aren't any
            return schema.Minimum is null && schema.ExclusiveMinimum is null &&
                schema.Maximum is null && schema.ExclusiveMaximum is null &&
                schema.MultipleOf is null && schema.Format?.ToLowerInvariant() is not ("int32" or "int64" or "float" or "double");
        }

        // bounds out of decimal range can't be checked, so they reject the value
        if (!TryParseBound(schema.Minimum, out var minimum) || (minimum is { } min && number < min) ||
            !TryParseBound(schema.ExclusiveMinimum, out var exclusiveMinimum) || (exclusiveMinimum is { } exclusiveMin && number <= exclusiveMin) ||
            !TryParseBound(schema.Maximum, out var maximum) || (maximum is { } max && number > max) ||
            !TryParseBound(schema.ExclusiveMaximum, out var exclusiveMaximum) || (exclusiveMaximum is { } exclusiveMax && number >= exclusiveMax) ||
            (schema.MultipleOf is decimal multipleOf && multipleOf > 0 && number % multipleOf != 0))
        {
            return false;
        }

        return schema.Format?.ToLowerInvariant() switch
        {
            "int32" => number is >= int.MinValue and <= int.MaxValue,
            "int64" => number is >= long.MinValue and <= long.MaxValue,
            _ => true
        };
    }

    private static bool SatisfiesStringConstraints(string text, IOpenApiSchema schema)
    {
        // JSON Schema counts code points, not UTF-16 code units
        var length = text.EnumerateRunes().Count();
        if ((schema.MinLength is int minLength && length < minLength) ||
            (schema.MaxLength is int maxLength && length > maxLength))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(schema.Pattern))
        {
            try
            {
                if (!Regex.IsMatch(text, schema.Pattern, RegexOptions.None, TimeSpan.FromSeconds(1)))
                {
                    return false;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                // patterns that .NET can't parse aren't checked
            }
        }

        return schema.Format?.ToLowerInvariant() switch
        {
            "uuid" => Guid.TryParse(text, out _),
            "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            "date-time" => Rfc3339DateTime().IsMatch(text) &&
                DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            _ => true
        };
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}:\d{2}(\.\d+)?([Zz]|[+-]\d{2}:\d{2})$")]
    private static partial Regex Rfc3339DateTime();

    // parses the number only if decimal represents it without rounding, so
    // that comparisons with bounds are exact
    private static bool TryParseExact(string text, out decimal value) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        GetCanonicalNumber(text) is { } canonical &&
        canonical == GetCanonicalNumber(value.ToString(CultureInfo.InvariantCulture));

    // sign, significant digits and exponent, eg. 1.50e2 -> 15e1
    private static string? GetCanonicalNumber(string text)
    {
        var match = NumberParts().Match(text.Trim());
        if (!match.Success)
        {
            return null;
        }
        long exponent = 0;
        if (match.Groups[4].Success && !long.TryParse(match.Groups[4].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
        {
            return null;
        }
        var digits = (match.Groups[2].Value + match.Groups[3].Value).TrimStart('0');
        exponent -= match.Groups[3].Value.Length;
        var trimmed = digits.TrimEnd('0');
        exponent += digits.Length - trimmed.Length;
        return trimmed.Length == 0 ? "0" :
            (match.Groups[1].Value == "-" ? "-" : "") + trimmed + "e" + exponent.ToString(CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"^([+-]?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$")]
    private static partial Regex NumberParts();

    private static bool TryParseBound(object? bound, out decimal? value)
    {
        value = null;
        if (bound is null)
        {
            return true;
        }
        if (!TryParseExact(Convert.ToString(bound, CultureInfo.InvariantCulture) ?? string.Empty, out var parsed))
        {
            return false;
        }
        value = parsed;
        return true;
    }

    // resolves the JSON pointer to the object that contains the property and
    // to the property's declarations. Doesn't create missing parent objects,
    // because they might need other required properties
    private static bool TryResolve(
        JsonObject body,
        IOpenApiSchema schema,
        string pointer,
        Context context,
        out JsonObject parent,
        out string propertyName,
        out List<IOpenApiSchema> propertySchemas)
    {
        parent = body;
        propertyName = string.Empty;
        propertySchemas = [schema];

        if (!pointer.StartsWith('/', StringComparison.Ordinal))
        {
            return false;
        }

        var segments = pointer[1..].Split('/').Select(UnescapePointerSegment).ToArray();
        for (var i = 0; i < segments.Length; i++)
        {
            propertySchemas = GetPropertySchemas(propertySchemas, parent, segments[i], context);
            if (propertySchemas.Count == 0)
            {
                return false;
            }

            if (i < segments.Length - 1)
            {
                // values in write-only objects, including write-only
                // alternatives that the object selects, aren't returned
                if (parent[segments[i]] is not JsonObject child ||
                    IsProhibited(child, propertySchemas, false, context))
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
