// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DevProxy.Abstractions.Utils;

sealed class ParsedSample
{
    public string QueryVersion { get; set; } = string.Empty;
    public string RequestUrl { get; set; } = string.Empty;
    public string SampleUrl { get; set; } = string.Empty;
    public string Search { get; set; } = string.Empty;
}

public static class ProxyUtils
{
    private static readonly ConcurrentDictionary<string, ParsedSchema> _schemaCache = new(StringComparer.Ordinal);
    // incremented when a schema is updated, so that schemas parsed from the previous copies aren't cached
    private static int _schemaGeneration;
    private static readonly byte[] _utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly Regex itemPathRegex = new(@"(?:\/)[\w]+:[\w\/.]+(:(?=\/)|$)");
    private static readonly Regex sanitizedItemPathRegex = new("^[a-z]+:<value>$", RegexOptions.IgnoreCase);
    private static readonly Regex entityNameRegex = new("^((microsoft.graph(.[a-z]+)+)|[a-z]+)$", RegexOptions.IgnoreCase);
    // all alpha must include 2 to allow for oauth2PermissionScopes
    private static readonly Regex allAlphaRegex = new("^[a-z2]+$", RegexOptions.IgnoreCase);
    private static readonly Regex deprecationRegex = new("^[a-z]+_v2$", RegexOptions.IgnoreCase);
    private static readonly Regex functionCallRegex = new(@"^[a-z][a-z0-9_.]*\(.*\)$", RegexOptions.IgnoreCase);
    private static readonly TimeSpan remoteSchemaFallbackTimeout = TimeSpan.FromSeconds(5);
    private static readonly Regex devProxySchemaUrlRegex = new(
        @"^https://raw\.githubusercontent\.com/dotnet/dev-proxy/main/schemas/v(?<version>[^/]+)/(?<file>[A-Za-z0-9_.-]+\.json)$",
        RegexOptions.IgnoreCase);

    private static Assembly? _assembly;
    private static string _productVersion = string.Empty;

    public static readonly string ReportsKey = "Reports";

    // doesn't end with a path separator
    public static string? AppFolder => Path.GetDirectoryName(AppContext.BaseDirectory);

