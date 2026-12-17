// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using DevProxy.Plugins.Mocking;
using DevProxy.Plugins.Models;
using DevProxy.Plugins.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Web;

namespace DevProxy.Plugins.Generation;

public sealed class MockGeneratorPluginConfiguration
{
    public bool IncludeSensitiveInformation { get; set; }
    public bool MatchRequestBody { get; set; }
    public IEnumerable<string> RedactJsonPaths { get; set; } = [];
}

public sealed class MockGeneratorPlugin(
    HttpClient httpClient,
    ILogger<MockGeneratorPlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection pluginConfigurationSection) :
    BaseReportingPlugin<MockGeneratorPluginConfiguration>(
        httpClient,
        logger,
        urlsToWatch,
        proxyConfiguration,
        pluginConfigurationSection)
{
    internal const string MocksFileName = "mocks.json";
    internal const string ConfigFileName = "devproxyrc.json";
    private const string Redacted = "REDACTED";

    private const string SchemaBaseUrl = "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/";

    // headers that differ between otherwise identical responses
    private static readonly HashSet<string> s_perResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Age", "Date", "Expires", "NEL", "Report-To", "Server-Timing"
    };

    // response headers whose value is a URL
    private static readonly HashSet<string> s_urlHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Location", "Location"
    };

    // URI references in a Link header, like <https://api.contoso.com/items?page=2>; rel="next"
    private static readonly Regex s_linkTargetRegex = new("<([^>]*)>", RegexOptions.Compiled);

    // JSON properties that commonly hold credentials in response bodies, for example
    // OAuth token responses. Generic names, like code or key, are left out because
    // they also appear in non-sensitive payloads, such as error responses.
    // Matched case-insensitively, so PascalCase variants are covered too.
    private static readonly HashSet<string> s_sensitiveJsonProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "access_token",
        "accessToken",
        "api_key",
        "apiKey",
        "client_secret",
        "clientSecret",
        "id_token",
        "idToken",
        "password",
        "refresh_token",
        "refreshToken",
        "secret",
        "token"
    };

    public override string Name => nameof(MockGeneratorPlugin);

    public override async Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(AfterRecordingStopAsync));

        ArgumentNullException.ThrowIfNull(e);

        if (!e.RequestLogs.Any())
        {
            Logger.LogDebug("No requests to process");
            return;
        }

        Logger.LogInformation("Creating mocks from recorded requests...");

        var recordedMocks = new List<RecordedMock>();

        foreach (var request in InRequestOrder(e.RequestLogs))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (request.MessageType != MessageType.InterceptedResponse ||
              request.Context is null ||
              request.Context.Session is null ||
              !ProxyUtils.MatchesUrlToWatch(UrlsToWatch, request.Context.Session.Request.OriginalUrl))
            {
                continue;
            }

            var recordedMock = CreateMock(request.Context.Session);
            recordedMocks.Add(recordedMock);
            Logger.LogDebug("Added mock for {Method} {Url}", recordedMock.Mock.Request!.Method, recordedMock.Mock.Request.Url);
        }

        if (Configuration.MatchRequestBody)
        {
            SetBodyFragments(recordedMocks);
        }

        SkipLoneEmptyResponses(recordedMocks);

        if (recordedMocks.Count == 0)
        {
            Logger.LogWarning("No completed requests to create mocks from");
            return;
        }

        var mocks = ReplayInRecordedOrder(recordedMocks);

        Logger.LogDebug("Sorting mocks...");
        // group mocks by URL (descending ordinal order) for readability. Generated
        // mocks use exact URLs, so this order doesn't affect matching. The sort is
        // stable so that repeated requests to the same URL keep their recorded order.
        mocks = [.. mocks.OrderByDescending(m => m.Mock.Request!.Url, StringComparer.Ordinal)];

        // write to a private folder first and then claim the final name with a
        // rename, which fails if the name is taken, so that concurrent exports
        // never share or overwrite each other's folder
        var tempFolder = Directory.CreateDirectory($".devproxy-mocks-{Guid.NewGuid():N}").Name;
        string folderName;
        try
        {
            Logger.LogDebug("Writing mocks to {FolderName}...", tempFolder);

            var binaryBodyCount = 0;
            foreach (var mock in mocks.Where(m => m.BinaryBody is not null))
            {
                var fileName = $"response-{++binaryBodyCount}.bin";
                Logger.LogDebug("Writing response body to {FileName}...", fileName);
                await File.WriteAllBytesAsync(Path.Combine(tempFolder, fileName), mock.BinaryBody!, cancellationToken);
                mock.Mock.Response!.Body = $"@{fileName}";
            }

            var mocksFile = new MockResponseConfiguration { Mocks = [.. mocks.Select(m => m.Mock)] };
            Logger.LogDebug("Serializing mocks...");
            await File.WriteAllTextAsync(Path.Combine(tempFolder, MocksFileName), JsonSerializer.Serialize(mocksFile, ProxyUtils.JsonSerializerOptions), cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(tempFolder, ConfigFileName), JsonSerializer.Serialize(CreateReplayConfig(mocks), ProxyUtils.JsonSerializerOptions), cancellationToken);

            folderName = MoveToOutputFolder(tempFolder, $"mocks-{DateTime.Now:yyyyMMddHHmmss}");
        }
        catch
        {
            if (Directory.Exists(tempFolder))
            {
                Directory.Delete(tempFolder, recursive: true);
            }
            throw;
        }

        var mocksFilePath = Path.Combine(folderName, MocksFileName);
        var configFilePath = Path.Combine(folderName, ConfigFileName);
        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation("Created mock file {FileName} with {MocksCount} mocks. To replay them, run Dev Proxy with --config-file {ConfigFile}", mocksFilePath, mocks.Count, configFilePath);
        }
        if (!Configuration.IncludeSensitiveInformation)
        {
            Logger.LogInformation("Sensitive headers, query parameters and JSON properties are redacted. Review the mocks, including non-JSON bodies, before you commit them");
        }

        StoreReport(mocksFilePath, e);

        Logger.LogTrace("Left {Name}", nameof(AfterRecordingStopAsync));
    }

    /// <summary>
    /// Renames the folder to the first free name based on <paramref name="baseName"/>,
    /// so that a recording exported in the same second as another one doesn't
    /// overwrite or mix with its files. The rename fails when the target exists,
    /// which makes claiming the name atomic, also across processes.
    /// </summary>
    private static string MoveToOutputFolder(string folder, string baseName)
    {
        for (var i = 1; ; i++)
        {
            var folderName = i == 1 ? baseName : $"{baseName}-{i}";
            if (Directory.Exists(folderName) || File.Exists(folderName))
            {
                continue;
            }
            try
            {
                Directory.Move(folder, folderName);
                return folderName;
            }
            catch (IOException) when (Directory.Exists(folderName) || File.Exists(folderName))
            {
                // another export claimed the name first
            }
        }
    }

    /// <summary>
    /// Returns the completed exchanges in the order in which their requests arrived,
    /// because that's the order in which MockResponsePlugin counts them for
    /// <c>nth</c>. Responses to concurrent requests can complete in a different
    /// order. Requests that started before the recording, and so have no
    /// intercepted request log, come first, in the order of their responses.
    /// </summary>
    private static IEnumerable<RequestLog> InRequestOrder(IEnumerable<RequestLog> requestLogs)
    {
        var logs = requestLogs.ToList();
        var requestPositions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < logs.Count; i++)
        {
            if (logs[i].MessageType == MessageType.InterceptedRequest && logs[i].Context?.Session is { } session)
            {
                _ = requestPositions.TryAdd(session.SessionId, i);
            }
        }

        return logs.OrderBy(log =>
            log.Context?.Session is { } session && requestPositions.TryGetValue(session.SessionId, out var position) ? position : -1);
    }

    private RecordedMock CreateMock(IProxySession session)
    {
        var request = session.Request;
        var response = session.Response!;
        Logger.LogDebug("Processing request {Method} {Url}...", request.Method, request.OriginalUrl);

        var (jsonBody, binaryBody) = GetResponseBody(response);
        var statusCode = (int)response.StatusCode;

        var mock = new MockResponse
        {
            Request = new()
            {
                Method = request.Method,
                Url = GetUrl(request.OriginalUrl),
            },
            Response = new()
            {
                StatusCode = statusCode,
                Headers = [.. response.Headers.Select(h => new MockResponseHeader(h.Name, GetHeaderValue(h.Name, h.Value)))],
                Body = jsonBody
            }
        };

        // sort by name only, so that the order of repeated headers stays significant
        var responseKey = string.Join('\n', mock.Response.Headers
            .Where(h => !s_perResponseHeaders.Contains(h.Name))
            .Select(h => (Name: h.Name.ToLowerInvariant(), h.Value))
            .OrderBy(h => h.Name, StringComparer.Ordinal)
            .Select(h => $"{h.Name}: {h.Value}")
            .Prepend(statusCode.ToString(CultureInfo.InvariantCulture))
            .Append(binaryBody is not null ? Convert.ToBase64String(SHA256.HashData(binaryBody)) : JsonSerializer.Serialize(jsonBody)));
        var requestBody = Configuration.MatchRequestBody && request.Method != "GET" && request.HasBody ? request.BodyString : null;
        var isEmptyOk = statusCode == 200 && jsonBody is null && binaryBody is null;
        return new(mock, binaryBody, responseKey, request.OriginalUrl, requestBody, request.ContentType, isEmptyOk);
    }

    private string GetHeaderValue(string name, string value)
    {
        if (Configuration.IncludeSensitiveInformation)
        {
            return value;
        }

        // redirects, for example OAuth callbacks, can carry codes and tokens
        if (s_urlHeaders.Contains(name))
        {
            return RedactUrlParameters(value, Redacted);
        }

        // pagination links, keeping their attributes
        if (string.Equals(name, "Link", StringComparison.OrdinalIgnoreCase))
        {
            return s_linkTargetRegex.Replace(value, m => $"<{RedactUrlParameters(m.Groups[1].Value, Redacted)}>");
        }

        if (!Http.SensitiveHeaders.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return value;
        }

        if (!string.Equals(name, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
        {
            return Redacted;
        }

        // keep the cookie name and attributes so the header keeps its shape
        var parts = value.Split(';', 2);
        var cookieName = parts[0].Split('=', 2)[0].Trim();
        return parts.Length > 1 ? $"{cookieName}={Redacted};{parts[1]}" : $"{cookieName}={Redacted}";
    }

    /// <summary>
    /// Returns the URL to match. Sensitive query parameter values are replaced with
    /// a wildcard, so the recorded secret isn't stored and the mock still matches
    /// when the replayed request uses a different value.
    /// </summary>
    private string GetUrl(string url) =>
        Configuration.IncludeSensitiveInformation ? url : RedactUrlParameters(url, "*");

    /// <summary>
    /// Replaces the values of sensitive parameters in the query and the fragment
    /// of the URL.
    /// </summary>
    private static string RedactUrlParameters(string url, string replacement)
    {
        var fragmentIndex = url.IndexOf('#', StringComparison.Ordinal);
        var fragment = fragmentIndex < 0 ? "" : $"#{RedactParameters(url[(fragmentIndex + 1)..], replacement)}";
        var withoutFragment = fragmentIndex < 0 ? url : url[..fragmentIndex];

        var queryIndex = withoutFragment.IndexOf('?', StringComparison.Ordinal);
        return queryIndex < 0
            ? $"{withoutFragment}{fragment}"
            : $"{withoutFragment[..(queryIndex + 1)]}{RedactParameters(withoutFragment[(queryIndex + 1)..], replacement)}{fragment}";
    }

    private static string RedactParameters(string parameters, string replacement) =>
        string.Join('&', parameters.Split('&').Select(pair =>
        {
            var parts = pair.Split('=', 2);
            return parts.Length == 2 && IsSensitiveFormField(HttpUtility.UrlDecode(parts[0]))
                ? $"{parts[0]}={replacement}"
                : pair;
        }));

    private static bool IsSensitiveFormField(string? name) =>
        name is not null &&
        (Http.SensitiveQueryParameters.Contains(name, StringComparer.OrdinalIgnoreCase) ||
        s_sensitiveJsonProperties.Contains(name) ||
        AuthDetector.IsAuthQueryParameter(name));

    /// <summary>
    /// Returns the JSON body of the response, or for any other content, its bytes
    /// to store in a separate file.
    /// </summary>
    private (object? jsonBody, byte[]? binaryBody) GetResponseBody(IHttpResponse response)
    {
        Logger.LogDebug("Getting response body...");

        if (response.ContentType is null || !response.HasBody)
        {
            Logger.LogDebug("Response has no content-type set or has no body. Skipping");
            return (null, null);
        }

        if (IsJson(response.ContentType))
        {
            Logger.LogDebug("Response is JSON");

            try
            {
                var original = response.BodyString;
                var encoding = GetEncoding(response.ContentType);
                var isUtf8 = encoding.CodePage == Encoding.UTF8.CodePage;
                var body = Configuration.IncludeSensitiveInformation ? original : RedactJson(original, escapeNonAscii: !isUtf8);
                var parsed = JsonSerializer.Deserialize<JsonElement>(body, ProxyUtils.JsonSerializerOptions);
                if (parsed.ValueKind is JsonValueKind.Object or JsonValueKind.Array && isUtf8)
                {
                    return (parsed, null);
                }

                // MockResponsePlugin replays inline bodies as UTF-8 and string
                // bodies verbatim (reading @-prefixed ones from disk), so keep
                // other documents as bytes in their declared charset
                Logger.LogDebug("JSON response isn't a UTF-8 object or array. Storing it as is");
                return (null, body == original ? response.Body.ToArray() : encoding.GetBytes(body));
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error reading response body");
                return (null, null);
            }
        }

        Logger.LogDebug("Response is binary");
        return (null, response.Body.ToArray());
    }

    private static Encoding GetEncoding(string contentType)
    {
        var charset = contentType.Split(';').Skip(1)
            .Select(p => p.Split('=', 2))
            .FirstOrDefault(p => p.Length == 2 && p[0].Trim().Equals("charset", StringComparison.OrdinalIgnoreCase))?[1]
            .Trim().Trim('"');
        try
        {
            return charset is null ? Encoding.UTF8 : Encoding.GetEncoding(charset);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    // matches application/json, text/json and structured +json media types
    private static bool IsJson(string? contentType) =>
        contentType?.Split(';', 2)[0].Contains("json", StringComparison.OrdinalIgnoreCase) == true;

    // escapeNonAscii keeps characters that the target charset can't represent as \u escapes
    private string RedactJson(string json, bool escapeNonAscii)
    {
        var token = ParseJson(json);
        // JValue equality compares values, so the same secret in two places would collapse
        var targets = SelectSensitiveTokens(token)
            .SelectMany(match => match is JContainer container ? container.DescendantsAndSelf().OfType<JValue>() : [.. new[] { match }.OfType<JValue>()])
            .ToHashSet<JToken>(ReferenceEqualityComparer.Instance);
        if (targets.Count == 0)
        {
            return json;
        }

        // redact a System.Text.Json copy, which keeps every other number as
        // recorded, instead of serializing the Newtonsoft values. Walking both
        // trees together finds each value's position in one pass
        var root = JsonNode.Parse(json);
        void Redact(JToken source, JsonNode? node, Action<JsonNode?> replace)
        {
            switch (source)
            {
                case JValue value when targets.Contains(value):
                    replace(value.Type switch
                    {
                        JTokenType.Null => null,
                        JTokenType.Boolean => JsonValue.Create(false),
                        JTokenType.Integer or JTokenType.Float => JsonValue.Create(0),
                        _ => JsonValue.Create(Redacted)
                    });
                    break;
                case JObject obj:
                    var jsonObject = node!.AsObject();
                    foreach (var property in obj.Properties())
                    {
                        var name = property.Name;
                        Redact(property.Value, jsonObject[name], r => jsonObject[name] = r);
                    }
                    break;
                case JArray array:
                    var jsonArray = node!.AsArray();
                    for (var i = 0; i < array.Count; i++)
                    {
                        var index = i;
                        Redact(array[i], jsonArray[i], r => jsonArray[index] = r);
                    }
                    break;
            }
        }
        Redact(token, root, r => root = r);

        return root?.ToJsonString(escapeNonAscii ? s_asciiJsonOptions : s_redactedJsonOptions) ?? "null";
    }

    // the default encoder escapes every non-ASCII character
    private static readonly JsonSerializerOptions s_asciiJsonOptions = new();

    private static readonly JsonSerializerOptions s_redactedJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private List<JToken> SelectSensitiveTokens(JToken token)
    {
        var matches = (token is JContainer container ? container.Descendants() : [])
            .OfType<JProperty>()
            .Where(p => s_sensitiveJsonProperties.Contains(p.Name))
            .Select(p => p.Value)
            .ToList();
        foreach (var path in Configuration.RedactJsonPaths)
        {
            try
            {
                matches.AddRange(token.SelectTokens(path));
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                Logger.LogError(ex, "Invalid JSONPath query '{Query}'", path);
            }
        }
        return matches;
    }

    private static JToken ParseJson(string json)
    {
        try
        {
            // keep strings that look like dates, and numbers, as recorded
            return ParseJson(json, Newtonsoft.Json.FloatParseHandling.Decimal);
        }
        catch (Newtonsoft.Json.JsonReaderException)
        {
            // numbers outside of the decimal range, like 1e100
            return ParseJson(json, Newtonsoft.Json.FloatParseHandling.Double);
        }
    }

    private static readonly JsonLoadSettings s_jsonLoadSettings = new()
    {
        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
    };

    private static JToken ParseJson(string json, Newtonsoft.Json.FloatParseHandling floatParseHandling)
    {
        using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(json))
        {
            DateParseHandling = Newtonsoft.Json.DateParseHandling.None,
            FloatParseHandling = floatParseHandling
        };
        // a duplicate property would hide the earlier value from redaction
        var token = JToken.ReadFrom(reader, s_jsonLoadSettings);
        // NDJSON and other content after the first value isn't a single JSON document
        if (reader.Read())
        {
            throw new Newtonsoft.Json.JsonReaderException("Unexpected content after the JSON value.");
        }
        return token;
    }

    /// <summary>
    /// Adds the request body as a body fragment to write requests to the same
    /// method and URL that differ in body, so that they're matched by body rather
    /// than by order. MockResponsePlugin matches a fragment as a case-insensitive
    /// substring and a mock without a fragment matches any body, so fragments are
    /// only used when every request in the group has a body that's safe to store
    /// and doesn't overlap another body. Otherwise the group replays in order.
    /// </summary>
    private void SetBodyFragments(List<RecordedMock> recordedMocks)
    {
        foreach (var group in recordedMocks
            .Where(m => m.Mock.Request!.Method != "GET")
            .GroupBy(m => (m.Mock.Request!.Method, Url: m.Mock.Request.Url.ToUpperInvariant())))
        {
            var bodies = group.Select(m => m.RequestBody).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (bodies.Length < 2)
            {
                continue;
            }

            if (bodies.Any(b => string.IsNullOrEmpty(b)) ||
                bodies.Length != group.Select(m => m.RequestBody).Distinct(StringComparer.Ordinal).Count() ||
                bodies.Any(b => bodies.Any(other => !ReferenceEquals(b, other) && b!.Contains(other!, StringComparison.OrdinalIgnoreCase))))
            {
                Logger.LogDebug("Request bodies of {Method} {Url} can't be told apart by fragment. Matching them by order instead", group.Key.Method, group.First().Mock.Request!.Url);
                continue;
            }

            if (!Configuration.IncludeSensitiveInformation && group.Any(m => ContainsSensitiveValues(m.RequestBody!, m.RequestContentType)))
            {
                Logger.LogDebug("Request bodies of {Method} {Url} might contain sensitive values. Matching them by order instead", group.Key.Method, group.First().Mock.Request!.Url);
                continue;
            }

            foreach (var recordedMock in group)
            {
                recordedMock.Mock.Request!.BodyFragment = recordedMock.RequestBody;
            }
        }
    }

    private bool ContainsSensitiveValues(string body, string? contentType)
    {
        if (IsJson(contentType))
        {
            try
            {
                return SelectSensitiveTokens(ParseJson(body)).Count > 0;
            }
            catch (Newtonsoft.Json.JsonReaderException)
            {
                return true;
            }
        }

        if (contentType?.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
        {
            return HttpUtility.ParseQueryString(body).AllKeys.Any(IsSensitiveFormField);
        }

        // can't tell what other content contains
        return true;
    }

    /// <summary>
    /// Keeps one mock for requests that always got the same response, and numbers
    /// the mocks with <c>nth</c> when the responses changed during the session, so
    /// that they're replayed in the recorded order. MockResponsePlugin counts a
    /// request for every matcher (method, URL pattern and body fragment) that it
    /// matches, so <c>nth</c> is computed the same way: a wildcard URL for a
    /// redacted query parameter also counts the recorded requests with extra
    /// parameters that it matches.
    /// </summary>
    private static List<RecordedMock> ReplayInRecordedOrder(List<RecordedMock> recordedMocks)
    {
        var matchers = recordedMocks
            .Select(MockMatcher.For)
            .ToArray();
        var distinctMatchers = matchers.Distinct().ToArray();
        // only a wildcard URL can match a request recorded for another matcher;
        // body fragments are set for all requests to a URL or for none of them
        var wildcardMatchers = distinctMatchers
            .Where(m => m.Url.Contains('*', StringComparison.Ordinal))
            .ToLookup(m => m.Method);

        var counts = distinctMatchers.ToDictionary(m => m, _ => 0);
        var nths = new int[recordedMocks.Count];
        var responseKeys = distinctMatchers.ToDictionary(m => m, _ => new HashSet<string>(StringComparer.Ordinal));
        var matchesOtherRequests = new HashSet<MockMatcher>();

        for (var i = 0; i < recordedMocks.Count; i++)
        {
            var recordedMock = recordedMocks[i];
            var ownMatcher = matchers[i];
            foreach (var matcher in wildcardMatchers[ownMatcher.Method])
            {
                if (!matcher.Equals(ownMatcher) && matcher.Matches(recordedMock))
                {
                    counts[matcher]++;
                    _ = matchesOtherRequests.Add(matcher);
                }
            }
            nths[i] = ++counts[ownMatcher];
            _ = responseKeys[ownMatcher].Add(recordedMock.ResponseKey);
        }

        var mocks = new List<RecordedMock>();
        for (var i = 0; i < recordedMocks.Count; i++)
        {
            var matcher = matchers[i];
            if (responseKeys[matcher].Count == 1 && !matchesOtherRequests.Contains(matcher))
            {
                // the first request to this matcher is always counted as 1
                if (nths[i] == 1)
                {
                    mocks.Add(recordedMocks[i]);
                }
                continue;
            }

            recordedMocks[i].Mock.Request!.Nth = nths[i];
            mocks.Add(recordedMocks[i]);
        }

        return mocks;
    }

    /// <summary>
    /// Skips 200 responses without a body, unless a mock with a body counts the
    /// same request for <c>nth</c>. Then the empty response keeps its place in
    /// the sequence, so that the later responses replay with their recorded
    /// <c>nth</c>.
    /// </summary>
    private void SkipLoneEmptyResponses(List<RecordedMock> recordedMocks)
    {
        var withBody = recordedMocks.Where(m => !m.IsEmptyOk).Select(MockMatcher.For).ToArray();
        var matchers = withBody.ToHashSet();
        var wildcardMatchers = withBody
            .Where(m => m.Url.Contains('*', StringComparison.Ordinal))
            .ToLookup(m => m.Method);

        _ = recordedMocks.RemoveAll(m =>
        {
            if (!m.IsEmptyOk ||
                matchers.Contains(MockMatcher.For(m)) ||
                wildcardMatchers[m.Mock.Request!.Method].Any(w => w.Matches(m)))
            {
                return false;
            }

            Logger.LogDebug("Skipping {Method} {Url} with 200 response code and no body", m.Mock.Request!.Method, m.Mock.Request.Url);
            return true;
        });
    }

    /// <summary>
    /// The part of a mock that MockResponsePlugin uses to match requests and to
    /// count them for <c>nth</c>.
    /// </summary>
    private sealed record MockMatcher(string Method, string Url, string? BodyFragment)
    {
        public static MockMatcher For(RecordedMock recordedMock) =>
            new(recordedMock.Mock.Request!.Method, recordedMock.Mock.Request.Url, recordedMock.Mock.Request.BodyFragment);

        public bool Equals(MockMatcher? other) =>
            other is not null &&
            Method == other.Method &&
            string.Equals(Url, other.Url, StringComparison.OrdinalIgnoreCase) &&
            BodyFragment == other.BodyFragment;

        public override int GetHashCode() =>
            HashCode.Combine(Method, StringComparer.OrdinalIgnoreCase.GetHashCode(Url), BodyFragment);

        public bool Matches(RecordedMock recordedMock)
        {
            if (Method != recordedMock.Mock.Request!.Method)
            {
                return false;
            }

            if (!string.Equals(Url, recordedMock.RequestUrl, StringComparison.OrdinalIgnoreCase) &&
                (!Url.Contains('*', StringComparison.Ordinal) || !WildcardUrlPattern.IsMatch(recordedMock.RequestUrl, Url)))
            {
                return false;
            }

            return Method == "GET" ||
                BodyFragment is null ||
                recordedMock.RequestBody?.Contains(BodyFragment, StringComparison.OrdinalIgnoreCase) == true;
        }
    }

    // replay watches the same URLs as the recording, so that watched requests
    // that weren't recorded are blocked instead of reaching the live API.
    // Patterns are redacted like mock URLs, so a replacement credential still matches
    private ReplayConfig CreateReplayConfig(IEnumerable<RecordedMock> mocks)
    {
        var urlsToWatch = new List<string>();
        foreach (var urlToWatch in UrlsToWatch)
        {
            var pattern = ProxyUtils.RegexToPattern(urlToWatch.Url);
            var redactedPattern = GetUrl(pattern);
            // a redacted exclusion can also match recorded requests that used
            // another credential, which would then bypass the mocks on replay
            if (urlToWatch.Exclude && redactedPattern != pattern)
            {
                var redactedRegex = new Regex(ProxyUtils.PatternToRegex(redactedPattern), RegexOptions.IgnoreCase);
                if (mocks.Any(m => redactedRegex.IsMatch(m.RequestUrl)))
                {
                    Logger.LogWarning("Removed the exclusion '!{Pattern}' from the replay urlsToWatch, because after redaction it matches recorded requests", redactedPattern);
                    continue;
                }
            }
            urlsToWatch.Add($"{(urlToWatch.Exclude ? "!" : "")}{redactedPattern}");
        }
        return new() { UrlsToWatch = [.. urlsToWatch] };
    }

    private sealed record RecordedMock(MockResponse Mock, byte[]? BinaryBody, string ResponseKey, string RequestUrl, string? RequestBody, string? RequestContentType, bool IsEmptyOk);

    private sealed class ReplayConfig
    {
        [JsonPropertyName("$schema")]
        public string Schema { get; } = $"{SchemaBaseUrl}rc.schema.json";
        public ReplayPlugin[] Plugins { get; } = [new()];
        public string[] UrlsToWatch { get; init; } = [];
        public ReplayMockResponsePluginConfig MockResponsePlugin { get; } = new();
    }

    private sealed class ReplayPlugin
    {
        public string Name { get; } = nameof(Mocking.MockResponsePlugin);
        public bool Enabled { get; } = true;
        public string PluginPath { get; } = "~appFolder/plugins/DevProxy.Plugins.dll";
        public string ConfigSection { get; } = "mockResponsePlugin";
    }

    private sealed class ReplayMockResponsePluginConfig
    {
        [JsonPropertyName("$schema")]
        public string Schema { get; } = $"{SchemaBaseUrl}mockresponseplugin.schema.json";
        public string MocksFile { get; } = MocksFileName;
        public bool BlockUnmockedRequests { get; } = true;
    }
}
