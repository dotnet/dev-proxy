// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using Microsoft.OpenApi;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DevProxy.Plugins.Mocking;

/// <param name="Body">The response body, or null when the response has no body.</param>
/// <param name="ContentType">The content type of the body, or null when the response has no body.</param>
internal sealed record OpenApiDocumentedResponse(HttpStatusCode StatusCode, string? ContentType, string? Body);

/// <summary>
/// Selects responses documented for OpenAPI operations and deterministically
/// generates their bodies from spec examples or schemas.
/// </summary>
internal static class OpenApiResponseBuilder
{
    /// <summary>
    /// Builds the response that the operation documents for the status code,
    /// with a body generated from the spec example, or else from the schema.
    /// Uses the response documented for the exact status code, or else for its
    /// range (eg. <c>4XX</c>), or else the <c>default</c> response.
    /// Returns <c>false</c> when the operation doesn't document a response for
    /// the status code or its body can't be generated.
    /// </summary>
    public static bool TryBuildDocumentedResponse(OpenApiOperation operation, HttpStatusCode statusCode, out OpenApiDocumentedResponse? response)
    {
        ArgumentNullException.ThrowIfNull(operation);

        response = null;
        var documentedResponse = GetDocumentedResponse(operation, statusCode);
        if (documentedResponse is null)
        {
            return false;
        }

        var (contentType, mediaType) = GetMediaType(documentedResponse);
        if (contentType is null || mediaType is null || statusCode == HttpStatusCode.NoContent)
        {
            response = new(statusCode, null, null);
            return true;
        }

        if (!CanGenerateBody(contentType, mediaType) ||
            !TryGenerateBody(contentType, mediaType, out var body))
        {
            return false;
        }

        response = new(statusCode, body is null ? null : contentType, body);
        return true;
    }

    /// <summary>
    /// Gets the response documented for the status code: for the exact status
    /// code, or else for its range (eg. <c>4XX</c>), or else the <c>default</c> response.
    /// </summary>
    public static IOpenApiResponse? GetDocumentedResponse(OpenApiOperation operation, HttpStatusCode statusCode)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var responses = operation.Responses;
        if (responses is null || responses.Count == 0)
        {
            return null;
        }

        var code = ((int)statusCode).ToString(CultureInfo.InvariantCulture);
        if (responses.TryGetValue(code, out var response))
        {
            return response;
        }

        var range = responses.FirstOrDefault(r =>
            r.Key.Length == 3 && r.Key[0] == code[0] &&
            r.Key.EndsWith("XX", StringComparison.OrdinalIgnoreCase));
        if (range.Value is not null)
        {
            return range.Value;
        }

        return responses.TryGetValue("default", out var defaultResponse) ? defaultResponse : null;
    }

    /// <summary>
    /// Gets the first documented 2xx response, or else the <c>default</c> response.
    /// </summary>
    public static (HttpStatusCode StatusCode, IOpenApiResponse? Response) GetSuccessResponse(OpenApiOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var responses = operation.Responses;
        if (responses is null || responses.Count == 0)
        {
            return (HttpStatusCode.OK, null);
        }

        var successResponse = responses
            .Where(r => r.Key.StartsWith('2', StringComparison.Ordinal))
            .OrderBy(r => r.Key, StringComparer.Ordinal)
            .FirstOrDefault();
        if (successResponse.Value is not null)
        {
            var statusCode = int.TryParse(successResponse.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : 200;
            return ((HttpStatusCode)statusCode, successResponse.Value);
        }

        return responses.TryGetValue("default", out var defaultResponse) ?
            (HttpStatusCode.OK, defaultResponse) :
            (HttpStatusCode.OK, null);
    }

    /// <summary>
    /// Gets the media type to respond with: the first JSON media type, or else the first one.
    /// </summary>
    public static (string? ContentType, IOpenApiMediaType? MediaType) GetMediaType(IOpenApiResponse? response)
    {
        if (response?.Content is null || response.Content.Count == 0)
        {
            return (null, null);
        }

        var media = response.Content.FirstOrDefault(c => IsJsonContentType(c.Key));
        if (media.Value is null)
        {
            media = response.Content.First();
        }

        // wildcard content types aren't valid response content types
        var contentType = media.Key.Contains('*', StringComparison.Ordinal) ? "application/json" : media.Key;
        return (contentType, media.Value);
    }

    // JSON bodies can be generated from any schema. Text bodies only from
    // string schemas. For other media types, eg. XML, and text with non-string
    // schemas, only string examples from the spec can be used as-is
    public static bool CanGenerateBody(string contentType, IOpenApiMediaType mediaType)
    {
        ArgumentNullException.ThrowIfNull(contentType);
        ArgumentNullException.ThrowIfNull(mediaType);

        if (IsJsonContentType(contentType))
        {
            return true;
        }

        var example = GetExample(mediaType);
        if (example is not null)
        {
            return example is JsonValue value && value.GetValueKind() == JsonValueKind.String;
        }

        return contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
            OpenApiSchemaSampleGenerator.IsStringSchema(mediaType.Schema);
    }

    public static bool IsJsonContentType(string contentType) =>
        contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains('*', StringComparison.Ordinal);

    public static JsonNode? GetExample(IOpenApiMediaType mediaType)
    {
        ArgumentNullException.ThrowIfNull(mediaType);

        if (mediaType.Example is not null)
        {
            return mediaType.Example;
        }

        return mediaType.Examples?.Values
            .Select(e => e?.Value)
            .FirstOrDefault(v => v is not null);
    }

    /// <summary>
    /// Generates the body from the spec example, or else from the schema.
    /// Returns <c>false</c> when the body defined by the schema is too large to generate.
    /// </summary>
    /// <param name="body">The body, or null when the media type defines no body.</param>
    public static bool TryGenerateBody(string contentType, IOpenApiMediaType mediaType, out string? body)
    {
        ArgumentNullException.ThrowIfNull(contentType);
        ArgumentNullException.ThrowIfNull(mediaType);

        var isJson = IsJsonContentType(contentType);
        var example = GetExample(mediaType);
        if (example is not null)
        {
            body = Serialize(example, isJson);
            return true;
        }

        if (mediaType.Schema is null)
        {
            body = null;
            return true;
        }

        if (!OpenApiSchemaSampleGenerator.TryGenerateSample(mediaType.Schema, out var sample))
        {
            body = null;
            return false;
        }

        // schema allows only null, which is a valid JSON body
        body = sample is null ? (isJson ? "null" : null) : Serialize(sample, isJson);
        return true;
    }

    public static string Serialize(JsonNode node, bool isJson)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (!isJson && node is JsonValue value && value.TryGetValue<string>(out var stringValue))
        {
            return stringValue;
        }

        return node.ToJsonString(ProxyUtils.JsonSerializerOptions);
    }
}
