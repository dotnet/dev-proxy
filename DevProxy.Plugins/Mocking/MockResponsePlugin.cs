// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using DevProxy.Plugins.Behavior;
using DevProxy.Plugins.Models;
using DevProxy.Plugins.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevProxy.Plugins.Mocking;

public sealed class MockResponseConfiguration
{
    [JsonIgnore]
    public bool BlockUnmockedRequests { get; set; }
    public IEnumerable<MockResponse> Mocks { get; set; } = [];
    [JsonIgnore]
    public string MocksFile { get; set; } = "mocks.json";
    [JsonIgnore]
    public bool NoMocks { get; set; }
    [JsonPropertyName("$schema")]
    public string Schema { get; set; } = "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/mockresponseplugin.mocksfile.schema.json";
}

public class MockResponsePlugin(
    HttpClient httpClient,
    ILogger<MockResponsePlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection pluginConfigurationSection) :
    BasePlugin<MockResponseConfiguration>(
        httpClient,
        logger,
        urlsToWatch,
        proxyConfiguration,
        pluginConfigurationSection)
{
    private const string _noMocksOptionName = "--no-mocks";
    private const string _mocksFileOptionName = "--mocks-file";

    private readonly IProxyConfiguration _proxyConfiguration = proxyConfiguration;
    // tracks the number of intercepted requests matching each effective matcher
    // used in combination with mocks that have an Nth property
    private readonly ConcurrentDictionary<MockRequestKey, int> _requestCounts = [];

    private readonly record struct MockRequestKey(string Method, string Url, string? BodyFragment);

    // Serialized form (text + UTF-8) of each loaded mock body, computed once and
    // reused for every request the mock serves. Keyed weakly on the body object, so
    // entries go away with the mocks when they're reloaded.
    private static readonly ConditionalWeakTable<object, SerializedMockBody> s_serializedBodies = [];

    private sealed class SerializedMockBody(string text)
    {
        public string Text { get; } = text;
        public byte[] Utf8 { get; } = Encoding.UTF8.GetBytes(text);
    }

    private bool? _overridesBodyHooks;

    private MockResponsesLoader? _loader;
    private Argument<IEnumerable<string>>? _httpResponseFilesArgument;
    private Option<string>? _httpResponseMocksFileNameOption;

    public override string Name => nameof(MockResponsePlugin);

    public override async Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);

        await base.InitializeAsync(e, cancellationToken);

        _loader = ActivatorUtilities.CreateInstance<MockResponsesLoader>(e.ServiceProvider, Configuration);
    }

    public override Option[] GetOptions()
    {
        var _noMocks = new Option<bool?>(_noMocksOptionName, "-n")
        {
            Description = "Disable loading mock requests",
            HelpName = "no-mocks"
        };

        var _mocksFile = new Option<string?>(_mocksFileOptionName)
        {
            Description = "Provide a file populated with mock responses",
            HelpName = "mocks-file"
        };

        return [_noMocks, _mocksFile];
    }

    public override Command[] GetCommands()
    {
        var mocksCommand = new Command("mocks", "Manage mock responses");
        var mocksFromHttpResponseCommand = new Command("from-http-responses", "Create a mock response from HTTP responses");
        _httpResponseFilesArgument = new Argument<IEnumerable<string>>("http-response-files")
        {
            Arity = ArgumentArity.OneOrMore,
            Description = "Glob pattern to the file(s) containing HTTP responses to create mock responses from",
        };
        mocksFromHttpResponseCommand.Add(_httpResponseFilesArgument);
        _httpResponseMocksFileNameOption = new Option<string>("--mocks-file")
        {
            HelpName = "mocks file",
            Arity = ArgumentArity.ExactlyOne,
            Description = "File to save the generated mock responses to",
            Required = true
        };
        mocksFromHttpResponseCommand.Add(_httpResponseMocksFileNameOption);
        mocksFromHttpResponseCommand.SetAction(GenerateMocksFromHttpResponsesAsync);

        mocksCommand.AddCommands(new[]
        {
            mocksFromHttpResponseCommand
        }.OrderByName());
        return [mocksCommand];
    }

    public override void OptionsLoaded(OptionsLoadedArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        base.OptionsLoaded(e);

        var parseResult = e.ParseResult;

        // allow disabling of mocks as a command line option
        var noMocks = parseResult.GetValueOrDefault<bool?>(_noMocksOptionName);
        if (noMocks.HasValue)
        {
            Configuration.NoMocks = noMocks.Value;
        }
        if (Configuration.NoMocks)
        {
            // mocks have been disabled. No need to continue
            return;
        }

        // update the name of the mocks file to load from if supplied
        var mocksFile = parseResult.GetValueOrDefault<string?>(_mocksFileOptionName);
        if (mocksFile is not null)
        {
            Configuration.MocksFile = mocksFile;
        }

        Configuration.MocksFile = ProxyUtils.GetFullPath(Configuration.MocksFile, _proxyConfiguration.ConfigFile);

        // load the responses from the configured mocks file
        _loader!.InitFileWatcherAsync(CancellationToken.None).GetAwaiter().GetResult();

        ValidateMocks();
    }

    public override Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(BeforeRequestAsync));

        ArgumentNullException.ThrowIfNull(e);

        var request = e.ProxySession.Request;
        var state = e.ResponseState;
        if (Configuration.NoMocks)
        {
            Logger.LogRequest("Mocks disabled", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }
        if (!e.ShouldExecute(UrlsToWatch))
        {
            Logger.LogRequest("URL not matched", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }

        var matchingResponse = GetMatchingMockResponse(request);
        if (matchingResponse is not null)
        {
            // we need to clone the response so that we're not modifying
            // the original that might be used in other requests
            var clonedResponse = CloneForRequest(matchingResponse);
            ProcessMockResponseInternal(e, clonedResponse);
            state.HasBeenSet = true;
            return Task.CompletedTask;
        }
        else if (Configuration.BlockUnmockedRequests)
        {
            ProcessMockResponseInternal(e, new()
            {
                Request = new()
                {
                    Url = request.Url,
                    Method = request.Method ?? ""
                },
                Response = new()
                {
                    StatusCode = 502,
                    Body = new GraphErrorResponseBody(new()
                    {
                        Code = "Bad Gateway",
                        Message = $"No mock response found for {request.Method} {request.Url}"
                    })
                }
            });
            state.HasBeenSet = true;
            return Task.CompletedTask;
        }

        Logger.LogRequest("No matching mock response found", MessageType.Skipped, new LoggingContext(e.ProxySession));

        Logger.LogTrace("Left {Name}", nameof(BeforeRequestAsync));
        return Task.CompletedTask;
    }

    protected virtual void ProcessMockResponse(ref byte[] body, IList<MockResponseHeader> headers, ProxyRequestArgs e, MockResponse? matchingResponse)
    {
    }

    protected virtual void ProcessMockResponse(ref string? body, IList<MockResponseHeader> headers, ProxyRequestArgs e, MockResponse? matchingResponse)
    {
        if (string.IsNullOrEmpty(body))
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(body);
        ProcessMockResponse(ref bytes, headers, e, matchingResponse);
        body = Encoding.UTF8.GetString(bytes);
    }

    private void ValidateMocks()
    {
        Logger.LogDebug("Validating mock responses");

        if (Configuration.NoMocks)
        {
            Logger.LogDebug("Mocks are disabled");
            return;
        }

        if (Configuration.Mocks is null ||
            !Configuration.Mocks.Any())
        {
            Logger.LogDebug("No mock responses defined");
            return;
        }

        var unmatchedMockUrls = new List<string>();

        foreach (var mock in Configuration.Mocks)
        {
            if (mock.Request is null)
            {
                Logger.LogDebug("Mock response is missing a request");
                continue;
            }

            if (string.IsNullOrEmpty(mock.Request.Url))
            {
                Logger.LogDebug("Mock response is missing a URL");
                continue;
            }

            if (!ProxyUtils.MatchesUrlToWatch(UrlsToWatch, mock.Request.Url, true))
            {
                unmatchedMockUrls.Add(mock.Request.Url);
            }
        }

        if (unmatchedMockUrls.Count == 0)
        {
            return;
        }

        var suggestedWildcards = ProxyUtils.GetWildcardPatterns(unmatchedMockUrls.AsReadOnly());
        if (Logger.IsEnabled(LogLevel.Warning))
        {
            Logger.LogWarning(
                "The following URLs in {MocksFile} don't match any URL to watch: {UnmatchedMocks}. Add the following URLs to URLs to watch: {UrlsToWatch}",
                Configuration.MocksFile,
                string.Join(", ", unmatchedMockUrls),
                string.Join(", ", suggestedWildcards)
            );
        }
    }

    private MockResponse? GetMatchingMockResponse(IHttpRequest request)
    {
        if (Configuration.NoMocks ||
            Configuration.Mocks is null ||
            !Configuration.Mocks.Any())
        {
            return null;
        }

        var matchingMocks = Configuration.Mocks
            .Where(mockResponse => MatchesRequest(mockResponse, request))
            .ToList();

        // count the intercepted request once for each effective matcher,
        // regardless of whether a mock is eventually applied, so that
        // mocks with an Nth property fire on the nth matching request
        var requestCounts = new Dictionary<MockRequestKey, int>();
        foreach (var key in matchingMocks.Select(GetMockKey).Distinct())
        {
            requestCounts[key] = _requestCounts.AddOrUpdate(key, 1, (_, value) => value + 1);
        }

        return matchingMocks.FirstOrDefault(mockResponse =>
            (mockResponse.Request!.Nth is null ||
            mockResponse.Request.Nth == requestCounts[GetMockKey(mockResponse)]) &&
            ShouldApplyMock(mockResponse));
    }

    internal static bool IsValidRate(int rate) => rate is >= 0 and <= 100;

    private bool ShouldApplyMock(MockResponse mockResponse)
    {
        if (mockResponse.Rate is not { } rate || !IsValidRate(rate))
        {
            return true;
        }

        var roll = Random.Shared.Next(1, 101);
        if (roll <= rate)
        {
            return true;
        }

        Logger.LogDebug(
            "Skipping mock for {Method} {Url} based on its rate of {Rate}%",
            mockResponse.Request!.Method,
            mockResponse.Request.Url,
            rate);
        return false;
    }

    private static MockRequestKey GetMockKey(MockResponse mockResponse)
    {
        var request = mockResponse.Request!;
        return new(request.Method, request.Url, request.Method == "GET" ? null : request.BodyFragment);
    }

    private static bool MatchesRequest(MockResponse mockResponse, IHttpRequest request)
    {
        if (mockResponse.Request is null)
        {
            return false;
        }

        if (mockResponse.Request.Method != request.Method)
        {
            return false;
        }

        if (string.Equals(mockResponse.Request.Url, request.Url, StringComparison.OrdinalIgnoreCase))
        {
            return HasMatchingBody(mockResponse, request);
        }

        // check if the URL contains a wildcard
        // if it doesn't, it's not a match for the current request for sure
        if (!mockResponse.Request.Url.Contains('*', StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // turn mock URL with wildcard into a regex and match against the request URL
        return WildcardUrlPattern.IsMatch(request.Url, mockResponse.Request.Url) &&
            HasMatchingBody(mockResponse, request);
    }

    /// <summary>
    /// Copies a mock so that per-request processing (placeholder replacement,
    /// subclass hooks) can't modify the loaded original. A body loaded from the mocks
    /// file is an immutable <see cref="JsonElement"/>, so it's shared instead of
    /// round-tripping the whole mock through JSON; any other body takes the full
    /// <see cref="MockResponse.Clone"/>.
    /// </summary>
    private static MockResponse CloneForRequest(MockResponse mock)
    {
        object? body = mock.Response?.Body;
        if (body is not (null or JsonElement))
        {
            return (MockResponse)mock.Clone();
        }

        return new()
        {
            Request = mock.Request is null ? null : new()
            {
                BodyFragment = mock.Request.BodyFragment,
                Method = mock.Request.Method,
                Nth = mock.Request.Nth,
                Url = mock.Request.Url
            },
            Response = mock.Response is null ? null : new()
            {
                Body = body,
                Headers = mock.Response.Headers?.Select(h => new MockResponseHeader(h.Name, h.Value)).ToList(),
                StatusCode = mock.Response.StatusCode
            },
            Rate = mock.Rate
        };
    }

    /// <summary>
    /// Whether a subclass overrides either <c>ProcessMockResponse</c> body hook. When
    /// neither is overridden the hooks are no-ops, so a cached mock body can be sent
    /// as-is without the string → bytes → string round trip they'd otherwise cost.
    /// </summary>
    private bool OverridesBodyHooks => _overridesBodyHooks ??=
        IsOverridden(typeof(string).MakeByRefType()) || IsOverridden(typeof(byte[]).MakeByRefType());

    private bool IsOverridden(Type bodyType) =>
        GetType().GetMethod(
            nameof(ProcessMockResponse),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            [bodyType, typeof(IList<MockResponseHeader>), typeof(ProxyRequestArgs), typeof(MockResponse)])?
            .DeclaringType != typeof(MockResponsePlugin);

    private void ProcessMockResponseInternal(ProxyRequestArgs e, MockResponse matchingResponse)
    {
        string? body = null;
        var requestId = Guid.NewGuid().ToString();
        var requestDate = DateTime.Now.ToString("r", CultureInfo.InvariantCulture);
        var headers = ProxyUtils.BuildGraphResponseHeaders(e.ProxySession.Request, requestId, requestDate);
        var statusCode = HttpStatusCode.OK;
        if (matchingResponse.Response?.StatusCode is not null)
        {
            statusCode = (HttpStatusCode)matchingResponse.Response.StatusCode;
        }

        if (matchingResponse.Response?.Headers is not null)
        {
            ProxyUtils.MergeHeaders(headers, [.. matchingResponse.Response.Headers]);
        }

        ProxyUtils.AddCorsHeaders(e.ProxySession.Request.Headers, headers);

        // default the content type to application/json unless set in the mock response
        if (!headers.Any(h => h.Name.Equals("content-type", StringComparison.OrdinalIgnoreCase)) &&
            matchingResponse.Response?.Body is not null)
        {
            headers.Add(new("content-type", "application/json"));
        }

        if (e.SessionData.TryGetValue(nameof(RateLimitingPlugin), out var pluginData) &&
            pluginData is List<MockResponseHeader> rateLimitingHeaders)
        {
            ProxyUtils.MergeHeaders(headers, rateLimitingHeaders);
        }

        object? loadedBody = matchingResponse.Response?.Body;
        ReplacePlaceholders(matchingResponse.Response, e.ProxySession.Request, Logger);

        if (matchingResponse.Response?.Body is not null)
        {
            // Unless placeholder replacement produced a new body, reuse the loaded
            // body's serialized form instead of serializing it on every request.
            object currentBody = matchingResponse.Response.Body;
            var serialized = currentBody is JsonElement && ReferenceEquals(currentBody, loadedBody)
                ? s_serializedBodies.GetValue(currentBody, static b => new(ProxyUtils.SerializeBody(b)))
                : null;
            string bodyString = serialized?.Text ?? ProxyUtils.SerializeBody(currentBody);
            if (bodyString.StartsWith('@', StringComparison.Ordinal))
            {
                // we've got a mock body starting with @-token which means we're sending
                // a response from a file on disk
                // if we can read the file, we can immediately send the response and
                // skip the rest of the logic in this method
                var filePath = Path.Combine(Path.GetDirectoryName(Configuration.MocksFile) ?? "", ProxyUtils.ReplacePathTokens(bodyString[1..]));
                if (!File.Exists(filePath))
                {

                    Logger.LogError("File {FilePath} not found. Serving file path in the mock response", filePath);
                    body = bodyString;
                }
                else
                {
                    var bodyBytes = File.ReadAllBytes(filePath);
                    ProcessMockResponse(ref bodyBytes, headers, e, matchingResponse);
                    e.ProxySession.Respond(bodyBytes, statusCode, headers.Select(h => new HttpHeader(h.Name, h.Value)));
                    Logger.LogRequest($"{matchingResponse.Response.StatusCode ?? 200} {matchingResponse.Request?.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
                    return;
                }
            }
            else if (serialized is not null && !OverridesBodyHooks)
            {
                e.ProxySession.Respond(serialized.Utf8, statusCode, headers.Select(h => new HttpHeader(h.Name, h.Value)));
                Logger.LogRequest($"{matchingResponse.Response.StatusCode ?? 200} {matchingResponse.Request?.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
                return;
            }
            else
            {
                body = bodyString;
            }
        }
        else
        {
            // we need to remove the content-type header if the body is empty
            // some clients fail on empty body + content-type
            var contentTypeHeader = headers.FirstOrDefault(h => h.Name.Equals("content-type", StringComparison.OrdinalIgnoreCase));
            if (contentTypeHeader is not null)
            {
                _ = headers.Remove(contentTypeHeader);
            }
        }
        ProcessMockResponse(ref body, headers, e, matchingResponse);
        e.ProxySession.Respond(body ?? string.Empty, statusCode, headers.Select(h => new HttpHeader(h.Name, h.Value)));

        Logger.LogRequest($"{matchingResponse.Response?.StatusCode ?? 200} {matchingResponse.Request?.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
    }

    private async Task<int> GenerateMocksFromHttpResponsesAsync(ParseResult parseResult)
    {
        Logger.LogTrace("{Method} called", nameof(GenerateMocksFromHttpResponsesAsync));

        if (_httpResponseFilesArgument is null)
        {
            throw new InvalidOperationException("HTTP response files argument is not initialized.");
        }
        if (_httpResponseMocksFileNameOption is null)
        {
            throw new InvalidOperationException("HTTP response mocks file name option is not initialized.");
        }

        var outputFilePath = parseResult.GetValue(_httpResponseMocksFileNameOption);
        if (string.IsNullOrEmpty(outputFilePath))
        {
            Logger.LogError("No output file path provided for mock responses.");
            return 1;
        }

        var httpResponseFiles = parseResult.GetValue(_httpResponseFilesArgument);
        if (httpResponseFiles is null || !httpResponseFiles.Any())
        {
            Logger.LogError("No HTTP response files provided.");
            return 1;
        }

        var matcher = new Matcher();
        matcher.AddIncludePatterns(httpResponseFiles);

        var matchingFiles = matcher.GetResultsInFullPath(".");
        if (!matchingFiles.Any())
        {
            Logger.LogError("No matching HTTP response files found.");
            return 1;
        }

        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation("Found {FileCount} matching HTTP response files", matchingFiles.Count());
        }
        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("Matching files: {Files}", string.Join(", ", matchingFiles));
        }

        var mockResponses = new List<MockResponse>();
        var hasErrors = false;
        foreach (var file in matchingFiles)
        {
            Logger.LogInformation("Processing file: {File}", Path.GetRelativePath(".", file));
            try
            {
                mockResponses.Add(MockResponse.FromHttpResponse(await File.ReadAllTextAsync(file), Logger, out var hasParseErrors));
                hasErrors |= hasParseErrors;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error processing file {File}", file);
                hasErrors = true;
                continue;
            }
        }

        var mocksFile = new MockResponseConfiguration
        {
            Mocks = mockResponses
        };
        await File.WriteAllTextAsync(
            outputFilePath,
            JsonSerializer.Serialize(mocksFile, ProxyUtils.JsonSerializerOptions)
        );

        Logger.LogInformation("Generated mock responses saved to {OutputFile}", outputFilePath);

        Logger.LogTrace("Left {Method}", nameof(GenerateMocksFromHttpResponsesAsync));
        return hasErrors ? 1 : 0;
    }

    private static bool HasMatchingBody(MockResponse mockResponse, IHttpRequest request)
    {
        if (request.Method == "GET")
        {
            // GET requests don't have a body so we can't match on it
            return true;
        }

        if (mockResponse.Request?.BodyFragment is null)
        {
            // no body fragment to match on
            return true;
        }

        if (!request.HasBody || string.IsNullOrEmpty(request.BodyString))
        {
            // mock defines a body fragment but the request has no body
            // so it can't match
            return false;
        }

        return request.BodyString.Contains(mockResponse.Request.BodyFragment, StringComparison.OrdinalIgnoreCase);
    }

    private static void ReplacePlaceholders(MockResponseResponse? response, IHttpRequest request, ILogger logger)
    {
        logger.LogTrace("{Method} called", nameof(ReplacePlaceholders));

        if (response is null ||
            response.Body is null || !request.HasBody)
        {
            logger.LogTrace("Body is empty. Skipping replacing placeholders");
            return;
        }

        var contentType = request.ContentType;
        // Only attempt to parse JSON if content-type is:
        // - null or empty (for backward compatibility)
        // - a JSON type (application/json, application/vnd.api+json, etc.)
        var isJsonContent = string.IsNullOrEmpty(contentType) ||
            contentType.Contains("json", StringComparison.OrdinalIgnoreCase);

        if (!isJsonContent)
        {
            logger.LogDebug("Content-Type '{ContentType}' is not JSON. Skipping placeholder replacement", contentType);
            return;
        }

        try
        {
            var requestBody = JsonSerializer.Deserialize<JsonElement>(request.BodyString, ProxyUtils.JsonSerializerOptions);

            response.Body = ReplacePlaceholdersInObject(response.Body, requestBody, logger);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to parse request body as JSON");
            logger.LogWarning("Failed to parse request body as JSON. Placeholders in the mock response won't be replaced.");
        }

        logger.LogTrace("Left {Method}", nameof(ReplacePlaceholders));
    }

    private static object? ReplacePlaceholdersInObject(object? obj, JsonElement requestBody, ILogger logger)
    {
        logger.LogTrace("{Method} called", nameof(ReplacePlaceholdersInObject));

        if (obj is null)
        {
            return null;
        }

        // Handle JsonElement (which is what we get from System.Text.Json)
        if (obj is JsonElement element)
        {
            return ReplacePlaceholdersInJsonElement(element, requestBody, logger);
        }

        // Handle string values - check for placeholders
        if (obj is string strValue)
        {
            return ReplacePlaceholderInString(strValue, requestBody, logger);
        }

        // For other types, convert to JsonElement and process
        var json = JsonSerializer.Serialize(obj);
        var jsonElement = JsonSerializer.Deserialize<JsonElement>(json);
        return ReplacePlaceholdersInJsonElement(jsonElement, requestBody, logger);
    }

    private static object? ReplacePlaceholdersInJsonElement(JsonElement element, JsonElement requestBody, ILogger logger)
    {
        logger.LogTrace("{Method} called", nameof(ReplacePlaceholdersInJsonElement));

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var resultObj = new Dictionary<string, object?>();
                foreach (var property in element.EnumerateObject())
                {
                    resultObj[property.Name] = ReplacePlaceholdersInJsonElement(property.Value, requestBody, logger);
                }
                return resultObj;

            case JsonValueKind.Array:
                var resultArray = new List<object?>();
                foreach (var item in element.EnumerateArray())
                {
                    resultArray.Add(ReplacePlaceholdersInJsonElement(item, requestBody, logger));
                }
                return resultArray;
            case JsonValueKind.String:
                return ReplacePlaceholderInString(element.GetString() ?? "", requestBody, logger);
            case JsonValueKind.Number:
                return GetSafeNumber(element, logger);
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            default:
                return element.ToString();
        }
    }

#pragma warning disable CA1859
    // CA1859: This method must return object? because it may return different concrete types (string, int, bool, etc.) based on the JSON content.
    private static object? ReplacePlaceholderInString(string value, JsonElement requestBody, ILogger logger)
#pragma warning restore CA1859
    {
        logger.LogTrace("{Method} called", nameof(ReplacePlaceholderInString));

        logger.LogDebug("Processing value: {Value}", value);

        // Check if the value starts with @request.body.
        if (!value.StartsWith("@request.body.", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogDebug("Value {Value} does not start with @request.body. Skipping", value);
            return value;
        }

        // Extract the property path after @request.body.
        var propertyPath = value["@request.body.".Length..];

        logger.LogDebug("Extracted property path: {PropertyPath}", propertyPath);

        return GetValueFromRequestBody(requestBody, propertyPath, logger);
    }

    private static object? GetValueFromRequestBody(JsonElement requestBody, string propertyPath, ILogger logger)
    {
        logger.LogTrace("{Method} called", nameof(GetValueFromRequestBody));

        logger.LogDebug("Getting value for {PropertyPath}", propertyPath);

        try
        {
            // Split the property path by dots to handle nested properties
            var propertyNames = propertyPath.Split('.');
            return GetNestedValueFromJsonElement(requestBody, propertyNames, logger);
        }
        catch (Exception ex)
        {
            // If we can't get the property, return null
            logger.LogDebug(ex, "Failed to get value for {PropertyPath}. Returning null", propertyPath);
        }

        return null;
    }

    private static object? GetNestedValueFromJsonElement(JsonElement element, string[] propertyNames, ILogger logger)
    {
        logger.LogTrace("{Method} called", nameof(GetNestedValueFromJsonElement));

        var current = element;

        // Navigate through the nested properties
        foreach (var propertyName in propertyNames)
        {
            if (current.ValueKind != JsonValueKind.Object)
            {
                logger.LogDebug("Current JSON element is not an object. Cannot navigate to property {PropertyName}", propertyName);
                return null; // Can't navigate further if current element is not an object
            }

            if (!current.TryGetProperty(propertyName, out current))
            {
                logger.LogDebug("Property {PropertyName} not found in JSON. Returning null", propertyName);
                return null; // Property not found
            }
        }

        return ConvertJsonElementToObject(current, logger);
    }

    private static object? ConvertJsonElementToObject(JsonElement element, ILogger logger)
    {
        logger.LogTrace("{Method} called", nameof(ConvertJsonElementToObject));

        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => GetSafeNumber(element, logger),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            // For complex objects/arrays, return the JsonElement itself
            // which can be serialized later
            JsonValueKind.Object or JsonValueKind.Array => element,
            _ => element.ToString(),
        };
    }

    // Attempts to safely extract a number from a JsonElement, falling back to double or string if necessary
    private static object? GetSafeNumber(JsonElement element, ILogger logger)
    {
        logger.LogTrace("{Method} called", nameof(GetSafeNumber));

        // Try to get as int
        if (element.TryGetInt32(out var intValue))
        {
            return intValue;
        }
        if (element.TryGetInt64(out var longValue))
        {
            return longValue;
        }
        if (element.TryGetDecimal(out var decimalValue))
        {
            return decimalValue;
        }
        if (element.TryGetDouble(out var doubleValue))
        {
            return doubleValue;
        }

        // Fallback: return as string to avoid exceptions
        return element.GetRawText();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _loader?.Dispose();
        }
        base.Dispose(disposing);
    }
}