    /// <summary>
    /// Gets the path to the user data folder for Dev Proxy.
    /// On macOS: ~/Library/Application Support/dev-proxy/
    /// On Linux: ~/.config/dev-proxy/ (or $XDG_CONFIG_HOME/dev-proxy/)
    /// On Windows: %LocalAppData%\dev-proxy\
    /// </summary>
    public static string DataFolder
    {
        get
        {
            var basePath = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(basePath, "dev-proxy");
        }
    }
    public static JsonSerializerOptions JsonSerializerOptions { get; } = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true
    };
    public static JsonDocumentOptions JsonDocumentOptions { get; } = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };
    public static string ProductVersion
    {
        get
        {
            if (string.IsNullOrEmpty(_productVersion))
            {
                var assembly = GetAssembly();
                var assemblyVersionAttribute = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();

                if (assemblyVersionAttribute is null)
                {
                    _productVersion = assembly.GetName().Version?.ToString() ?? "";
                }
                else
                {
                    _productVersion = assemblyVersionAttribute.InformationalVersion;
                }
            }


            return _productVersion;
        }
    }

    static ProxyUtils()
    {
        // convert enum values to camelCase
        JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        // parse schemas again after a background check downloaded an update
        SchemaCache.SchemaUpdated += (_, _) =>
        {
            _ = Interlocked.Increment(ref _schemaGeneration);
            _schemaCache.Clear();
            Plugins.SchemaValidationCache.Invalidate();
        };
    }

    /// <summary>
    /// Converts a configured response body to the string sent to the client.
    /// String bodies are returned as-is; other values are serialized as JSON.
    /// </summary>
    public static string SerializeBody(object? body) => body switch
    {
        null => string.Empty,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } el => el.GetString() ?? string.Empty,
        JValue { Type: JTokenType.String } jv => jv.Value<string>() ?? string.Empty,
        _ => JsonSerializer.Serialize(body, JsonSerializerOptions)
    };

    public static bool IsGraphRequest(IHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return IsGraphUrl(request.RequestUri);
    }

    public static bool IsGraphUrl(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        return uri.Host.StartsWith("graph.microsoft.", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.StartsWith("dod-graph.microsoft.", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.StartsWith("microsoftgraph.", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsGraphBatchUrl(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        return uri.AbsoluteUri.EndsWith("/$batch", StringComparison.OrdinalIgnoreCase);
    }

    public static Uri GetAbsoluteRequestUrlFromBatch(Uri batchRequestUri, string relativeRequestUrl)
    {
        ArgumentNullException.ThrowIfNull(batchRequestUri);

        var hostName = batchRequestUri.Host;
        var graphVersion = batchRequestUri.Segments[1].TrimEnd('/');
        // Requests in a batch can omit the leading slash
        if (relativeRequestUrl is { Length: > 0 } && relativeRequestUrl[0] != '/')
        {
            relativeRequestUrl = $"/{relativeRequestUrl}";
        }
        var absoluteRequestUrl = new Uri($"https://{hostName}/{graphVersion}{relativeRequestUrl}");
        return absoluteRequestUrl;
    }

    public static bool IsSdkRequest(IHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.Headers.Contains("SdkVersion");
    }

    public static bool IsGraphBetaRequest(IHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return IsGraphRequest(request) &&
            IsGraphBetaUrl(request.RequestUri);
    }

    public static bool IsGraphBetaUrl(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        return uri.AbsolutePath.Contains("/beta/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Utility to build HTTP response headers consistent with Microsoft Graph
    /// </summary>
    /// <param name="request">The http request for which response headers are being constructed</param>
    /// <param name="requestId">string a guid representing the a unique identifier for the request</param>
    /// <param name="requestDate">string representation of the date and time the request was made</param>
    /// <returns>IList<MockResponseHeader> with defaults consistent with Microsoft Graph. Automatically adds CORS headers when the Origin header is present</returns>
    public static IList<MockResponseHeader> BuildGraphResponseHeaders(IHttpRequest request, string requestId, string requestDate)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!IsGraphRequest(request))
        {
            return [];
        }

        return BuildGraphResponseHeadersCore(request.Headers, requestId, requestDate);
    }

    /// <summary>
    /// Adds CORS headers for a synthesized response when the request contains an Origin header.
    /// The Origin header is reflected because credential mode is not included in HTTP requests.
    /// </summary>
    /// <param name="requestHeaders">The headers from the request being answered.</param>
    /// <param name="responseHeaders">The headers being built for the synthesized response.</param>
    public static void AddCorsHeaders(IHeaderCollection requestHeaders, IList<MockResponseHeader> responseHeaders)
    {
        ArgumentNullException.ThrowIfNull(requestHeaders);
        ArgumentNullException.ThrowIfNull(responseHeaders);

        AddCorsHeadersCore(requestHeaders, responseHeaders, h => h.Name, h => h.Value, (name, value) => new(name, value));
    }

    /// <summary>
    /// Adds CORS headers for a synthesized response when the request contains an Origin header.
    /// The Origin header is reflected because credential mode is not included in HTTP requests.
    /// </summary>
    /// <param name="requestHeaders">The headers from the request being answered.</param>
    /// <param name="responseHeaders">The headers being built for the synthesized response.</param>
    public static void AddCorsHeaders(IHeaderCollection requestHeaders, IList<IHttpHeader> responseHeaders)
    {
        ArgumentNullException.ThrowIfNull(requestHeaders);
        ArgumentNullException.ThrowIfNull(responseHeaders);

        AddCorsHeadersCore(requestHeaders, responseHeaders, h => h.Name, h => h.Value, (name, value) => new HttpHeader(name, value));
    }

    /// <summary>
    /// Adds CORS headers for a synthesized response when the request contains an Origin header.
    /// The Origin header is reflected because credential mode is not included in HTTP requests.
    /// </summary>
    /// <param name="requestHeaders">The headers from the request being answered.</param>
    /// <param name="responseHeaders">The headers being built for the synthesized response.</param>
    public static void AddCorsHeaders(IHeaderCollection requestHeaders, IList<HttpHeader> responseHeaders)
    {
        ArgumentNullException.ThrowIfNull(requestHeaders);
        ArgumentNullException.ThrowIfNull(responseHeaders);

        AddCorsHeadersCore(requestHeaders, responseHeaders, h => h.Name, h => h.Value, (name, value) => new HttpHeader(name, value));
    }

    private static void AddCorsHeadersCore<THeader>(
        IHeaderCollection requestHeaders,
        IList<THeader> responseHeaders,
        Func<THeader, string> getName,
        Func<THeader, string> getValue,
        Func<string, string, THeader> createHeader)
    {
        var origin = requestHeaders.FirstOrDefault(h => h.Name.Equals("Origin", StringComparison.OrdinalIgnoreCase))?.Value;
        if (string.IsNullOrEmpty(origin))
        {
            return;
        }

        SetHeader(responseHeaders, "Access-Control-Allow-Origin", origin, getName, createHeader);
        SetHeader(responseHeaders, "Access-Control-Allow-Credentials", "true", getName, createHeader);

        var varyValues = responseHeaders
            .Where(h => getName(h).Equals("Vary", StringComparison.OrdinalIgnoreCase))
            .SelectMany(h => getValue(h).Split(','))
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (varyValues.Contains("*"))
        {
            varyValues = ["*"];
        }
        else if (!varyValues.Contains("Origin", StringComparer.OrdinalIgnoreCase))
        {
            varyValues.Add("Origin");
        }

        foreach (var varyHeader in responseHeaders.Where(h => getName(h).Equals("Vary", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _ = responseHeaders.Remove(varyHeader);
        }
        responseHeaders.Add(createHeader("Vary", string.Join(", ", varyValues)));
    }

    private static void SetHeader<THeader>(
        IList<THeader> headers,
        string name,
        string value,
        Func<THeader, string> getName,
        Func<string, string, THeader> createHeader)
    {
        foreach (var matchingHeader in headers.Where(h => getName(h).Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _ = headers.Remove(matchingHeader);
        }
        headers.Add(createHeader(name, value));
    }

    private static List<MockResponseHeader> BuildGraphResponseHeadersCore(IHeaderCollection requestHeaders, string requestId, string requestDate)
    {
        var headers = new List<MockResponseHeader>
            {
                new ("Cache-Control", "no-store"),
                new ("x-ms-ags-diagnostic", ""),
                new ("Strict-Transport-Security", ""),
                new ("request-id", requestId),
                new ("client-request-id", requestId),
                new ("Date", requestDate),
                new ("Content-Type", "application/json")
            };
        if (requestHeaders.FirstOrDefault(h => h.Name.Equals("Origin", StringComparison.OrdinalIgnoreCase)) is not null)
        {
            AddCorsHeaders(requestHeaders, headers);
            headers.Add(new("Access-Control-Expose-Headers", "ETag, Location, Preference-Applied, Content-Range, request-id, client-request-id, ReadWriteConsistencyToken, SdkVersion, WWW-Authenticate, x-ms-client-gcc-tenant, Retry-After"));
        }
        return headers;
    }

    public static string ReplacePathTokens(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path ?? string.Empty;
        }

        path = ExpandHomeDirectory(path);
        path = path.Replace("~dataFolder", DataFolder, StringComparison.OrdinalIgnoreCase);
        return path.Replace("~appFolder", AppFolder, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExpandHomeDirectory(string path)
    {
        if (path.Length < 2 || path[0] != '~' ||
            (path[1] != '/' && !(OperatingSystem.IsWindows() && path[1] == '\\')))
        {
            return path;
        }

        var homeFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(homeFolder))
        {
            return path;
        }

        return Path.Join(homeFolder, path[2..]);
    }

    public static string GetFullPath(string? path, string? basePath) =>
        Path.GetFullPath(ReplacePathTokens(path), Path.GetDirectoryName(basePath) ?? string.Empty);

    // from: https://github.com/microsoftgraph/microsoft-graph-explorer-v4/blob/db86b903f36ef1b882996d46aee52cd49ed4444b/src/app/utils/query-url-sanitization.ts
#pragma warning disable CA1055
    public static string SanitizeUrl(string absoluteUrl)
#pragma warning restore CA1055
    {
        absoluteUrl = Uri.UnescapeDataString(absoluteUrl);
        var uri = new Uri(absoluteUrl);

        var parsedSample = ParseSampleUrl(absoluteUrl);
        var queryString = !string.IsNullOrEmpty(parsedSample.Search) ? $"?{SanitizeQueryParameters(parsedSample.Search)}" : "";

        // Sanitize item path specified in query url
        var resourceUrl = parsedSample.RequestUrl;
        if (!string.IsNullOrEmpty(resourceUrl))
        {
            resourceUrl = itemPathRegex.Replace(parsedSample.RequestUrl, match =>
            {
                return $"{match.Value[..match.Value.IndexOf(':', StringComparison.OrdinalIgnoreCase)]}:<value>";
            });
            // Split requestUrl into segments that can be sanitized individually
            var urlSegments = resourceUrl.Split('/');
            var sanitizedSegments = new string[urlSegments.Length];
            for (var i = 0; i < urlSegments.Length; i++)
            {
                sanitizedSegments[i] = SanitizePathSegment(i < 1 ? "" : urlSegments[i - 1], urlSegments[i]);
            }
            resourceUrl = string.Join('/', sanitizedSegments);
        }
        return $"{uri.GetLeftPart(UriPartial.Authority)}/{parsedSample.QueryVersion}/{resourceUrl}{queryString}";
    }

    /// <summary>
    /// Validates <paramref name="json"/> against the schema at <paramref name="schemaUrl"/>.
    /// Reports a schema that couldn't be retrieved as invalid. Use
    /// <see cref="ValidateJsonAgainstSchemaAsync(string?, string?, HttpClient, ILogger, CancellationToken)"/>
    /// to tell these cases apart.
    /// </summary>
    public static async Task<(bool IsValid, IEnumerable<string> ValidationErrors)> ValidateJsonAsync(string? json, string? schemaUrl, HttpClient httpClient, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ValidateJsonAgainstSchemaAsync(json, schemaUrl, httpClient, logger, cancellationToken);
            return (result.Status == SchemaValidationStatus.Valid, result.Errors);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error validating JSON");
            return (false, [ex.Message]);
        }
    }

    /// <summary>
    /// Validates <paramref name="json"/> against the schema at <paramref name="schemaUrl"/>.
    /// Schemas for the current Dev Proxy version are loaded from the schemas shipped with
    /// Dev Proxy, and only downloaded when the document doesn't match the local schema.
    /// </summary>
    /// <returns>
    /// The validation result. If the schema can't be loaded, downloaded or parsed, for example when
    /// there's no network connection, the status is <see cref="SchemaValidationStatus.SchemaUnavailable"/>
    /// so that callers can skip validation instead of treating the document as invalid.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<SchemaValidationResult> ValidateJsonAgainstSchemaAsync(string? json, string? schemaUrl, HttpClient httpClient, ILogger logger, CancellationToken cancellationToken) =>
        ValidateJsonAgainstSchemaAsync(json, schemaUrl, httpClient, logger, Path.Combine(AppFolder ?? string.Empty, "schemas"), NormalizeVersion(ProductVersion), remoteSchemaFallbackTimeout, cancellationToken, schemaCache: SchemaCache.Default);

    /// <summary>
    /// Validates Dev Proxy configuration, such as a config file or a plugin's
    /// configuration, against the schema at <paramref name="schemaUrl"/>, like
    /// <see cref="ValidateJsonAgainstSchemaAsync(string?, string?, HttpClient, ILogger, CancellationToken)"/>.
    /// Values with environment variable placeholders are assumed to be valid,
    /// because they're only resolved when the proxy runs.
    /// </summary>
    public static Task<SchemaValidationResult> ValidateConfigurationAgainstSchemaAsync(string? json, string? schemaUrl, HttpClient httpClient, ILogger logger, CancellationToken cancellationToken) =>
        ValidateConfigurationAgainstSchemaAsync(json, schemaUrl, httpClient, logger, checkSchemasForUpdates: false, cancellationToken);

    /// <summary>
    /// Validates Dev Proxy configuration like
    /// <see cref="ValidateConfigurationAgainstSchemaAsync(string?, string?, HttpClient, ILogger, CancellationToken)"/>.
    /// </summary>
    /// <param name="checkSchemasForUpdates">Whether to check cached schemas for
    /// updates before validating, with a short timeout, rather than validating
    /// against the cached schemas right away and checking for updates in the background.</param>
    public static Task<SchemaValidationResult> ValidateConfigurationAgainstSchemaAsync(string? json, string? schemaUrl, HttpClient httpClient, ILogger logger, bool checkSchemasForUpdates, CancellationToken cancellationToken) =>
        ValidateConfigurationAgainstSchemaAsync(json, schemaUrl, httpClient, logger, checkSchemasForUpdates, null, cancellationToken);

    /// <param name="trustedDomains">The domains from which schemas can be
    /// downloaded, or null for the domains that the config file trusts.</param>
    internal static Task<SchemaValidationResult> ValidateConfigurationAgainstSchemaAsync(string? json, string? schemaUrl, HttpClient httpClient, ILogger logger, bool checkSchemasForUpdates, IReadOnlyCollection<string>? trustedDomains, CancellationToken cancellationToken) =>
        ValidateJsonAgainstSchemaAsync(json, schemaUrl, httpClient, logger, Path.Combine(AppFolder ?? string.Empty, "schemas"), NormalizeVersion(ProductVersion), remoteSchemaFallbackTimeout, cancellationToken, ignorePlaceholders: true, SchemaCache.Default, checkSchemasForUpdates, trustedDomains);

    /// <param name="trustedDomains">The domains from which schemas can be
    /// downloaded, in addition to Dev Proxy's schemas, or null for the domains
    /// that the config file trusts.</param>
    internal static Task<SchemaValidationResult> ValidateJsonAgainstSchemaAsync(string? json, string? schemaUrl, HttpClient httpClient, ILogger logger, string? localSchemasFolder, string currentVersion, TimeSpan remoteSchemaFallbackTimeout, CancellationToken cancellationToken, bool ignorePlaceholders = false, SchemaCache? schemaCache = null, bool checkForUpdates = false, IReadOnlyCollection<string>? trustedDomains = null)
    {
        logger.LogDebug("Validating JSON against schema {SchemaUrl}", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));

        if (string.IsNullOrEmpty(json))
        {
            logger.LogDebug("JSON is empty, skipping validation");
            return Task.FromResult(new SchemaValidationResult(SchemaValidationStatus.Valid, []));
        }
        if (string.IsNullOrEmpty(schemaUrl))
        {
            logger.LogDebug("Schema URL is empty, skipping validation");
            return Task.FromResult(new SchemaValidationResult(SchemaValidationStatus.Valid, []));
        }

        return ValidateAgainstSchemaAsync(() => JToken.Parse(json), schemaUrl, httpClient, logger, localSchemasFolder, currentVersion, remoteSchemaFallbackTimeout, ignorePlaceholders, new(schemaCache, checkForUpdates, trustedDomains ?? SchemaNetworkPolicy.GetTrustedDomains(SchemaNetworkPolicy.TrustedDomains)), cancellationToken);
    }

    /// <summary>
    /// Returns the path of the schema shipped with Dev Proxy that corresponds
    /// to the given schema URL, or null if the URL doesn't point to a Dev Proxy
    /// schema for the current version or the schema isn't available locally.
    /// </summary>
    internal static string? GetLocalSchemaPath(string? schemaUrl, string? currentVersion, string? localSchemasFolder)
    {
        if (string.IsNullOrEmpty(schemaUrl) ||
            string.IsNullOrEmpty(currentVersion) ||
            string.IsNullOrEmpty(localSchemasFolder))
        {
            return null;
        }

        var match = devProxySchemaUrlRegex.Match(schemaUrl);
        if (!match.Success ||
            !string.Equals(match.Groups["version"].Value, currentVersion, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var localSchemaPath = Path.Combine(localSchemasFolder, match.Groups["file"].Value);
        return File.Exists(localSchemaPath) ? localSchemaPath : null;
    }

    /// <summary>
    /// Returns the URL of the configuration schema of a plugin shipped with
    /// Dev Proxy, or null if the plugin isn't built in or has no schema.
    /// Plugins that reuse the configuration of the plugin they inherit from
    /// get the schema of that plugin.
    /// </summary>
#pragma warning disable CA1055 // schema URLs are passed around as strings, like in $schema
    public static string? GetBuiltInPluginSchemaUrl(Type pluginType) =>
        GetBuiltInPluginSchemaUrl(pluginType, NormalizeVersion(ProductVersion), Path.Combine(AppFolder ?? string.Empty, "schemas"));
#pragma warning restore CA1055

    internal static string? GetBuiltInPluginSchemaUrl(Type pluginType, string currentVersion, string? localSchemasFolder)
    {
        ArgumentNullException.ThrowIfNull(pluginType);

        for (var type = pluginType; type is not null && DocsLinks.IsBuiltInPluginAssembly(type.Assembly); type = type.BaseType)
        {
            var schemaUrl = $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{currentVersion}/{type.Name.ToLowerInvariant()}.schema.json";
            if (GetLocalSchemaPath(schemaUrl, currentVersion, localSchemasFolder) is not null)
            {
                return schemaUrl;
            }
        }

        return null;
    }

    private static async Task<SchemaValidationResult> ValidateAgainstSchemaAsync(Func<JToken> parseJson, string schemaUrl, HttpClient httpClient, ILogger logger, string? localSchemasFolder, string currentVersion, TimeSpan remoteSchemaFallbackTimeout, bool ignorePlaceholders, SchemaLoadOptions loadOptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        cancellationToken.ThrowIfCancellationRequested();

        // like HttpClient, a relative schema URL is relative to the client's base address
        if (!Uri.TryCreate(schemaUrl, UriKind.Absolute, out _) && httpClient.BaseAddress is not null &&
            Uri.TryCreate(httpClient.BaseAddress, schemaUrl, out var absoluteSchemaUri))
        {
            schemaUrl = absoluteSchemaUri.AbsoluteUri;
        }

        // parse the JSON at most once, because a stream can only be read once
        JToken? token = null;
        Exception? parseError = null;
        SchemaValidationResult Validate(JSchema schema, SchemaOrigin origin) => ValidateCore(schema) with { Origin = origin };
        SchemaValidationResult ValidateCore(JSchema schema)
        {
            if (token is null && parseError is null)
            {
                try
                {
                    logger.LogDebug("Parsing JSON");
                    token = parseJson();
                }
                catch (Exception ex)
                {
                    parseError = ex;
                }
            }

            if (parseError is not null)
            {
                logger.LogDebug(parseError, "Error validating JSON");
                return new(SchemaValidationStatus.Invalid, [parseError.Message]);
            }

            try
            {
                logger.LogDebug("Validating JSON");
                var document = token!;
                _ = document.IsValid(schema, out IList<ValidationError> errors);
                List<string> messages = [.. errors.SelectMany(error => GetErrorMessages(error, ignorePlaceholders ? document : null))];
                return new(messages.Count == 0 ? SchemaValidationStatus.Valid : SchemaValidationStatus.Invalid, messages);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Error validating JSON");
                return new(SchemaValidationStatus.Invalid, [ex.Message]);
            }
        }

        var localSchema = await LoadLocalSchemaAsync(schemaUrl, logger, localSchemasFolder, currentVersion, cancellationToken);
        if (localSchema is not null)
        {
            var localResult = Validate(localSchema.Value.Schema, localSchema.Value.Origin);
            // an updated schema can't fix JSON that can't be parsed
            if (localResult.Status == SchemaValidationStatus.Valid || parseError is not null)
            {
                return localResult;
            }

            // The schema might have been fixed after the release, so check
            // the latest version online before reporting the document as invalid
            (JSchema Schema, SchemaOrigin Origin) remoteSchema;
            try
            {
                logger.LogDebug("JSON doesn't match the local schema. Checking the online schema for updates");
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(remoteSchemaFallbackTimeout);
                // the published references too, because a fix might be in one of them
                remoteSchema = await GetSchemaAsync(schemaUrl, httpClient, logger, localSchemasFolder, currentVersion, loadOptions with { UseInstalledReferences = false }, timeoutCts.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Couldn't retrieve schema {SchemaUrl}. Using the local schema validation result", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
                return localResult;
            }

            return Validate(remoteSchema.Schema, remoteSchema.Origin);
        }

        (JSchema Schema, SchemaOrigin Origin) schema;
        try
        {
            schema = await GetSchemaAsync(schemaUrl, httpClient, logger, localSchemasFolder, currentVersion, loadOptions, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SchemaNotTrustedException ex)
        {
            logger.LogDebug("Not downloading schema {SchemaUrl}: {Reason}", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl), ex.Message);
            return new(SchemaValidationStatus.SchemaNotTrusted, [ex.Message]);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error retrieving schema {SchemaUrl}", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
            return new(SchemaValidationStatus.SchemaUnavailable, [ex.Message]);
        }

        return Validate(schema.Schema, schema.Origin);
    }

    private static async Task<(JSchema Schema, SchemaOrigin Origin)?> LoadLocalSchemaAsync(string schemaUrl, ILogger logger, string? localSchemasFolder, string currentVersion, CancellationToken cancellationToken)
    {
        var localSchemaPath = GetLocalSchemaPath(schemaUrl, currentVersion, localSchemasFolder);
        if (localSchemaPath is null)
        {
            return null;
        }

        try
        {
            logger.LogDebug("Loading local schema {LocalSchemaPath} for {SchemaUrl}", localSchemaPath, SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
            var schemaContents = await File.ReadAllTextAsync(localSchemaPath, cancellationToken);
            // referenced schemas must be shipped too, so that the result doesn't depend on the network
            var schema = await ParseSchemaAsync(schemaUrl, schemaContents, async (uri, _, _, ct) =>
            {
                var referencedSchemaPath = GetLocalSchemaPath(uri.AbsoluteUri, currentVersion, localSchemasFolder) ??
                    throw new FileNotFoundException($"Referenced schema {uri} isn't available locally");
                return (uri, await File.ReadAllTextAsync(referencedSchemaPath, ct));
            }, cancellationToken);
            return (schema, new(new(schemaUrl), SchemaSource.Installed, File.GetLastWriteTimeUtc(localSchemaPath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JSchemaReaderException or Newtonsoft.Json.JsonReaderException)
        {
            logger.LogDebug(ex, "Couldn't load local schema {LocalSchemaPath}", localSchemaPath);
            return null;
        }
    }

    /// <summary>
    /// Validates UTF-8 JSON read from <paramref name="json"/> against the schema at <paramref name="schemaUrl"/>.
    /// The stream is read from its current position and isn't disposed.
    /// Schemas for the current Dev Proxy version are loaded from the schemas shipped with
    /// Dev Proxy, and only downloaded when the document doesn't match the local schema.
    /// </summary>
    /// <returns>
    /// The validation result. If the schema can't be loaded, downloaded or parsed, for example when
    /// there's no network connection, the status is <see cref="SchemaValidationStatus.SchemaUnavailable"/>
    /// so that callers can skip validation instead of treating the document as invalid.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    internal static Task<SchemaValidationResult> ValidateJsonAgainstSchemaAsync(Stream json, string? schemaUrl, HttpClient httpClient, ILogger logger, CancellationToken cancellationToken) =>
        ValidateJsonAgainstSchemaAsync(json, schemaUrl, httpClient, logger, Path.Combine(AppFolder ?? string.Empty, "schemas"), NormalizeVersion(ProductVersion), remoteSchemaFallbackTimeout, cancellationToken, SchemaCache.Default);

    internal static Task<SchemaValidationResult> ValidateJsonAgainstSchemaAsync(Stream json, string? schemaUrl, HttpClient httpClient, ILogger logger, string? localSchemasFolder, string currentVersion, TimeSpan remoteSchemaFallbackTimeout, CancellationToken cancellationToken, SchemaCache? schemaCache = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(logger);

        logger.LogDebug("Validating JSON against schema {SchemaUrl}", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));

        if (json.CanSeek && json.Length - json.Position == 0)
        {
            logger.LogDebug("JSON is empty, skipping validation");
            return Task.FromResult(new SchemaValidationResult(SchemaValidationStatus.Valid, []));
        }
        if (string.IsNullOrEmpty(schemaUrl))
        {
            logger.LogDebug("Schema URL is empty, skipping validation");
            return Task.FromResult(new SchemaValidationResult(SchemaValidationStatus.Valid, []));
        }

        return ValidateAgainstSchemaAsync(() => ParseJson(json), schemaUrl, httpClient, logger, localSchemasFolder, currentVersion, remoteSchemaFallbackTimeout, ignorePlaceholders: false, new(schemaCache, CheckForUpdates: false, SchemaNetworkPolicy.GetTrustedDomains(SchemaNetworkPolicy.TrustedDomains)), cancellationToken);
    }

    private static JToken ParseJson(Stream json)
    {
        // the JSON is read from a local or in-memory stream, where sync reads are cheaper than async ones
#pragma warning disable CA1849
        using var streamReader = new StreamReader(json, leaveOpen: true);
        using var jsonReader = new Newtonsoft.Json.JsonTextReader(streamReader);
        var token = JToken.Load(jsonReader);
        // same as JToken.Parse: fail on anything other than comments after the root value
        while (jsonReader.Read())
        {
        }
#pragma warning restore CA1849
        return token;
    }

    // Parsed schemas are cached per process and parsed again when a
    // background check downloads an updated schema.
    // limits for loading the schemas that a schema references, so that a
    // schema can't stall validation or use excessive memory
    internal const int MaxReferencedSchemas = 100;
    internal const int MaxSchemasLength = 10 * 1024 * 1024;
    private static readonly TimeSpan _schemaLoadTimeout = TimeSpan.FromSeconds(30);
    // optional references share part of the load time, so that one that
    // stalls doesn't leave too little time for the schemas the validator needs
    private static readonly TimeSpan _optionalReferencesTimeout = TimeSpan.FromSeconds(10);

    /// <param name="Cache">The disk cache for downloaded schemas, or null to always download them.</param>
    /// <param name="CheckForUpdates">Whether to check cached schemas for updates before using them.</param>
    /// <param name="TrustedDomains">The domains from which schemas can be downloaded, in addition to Dev Proxy's schemas.</param>
    internal sealed record SchemaLoadOptions(SchemaCache? Cache, bool CheckForUpdates, IReadOnlyCollection<string> TrustedDomains)
    {
        /// <summary>
        /// Whether references to Dev Proxy's schemas for the installed version
        /// use the installed copies, which match the installed plugins.
        /// </summary>
        public bool UseInstalledReferences { get; init; } = true;
    }

    private sealed record ParsedSchema(JSchema Schema, SchemaOrigin Origin, DateTimeOffset ParsedAt, bool CheckedForUpdates, int Generation);

    /// <exception cref="SchemaNotTrustedException">The policy doesn't allow downloading the schema or a schema that it references.</exception>
    private static async Task<(JSchema Schema, SchemaOrigin Origin)> GetSchemaAsync(string schemaUrl, HttpClient httpClient, ILogger logger, string? localSchemasFolder, string currentVersion, SchemaLoadOptions loadOptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        cancellationToken.ThrowIfCancellationRequested();

        var schemaUri = new Uri(schemaUrl);
        // serialized, so that different lists of trusted domains get different keys
        var cacheKey = JsonSerializer.Serialize(new object[] { schemaUrl, loadOptions.UseInstalledReferences, loadOptions.TrustedDomains });
        // parsed schemas are reused until they're due for an update check, so
        // that the cache checks the schema and its references for updates
        // a schema parsed before the cached schemas were updated isn't used,
        // even if it was stored after they were updated
        if (_schemaCache.TryGetValue(cacheKey, out var cachedSchema) &&
            cachedSchema.Generation == Volatile.Read(ref _schemaGeneration) &&
            (cachedSchema.CheckedForUpdates || !loadOptions.CheckForUpdates) &&
            DateTimeOffset.UtcNow - cachedSchema.ParsedAt < SchemaCache.MinimumCheckInterval)
        {
            logger.LogDebug("Using cached schema {SchemaUrl}", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
            return (cachedSchema.Schema, cachedSchema.Origin);
        }

        var generation = Volatile.Read(ref _schemaGeneration);
        // AsyncLocal, so it only applies to this validation
        SchemaNetworkPolicy.CurrentTrustedDomains = loadOptions.TrustedDomains;

        // one deadline for downloading the schema and the schemas it references,
        // because HttpClient.Timeout doesn't cover reading a streamed response
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(_schemaLoadTimeout);
        // checking the schema and the schemas it references for updates
        // shares one time budget, after which the cached copies are used
        var updateCheckDeadline = System.Diagnostics.Stopwatch.StartNew();
        // downloaded copies that replace the cached ones once the schema is parsed
        List<(Uri Uri, SchemaDocument Document)> pendingCopies = [];
        // schemas downloaded for the first time, which have no copies that
        // worked before, so they're used again when the updates are rolled back
        Dictionary<Uri, SchemaDocument> firstDownloads = [];
        // schemas that use local files aren't reused, because the files can change
        var usesLocalFiles = false;
        try
        {
            (JSchema Schema, SchemaOrigin Origin) result;
            try
            {
                result = await LoadAndParseAsync(loadOptions.CheckForUpdates ? SchemaCacheMode.CheckForUpdates : SchemaCacheMode.CheckInBackground, deadlineCts.Token);
            }
            catch (SchemaNotTrustedException ex) when (pendingCopies.Count > 0 && !deadlineCts.IsCancellationRequested)
            {
                // an update can reference a domain that isn't trusted. It's kept
                // for configurations that trust it, and the copies that worked
                // before are used if they're trusted
                logger.LogDebug(ex, "Updated copy of schema {SchemaUrl} or the schemas it references isn't trusted. Using the copies that worked before", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
                KeepFirstDownloads();
                try
                {
                    result = await LoadAndParseAsync(SchemaCacheMode.WorkingCopyOnly, deadlineCts.Token);
                }
                catch (Exception fallbackException) when (!deadlineCts.IsCancellationRequested)
                {
                    logger.LogDebug(fallbackException, "Couldn't use the copies of schema {SchemaUrl} that worked before", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
                    throw;
                }
            }
            catch (TimeoutException ex) when (pendingCopies.Count > 0 && !deadlineCts.IsCancellationRequested)
            {
                // the update is kept, so that a later check can load the
                // schemas it references
                logger.LogDebug(ex, "Loading the updated copy of schema {SchemaUrl} took longer than the time for checking for updates. Using the copies that worked before", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
                KeepFirstDownloads();
                try
                {
                    result = await LoadAndParseAsync(SchemaCacheMode.WorkingCopyOnly, deadlineCts.Token);
                }
                catch (Exception fallbackException) when (!deadlineCts.IsCancellationRequested)
                {
                    logger.LogDebug(fallbackException, "Couldn't use the copies of schema {SchemaUrl} that worked before", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
                    throw;
                }
            }
            catch (Exception ex) when (pendingCopies.Count > 0 && !deadlineCts.IsCancellationRequested)
            {
                // for example, a maintenance page or a schema with a broken reference
                logger.LogDebug(ex, "Couldn't use the updated copy of schema {SchemaUrl} or the schemas it references. Using the copies that worked before", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
                foreach (var (uri, document) in pendingCopies.Where(p => p.Document.ReplacesWorkingCopy))
                {
                    SchemaCache.Discard(uri, document, logger);
                }
                KeepFirstDownloads();
                try
                {
                    result = await LoadAndParseAsync(SchemaCacheMode.WorkingCopyOnly, deadlineCts.Token);
                }
                catch (Exception fallbackException) when (!deadlineCts.IsCancellationRequested)
                {
                    // the error can come from a schema downloaded for the first time
                    logger.LogDebug(fallbackException, "Couldn't use the copies of schema {SchemaUrl} that worked before", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
                    foreach (var (uri, document) in firstDownloads)
                    {
                        SchemaCache.Discard(uri, document, logger);
                    }
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
                    throw;
                }
            }

            foreach (var (uri, document) in pendingCopies)
            {
                loadOptions.Cache!.Commit(uri, document, logger);
            }
            if (!usesLocalFiles && generation == Volatile.Read(ref _schemaGeneration))
            {
                _schemaCache[cacheKey] = new(result.Schema, result.Origin, DateTimeOffset.UtcNow, loadOptions.CheckForUpdates, generation);
            }
            return result;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadlineCts.IsCancellationRequested)
        {
            throw new InvalidDataException($"Loading schema {schemaUrl} and the schemas it references took longer than {_schemaLoadTimeout.TotalSeconds} seconds", ex);
        }

        void KeepFirstDownloads()
        {
            foreach (var (uri, document) in pendingCopies.Where(p => !p.Document.ReplacesWorkingCopy))
            {
                firstDownloads[uri] = document;
            }
            pendingCopies.Clear();
        }

        async Task<(JSchema Schema, SchemaOrigin Origin)> LoadAndParseAsync(SchemaCacheMode mode, CancellationToken ct)
        {
            var document = await LoadSchemaDocumentAsync(schemaUri, MaxSchemasLength, isReference: false, isOptional: false, mode, ct);
            logger.LogDebug("Parsing schema");
            var schema = await ParseSchemaAsync(document.Uri.AbsoluteUri, document.Contents, async (uri, maxLength, isOptional, ct) =>
            {
                var referenced = await LoadSchemaDocumentAsync(uri, maxLength, isReference: true, isOptional, mode, ct);
                return (referenced.Uri, referenced.Contents);
            }, ct);
            return (schema, new(schemaUri, document.Source, document.Date));
        }

        async Task<SchemaDocument> LoadSchemaDocumentAsync(Uri uri, int maxLength, bool isReference, bool isOptional, SchemaCacheMode mode, CancellationToken ct)
        {
            // references to Dev Proxy's schemas for the installed version, for
            // example from an extended schema that adds custom plugins, use the
            // installed schemas, which match the installed plugins
            if (isReference && loadOptions.UseInstalledReferences &&
                GetLocalSchemaPath(uri.AbsoluteUri, currentVersion, localSchemasFolder) is { } installedSchemaPath)
            {
                logger.LogDebug("Using installed schema {LocalSchemaPath} for {SchemaUrl}", installedSchemaPath, uri);
                return new(uri, await File.ReadAllTextAsync(installedSchemaPath, ct), SchemaSource.Installed, File.GetLastWriteTimeUtc(installedSchemaPath));
            }

            // local schema files, like an extended schema that combines custom
            // plugins, are trusted, because they're on the user's machine
            if (uri.IsFile)
            {
                // a network share isn't a local file and isn't covered by the download policy
                if (uri.IsUnc || !string.IsNullOrEmpty(uri.Host))
                {
                    throw new SchemaNotTrustedException($"Schema '{uri}' is on a network share. Only local schema files and downloads from trusted domains are supported");
                }
                usesLocalFiles = true;
                var path = uri.LocalPath;
                // a character takes at most 4 bytes in UTF-8
                if (new FileInfo(path).Length > maxLength * 4L)
                {
                    throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters");
                }
                var localContents = await File.ReadAllTextAsync(path, ct);
                if (localContents.Length > maxLength)
                {
                    throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters");
                }
                logger.LogDebug("Using local schema {SchemaPath}", path);
                return new(uri, localContents, SchemaSource.Local, File.GetLastWriteTimeUtc(path));
            }

            // checked before using a cached copy too, so that the result doesn't
            // depend on what's cached
            if (SchemaNetworkPolicy.GetBlockedReason(uri, loadOptions.TrustedDomains) is { } blockedReason)
            {
                throw new SchemaNotTrustedException(blockedReason);
            }

            // the policy's client also checks redirects
            var client = SchemaNetworkPolicy.DownloadWithCallerClient ? httpClient : SchemaNetworkPolicy.Client;
            if (loadOptions.Cache is null)
            {
                logger.LogDebug("Downloading schema {SchemaUrl}", uri);
                var downloaded = await SchemaCache.DownloadAsync(client, uri, null, maxLength, ct);
                return new(downloaded.Uri, downloaded.Contents!, SchemaSource.Downloaded, DateTimeOffset.UtcNow);
            }

            var updateCheckTimeLeft = SchemaCache.UpdateCheckTimeout - updateCheckDeadline.Elapsed;
            // schemas that an update references, which might not be cached,
            // are loaded within the time for checking for updates, including
            // at startup, so that there's time left to use the copies that
            // worked before. Schemas downloaded for the first time have no
            // such copies and get the time for loading schemas
            using var updateCts = pendingCopies.Exists(p => p.Document.ReplacesWorkingCopy)
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : null;
            updateCts?.CancelAfter(updateCheckTimeLeft > TimeSpan.Zero ? updateCheckTimeLeft : TimeSpan.Zero);
            if (mode == SchemaCacheMode.CheckForUpdates && updateCheckTimeLeft <= TimeSpan.Zero)
            {
                mode = SchemaCacheMode.CheckInBackground;
            }
            SchemaDocument document;
            if (mode == SchemaCacheMode.WorkingCopyOnly && firstDownloads.TryGetValue(uri, out var firstDownload))
            {
                document = firstDownload;
            }
            else
            {
                try
                {
                    document = await loadOptions.Cache.LoadAsync(uri, client, maxLength, mode, logger, updateCts?.Token ?? ct, updateCheckTimeLeft);
                }
                catch (OperationCanceledException ex) when (updateCts is { IsCancellationRequested: true } && !ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"Loading schema {uri}, which an updated schema references, took longer than the time for checking for updates", ex);
                }
            }
            if (document.IsPending && !IsJson(document.Contents))
            {
                // for example, a maintenance page, which mustn't replace the copy that worked
                logger.LogDebug("Updated copy of schema {SchemaUrl} isn't JSON. Using the copy that worked before", uri);
                SchemaCache.Discard(uri, document, logger);
                document = await loadOptions.Cache.LoadAsync(uri, client, maxLength, SchemaCacheMode.WorkingCopyOnly, logger, ct);
            }
            // tracked before checking its redirects, so that an update that
            // redirects to a domain that isn't trusted falls back to the working copy
            if (document.IsPending && !isOptional)
            {
                pendingCopies.Add((uri, document));
            }
            // a cached copy can come from redirects to domains that aren't trusted anymore
            foreach (var redirect in document.Redirects)
            {
                if (SchemaNetworkPolicy.GetBlockedReason(redirect, loadOptions.TrustedDomains) is { } redirectBlockedReason)
                {
                    throw new SchemaNotTrustedException(redirectBlockedReason);
                }
            }
            return document;
        }
    }

    /// <summary>
    /// Parses a schema and the schemas it references by URL, such as the
    /// plugin schemas that the config schema references for inline plugin
    /// configuration. References are resolved relative to <paramref name="schemaUrl"/>
    /// or the <c>$id</c> of the schema that contains them.
    /// </summary>
    /// <exception cref="InvalidDataException">The referenced schemas exceed the limits for their number or size.</exception>
    /// <param name="loadReferencedSchemaAsync">Loads a referenced schema and returns it with the URL from which
    /// it was retrieved, after redirects, which is the base URL of its references.</param>
    private static async Task<JSchema> ParseSchemaAsync(string schemaUrl, string schemaContents, Func<Uri, int, bool, CancellationToken, Task<(Uri RetrievedFrom, string Contents)>> loadReferencedSchemaAsync, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(schemaUrl, UriKind.Absolute, out var baseUri))
        {
            return JSchema.Parse(schemaContents);
        }

        var resolver = new JSchemaPreloadedResolver();
        var loaded = new HashSet<string>(StringComparer.Ordinal) { GetUriWithoutFragment(baseUri).AbsoluteUri };
        // the references of an optional schema are optional too
        // schemas embedded in a loaded schema with their own $id don't need to
        // be loaded, so they're registered as soon as the schema is loaded
        var rootReferences = GetExternalSchemaReferences(baseUri, schemaContents);
        loaded.UnionWith(rootReferences.Resources.Keys.Select(id => id.AbsoluteUri));
        // loaded schemas by URL, so that JSON Pointers into them can be followed
        var documents = new Dictionary<string, (JToken Root, Uri BaseUri)>(StringComparer.Ordinal);
        AddDocument(baseUri, baseUri, JToken.Parse(schemaContents), rootReferences);
        // JSON Pointers from required positions, which make the subschemas
        // they point to required, even inside keywords the validator doesn't know
        var pointers = new List<Uri>();
        var resolvedPointers = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<(Uri BaseUri, SchemaReferences References, bool IsOptional)>([(baseUri, rootReferences, false)]);
        // required references that couldn't be loaded, which are reported if
        // a schema loaded later doesn't embed them
        var failedRequired = new List<(Uri ReferenceUri, System.Runtime.ExceptionServices.ExceptionDispatchInfo Error)>();
        var totalLength = schemaContents.Length;
        var referencedSchemasCount = 0;
        var optionalReferencesTime = System.Diagnostics.Stopwatch.StartNew();
        // optional references are loaded after all required ones, so that an
        // optional reference that can't be loaded doesn't block a required one
        var deferred = new Queue<(Uri ReferenceUri, Uri BaseUri)>();
        while (true)
        {
            if (pending.TryDequeue(out var schema))
            {
                var references = schema.References;
                if (!schema.IsOptional)
                {
                    pointers.AddRange(references.Pointers);
                }
                foreach (var (referenceUri, isOptional) in references.Required.Select(uri => (uri, schema.IsOptional)).Concat(references.Optional.Select(uri => (uri, true))))
                {
                    if (isOptional)
                    {
                        deferred.Enqueue((referenceUri, schema.BaseUri));
                    }
                    else
                    {
                        await LoadReferenceAsync(referenceUri, schema.BaseUri, isOptional: false);
                    }
                }
            }
            else if (ResolveRequiredPointers())
            {
                continue;
            }
            else if (failedRequired.Count > 0)
            {
                foreach (var (referenceUri, error) in failedRequired)
                {
                    if (!loaded.Contains(referenceUri.AbsoluteUri))
                    {
                        error.Throw();
                    }
                }
                failedRequired.Clear();
            }
            else if (deferred.TryDequeue(out var reference))
            {
                await LoadReferenceAsync(reference.ReferenceUri, reference.BaseUri, isOptional: true);
            }
            else
            {
                break;
            }
        }

        return JSchema.Parse(schemaContents, new JSchemaReaderSettings { Resolver = resolver, BaseUri = baseUri });

        void AddDocument(Uri uri, Uri documentBaseUri, JToken root, SchemaReferences references)
        {
            _ = documents.TryAdd(GetUriWithoutFragment(uri).AbsoluteUri, (root, documentBaseUri));
            _ = documents.TryAdd(GetUriWithoutFragment(documentBaseUri).AbsoluteUri, (root, documentBaseUri));
            foreach (var (resourceId, resource) in references.Resources)
            {
                _ = documents.TryAdd(resourceId.AbsoluteUri, (resource, resourceId));
            }
        }

        // pointers into schemas that aren't loaded yet are kept for later
        bool ResolveRequiredPointers()
        {
            var resolvedAny = false;
            foreach (var pointer in pointers.ToArray())
            {
                if (!documents.TryGetValue(GetUriWithoutFragment(pointer).AbsoluteUri, out var document))
                {
                    continue;
                }
                _ = pointers.Remove(pointer);
                if (!resolvedPointers.Add(pointer.AbsoluteUri) ||
                    ResolveJsonPointer(document.Root, document.BaseUri, pointer.Fragment[1..]) is not { } target)
                {
                    continue;
                }
                var references = new SchemaReferences([], [], [], []);
                AddExternalSchemaReferences(target.Token, target.BaseUri, GetIdKeywords(document.Root), isSchemaMap: false, isOptional: false, references);
                pending.Enqueue((document.BaseUri, references, false));
                resolvedAny = true;
            }
            return resolvedAny;
        }

        async Task LoadReferenceAsync(Uri referenceUri, Uri referencingSchemaUri, bool isOptional)
        {
            // a downloaded schema can't read files on the user's machine, even
            // if a local schema already loaded them
            if (referenceUri.IsFile && !referencingSchemaUri.IsFile)
            {
                if (isOptional)
                {
                    return;
                }
                throw new SchemaNotTrustedException($"Schema '{referencingSchemaUri}' references the local file '{referenceUri}'. Only local schemas can reference local files");
            }

            if (!loaded.Add(referenceUri.AbsoluteUri))
            {
                return;
            }

            // optional references that don't fit the limits are skipped, so
            // that they don't make the schema unusable
            if (isOptional && referencedSchemasCount >= MaxReferencedSchemas)
            {
                return;
            }
            if (++referencedSchemasCount > MaxReferencedSchemas)
            {
                throw new InvalidDataException($"Schema {schemaUrl} references more than {MaxReferencedSchemas} schemas");
            }

            Uri retrievedFrom;
            string contents;
            var optionalTimeLeft = _optionalReferencesTimeout - optionalReferencesTime.Elapsed;
            if (isOptional && optionalTimeLeft <= TimeSpan.Zero)
            {
                return;
            }
            using var loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (isOptional)
            {
                loadCts.CancelAfter(optionalTimeLeft);
            }
            try
            {
                (retrievedFrom, contents) = await loadReferencedSchemaAsync(referenceUri, MaxSchemasLength - totalLength, isOptional, loadCts.Token);
                if (isOptional && !IsJson(contents))
                {
                    return;
                }
            }
            catch (Exception) when (isOptional && !cancellationToken.IsCancellationRequested)
            {
                // the validator resolves it only if another reference points into it
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // it can be embedded in a schema that's loaded later
                _ = loaded.Remove(referenceUri.AbsoluteUri);
                failedRequired.Add((referenceUri, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex)));
                return;
            }
            if (isOptional && totalLength + contents.Length > MaxSchemasLength)
            {
                return;
            }
            totalLength += contents.Length;
            if (totalLength > MaxSchemasLength)
            {
                throw new InvalidDataException($"Schema {schemaUrl} and the schemas it references are larger than {MaxSchemasLength} characters");
            }

            contents = SetBaseUri(contents, referenceUri, retrievedFrom);
            resolver.Add(referenceUri, contents);
            var loadedReferences = GetExternalSchemaReferences(retrievedFrom, contents);
            AddDocument(referenceUri, retrievedFrom, JToken.Parse(contents), loadedReferences);
            // the validator doesn't find schemas embedded in a referenced schema
            // by their $id, so they're added as schemas of their own
            foreach (var (resourceId, resource) in loadedReferences.Resources)
            {
                if (loaded.Add(resourceId.AbsoluteUri))
                {
                    resolver.Add(resourceId, resource.ToString(Newtonsoft.Json.Formatting.None));
                }
            }
            pending.Enqueue((retrievedFrom, loadedReferences, isOptional));
        }
    }

    // The validator resolves the references of a referenced schema relative to
    // the URL that references it. When the schema was retrieved from another
    // URL after a redirect, its references are relative to that URL instead,
    // so declare it as the schema's base URL. A relative identifier that the
    // schema declares is made absolute, because it's relative to that URL too.
    private static string SetBaseUri(string contents, Uri referenceUri, Uri retrievedFrom)
    {
        if (GetUriWithoutFragment(referenceUri) == GetUriWithoutFragment(retrievedFrom) ||
            JToken.Parse(contents) is not JObject schema)
        {
            return contents;
        }

        var idKeywords = GetIdKeywords(schema).Where(schema.ContainsKey).ToArray();
        if (idKeywords.Length == 0)
        {
            // $id for draft 6 and later, id for draft 4
            schema.AddFirst(new JProperty("id", retrievedFrom.AbsoluteUri));
            schema.AddFirst(new JProperty("$id", retrievedFrom.AbsoluteUri));
            return schema.ToString(Newtonsoft.Json.Formatting.None);
        }

        var changed = false;
        foreach (var keyword in idKeywords)
        {
            if (schema[keyword] is JValue { Type: JTokenType.String } id &&
                !Uri.TryCreate(id.Value<string>(), UriKind.Absolute, out _) &&
                Uri.TryCreate(retrievedFrom, id.Value<string>(), out var absoluteId))
            {
                schema[keyword] = absoluteId.AbsoluteUri;
                changed = true;
            }
        }
        return changed ? schema.ToString(Newtonsoft.Json.Formatting.None) : contents;
    }

    private static bool IsJson(string contents)
    {
        try
        {
            _ = JToken.Parse(contents);
            return true;
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return false;
        }
    }

    // The keywords that declare a schema's identifier, which is its base URL:
    // id up to draft 4, $id from draft 6. If the schema doesn't declare its
    // draft, $id is used, or id if there's no $id.
    private static string[] GetIdKeywords(JToken schema)
    {
        var draft = schema is JObject root && root.TryGetValue("$schema", StringComparison.Ordinal, out var schemaToken) && schemaToken.Type == JTokenType.String
            ? schemaToken.Value<string>() ?? string.Empty
            : string.Empty;
        if (draft.Contains("draft-03", StringComparison.Ordinal) || draft.Contains("draft-04", StringComparison.Ordinal))
        {
            return ["id"];
        }
        return draft.Length > 0 && draft.Contains("json-schema.org", StringComparison.Ordinal) ? ["$id"] : ["$id", "id"];
    }

    // Errors in subschemas that must all match, like the plugin schemas that the
    // config schema applies to inline plugin config, are reported as a single
    // error without details, so report the underlying errors instead.
    // Errors in values of placeholderDocument that have environment variable
    // placeholders are skipped, because the values are only known when the proxy runs
    private static IEnumerable<string> GetErrorMessages(ValidationError error, JToken? placeholderDocument) =>
        error.ErrorType is (ErrorType.AllOf or ErrorType.Then or ErrorType.Else or ErrorType.Ref) && error.ChildErrors.Count > 0
            ? error.ChildErrors.SelectMany(childError => GetErrorMessages(childError, placeholderDocument))
            : placeholderDocument is not null && IsPlaceholderValue(placeholderDocument, error.Path) ? []
            : [error.LineNumber > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0} Path '{1}', line {2}, position {3}.", error.Message, error.Path, error.LineNumber, error.LinePosition)
                : string.Format(CultureInfo.InvariantCulture, "{0} Path '{1}'.", error.Message, error.Path)];

    private static bool IsPlaceholderValue(JToken document, string path)
    {
        try
        {
            return document.SelectToken(path) is JValue { Type: JTokenType.String } value &&
                EnvironmentVariablePlaceholders.ContainsUnescapedPlaceholder(value.Value<string>());
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return false;
        }
    }

    // keywords whose values are schemas or arrays of schemas
    private static readonly HashSet<string> _schemaKeywords = new(["additionalItems", "additionalProperties", "allOf", "anyOf", "contains", "contentSchema", "disallow", "else", "extends", "if", "items", "not", "oneOf", "prefixItems", "propertyNames", "then", "type", "unevaluatedItems", "unevaluatedProperties"], StringComparer.Ordinal);
    // keywords whose values map names, which can be anything, to schemas
    private static readonly HashSet<string> _schemaMapKeywords = new(["$defs", "definitions", "dependencies", "dependentSchemas", "patternProperties", "properties"], StringComparer.Ordinal);
    // keywords whose values are data, not schemas, so a $ref in them isn't a reference
    private static readonly HashSet<string> _schemaDataKeywords = new(["const", "default", "enum", "example", "examples"], StringComparer.Ordinal);

    /// <param name="Pointers">References with a JSON Pointer from required positions, including fragment.</param>
    private sealed record SchemaReferences(HashSet<Uri> Required, HashSet<Uri> Optional, Dictionary<Uri, JObject> Resources, HashSet<Uri> Pointers);

    /// <returns>The token that the JSON Pointer points to and its base URL, or null if there's no such token.</returns>
    private static (JToken Token, Uri BaseUri)? ResolveJsonPointer(JToken root, Uri baseUri, string pointer)
    {
        if (pointer.Length > 0 && pointer[0] != '/')
        {
            return null;
        }
        var idKeywords = GetIdKeywords(root);
        var token = root;
        foreach (var escapedSegment in pointer.Split('/').Skip(1))
        {
            if (token is JObject schema &&
                idKeywords.Select(keyword => schema.TryGetValue(keyword, StringComparison.Ordinal, out var value) ? value : null).FirstOrDefault(value => value is not null) is { Type: JTokenType.String } id &&
                Uri.TryCreate(baseUri, id.Value<string>(), out var idUri))
            {
                baseUri = idUri;
            }
            var segment = Uri.UnescapeDataString(escapedSegment).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            JToken? next = token switch
            {
                JObject @object => @object.TryGetValue(segment, StringComparison.Ordinal, out var value) ? value : null,
                JArray array => int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < array.Count ? array[index] : null,
                _ => null
            };
            if (next is null)
            {
                return null;
            }
            token = next;
        }
        return (token, baseUri);
    }

    /// <returns>
    /// The absolute URLs, without fragment, of the schemas that the schema references,
    /// and of the schema resources that it declares with <c>$id</c>. References in
    /// keywords that the validator doesn't know, like <c>x-editor</c>, are optional,
    /// because the schema only needs them if another reference points into them.
    /// </returns>
    private static SchemaReferences GetExternalSchemaReferences(Uri baseUri, string schemaContents)
    {
        var references = new SchemaReferences([], [], [], []);
        var schema = JToken.Parse(schemaContents);
        AddExternalSchemaReferences(schema, baseUri, GetIdKeywords(schema), isSchemaMap: false, isOptional: false, references);
        references.Optional.ExceptWith(references.Required);
        return references;
    }

    private static void AddExternalSchemaReferences(JToken token, Uri baseUri, string[] idKeywords, bool isSchemaMap, bool isOptional, SchemaReferences references)
    {
        if (token is JArray array)
        {
            foreach (var item in array)
            {
                AddExternalSchemaReferences(item, baseUri, idKeywords, isSchemaMap: false, isOptional, references);
            }
            return;
        }

        if (token is not JObject schema)
        {
            return;
        }

        if (isSchemaMap)
        {
            foreach (var property in schema.Properties())
            {
                AddExternalSchemaReferences(property.Value, baseUri, idKeywords, isSchemaMap: false, isOptional, references);
            }
            return;
        }

        // references are relative to the closest $id
        var id = idKeywords.Select(keyword => schema.TryGetValue(keyword, StringComparison.Ordinal, out var value) ? value : null).FirstOrDefault(value => value is not null);
        if (id is not null && id.Type == JTokenType.String &&
            Uri.TryCreate(baseUri, id.Value<string>(), out var idUri))
        {
            baseUri = idUri;
            _ = references.Resources.TryAdd(GetUriWithoutFragment(idUri), schema);
        }

        foreach (var property in schema.Properties())
        {
            if (property.Name == "$ref")
            {
                var reference = property.Value.Type == JTokenType.String ? property.Value.Value<string>() : null;
                if (reference is { Length: > 0 } && Uri.TryCreate(baseUri, reference, out var referenceUri))
                {
                    if (reference[0] != '#')
                    {
                        _ = (isOptional ? references.Optional : references.Required).Add(GetUriWithoutFragment(referenceUri));
                    }
                    if (!isOptional && referenceUri.Fragment.StartsWith("#/", StringComparison.Ordinal))
                    {
                        _ = references.Pointers.Add(referenceUri);
                    }
                }
            }
            else if (!_schemaDataKeywords.Contains(property.Name))
            {
                var isMap = _schemaMapKeywords.Contains(property.Name);
                AddExternalSchemaReferences(property.Value, baseUri, idKeywords, isMap, isOptional || (!isMap && !_schemaKeywords.Contains(property.Name)), references);
            }
        }
    }

    private static Uri GetUriWithoutFragment(Uri uri) =>
        new UriBuilder(uri) { Fragment = string.Empty }.Uri;

    /// <summary>
    /// Reads the value of the top-level <c>$schema</c> property from UTF-8 JSON without
    /// parsing the whole document. Reading stops as soon as the property is found. If the
    /// document doesn't have the property, it's read to the end, which checks that it's valid JSON.
    /// The stream is read from its current position and isn't disposed.
    /// </summary>
    /// <returns>The schema URL, or <c>null</c> if the root isn't an object or doesn't have a <c>$schema</c> property.</returns>
    /// <exception cref="JsonException">The JSON is invalid before the <c>$schema</c> property is found.</exception>
    /// <exception cref="InvalidOperationException">The <c>$schema</c> property isn't a string.</exception>
    public static string? ReadSchemaReference(Stream utf8Json) =>
        ReadSchemaReference(utf8Json, readToEnd: false);

    /// <summary>
    /// Reads UTF-8 JSON to the end without materializing it, to check that it's valid JSON.
    /// The stream is read from its current position and isn't disposed.
    /// </summary>
    /// <exception cref="JsonException">The JSON is invalid.</exception>
    internal static void EnsureValidJson(Stream utf8Json) =>
        _ = ReadSchemaReference(utf8Json, readToEnd: true);

    private static string? ReadSchemaReference(Stream utf8Json, bool readToEnd)
    {
        ArgumentNullException.ThrowIfNull(utf8Json);

        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            var state = new JsonReaderState(new JsonReaderOptions
            {
                AllowTrailingCommas = JsonDocumentOptions.AllowTrailingCommas,
                CommentHandling = JsonDocumentOptions.CommentHandling
            });

            var dataLength = utf8Json.ReadAtLeast(buffer, _utf8Bom.Length, throwOnEndOfStream: false);
            var isFinalBlock = dataLength < _utf8Bom.Length;
            if (buffer.AsSpan(0, dataLength).StartsWith(_utf8Bom))
            {
                buffer.AsSpan(_utf8Bom.Length, dataLength - _utf8Bom.Length).CopyTo(buffer);
                dataLength -= _utf8Bom.Length;
            }

            var isSchemaValue = false;
            string? schemaUrl = null;
            bool? isRootObject = null;
            while (true)
            {
                if (!isFinalBlock && dataLength < buffer.Length)
                {
                    var read = utf8Json.Read(buffer, dataLength, buffer.Length - dataLength);
                    isFinalBlock = read == 0;
                    dataLength += read;
                }

                var reader = new Utf8JsonReader(buffer.AsSpan(0, dataLength), isFinalBlock, state);
                while (reader.Read())
                {
                    if (isSchemaValue)
                    {
                        isSchemaValue = false;
                        schemaUrl = reader.TokenType switch
                        {
                            JsonTokenType.String => reader.GetString(),
                            JsonTokenType.Null => null,
                            _ => throw new InvalidOperationException("The $schema property must be a string")
                        };
                        if (!readToEnd)
                        {
                            return schemaUrl;
                        }
                        continue;
                    }

                    // keep reading a root that isn't an object, so that invalid JSON is reported
                    isRootObject ??= reader.TokenType == JsonTokenType.StartObject;
                    if (isRootObject == true &&
                        reader.CurrentDepth == 1 &&
                        reader.TokenType == JsonTokenType.PropertyName &&
                        reader.ValueTextEquals("$schema"u8))
                    {
                        isSchemaValue = true;
                    }
                }

                if (isFinalBlock)
                {
                    return schemaUrl;
                }

                state = reader.CurrentState;
                var consumed = (int)reader.BytesConsumed;
                buffer.AsSpan(consumed, dataLength - consumed).CopyTo(buffer);
                dataLength -= consumed;

                // a single token doesn't fit in the buffer
                if (dataLength == buffer.Length)
                {
                    var largerBuffer = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, dataLength).CopyTo(largerBuffer);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = largerBuffer;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static string ReplaceVariables(string s, Dictionary<string, string> variables, Func<string, string>? formatVariableRef = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(variables);

        formatVariableRef ??= v => $"@{v}";

        var s1 = s;

        foreach (var variable in variables)
        {
            s1 = s1.Replace(formatVariableRef(variable.Key), variable.Value, StringComparison.OrdinalIgnoreCase);
        }

        return s1;
    }

    /// <summary>
    /// Resolves a <c>$schema</c> value that's a relative path, like
    /// <c>schemas/devproxyrc.schema.json</c>, against the folder of the file
    /// that contains it, and returns it as a <c>file:</c> URL. Absolute URLs,
    /// including <c>file:</c> URLs, are returned unchanged.
    /// </summary>
#pragma warning disable CA1055 // schema URLs are passed around as strings, like in $schema
    public static string ResolveSchemaUrl(string schemaUrl, string? containingFile)
#pragma warning restore CA1055
    {
        ArgumentNullException.ThrowIfNull(schemaUrl);
        if (string.IsNullOrEmpty(containingFile) || string.IsNullOrWhiteSpace(schemaUrl) ||
            Uri.TryCreate(schemaUrl, UriKind.Absolute, out _))
        {
            return schemaUrl;
        }

        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(containingFile)) ?? string.Empty;
            return new Uri(Path.GetFullPath(Path.Combine(folder, schemaUrl.Replace('\\', Path.DirectorySeparatorChar)))).AbsoluteUri;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
        {
            // validation reports the schema as unavailable
            return schemaUrl;
        }
    }

    public static void ValidateSchemaVersion(string schemaUrl, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(schemaUrl))
        {
            logger.LogDebug("Schema is empty, skipping schema version validation.");
            return;
        }

        if (Uri.TryCreate(schemaUrl, UriKind.Absolute, out _) && !IsVersionedSchemaUrl(schemaUrl))
        {
            logger.LogInformation(UnversionedSchemaMessage, SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
            return;
        }

        var warning = GetSchemaVersionMismatchWarning(schemaUrl);
        if (warning is not null)
        {
            logger.LogWarning("{Warning}", warning);
        }
    }

    /// <summary>
    /// The message logged for a schema URL without a version, such as an
    /// extended schema that adds custom plugins, with the URL as its argument.
    /// </summary>
    public const string UnversionedSchemaMessage = "Schema {SchemaUrl} has no version in its URL, skipping schema version validation.";

    /// <summary>
    /// Returns whether the schema URL contains a version folder, like
    /// Dev Proxy's schemas (.../v1.2.3/rc.schema.json), which is compared with
    /// the installed version. Other schemas, like extended schemas that add
    /// custom plugins, aren't checked.
    /// </summary>
    public static bool IsVersionedSchemaUrl(string schemaUrl) =>
        TryGetSchemaVersion(schemaUrl, out _);

    private static bool TryGetSchemaVersion(string schemaUrl, out string version)
    {
        version = string.Empty;
        if (!Uri.TryCreate(schemaUrl, UriKind.Absolute, out var uri) || uri.Segments.Length <= 2)
        {
            return false;
        }

        var segment = uri.Segments[^2].TrimEnd('/');
        if (segment.Length < 2 || segment[0] is not ('v' or 'V') || !char.IsAsciiDigit(segment[1]))
        {
            return false;
        }

        version = segment[1..];
        return true;
    }

    /// <summary>
    /// Checks whether the installed version is compatible with the schema version.
    /// Returns a warning if the major or minor versions differ or the installed
    /// version is older, or null if they are compatible or the URL cannot be parsed.
    /// </summary>
    public static string? GetSchemaVersionMismatchWarning(string schemaUrl)
        => GetSchemaVersionMismatchWarning(schemaUrl, ProductVersion);

    internal static string? GetSchemaVersionMismatchWarning(string schemaUrl, string installedVersion)
    {
        if (string.IsNullOrWhiteSpace(schemaUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(schemaUrl, UriKind.Absolute, out _))
        {
            return $"The $schema value '{schemaUrl}' is not a valid URL. Schema version could not be validated.";
        }

        // extended schemas, like the ones that add custom plugins, have no version
        if (!TryGetSchemaVersion(schemaUrl, out var schemaVersion))
        {
            return null;
        }

        var schemaCoreVersion = NormalizeVersion(schemaVersion).Split('+')[0];
        var installedCoreVersion = NormalizeVersion(installedVersion).Split('+')[0];
        var isCompatible =
            Version.TryParse(schemaCoreVersion, out var parsedSchemaVersion) &&
            Version.TryParse(installedCoreVersion, out var parsedInstalledVersion) &&
            parsedSchemaVersion!.Major == parsedInstalledVersion!.Major &&
            parsedSchemaVersion.Minor == parsedInstalledVersion.Minor &&
            parsedInstalledVersion.CompareTo(parsedSchemaVersion) >= 0;
        return isCompatible
            ? null
            : $"This configuration targets Dev Proxy {schemaVersion}, but version {installedVersion} is installed. Some settings might not work. Use a matching Dev Proxy version.";
    }

    /// <summary>
    /// Returns the ordered list of config file paths to search.
    /// The first existing file in the list should be used.
    /// </summary>
    public static IEnumerable<string?> GetConfigFileCandidates(string? userConfigFile)
    {
        return [
            // config file specified by the user takes precedence
            // null if not specified
            userConfigFile,
            // current directory - JSON/JSONC files
            "devproxyrc.jsonc",
            "devproxyrc.json",
            // current directory - YAML files
            "devproxyrc.yaml",
            "devproxyrc.yml",
            // .devproxy subdirectory - JSON/JSONC files
            Path.Combine(".devproxy", "devproxyrc.jsonc"),
            Path.Combine(".devproxy", "devproxyrc.json"),
            // .devproxy subdirectory - YAML files
            Path.Combine(".devproxy", "devproxyrc.yaml"),
            Path.Combine(".devproxy", "devproxyrc.yml"),
            // app folder - JSON/JSONC files
            Path.Combine(AppFolder ?? "", "devproxyrc.jsonc"),
            Path.Combine(AppFolder ?? "", "devproxyrc.json"),
            // app folder - YAML files
            Path.Combine(AppFolder ?? "", "devproxyrc.yaml"),
            Path.Combine(AppFolder ?? "", "devproxyrc.yml")
        ];
    }

    /// <summary>
    /// Compares two semantic versions strings.
    /// </summary>
    /// <param name="a">ver1</param>
    /// <param name="b">ver2</param>
    /// <returns>
    /// Returns 0 if the versions are equal, -1 if a is less than b, and 1 if a is greater than b.
    /// An invalid argument is "rounded" to a minimal version.
    /// </returns>
    public static int CompareSemVer(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b))
        {
            return 0;
        }
        else if (string.IsNullOrWhiteSpace(a))
        {
            return -1;
        }
        else if (string.IsNullOrWhiteSpace(b))
        {
            return 1;
        }

        a = a.TrimStart('v');
        b = b.TrimStart('v');

        var aParts = a.Split('-');
        var bParts = b.Split('-');

        var aParsed = Version.TryParse(aParts[0], out var aVersion);
        var bParsed = Version.TryParse(bParts[0], out var bVersion);
        if (!aParsed && !bParsed)
        {
            return 0;
        }
        else if (!aParsed)
        {
            return -1;
        }
        else if (!bParsed)
        {
            return 1;
        }

        var compare = aVersion!.CompareTo(bVersion);
        if (compare != 0)
        {
            // if the versions are different, return the comparison result
            return compare;
        }

        // if the versions are the same, compare the prerelease tags
        if (aParts.Length == 1 && bParts.Length == 1)
        {
            // if both versions are stable, they are equal
            return 0;
        }
        else if (aParts.Length == 1)
        {
            // if a is stable and b is not, a is greater
            return 1;
        }
        else if (bParts.Length == 1)
        {
            // if b is stable and a is not, b is greater
            return -1;
        }
        else if (aParts[1] == bParts[1])
        {
            // if both versions are prerelease and the tags are the same, they are equal
            return 0;
        }
        else
        {
            // if both versions are prerelease, b is greater
            return -1;
        }
    }

    /// <summary>
    /// Produces major.minor.patch version dropping a pre-release suffix.
    /// </summary>
    /// <param name="version">A version looks like "0.28.1", "0.28.1-alpha", "0.28.10-beta.1", "0.28.10-rc.1", or "0.28.0-preview-1", etc.</param>
    public static string NormalizeVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return version;
        }

        return version.Split('-', StringSplitOptions.None)[0];
    }

    public static string GetGraphVersion(string url)
    {
        var uri = new Uri(url);
        return uri.Segments[1].Replace("/", "", StringComparison.OrdinalIgnoreCase);
    }

    public static void MergeHeaders(IList<MockResponseHeader> allHeaders, IList<MockResponseHeader> headersToAdd)
    {
        ArgumentNullException.ThrowIfNull(allHeaders);
        ArgumentNullException.ThrowIfNull(headersToAdd);

        foreach (var header in headersToAdd)
        {
            if (header.Name.Equals("Vary", StringComparison.OrdinalIgnoreCase))
            {
                var varyValues = allHeaders
                    .Where(h => h.Name.Equals("Vary", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(h => h.Value.Split(','))
                    .Concat(header.Value.Split(','))
                    .Select(value => value.Trim())
                    .Where(value => value.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (varyValues.Contains("*"))
                {
                    varyValues = ["*"];
                }

                foreach (var varyHeader in allHeaders.Where(h => h.Name.Equals("Vary", StringComparison.OrdinalIgnoreCase)).ToArray())
                {
                    _ = allHeaders.Remove(varyHeader);
                }
                allHeaders.Add(new(header.Name, string.Join(", ", varyValues)));
                continue;
            }

            var existingHeader = allHeaders.FirstOrDefault(h => h.Name.Equals(header.Name, StringComparison.OrdinalIgnoreCase));
            if (existingHeader is not null)
            {
                if (header.Name.Equals("Access-Control-Expose-Headers", StringComparison.OrdinalIgnoreCase) ||
                    header.Name.Equals("Access-Control-Allow-Headers", StringComparison.OrdinalIgnoreCase))
                {
                    var existingValues = existingHeader.Value.Split(',').Select(v => v.Trim());
                    var newValues = header.Value.Split(',').Select(v => v.Trim());
                    var allValues = existingValues.Union(newValues).Distinct();
                    _ = allHeaders.Remove(existingHeader);
                    allHeaders.Add(new(header.Name, string.Join(", ", allValues)));
                    continue;
                }

                // don't remove headers that we've just added
                if (!headersToAdd.Contains(existingHeader))
                {
                    _ = allHeaders.Remove(existingHeader);
                }
            }

            allHeaders.Add(header);
        }
    }

    public static bool MatchesUrlToWatch(ISet<UrlToWatch> watchedUrls, string url, bool evaluateWildcards = false)
    {
        ArgumentNullException.ThrowIfNull(watchedUrls);
        ArgumentNullException.ThrowIfNull(url);

        if (evaluateWildcards && url.Contains('*', StringComparison.OrdinalIgnoreCase))
        {
            // url contains a wildcard, so convert it to regex and compare
            var match = watchedUrls.FirstOrDefault(r =>
            {
                var pattern = RegexToPattern(r.Url);
                var result = UrlRegexComparer.CompareRegexPatterns(pattern, url);
                return result != UrlRegexComparisonResult.PatternsMutuallyExclusive;
            });
            return match is not null && !match.Exclude;
        }
        else
        {
            var match = watchedUrls.FirstOrDefault(r => r.Url.IsMatch(url));
            return match is not null && !match.Exclude;
        }
    }

    public static string PatternToRegex(string pattern)
    {
        return $"^{Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.OrdinalIgnoreCase)}$";
    }

    /// <summary>
    /// Normalizes a WebSocket URL scheme to its HTTP equivalent (<c>wss://</c> →
    /// <c>https://</c>, <c>ws://</c> → <c>http://</c>), leaving any other scheme untouched.
    ///
    /// <para>
    /// The proxy engine reports an intercepted WebSocket upgrade with an <c>http(s)</c>
    /// scheme (a <c>ws(s)</c> connection is an HTTP <c>Upgrade</c> on the wire). Authors,
    /// however, naturally write <c>wss://host/*</c> in <c>urlsToWatch</c> and mock URLs.
    /// Normalizing both sides to <c>http(s)</c> before matching lets either form work.
    /// </para>
    /// </summary>
    public static string NormalizeWebSocketScheme(string url)
    {
        ArgumentNullException.ThrowIfNull(url);

        if (url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat("https://", url.AsSpan("wss://".Length));
        }
        if (url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat("http://", url.AsSpan("ws://".Length));
        }
        return url;
    }

    public static string RegexToPattern(Regex regex)
    {
        ArgumentNullException.ThrowIfNull(regex);

        // strip only the anchors, so escaped literal ^ and $ survive unescaping
        var source = regex.ToString();
        if (source.Length > 0 && source[0] == '^')
        {
            source = source[1..];
        }
        if (source.Length > 0 && source[^1] == '$' && (source.Length - 1 - source[..^1].TrimEnd('\\').Length) % 2 == 0)
        {
            source = source[..^1];
        }

        return Regex.Unescape(source)
            .Replace(".*", "*", StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<string> GetWildcardPatterns(ReadOnlyCollection<string> urls)
    {
        return [.. urls
            .GroupBy(url =>
            {
                if (url.Contains('*', StringComparison.OrdinalIgnoreCase))
                {
                    return url;
                }

                var uri = new Uri(url);
                return $"{uri.Scheme}://{uri.Host}";
            })
            .Select(group =>
            {
                if (group.Count() == 1)
                {
                    var url = group.First();
                    if (url.Contains('*', StringComparison.OrdinalIgnoreCase))
                    {
                        return url;
                    }

                    // For single URLs, use the URL up to the last segment
                    var uri = new Uri(url);
                    var path = uri.AbsolutePath;
                    var lastSlashIndex = path.AsSpan().LastIndexOf('/');
                    return $"{group.Key}{path[..lastSlashIndex]}/*";
                }

                // For multiple URLs, find the common prefix
                var paths = group.Select(url =>
                {
                    return url.Contains('*', StringComparison.OrdinalIgnoreCase) ? url : new Uri(url).AbsolutePath;
                }).ToList();
                var commonPrefix = GetCommonPrefix(paths);
                return $"{group.Key}{commonPrefix}*";
            })
            .OrderBy(x => x)];
    }

#pragma warning disable CA1055
    public static string UrlWithParametersToRegex(string urlWithParameters)
#pragma warning restore CA1055
    {
        ArgumentNullException.ThrowIfNull(urlWithParameters);

        return $"^{Regex.Replace(Regex.Escape(urlWithParameters), "\\\\{[^}]+}", ".*")}";
    }

    internal static Assembly GetAssembly()
            => _assembly ??= (Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly());

    /**
    * Skipped segments:
    * - Entities, entity sets and navigation properties, expected to contain alphabetic letters only
    * - Deprecated entities in the form <entity>_v2
    * The remaining URL segments are assumed to be variables that need to be sanitized
    * @param segment
    */
    private static string SanitizePathSegment(string previousSegment, string segment)
    {
        var segmentsToIgnore = new[] { "$value", "$count", "$ref", "$batch" };

        if (IsAllAlpha(segment) ||
            IsDeprecation(segment) ||
            sanitizedItemPathRegex.IsMatch(segment) ||
            segmentsToIgnore.Contains(segment.ToLowerInvariant()) ||
            entityNameRegex.IsMatch(segment))
        {
            return segment;
        }

        // Check if segment is in this form: users('<some-id>|<UPN>') and transform to users(<value>)
        // or getOffice365ActiveUserDetail(period='D7') and transform to getOffice365ActiveUserDetail(period=<value>)
        if (IsFunctionCall(segment))
        {
            var openingBracketIndex = segment.IndexOf('(', StringComparison.Ordinal);
            var textWithinBrackets = segment[(openingBracketIndex + 1)..^1];
            var sanitizedText = string.IsNullOrWhiteSpace(textWithinBrackets)
                ? string.Empty
                : string.Join(',', SplitOutsideQuotes(textWithinBrackets, ',')
                    .Select(text =>
                    {
                        var keyValue = SplitOutsideQuotes(text, '=');
                        if (keyValue.Count > 1)
                        {
                            var key = keyValue[0].Trim();
                            key = !IsAllAlpha(key) ? "<key>" : key;
                            return $"{key}=<value>";
                        }
                        return "<value>";
                    }));

            return $"{segment[..openingBracketIndex]}({sanitizedText})";
        }

        if (IsPlaceHolderSegment(segment))
        {
            return segment;
        }

        if (!IsAllAlpha(previousSegment) && !IsDeprecation(previousSegment))
        {
            previousSegment = "unknown";
        }

        return $"{{{previousSegment}-id}}";
    }

    private static string SanitizeQueryParameters(string queryString)
    {
        // remove leading ? from query string and decode
        queryString = Uri.UnescapeDataString(
            new Regex(@"\+").Replace(queryString[1..], " ")
        );
        return string.Join('&', queryString.Split('&').Select(s => s));
    }

    private static bool IsAllAlpha(string value) => allAlphaRegex.IsMatch(value);

    private static bool IsDeprecation(string value) => deprecationRegex.IsMatch(value);

    private static bool IsFunctionCall(string value) => functionCallRegex.IsMatch(value);

    // Splits on the separator, ignoring separators inside OData single-quoted
    // string literals (where a quote is escaped by doubling it)
    private static List<string> SplitOutsideQuotes(string value, char separator)
    {
        var parts = new List<string>();
        var inQuotes = false;
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\'')
            {
                inQuotes = !inQuotes;
            }
            else if (value[i] == separator && !inQuotes)
            {
                parts.Add(value[start..i]);
                start = i + 1;
            }
        }
        parts.Add(value[start..]);
        return parts;
    }

    private static bool IsPlaceHolderSegment(string segment)
    {
        return segment is ['{', .., '}'];
    }

    private static ParsedSample ParseSampleUrl(string url, string? version = null)
    {
        var parsedSample = new ParsedSample();

        if (!string.IsNullOrEmpty(url))
        {
            try
            {
                url = RemoveExtraSlashesFromUrl(url);
                parsedSample.QueryVersion = version ?? GetGraphVersion(url);
                parsedSample.RequestUrl = GetRequestUrl(url, parsedSample.QueryVersion);
                parsedSample.Search = GenerateSearchParameters(url, "");
                parsedSample.SampleUrl = GenerateSampleUrl(url, parsedSample.QueryVersion, parsedSample.RequestUrl, parsedSample.Search);
            }
            catch (Exception) { }
        }

        return parsedSample;
    }

    private static string RemoveExtraSlashesFromUrl(string url)
    {
        return new Regex(@"([^:]\/)\/+").Replace(url, "$1");
    }

    private static string GetRequestUrl(string url, string version)
    {
        var uri = new Uri(url);
        var versionToReplace = uri.AbsolutePath.StartsWith($"/{version}", StringComparison.OrdinalIgnoreCase)
            ? version
            : GetGraphVersion(url);
        var requestContent = uri.AbsolutePath.Split(versionToReplace).LastOrDefault() ?? "";
        return Uri.UnescapeDataString(requestContent.TrimEnd('/')).TrimStart('/');
    }

    private static string GenerateSearchParameters(string url, string search)
    {
        var uri = new Uri(url);

        if (!string.IsNullOrEmpty(uri.Query))
        {
            try
            {
                search = Uri.UnescapeDataString(uri.Query);
            }
            catch (Exception)
            {
                search = uri.Query;
            }
        }

        return new Regex(@"\s").Replace(search, "+");
    }

    private static string GenerateSampleUrl(
        string url,
        string queryVersion,
        string requestUrl,
        string search
    )
    {
        var uri = new Uri(url);
        var origin = uri.GetLeftPart(UriPartial.Authority);
        return RemoveExtraSlashesFromUrl($"{origin}/{queryVersion}/{requestUrl + search}");
    }

    private static string GetCommonPrefix(List<string> paths)
    {
        if (paths.Count == 0)
        {
            return string.Empty;
        }

        var firstPath = paths[0];
        var commonPrefixLength = firstPath.Length;

        for (var i = 1; i < paths.Count; i++)
        {
            commonPrefixLength = Math.Min(commonPrefixLength, paths[i].Length);
            for (var j = 0; j < commonPrefixLength; j++)
            {
                if (firstPath[j] != paths[i][j])
                {
                    commonPrefixLength = j;
                    break;
                }
            }
        }

        // Find the last complete path segment
        var prefix = firstPath[..commonPrefixLength];
        var lastSlashIndex = prefix.AsSpan().LastIndexOf('/');
        return lastSlashIndex >= 0 ? prefix[..(lastSlashIndex + 1)] : prefix;
    }
}
