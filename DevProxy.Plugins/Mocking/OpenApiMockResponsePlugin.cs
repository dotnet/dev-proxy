// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.LanguageModel;
using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using DevProxy.Plugins.Behavior;
using DevProxy.Plugins.Reporting;
using DevProxy.Plugins.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DevProxy.Plugins.Mocking;

public sealed class OpenApiMockResponsePluginConfiguration
{
    public string SpecFile { get; set; } = string.Empty;
    public bool UseLanguageModel { get; set; } = true;
    public bool ReflectRequest { get; set; } = true;
#pragma warning disable CA2227 // needed for configuration binding
    public Dictionary<string, string> ReflectRequestMappings { get; set; } = [];
#pragma warning restore CA2227
}

public sealed partial class OpenApiMockResponsePlugin(
    HttpClient httpClient,
    ILogger<OpenApiMockResponsePlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    ILanguageModelClient languageModelClient,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection pluginConfigurationSection) :
    BasePlugin<OpenApiMockResponsePluginConfiguration>(
        httpClient,
        logger,
        urlsToWatch,
        proxyConfiguration,
        pluginConfigurationSection)
{
    private const string PromptFileName = "openapi_mock_response";

#pragma warning disable CA2213 // HttpClient is injected, so we don't dispose it
    private readonly HttpClient _httpClient = httpClient;
#pragma warning restore CA2213
    private readonly ILanguageModelClient _languageModelClient = languageModelClient;

    // the spec and the response bodies generated from it, cached per operation
    // (method + path template), are published together, so that requests
    // handled during a reload can't add stale bodies to the new cache
    private volatile SpecSnapshot? _snapshot;
    private OpenApiMockResponseSpecLoader? _loader;

    public override string Name => nameof(OpenApiMockResponsePlugin);

    public override async Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);

        await base.InitializeAsync(e, cancellationToken);

        if (string.IsNullOrWhiteSpace(Configuration.SpecFile))
        {
            Logger.LogError("No OpenAPI spec file specified. Set the specFile property in the {Plugin} configuration. The plugin will be disabled.", Name);
            Enabled = false;
            return;
        }

        if (IsRemoteSpec(Configuration.SpecFile))
        {
            await LoadRemoteSpecAsync(Configuration.SpecFile, cancellationToken);
        }
        else
        {
            Configuration.SpecFile = ProxyUtils.GetFullPath(Configuration.SpecFile, ProxyConfiguration.ConfigFile);
            _loader = ActivatorUtilities.CreateInstance<OpenApiMockResponseSpecLoader>(
                e.ServiceProvider,
                Configuration,
                (Action<string>)LoadSpec);
            await _loader.InitFileWatcherAsync(cancellationToken);
        }
    }

    public override async Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(BeforeRequestAsync));

        ArgumentNullException.ThrowIfNull(e);

        if (!e.ShouldExecute(UrlsToWatch))
        {
            Logger.LogRequest("URL not matched", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return;
        }

        var snapshot = _snapshot;
        if (snapshot is null)
        {
            Logger.LogRequest("OpenAPI spec not loaded", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return;
        }

        var request = e.ProxySession.Request;
        var pathItem = snapshot.Document.FindMatchingPathItem(request.RequestUri.AbsoluteUri, Logger);
        if (pathItem is null)
        {
            Logger.LogRequest("No matching path in the OpenAPI spec", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return;
        }

        var (pathTemplate, pathItemValue) = pathItem.Value;
        var method = new HttpMethod(request.Method);
        if (pathItemValue.Operations?.TryGetValue(method, out var operation) != true || operation is null)
        {
            Logger.LogRequest("No matching operation in the OpenAPI spec", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return;
        }

        var (statusCode, response) = OpenApiResponseBuilder.GetSuccessResponse(operation);
        var (contentType, mediaType) = OpenApiResponseBuilder.GetMediaType(response);
        if (mediaType is not null && contentType is not null && !OpenApiResponseBuilder.CanGenerateBody(contentType, mediaType))
        {
            Logger.LogRequest($"Can't generate {contentType} response without an example in the OpenAPI spec", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return;
        }

        string? body = null;
        if (mediaType is not null && statusCode != HttpStatusCode.NoContent)
        {
            var cacheKey = $"{method.Method} {pathTemplate}";
            var lazyBody = snapshot.ResponseCache.GetOrAdd(cacheKey, _ => new(() =>
                // don't tie the cached generation to a single request's lifetime
                GenerateBodyAsync(snapshot, method.Method, pathTemplate, operation, contentType!, mediaType, CancellationToken.None)));
            try
            {
                var generated = await lazyBody.Value;
                if (generated is null)
                {
                    Logger.LogRequest("Response defined in the OpenAPI spec is too large to generate", MessageType.Skipped, new LoggingContext(e.ProxySession));
                    return;
                }
                body = generated.Body;
            }
            catch (Exception ex)
            {
                // don't cache failures so that the next request retries
                _ = snapshot.ResponseCache.TryRemove(new(cacheKey, lazyBody));
                Logger.LogError(ex, "Failed to generate response for {Method} {Path}", method.Method, pathTemplate);
                return;
            }

            // the cache holds unmodified bodies shared by all requests to the
            // operation, so request values are applied to a copy
            if (Configuration.ReflectRequest && body is not null && mediaType.Schema is not null &&
                OpenApiResponseBuilder.IsJsonContentType(contentType!))
            {
                body = ReflectRequest(snapshot, request, pathTemplate, pathItemValue, operation, mediaType.Schema, body);
            }
        }

        var headers = new List<MockResponseHeader>();
        if (body is not null && contentType is not null)
        {
            headers.Add(new("Content-Type", contentType));
        }
        if (request.Headers.Any(h => h.Name.Equals("Origin", StringComparison.OrdinalIgnoreCase)))
        {
            headers.Add(new("Access-Control-Allow-Origin", "*"));
        }
        if (e.SessionData.TryGetValue(nameof(RateLimitingPlugin), out var pluginData) &&
            pluginData is List<MockResponseHeader> rateLimitingHeaders)
        {
            ProxyUtils.MergeHeaders(headers, rateLimitingHeaders);
        }

        e.ProxySession.Respond(body ?? string.Empty, statusCode, headers.Select(h => new HttpHeader(h.Name, h.Value)));
        e.ResponseState.HasBeenSet = true;

        Logger.LogRequest($"{(int)statusCode} {pathTemplate}", MessageType.Mocked, new LoggingContext(e.ProxySession));

        Logger.LogTrace("Left {Name}", nameof(BeforeRequestAsync));
    }

    private static bool IsRemoteSpec(string specFile) =>
        Uri.TryCreate(specFile, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task LoadRemoteSpecAsync(string specUrl, CancellationToken cancellationToken)
    {
        try
        {
            Logger.LogDebug("Downloading OpenAPI spec from {SpecUrl}...", specUrl);
            var contents = await _httpClient.GetStringAsync(new Uri(specUrl), cancellationToken);
            LoadSpec(contents);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to download OpenAPI spec from {SpecUrl}", specUrl);
        }
    }

    private void LoadSpec(string contents)
    {
        try
        {
            contents = ProxyUtils.ReplaceVariables(contents, ProxyConfiguration.Env, v => $"{{{v}}}");

            var settings = new OpenApiReaderSettings();
            settings.AddYamlReader();
            var readResult = OpenApiDocument.Parse(contents, null, settings);
            var document = readResult.Document;
            if (document is null)
            {
                Logger.LogError("Failed to parse OpenAPI spec {SpecFile}", Configuration.SpecFile);
                return;
            }

            if (document.Servers is null || document.Servers.Count == 0)
            {
                Logger.LogWarning("OpenAPI spec {SpecFile} doesn't define any servers. Requests can't be matched to its operations", Configuration.SpecFile);
            }

            PrioritizeConcretePaths(document);
            // the spec changed, so previously generated responses might be invalid
            _snapshot = new(
                document,
                new(StringComparer.Ordinal),
                // OAS 3.1 requires null to be listed in enums, unlike OAS 3.0 nullable enums
                readResult.Diagnostic?.SpecificationVersion >= OpenApiSpecVersion.OpenApi3_1,
                GetDocumentUri(Configuration.SpecFile));

            Logger.LogInformation("Loaded OpenAPI spec {SpecFile} with {PathCount} paths", Configuration.SpecFile, document.Paths?.Count ?? 0);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to load OpenAPI spec {SpecFile}", Configuration.SpecFile);
        }
    }

    // used to resolve self-relative references, like 'pets.yaml#/components/schemas/Cat'
    private static Uri? GetDocumentUri(string specFile)
    {
        if (IsRemoteSpec(specFile))
        {
            return new(specFile);
        }

        try
        {
            return new(Path.GetFullPath(specFile));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
        {
            return null;
        }
    }

    // FindMatchingPathItem returns the first matching path, so put concrete
    // paths, eg. /users/me, before templated ones, eg. /users/{id}
    private static void PrioritizeConcretePaths(OpenApiDocument document)
    {
        if (document.Paths is null || document.Paths.Count == 0)
        {
            return;
        }

        var orderedPaths = new OpenApiPaths();
        foreach (var (path, pathItem) in document.Paths.OrderBy(p => p.Key.Count(c => c == '{')))
        {
            orderedPaths.Add(path, pathItem);
        }
        document.Paths = orderedPaths;
    }

    private async Task<GeneratedBody?> GenerateBodyAsync(SpecSnapshot snapshot, string method, string pathTemplate, OpenApiOperation operation, string contentType, IOpenApiMediaType mediaType, CancellationToken cancellationToken)
    {
        if (OpenApiResponseBuilder.GetExample(mediaType) is not null)
        {
            Logger.LogDebug("Using example from the OpenAPI spec for {Method} {Path}", method, pathTemplate);
        }
        else if (mediaType.Schema is not null)
        {
            if (Configuration.UseLanguageModel && OpenApiResponseBuilder.IsJsonContentType(contentType))
            {
                var generated = await GenerateWithLanguageModelAsync(snapshot, method, pathTemplate, operation, mediaType.Schema, cancellationToken);
                if (generated is not null)
                {
                    return new(generated);
                }
            }

            Logger.LogDebug("Generating response for {Method} {Path} from schema", method, pathTemplate);
        }

        if (!OpenApiResponseBuilder.TryGenerateBody(contentType, mediaType, out var body))
        {
            Logger.LogWarning("Response for {Method} {Path} defined in the OpenAPI spec exceeds the maximum size of {MaxSize} nodes and characters. Not mocking it", method, pathTemplate, OpenApiSchemaSampleGenerator.MaxSampleSize);
            return null;
        }
        return new(body);
    }

    private string ReflectRequest(SpecSnapshot snapshot, IHttpRequest request, string pathTemplate, IOpenApiPathItem pathItem, OpenApiOperation operation, IOpenApiSchema schema, string body)
    {
        JsonObject responseBody;
        try
        {
            if (JsonNode.Parse(body) is not JsonObject obj)
            {
                // reflecting request values in array items, eg. a filter
                // value, could produce inconsistent results
                return body;
            }
            responseBody = obj;
        }
        catch (JsonException)
        {
            return body;
        }

        JsonObject? requestBody = null;
        if (request.Method is "POST" or "PUT" or "PATCH" && request.HasBody &&
            request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                requestBody = JsonNode.Parse(request.BodyString) as JsonObject;
            }
            catch (JsonException)
            {
                Logger.LogDebug("Request body isn't valid JSON. Not reflecting it in the response");
            }
        }

        var parameters = GetRequestParameters(request.RequestUri, pathTemplate, pathItem, operation);
        if (!OpenApiRequestReflector.Reflect(responseBody, schema, parameters, requestBody,
            Configuration.ReflectRequestMappings, snapshot.StrictNullableEnums, snapshot.DocumentUri))
        {
            return body;
        }

        return responseBody.ToJsonString(ProxyUtils.JsonSerializerOptions);
    }

    private static List<ReflectedParameter> GetRequestParameters(Uri requestUri, string pathTemplate, IOpenApiPathItem pathItem, OpenApiOperation operation)
    {
        // operation-level parameters override path-level parameters with the same name and location
        var definitions = (operation.Parameters ?? [])
            .Concat(pathItem.Parameters ?? [])
            .Where(p => p?.Name is not null && p.In is ParameterLocation.Path or ParameterLocation.Query)
            .DistinctBy(p => (p.Name, p.In))
            .ToList();

        var parameters = new List<ReflectedParameter>();

        var pathValues = GetPathParameterValues(requestUri, pathTemplate);
        foreach (var (name, value) in pathValues)
        {
            var definition = definitions.FirstOrDefault(p => p.In == ParameterLocation.Path && p.Name == name);
            parameters.Add(new(name, [value], definition?.Style ?? ParameterStyle.Simple, definition?.Explode ?? false, Uri.UnescapeDataString));
        }

        var query = OpenApiValidationPlugin.ParseQueryString(requestUri.Query);
        foreach (var definition in definitions.Where(p => p.In == ParameterLocation.Query))
        {
            var style = definition.Style ?? ParameterStyle.Form;
            if (style == ParameterStyle.DeepObject)
            {
                continue;
            }
            if (query.TryGetValue(definition.Name!, out var values))
            {
                parameters.Add(new(definition.Name!, values, style, definition.Explode, OpenApiValidationPlugin.Unescape));
            }
        }

        return parameters;
    }

    // the request matched the path template, including the server URL, so
    // matching the template against the end of the request path is enough
    private static List<(string Name, string Value)> GetPathParameterValues(Uri requestUri, string pathTemplate)
    {
        var names = new List<string>();
        var pattern = PathParameterRegex().Replace(Regex.Escape(pathTemplate), m =>
        {
            names.Add(Regex.Unescape(m.Groups[1].Value));
            return "([^/]+)";
        });
        if (names.Count == 0)
        {
            return [];
        }

        var match = Regex.Match(requestUri.AbsolutePath, $"{pattern}$", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (!match.Success)
        {
            return [];
        }

        // values are decoded after splitting arrays, so that encoded delimiters are kept in items
        return [.. names.Select((name, i) => (name, match.Groups[i + 1].Value))];
    }

    [GeneratedRegex(@"\\\{([^}]+)\}")]
    private static partial Regex PathParameterRegex();

    private async Task<string?> GenerateWithLanguageModelAsync(SpecSnapshot snapshot, string method, string pathTemplate, OpenApiOperation operation, IOpenApiSchema schema, CancellationToken cancellationToken)
    {
        try
        {
            if (!await _languageModelClient.IsEnabledAsync(cancellationToken))
            {
                return null;
            }

            if (!OpenApiSchemaSampleGenerator.TryDescribe(schema, out var schemaDescription))
            {
                Logger.LogDebug("Schema for {Method} {Path} is too complex to describe to the language model", method, pathTemplate);
                return null;
            }
            var expectedType = schemaDescription["type"]?.GetValue<string>();
            if (expectedType == "null")
            {
                // the only valid value is null, so there's nothing to generate
                return null;
            }

            Logger.LogInformation("Generating response for {Method} {Path} using language model...", method, pathTemplate);

            var response = await _languageModelClient.GenerateChatCompletionAsync(PromptFileName, new()
            {
                { "request", $"{method} {pathTemplate}" },
                { "description", string.Join(" ", new[] { operation.Summary, operation.Description }.Where(s => !string.IsNullOrWhiteSpace(s))) },
                { "schema", schemaDescription.ToJsonString(ProxyUtils.JsonSerializerOptions) }
            }, cancellationToken);

            var json = NormalizeToExpectedType(ExtractJson(response?.Response), expectedType);
            if (json is null)
            {
                Logger.LogWarning("Language model didn't return valid JSON matching the schema for {Method} {Path}. Generating response from schema", method, pathTemplate);
                Logger.LogDebug("Language model response: {Response}", response?.Response);
                return null;
            }

            var errors = OpenApiSchemaValidator.Validate(json, schema, SchemaValidationDirection.Response,
                strictNullableEnums: snapshot.StrictNullableEnums, documentUri: snapshot.DocumentUri);
            if (errors.Count > 0)
            {
                Logger.LogWarning("Language model response for {Method} {Path} doesn't match the schema: {Errors}. Generating response from schema",
                    method, pathTemplate, FormatValidationErrors(errors));
                Logger.LogDebug("Language model response: {Response}", response?.Response);
                return null;
            }

            return json.ToJsonString(ProxyUtils.JsonSerializerOptions);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to generate response for {Method} {Path} using language model. Generating response from schema", method, pathTemplate);
            return null;
        }
    }

    private static string FormatValidationErrors(List<SchemaValidationError> errors)
    {
        const int maxErrors = 5;
        var formatted = string.Join("; ", errors.Take(maxErrors).Select(e => $"{e.Path}: {e.Message}"));
        return errors.Count > maxErrors ? $"{formatted}; and {errors.Count - maxErrors} more" : formatted;
    }

    private static JsonNode? NormalizeToExpectedType(JsonNode? json, string? expectedType)
    {
        // small models often wrap scalar values in an object, eg. { "count": 42 }
        if (expectedType is "string" or "number" or "integer" or "boolean" &&
            json is JsonObject { Count: 1 } wrapper &&
            wrapper.First().Value is JsonValue wrappedValue)
        {
            json = wrappedValue.DeepClone();
        }

        switch (expectedType)
        {
            case "array" when json is JsonObject obj:
                // small models often wrap the array in an object, eg. { "users": [...] },
                // or return a single item instead of an array
                var arrays = obj.Where(p => p.Value is JsonArray).ToArray();
                if (arrays.Length == 1 && obj.Count == 1)
                {
                    return arrays[0].Value!.DeepClone();
                }
                return new JsonArray(obj.DeepClone());
            case "array" when json is not JsonArray:
            case "object" when json is not JsonObject:
                return null;
            case "string" when GetValueKind(json) != JsonValueKind.String:
            case "number" when GetValueKind(json) != JsonValueKind.Number:
            case "integer" when GetValueKind(json) != JsonValueKind.Number ||
                !json!.AsValue().TryGetValue<decimal>(out var integer) || integer != decimal.Truncate(integer):
            case "boolean" when GetValueKind(json) is not (JsonValueKind.True or JsonValueKind.False):
                return null;
            default:
                return json;
        }
    }

    private static JsonValueKind? GetValueKind(JsonNode? json) =>
        json is JsonValue value ? value.GetValueKind() : null;

    private static JsonNode? ExtractJson(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        // the response might be a complete JSON value, including scalars,
        // optionally wrapped in Markdown code fences
        var trimmed = response.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal) && trimmed.EndsWith("```", StringComparison.Ordinal) && trimmed.Length > 6)
        {
            var firstLineEnd = trimmed.IndexOf('\n', StringComparison.Ordinal);
            trimmed = firstLineEnd < 0 ?
                trimmed[3..^3].Trim() :
                trimmed[(firstLineEnd + 1)..^3].Trim();
        }
        if (TryParseJson(trimmed, out var json))
        {
            return json;
        }

        // or JSON wrapped in other text, like markdown code fences
        var start = response.IndexOfAny(['{', '[']);
        var end = response.LastIndexOfAny(['}', ']']);
        if (start < 0 || end <= start)
        {
            return null;
        }

        return TryParseJson(response[start..(end + 1)], out json) ? json : null;
    }

    private static bool TryParseJson(string value, out JsonNode? json)
    {
        try
        {
            json = JsonNode.Parse(value);
            return json is not null;
        }
        catch (JsonException)
        {
            json = null;
            return false;
        }
    }

    private sealed record SpecSnapshot(
        OpenApiDocument Document,
        ConcurrentDictionary<string, Lazy<Task<GeneratedBody?>>> ResponseCache,
        bool StrictNullableEnums,
        Uri? DocumentUri);

    // Body is null for responses without a body. A null GeneratedBody means
    // that the response can't be generated
    private sealed record GeneratedBody(string? Body);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _loader?.Dispose();
        }
        base.Dispose(disposing);
    }
}
