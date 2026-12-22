// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using DevProxy.Plugins.Mocking;
using DevProxy.Plugins.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DevProxy.Plugins.Reporting;

public enum OpenApiInvalidRequestAction
{
    Report,
    Reject
}

public sealed class OpenApiValidationPluginConfiguration
{
    public OpenApiInvalidRequestAction OnInvalidRequest { get; set; } = OpenApiInvalidRequestAction.Report;
    public bool ReportUnmatchedRequests { get; set; }
    public IEnumerable<string>? SpecFiles { get; set; }
    public string? SpecsFolder { get; set; }
    public bool ValidateRequests { get; set; }
}

public sealed class OpenApiValidationPlugin(
    HttpClient httpClient,
    ILogger<OpenApiValidationPlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection pluginConfigurationSection,
    IRunRecorder? runRecorder = null) :
    BaseReportingPlugin<OpenApiValidationPluginConfiguration>(
        httpClient,
        logger,
        urlsToWatch,
        proxyConfiguration,
        pluginConfigurationSection)
{
    // headers that OpenAPI says to ignore when defined as header parameters
    private static readonly string[] _ignoredHeaderParameters = ["Accept", "Content-Type", "Authorization"];

    private const int MaxBodySize = 5 * 1024 * 1024;

    private readonly ConditionalWeakTable<IProxySession, object> _completedSessions = [];
    // request findings are kept separately, so that validating a request before
    // it's sent doesn't keep its response from being validated later, and the
    // request is validated once, also when it's reported in both phases
    private readonly ConditionalWeakTable<IProxySession, RequestOutcome> _requestOutcomes = [];
    private readonly ConditionalWeakTable<IProxySession, ValidationOutcome> _outcomes = [];
    private List<LoadedSpec> _specs = [];

    public override string Name => nameof(OpenApiValidationPlugin);

    public override async Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
    {
        await base.InitializeAsync(e, cancellationToken);

        var specFiles = new List<string>();

        foreach (var specFile in Configuration.SpecFiles ?? [])
        {
            if (string.IsNullOrWhiteSpace(specFile))
            {
                continue;
            }

            var fullPath = ProxyUtils.GetFullPath(specFile, ProxyConfiguration.ConfigFile);
            if (!File.Exists(fullPath))
            {
                Enabled = false;
                throw new InvalidOperationException($"Spec file '{fullPath}' does not exist.");
            }
            specFiles.Add(fullPath);
        }

        if (!string.IsNullOrWhiteSpace(Configuration.SpecsFolder))
        {
            var folderPath = ProxyUtils.GetFullPath(Configuration.SpecsFolder, ProxyConfiguration.ConfigFile);
            if (!Directory.Exists(folderPath))
            {
                Enabled = false;
                throw new InvalidOperationException($"Specs folder '{folderPath}' does not exist.");
            }

            specFiles.AddRange(Directory
                .EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories)
                .Where(IsSpecFile)
                .Order(StringComparer.Ordinal));
        }

        if (Configuration.SpecFiles?.Any() != true && string.IsNullOrWhiteSpace(Configuration.SpecsFolder))
        {
            Enabled = false;
            throw new InvalidOperationException("Specify at least one OpenAPI spec using specFiles or specsFolder.");
        }

        _specs = await LoadSpecsAsync(specFiles.Distinct(StringComparer.Ordinal), cancellationToken);
        if (_specs.Count == 0)
        {
            Logger.LogWarning("No valid OpenAPI specs with absolute server URLs found. Requests won't be validated.");
        }
    }

    public override Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(BeforeRequestAsync));

        ArgumentNullException.ThrowIfNull(e);

        // requests are validated even when a plugin before this one already
        // answered them, because the client still sent an invalid request.
        // Skipped requests are logged after the response
        if (!Configuration.ValidateRequests ||
            !e.HasRequestUrlMatch(UrlsToWatch) ||
            IsCorsPreflight(e.ProxySession.Request))
        {
            return Task.CompletedTask;
        }

        var outcome = GetOrValidateRequest(e.ProxySession);
        if (outcome.Match is null)
        {
            return Task.CompletedTask;
        }

        outcome.IsReported = true;
        if (outcome.Issues.Count == 0)
        {
            runRecorder?.RecordCheck(Name);
            Logger.LogTrace("Left {Name}", nameof(BeforeRequestAsync));
            return Task.CompletedTask;
        }

        var loggingContext = new LoggingContext(e.ProxySession);
        var operation = DescribeOperation(e.ProxySession.Request, outcome.Match);
        // a request counts as one violation, regardless of how many issues
        // it has, because the run summary counts each finding once per request
        var violation = RequestLogEvent.CreateViolation(DescribeFinding(e.ProxySession.Request, outcome.Match));
        foreach (var issue in outcome.Issues)
        {
            Logger.LogRequest($"OpenAPI request violation{operation}: {DescribeRequestIssue(issue)}", MessageType.Violation, loggingContext, violation);
        }

        if (Configuration.OnInvalidRequest == OpenApiInvalidRequestAction.Reject)
        {
            if (e.ResponseState.HasBeenSet || e.ProxySession.HasResponse)
            {
                Logger.LogRequest(
                    $"Couldn't reject the invalid request because a plugin before {Name} already answered it. Move {Name} before mocking plugins.",
                    MessageType.Warning,
                    loggingContext);
            }
            else
            {
                Reject(e, outcome);
            }
        }

        Logger.LogTrace("Left {Name}", nameof(BeforeRequestAsync));
        return Task.CompletedTask;
    }

    public override Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(AfterResponseAsync));

        ArgumentNullException.ThrowIfNull(e);

        // the pipeline calls AfterResponse only after the response has been fully
        // sent, unlike FinishedProcessingRequest, which is also logged for failed
        // or canceled streams
        _completedSessions.AddOrUpdate(e.ProxySession, true);

        var loggingContext = new LoggingContext(e.ProxySession);
        if (!e.HasRequestUrlMatch(UrlsToWatch))
        {
            Logger.LogRequest("URL not matched", MessageType.Skipped, loggingContext);
            return Task.CompletedTask;
        }
        if (IsCorsPreflight(e.ProxySession.Request))
        {
            Logger.LogRequest("Skipping CORS preflight request", MessageType.Skipped, loggingContext);
            return Task.CompletedTask;
        }

        var outcome = GetOrValidate(e.ProxySession);
        foreach (var note in outcome.Notes)
        {
            Logger.LogRequest(note, MessageType.Normal, loggingContext);
        }
        if (outcome.Result is null)
        {
            Logger.LogRequest("No matching OpenAPI spec", MessageType.Skipped, loggingContext);
        }
        else if (outcome.Result.Issues.Any())
        {
            // request issues reported as violations before the request was sent
            // aren't logged again
            var requestReported = _requestOutcomes.TryGetValue(e.ProxySession, out var requestOutcome) && requestOutcome.IsReported;
            foreach (var issue in outcome.Result.Issues)
            {
                if (requestReported && issue.Location == OpenApiValidationIssueLocation.Request)
                {
                    continue;
                }
                Logger.LogRequest(
                    $"OpenAPI {issue.Location.ToString().ToLowerInvariant()} validation: {issue}",
                    MessageType.Warning,
                    loggingContext);
            }
        }
        else
        {
            Logger.LogRequest($"Request and response match {outcome.Result.Operation}", MessageType.Processed, loggingContext);
        }

        Logger.LogTrace("Left {Name}", nameof(AfterResponseAsync));
        return Task.CompletedTask;
    }

    public override Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(AfterRecordingStopAsync));

        ArgumentNullException.ThrowIfNull(e);

        IProxySession[] GetSessions(MessageType messageType) => [.. e.RequestLogs
            .Where(l =>
                l.MessageType == messageType &&
                l.Context?.Session is not null &&
                l.Context.Session.HasResponse &&
                ProxyUtils.MatchesUrlToWatch(UrlsToWatch, l.Context.Session.Request.OriginalUrl) &&
                !IsCorsPreflight(l.Context.Session.Request))
            .Select(l => l.Context!.Session)
            .Distinct()];

        // only validate sessions whose response was fully sent, because the body
        // of a streamed response might still be arriving when the recording stops,
        // or the stream might have failed or been canceled
        var finished = GetSessions(MessageType.FinishedProcessingRequest);
        var sessions = finished.Where(s => _completedSessions.TryGetValue(s, out _)).ToArray();
        var pending = GetSessions(MessageType.InterceptedResponse)
            .Union(finished)
            .Except(sessions)
            // like completed requests, requests to servers that aren't in any spec
            // are only reported when reporting unmatched requests is enabled
            .Where(s => Configuration.ReportUnmatchedRequests || FindOperation(s.Request) is not null)
            .ToArray();

        if (sessions.Length == 0 && pending.Length == 0)
        {
            // don't leave the report from a previous recording behind
            _ = ((Dictionary<string, object>)e.GlobalData[ProxyUtils.ReportsKey]).Remove(ReportKey);
            Logger.LogRequest("No requests to process", MessageType.Skipped);
            return Task.CompletedTask;
        }

        var validated = 0;
        var results = new List<OpenApiValidationResult>();
        var unmatched = new List<string>();
        var skipped = pending
            .Select(s => $"{s.Request.Method} {s.Request.OriginalUrl}: Skipped validating because the response didn't complete before the recording stopped")
            .ToList();

        foreach (var session in sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var outcome = GetOrValidate(session);
            if (outcome.Result is null)
            {
                unmatched.Add($"{session.Request.Method} {session.Request.OriginalUrl}");
                continue;
            }

            validated++;
            skipped.AddRange(outcome.Notes.Select(n => $"{session.Request.Method} {session.Request.OriginalUrl}: {n}"));
            if (outcome.Result.Issues.Any())
            {
                results.Add(outcome.Result);
            }
        }

        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation(
                "Validated {Validated} request(s) against OpenAPI specs. {WithIssues} request(s) with issues.",
                validated,
                results.Count);
        }

        var report = new OpenApiValidationPluginReport
        {
            ValidatedRequests = validated,
            Results = results,
            UnmatchedRequests = Configuration.ReportUnmatchedRequests ? [.. unmatched.Distinct()] : null,
            SkippedValidations = skipped.Count > 0 ? skipped : null
        };
        StoreReport(report, e);

        Logger.LogTrace("Left {Name}", nameof(AfterRecordingStopAsync));
        return Task.CompletedTask;
    }

    internal OpenApiValidationResult? Validate(IProxySession session) => GetOrValidate(session).Result;

    internal IReadOnlyList<string> GetNotes(IProxySession session) => GetOrValidate(session).Notes;

    private RequestOutcome GetOrValidateRequest(IProxySession session) =>
        _requestOutcomes.GetValue(session, ValidateRequest);

    private ValidationOutcome GetOrValidate(IProxySession session)
    {
        var requestOutcome = GetOrValidateRequest(session);
        // without a response, the outcome isn't cached, so that the response is
        // validated once it's available
        return session.Response is null
            ? CreateOutcome(session, requestOutcome)
            : _outcomes.GetValue(session, s => CreateOutcome(s, requestOutcome));
    }

    private RequestOutcome ValidateRequest(IProxySession session)
    {
        var request = session.Request;
        var issues = new List<OpenApiValidationIssue>();
        var notes = new List<string>();

        var match = FindOperation(request);
        if (match is null)
        {
            return new(null, issues, notes);
        }

        if (match.PathTemplate is null)
        {
            issues.Add(new()
            {
                Location = OpenApiValidationIssueLocation.Request,
                Part = "path",
                Rule = "paths",
                Message = $"Path '{match.RelativePath}' isn't documented in the spec"
            });
        }
        else if (match.Operation is null)
        {
            issues.Add(new()
            {
                Location = OpenApiValidationIssueLocation.Request,
                Part = "method",
                Rule = "operation",
                Message = $"Method {request.Method} isn't documented for path '{match.PathTemplate}'"
            });
        }
        else
        {
            ValidateParameters(request, match, issues);
            ValidateRequestBody(request, match.Operation, issues, notes, match.Spec);
        }

        return new(match, issues, notes);
    }

    private static ValidationOutcome CreateOutcome(IProxySession session, RequestOutcome requestOutcome)
    {
        var match = requestOutcome.Match;
        if (match is null)
        {
            return new(null, requestOutcome.Notes);
        }

        var request = session.Request;
        var response = session.Response;
        var issues = new List<OpenApiValidationIssue>(requestOutcome.Issues);
        var notes = new List<string>(requestOutcome.Notes);
        // the error response for a rejected request comes from the proxy, not the API
        if (response is not null && match.Operation is not null && !requestOutcome.IsRejected)
        {
            ValidateResponse(response, match.Operation, issues, notes, match.Spec);
        }

        return new(new()
        {
            Request = $"{request.Method} {request.OriginalUrl}",
            StatusCode = response is null ? null : (int)response.StatusCode,
            Operation = match.Operation is null ? null : $"{request.Method} {match.PathTemplate}",
            OperationId = match.Operation?.OperationId,
            SpecFile = match.Spec.FilePath,
            Issues = issues
        }, notes);
    }

    private void Reject(ProxyRequestArgs e, RequestOutcome outcome)
    {
        var match = outcome.Match!;
        var request = e.ProxySession.Request;
        var headers = new List<HttpHeader>();

        HttpStatusCode statusCode;
        if (match.PathTemplate is null)
        {
            statusCode = HttpStatusCode.NotFound;
        }
        else if (match.Operation is null)
        {
            statusCode = HttpStatusCode.MethodNotAllowed;
            headers.Add(new("Allow", string.Join(", ", GetAllowedMethods(request))));
        }
        else
        {
            // prefer the status code that the operation documents
            statusCode = !DocumentsStatusCode(match.Operation, HttpStatusCode.BadRequest) &&
                DocumentsStatusCode(match.Operation, HttpStatusCode.UnprocessableEntity)
                ? HttpStatusCode.UnprocessableEntity
                : HttpStatusCode.BadRequest;
        }

        byte[] body;
        if (match.Operation is not null &&
            OpenApiResponseBuilder.TryBuildDocumentedResponse(match.Operation, statusCode, out var documented))
        {
            var (bytes, contentType) = EncodeBody(documented!.Body ?? string.Empty, documented.ContentType);
            body = bytes;
            if (contentType is not null)
            {
                headers.Add(new("Content-Type", contentType));
            }
        }
        else
        {
            body = Encoding.UTF8.GetBytes(CreateProblemDetails(statusCode, outcome.Issues));
            headers.Add(new("Content-Type", "application/problem+json"));
        }

        if (request.Headers.Any(h => h.Name.Equals("Origin", StringComparison.OrdinalIgnoreCase)))
        {
            headers.Add(new("Access-Control-Allow-Origin", "*"));
        }

        e.ProxySession.Respond(body, statusCode, headers);
        e.ResponseState.HasBeenSet = true;
        outcome.IsRejected = true;

        Logger.LogRequest($"{(int)statusCode} Rejected the request because it doesn't match the OpenAPI spec", MessageType.Mocked, new LoggingContext(e.ProxySession));
    }

    private static bool DocumentsStatusCode(OpenApiOperation operation, HttpStatusCode statusCode) =>
        operation.Responses?.ContainsKey(((int)statusCode).ToString(CultureInfo.InvariantCulture)) == true;

    // RFC 9457 problem details
    private static string CreateProblemDetails(HttpStatusCode statusCode, IEnumerable<OpenApiValidationIssue> issues)
    {
        var problem = new JsonObject
        {
            ["type"] = "about:blank",
            ["title"] = statusCode switch
            {
                HttpStatusCode.NotFound => "Not Found",
                HttpStatusCode.MethodNotAllowed => "Method Not Allowed",
                HttpStatusCode.UnprocessableEntity => "Unprocessable Content",
                _ => "Bad Request"
            },
            ["status"] = (int)statusCode,
            ["detail"] = $"The request doesn't match the OpenAPI spec. {string.Join(" ", issues.Select(i => $"{DescribeRequestIssue(i)}."))}",
            ["errors"] = new JsonArray([.. issues.Select(CreateProblemError)])
        };
        return problem.ToJsonString();
    }

    private static JsonObject CreateProblemError(OpenApiValidationIssue issue)
    {
        var error = new JsonObject
        {
            ["part"] = issue.Part,
            ["rule"] = issue.Rule,
            ["message"] = issue.Message
        };
        if (!string.IsNullOrEmpty(issue.JsonPointer))
        {
            error["pointer"] = issue.JsonPointer;
        }
        return error;
    }

    // stable across requests: uses the spec's path template, never the concrete URL
    private static string DescribeFinding(IHttpRequest request, OperationMatch? match) =>
        match?.PathTemplate is { } pathTemplate
            ? $"request doesn't match spec for {request.Method} {pathTemplate}"
            : "request doesn't match spec: undocumented path";

    private static string DescribeOperation(IHttpRequest request, OperationMatch match) =>
        match.Operation is null
            ? string.Empty
            : match.Operation.OperationId is { Length: > 0 } operationId
                ? $" of {request.Method} {match.PathTemplate} ({operationId})"
                : $" of {request.Method} {match.PathTemplate}";

    // e.g. "query parameter 'limit' (rule: parameter.schema): ..." or "body /name (rule: requestBody.schema): ..."
    private static string DescribeRequestIssue(OpenApiValidationIssue issue)
    {
        var where = new StringBuilder(issue.Part);
        if (issue.Part == "body")
        {
            if (!string.IsNullOrEmpty(issue.JsonPointer))
            {
                _ = where.Append(' ').Append(issue.JsonPointer);
            }
        }
        else if (!string.IsNullOrEmpty(issue.Path))
        {
            _ = where.Append(" '").Append(issue.Path).Append('\'');
        }
        if (!string.IsNullOrEmpty(issue.Rule))
        {
            _ = where.Append(where.Length > 0 ? " " : string.Empty).Append("(rule: ").Append(issue.Rule).Append(')');
        }
        return where.Length > 0 ? $"{where}: {issue.Message}" : issue.Message;
    }

    /// <summary>
    /// Converts a value path from the schema validator, e.g. <c>$.items[0]["a.b"]</c>,
    /// to a JSON pointer relative to the root, e.g. <c>/items/0/a.b</c>.
    /// </summary>
    internal static string ToJsonPointer(string path, string root)
    {
        if (!path.StartsWith(root, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var pointer = new StringBuilder();
        var i = root.Length;
        while (i < path.Length)
        {
            string token;
            if (path[i] == '.')
            {
                var end = path.IndexOfAny(['.', '['], i + 1);
                end = end < 0 ? path.Length : end;
                token = path[(i + 1)..end];
                i = end;
            }
            else if (path[i] == '[' && i + 1 < path.Length && path[i + 1] == '"')
            {
                // quoted property names are JSON strings, which can contain ']'
                var end = i + 2;
                while (end < path.Length && path[end] != '"')
                {
                    end += path[end] == '\\' ? 2 : 1;
                }
                if (end + 1 >= path.Length || path[end + 1] != ']')
                {
                    return string.Empty;
                }
                token = JsonSerializer.Deserialize<string>(path[(i + 1)..(end + 1)]) ?? string.Empty;
                i = end + 2;
            }
            else if (path[i] == '[')
            {
                var end = path.IndexOf(']', i, StringComparison.Ordinal);
                if (end < 0)
                {
                    return string.Empty;
                }
                token = path[(i + 1)..end];
                i = end + 1;
            }
            else
            {
                return string.Empty;
            }
            _ = pointer.Append('/').Append(token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal));
        }
        return pointer.ToString();
    }

    // encodes the body with the charset that the content type declares, so that the
    // bytes match the header, falling back to UTF-8 for unsupported charsets
    private static (byte[] Body, string? ContentType) EncodeBody(string body, string? contentType)
    {
        if (contentType is null ||
            !MediaTypeHeaderValue.TryParse(contentType, out var mediaType) ||
            string.IsNullOrEmpty(mediaType.CharSet))
        {
            return (Encoding.UTF8.GetBytes(body), contentType);
        }

        try
        {
            return (Encoding.GetEncoding(mediaType.CharSet.Trim('"')).GetBytes(body), contentType);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            mediaType.CharSet = "utf-8";
            return (Encoding.UTF8.GetBytes(body), mediaType.ToString());
        }
    }

    // the methods that the most specific matching path documents for the request URL,
    // with server-level overrides applied, across all specs
    private List<string> GetAllowedMethods(IHttpRequest request)
    {
        var requestUri = new Uri(request.OriginalUrl);
        var requestUrl = requestUri.GetLeftPart(UriPartial.Path);
        string[] requestUrls = requestUri.IsDefaultPort && requestUri.Port >= 0
            ? [requestUrl, InsertPort(requestUri, requestUrl)]
            : [requestUrl];

        var methods = new List<string>();
        foreach (var server in _specs.SelectMany(s => s.Servers))
        {
            foreach (var relativePath in GetRelativePaths(server, requestUrls))
            {
                if (FindPaths(server, relativePath).FirstOrDefault().Path is not { } path)
                {
                    continue;
                }

                foreach (var method in path.Operations.Keys.Select(m => m.Method.ToUpperInvariant()))
                {
                    if (!methods.Contains(method, StringComparer.Ordinal))
                    {
                        methods.Add(method);
                    }
                }
            }
        }
        return methods;
    }

    private OperationMatch? FindOperation(IHttpRequest request)
    {
        var requestUri = new Uri(request.OriginalUrl);
        var requestUrl = requestUri.GetLeftPart(UriPartial.Path);
        // request URLs omit default ports, but servers can require them, e.g. through
        // a variable like https://api.contoso.com:{port} with port: { default: '443' }
        string[] requestUrls = requestUri.IsDefaultPort && requestUri.Port >= 0
            ? [requestUrl, InsertPort(requestUri, requestUrl)]
            : [requestUrl];
        var method = new HttpMethod(request.Method);
        OperationMatch? firstPathMatch = null;
        OperationMatch? firstServerMatch = null;

        // prefer a spec that documents the requested method; fall back to
        // a matching path without the method, and then to a matching server
        foreach (var spec in _specs)
        {
            foreach (var server in spec.Servers)
            {
                // server variables can match values with a different number of path
                // segments (e.g. api or api/v1), so try every boundary between the
                // server URL and the path, starting with the longest server URL
                OperationMatch? serverPathMatch = null;
                OperationMatch? serverOnlyMatch = null;
                foreach (var relativePath in GetRelativePaths(server, requestUrls))
                {
                    // paths are ordered from the most specific, which takes precedence
                    // per the OpenAPI spec, even if it doesn't document the method
                    var bestPath = FindPaths(server, relativePath).FirstOrDefault();
                    if (bestPath.Path is { } path)
                    {
                        if (path.Operations.TryGetValue(method, out var operation))
                        {
                            return new OperationMatch(spec, relativePath, path.Template, path.PathItem, operation, bestPath.PathValues);
                        }
                        serverPathMatch ??= new OperationMatch(spec, relativePath, path.Template, path.PathItem, null, bestPath.PathValues);
                    }
                    else
                    {
                        serverOnlyMatch ??= new OperationMatch(spec, relativePath, null, null, null, []);
                    }
                }

                firstPathMatch ??= serverPathMatch;
                firstServerMatch ??= serverOnlyMatch;
            }
        }

        return firstPathMatch ?? firstServerMatch;
    }

    private static IEnumerable<string> GetRelativePaths(ServerScope server, string[] requestUrls)
    {
        foreach (var url in requestUrls)
        {
            var pathStart = url.IndexOf('/', url.IndexOf("://", StringComparison.Ordinal) + 3, StringComparison.Ordinal);
            if (pathStart < 0)
            {
                pathStart = url.Length;
            }

            // the server URL must end at a path segment boundary
            for (var boundary = url.Length; boundary >= pathStart; boundary--)
            {
                if ((boundary == url.Length || url[boundary] == '/') && server.Regex.IsMatch(url.AsSpan(0, boundary)))
                {
                    var relativePath = url[boundary..];
                    yield return relativePath.Length == 0 ? "/" : relativePath;
                }
            }
        }
    }

    private static string InsertPort(Uri uri, string url)
    {
        var authority = uri.GetLeftPart(UriPartial.Authority);
        return string.Create(CultureInfo.InvariantCulture, $"{authority}:{uri.Port}{url[authority.Length..]}");
    }

    private static IEnumerable<(CompiledPath Path, Dictionary<string, string> PathValues)> FindPaths(ServerScope server, string relativePath)
    {
        // paths are ordered so that literal paths are preferred over templated paths
        // (e.g. /users/me over /users/{id}), and among templated paths, those with fewer parameters
        foreach (var path in server.Paths)
        {
            var m = path.Regex.Match(relativePath);
            if (!m.Success)
            {
                continue;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < path.ParameterNames.Count; i++)
            {
                // values are decoded after splitting arrays, so that encoded delimiters are kept in items
                values[path.ParameterNames[i]] = m.Groups[i + 1].Value;
            }
            yield return (path, values);
        }
    }

    private static void ValidateParameters(IHttpRequest request, OperationMatch match, List<OpenApiValidationIssue> issues)
    {
        var parameters = GetEffectiveParameters(match.PathItem!, match.Operation!);
        var query = ParseQueryString(new Uri(request.OriginalUrl).Query);

        var queryParameters = parameters
            .Where(p => p.In == ParameterLocation.Query && p.Name is not null)
            .ToArray();
        var knownQueryKeys = queryParameters
            .Select(p => new ObjectQueryKey(p.Name!, false))
            .Concat(queryParameters.SelectMany(GetObjectQueryKeys))
            .Concat(GetQueryApiKeyNames(match).Select(n => new ObjectQueryKey(n, false)))
            .ToArray();
        // exploded form dictionaries (e.g. owner=Alex) are sent as arbitrary keys,
        // so they consist of the query keys that aren't otherwise documented
        var dynamicQueryKeys = query.Keys
            .Where(name => !knownQueryKeys.Any(k => k.IsMatch(name)))
            .ToArray();

        foreach (var parameter in parameters)
        {
            if (parameter.Name is null || parameter.In is null)
            {
                continue;
            }

            List<string>? values = null;
            Func<string, string>? decode = null;
            switch (parameter.In)
            {
                case ParameterLocation.Path:
                    if (match.PathValues.TryGetValue(parameter.Name, out var pathValue))
                    {
                        values = [pathValue];
                        decode = Uri.UnescapeDataString;
                    }
                    break;
                case ParameterLocation.Query:
                    if (query.TryGetValue(parameter.Name, out var queryValues))
                    {
                        values = queryValues;
                        decode = Unescape;
                    }
                    else if (GetObjectQueryKeys(parameter).Any(k => query.Keys.Any(k.IsMatch)) ||
                        (dynamicQueryKeys.Length > 0 && IsExplodedFormDictionary(parameter)))
                    {
                        // values of deepObject (e.g. filter[name]=value) and exploded
                        // form object (e.g. name=value) parameters aren't validated
                        continue;
                    }
                    break;
                case ParameterLocation.Header:
                    if (_ignoredHeaderParameters.Contains(parameter.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var headerValues = request.Headers.GetAll(parameter.Name).Select(h => h.Value).ToList();
                    if (headerValues.Count > 0)
                    {
                        values = headerValues;
                    }
                    break;
                default:
                    // cookie and querystring parameters aren't validated
                    continue;
            }

            var locationName = parameter.In.Value.ToString().ToLowerInvariant();
            if (values is null)
            {
                if (parameter.Required)
                {
                    issues.Add(new()
                    {
                        Location = OpenApiValidationIssueLocation.Request,
                        Path = parameter.Name,
                        Part = locationName,
                        Rule = "parameter.required",
                        Message = $"Missing required {locationName} parameter '{parameter.Name}'"
                    });
                }
                continue;
            }

            ValidateParameterValue(parameter.Name, $"{locationName} parameter", values, parameter.Schema,
                parameter.Style ?? GetDefaultStyle(parameter.In.Value), parameter.Explode,
                OpenApiValidationIssueLocation.Request, issues, match.Spec, decode, locationName);
        }

        // unknown query parameters
        var hasQueryStringParameter = parameters.Any(p => p.In == ParameterLocation.QueryString);
        if (hasQueryStringParameter || queryParameters.Any(IsExplodedFormDictionary))
        {
            return;
        }

        foreach (var name in dynamicQueryKeys)
        {
            issues.Add(new()
            {
                Location = OpenApiValidationIssueLocation.Request,
                Path = name,
                Part = "query",
                Rule = "parameters",
                Message = $"Query parameter '{name}' isn't documented"
            });
        }
    }

    // API keys sent in the query string are documented by apiKey security schemes
    // applied to the operation (or by default, to the document) rather than by parameters
    private static IEnumerable<string> GetQueryApiKeyNames(OperationMatch match) =>
        (match.Operation!.Security ?? match.Spec.Security ?? [])
            .SelectMany(requirement => requirement.Keys)
            .Where(scheme => scheme.Type == SecuritySchemeType.ApiKey && scheme.In == ParameterLocation.Query && scheme.Name is not null)
            .Select(scheme => scheme.Name!);

    private static ParameterStyle GetDefaultStyle(ParameterLocation location) => location switch
    {
        ParameterLocation.Query or ParameterLocation.Cookie => ParameterStyle.Form,
        _ => ParameterStyle.Simple
    };

    private readonly record struct ObjectQueryKey(string Name, bool IsPrefix)
    {
        public bool IsMatch(string key) => IsPrefix
            ? key.StartsWith(Name, StringComparison.Ordinal)
            : string.Equals(key, Name, StringComparison.Ordinal);
    }

    // Query keys used to serialize object parameters: deepObject parameters
    // are sent as filter[name]=value and exploded form objects as name=value
    private static IEnumerable<ObjectQueryKey> GetObjectQueryKeys(IOpenApiParameter parameter)
    {
        if (parameter.Name is null)
        {
            return [];
        }

        if (parameter.Style == ParameterStyle.DeepObject)
        {
            return [new($"{parameter.Name}[", true)];
        }

        if (IsExplodedFormObject(parameter))
        {
            return OpenApiSchemaValidator.GetPropertyNames(parameter.Schema).Select(p => new ObjectQueryKey(p, false));
        }

        return [];
    }

    private static bool IsExplodedFormObject(IOpenApiParameter parameter)
    {
        var type = OpenApiSchemaValidator.GetEffectiveType(parameter.Schema);
        return parameter.In == ParameterLocation.Query &&
            (parameter.Style ?? ParameterStyle.Form) == ParameterStyle.Form && parameter.Explode &&
            type is not null && type.Value.HasFlag(JsonSchemaType.Object);
    }

    private static bool IsExplodedFormDictionary(IOpenApiParameter parameter) =>
        IsExplodedFormObject(parameter) && OpenApiSchemaValidator.AllowsDynamicProperties(parameter.Schema);

    /// <param name="decode">Function to decode <paramref name="values"/>, or null if they aren't encoded.</param>
    /// <param name="part">Part of the request with the parameter, or null for response headers.</param>
    private static void ValidateParameterValue(string name, string kind, List<string> values, IOpenApiSchema? schema,
        ParameterStyle style, bool explode, OpenApiValidationIssueLocation location, List<OpenApiValidationIssue> issues,
        LoadedSpec spec, Func<string, string>? decode = null, string? part = null)
    {
        if (schema is null || OpenApiSchemaValidator.GetEffectiveType(schema) == JsonSchemaType.Object)
        {
            return;
        }

        var direction = location == OpenApiValidationIssueLocation.Request
            ? SchemaValidationDirection.Request
            : SchemaValidationDirection.Response;
        // serialized values are ambiguous, e.g. a value might be valid as a string when
        // the schema allows multiple types, so the value is valid if any interpretation is.
        // Errors are reported for the most likely interpretation, which comes first
        List<SchemaValidationError>? errors = null;
        foreach (var candidate in OpenApiSchemaValidator.GetParameterValueCandidates(values, schema, name, style, explode, decode, direction, spec.StrictNullableEnums))
        {
            var candidateErrors = OpenApiSchemaValidator.Validate(candidate, schema, direction, name, spec.StrictNullableEnums, spec.DocumentUri);
            if (candidateErrors.Count == 0)
            {
                return;
            }
            errors ??= candidateErrors;
        }

        var displayValue = string.Join(",", decode is null ? values : values.Select(decode));
        foreach (var error in errors ?? [])
        {
            issues.Add(new()
            {
                Location = location,
                Path = error.Path,
                Part = part,
                JsonPointer = part is null ? null : ToJsonPointer(error.Path, name),
                Rule = part is null ? null : "parameter.schema",
                Message = $"Invalid {kind} value '{displayValue}': {error.Message}"
            });
        }
    }

    private static void ValidateRequestBody(IHttpRequest request, OpenApiOperation operation, List<OpenApiValidationIssue> issues, List<string> notes, LoadedSpec spec)
    {
        var requestBody = operation.RequestBody;
        var hasBody = request.Body.Length > 0;

        if (!hasBody)
        {
            if (requestBody?.Required == true && !request.HasBody)
            {
                issues.Add(new()
                {
                    Location = OpenApiValidationIssueLocation.Request,
                    Part = "body",
                    Rule = "requestBody.required",
                    Message = "Missing required request body"
                });
            }
            return;
        }

        if (requestBody is null)
        {
            issues.Add(new()
            {
                Location = OpenApiValidationIssueLocation.Request,
                Part = "body",
                Rule = "requestBody",
                Message = "Request body isn't documented for this operation"
            });
            return;
        }

        ValidateBody(request, requestBody.Content, OpenApiValidationIssueLocation.Request, issues, notes, spec);
    }

    private static void ValidateResponse(IHttpResponse response, OpenApiOperation operation, List<OpenApiValidationIssue> issues, List<string> notes, LoadedSpec spec)
    {
        var statusCode = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        var responses = operation.Responses;
        IOpenApiResponse? specResponse = null;
        if (responses is not null)
        {
            specResponse =
                responses.FirstOrDefault(r => r.Key == statusCode).Value ??
                responses.FirstOrDefault(r => string.Equals(r.Key, $"{statusCode[0]}XX", StringComparison.OrdinalIgnoreCase)).Value ??
                responses.FirstOrDefault(r => string.Equals(r.Key, "default", StringComparison.OrdinalIgnoreCase)).Value;
        }

        if (specResponse is null)
        {
            issues.Add(new()
            {
                Location = OpenApiValidationIssueLocation.Response,
                Message = $"Status code {statusCode} isn't documented for this operation"
            });
            return;
        }

        foreach (var (headerName, header) in specResponse.Headers ?? new Dictionary<string, IOpenApiHeader>())
        {
            if (string.Equals(headerName, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var values = response.Headers.GetAll(headerName).Select(h => h.Value).ToList();
            if (values.Count == 0)
            {
                if (header.Required)
                {
                    issues.Add(new()
                    {
                        Location = OpenApiValidationIssueLocation.Response,
                        Path = headerName,
                        Message = $"Missing required response header '{headerName}'"
                    });
                }
                continue;
            }

            ValidateParameterValue(headerName, "response header", values, header.Schema,
                header.Style ?? ParameterStyle.Simple, header.Explode,
                OpenApiValidationIssueLocation.Response, issues, spec);
        }

        // a body that the proxy didn't capture (e.g. a large streamed response) is
        // still validated for its content type
        if (response.Body.Length == 0 && response.IsBodyCaptured)
        {
            return;
        }

        if (specResponse.Content is not { Count: > 0 })
        {
            issues.Add(new()
            {
                Location = OpenApiValidationIssueLocation.Response,
                Message = $"Response body isn't documented for status code {statusCode}"
            });
            return;
        }

        ValidateBody(response, specResponse.Content, OpenApiValidationIssueLocation.Response, issues, notes, spec);
    }

    private static void ValidateBody(IHttpMessage message, IDictionary<string, IOpenApiMediaType>? content,
        OpenApiValidationIssueLocation location, List<OpenApiValidationIssue> issues, List<string> notes, LoadedSpec spec)
    {
        if (content is not { Count: > 0 })
        {
            return;
        }

        var locationName = location.ToString().ToLowerInvariant();
        var isRequest = location == OpenApiValidationIssueLocation.Request;
        var part = isRequest ? "body" : null;
        var contentType = GetMediaType(message.ContentType);
        if (contentType is null)
        {
            issues.Add(new()
            {
                Location = location,
                Part = part,
                Rule = isRequest ? "requestBody.content" : null,
                Message = $"The {locationName} has a body but no Content-Type header"
            });
            return;
        }

        var mediaType = FindMediaType(content, contentType);
        if (mediaType is null)
        {
            issues.Add(new()
            {
                Location = location,
                Part = part,
                Rule = isRequest ? "requestBody.content" : null,
                Message = $"Content type '{contentType}' isn't documented. Documented: {string.Join(", ", content.Keys)}"
            });
            return;
        }

        if (!IsJsonMediaType(contentType))
        {
            return;
        }

        if (!message.IsBodyCaptured)
        {
            notes.Add($"Skipped validating the {locationName} body because the proxy didn't capture it (streamed bodies larger than the inspection limit aren't retained)");
            return;
        }

        // validation runs inline while processing the response, so skip
        // large bodies to avoid stalling the proxy
        if (message.Body.Length > MaxBodySize)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"Skipped validating the {locationName} body because it's {message.Body.Length:N0} bytes, which exceeds the maximum of {MaxBodySize:N0} bytes"));
            return;
        }

        JsonDocument json;
        try
        {
            // BodyString decodes the body using the declared charset; UTF-8 bodies
            // are parsed as bytes, without the byte order mark which the parser rejects
            json = HasNonUtf8Charset(message.ContentType)
                ? JsonDocument.Parse(message.BodyString.TrimStart('\uFEFF'))
                : JsonDocument.Parse(message.Body.Span.StartsWith(Encoding.UTF8.Preamble)
                    ? message.Body[Encoding.UTF8.Preamble.Length..]
                    : message.Body);
        }
        catch (JsonException ex)
        {
            issues.Add(new()
            {
                Location = location,
                Part = part,
                Rule = isRequest ? "requestBody.content.schema" : null,
                Message = $"The {locationName} body isn't valid JSON: {ex.Message}"
            });
            return;
        }

        using (json)
        {
            var direction = location == OpenApiValidationIssueLocation.Request
                ? SchemaValidationDirection.Request
                : SchemaValidationDirection.Response;
            foreach (var error in OpenApiSchemaValidator.Validate(json.RootElement, mediaType.Schema, direction, strictNullableEnums: spec.StrictNullableEnums, documentUri: spec.DocumentUri))
            {
                issues.Add(new()
                {
                    Location = location,
                    Path = error.Path,
                    Part = part,
                    JsonPointer = isRequest ? ToJsonPointer(error.Path, "$") : null,
                    Rule = isRequest ? "requestBody.content.schema" : null,
                    Message = error.Message
                });
            }
        }
    }

    private static IOpenApiMediaType? FindMediaType(IDictionary<string, IOpenApiMediaType> content, string contentType)
    {
        var entries = content
            .Select(c => (MediaType: GetMediaType(c.Key) ?? c.Key, c.Value))
            .ToArray();

        var exact = entries.FirstOrDefault(c => string.Equals(c.MediaType, contentType, StringComparison.OrdinalIgnoreCase));
        if (exact.Value is not null)
        {
            return exact.Value;
        }

        var typeWildcard = $"{contentType.Split('/')[0]}/*";
        var wildcard = entries.FirstOrDefault(c => string.Equals(c.MediaType, typeWildcard, StringComparison.OrdinalIgnoreCase));
        if (wildcard.Value is not null)
        {
            return wildcard.Value;
        }

        return entries.FirstOrDefault(c => c.MediaType == "*/*").Value;
    }

    private static string? GetMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return null;
        }

        return contentType.Split(';')[0].Trim().ToLowerInvariant();
    }

    private static bool HasNonUtf8Charset(string? contentType)
    {
        var charset = contentType?.Split(';')
            .Select(p => p.Trim())
            .FirstOrDefault(p => p.StartsWith("charset=", StringComparison.OrdinalIgnoreCase))?["charset=".Length..]
            .Trim('"');
        return !string.IsNullOrEmpty(charset) &&
            !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase) &&
            !charset.Equals("utf8", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsJsonMediaType(string mediaType) =>
        mediaType == "application/json" ||
        mediaType.EndsWith("+json", StringComparison.Ordinal);

    private static List<IOpenApiParameter> GetEffectiveParameters(IOpenApiPathItem pathItem, OpenApiOperation operation)
    {
        var parameters = new List<IOpenApiParameter>();
        parameters.AddRange(pathItem.Parameters ?? []);

        // operation-level parameters override path-level parameters with the same name
        // and location; header names are case-insensitive
        foreach (var parameter in operation.Parameters ?? [])
        {
            var comparison = parameter.In == ParameterLocation.Header
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            _ = parameters.RemoveAll(p => p.In == parameter.In && string.Equals(p.Name, parameter.Name, comparison));
            parameters.Add(parameter);
        }

        return parameters;
    }

    internal static Dictionary<string, List<string>> ParseQueryString(string query)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
        {
            return result;
        }

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = pair.IndexOf('=', StringComparison.Ordinal);
            var name = Unescape(separatorIndex < 0 ? pair : pair[..separatorIndex]);
            // values are decoded after splitting arrays, so that encoded delimiters are kept in items
            var value = separatorIndex < 0 ? string.Empty : pair[(separatorIndex + 1)..];

            if (!result.TryGetValue(name, out var values))
            {
                values = [];
                result[name] = values;
            }
            values.Add(value);
        }

        return result;
    }

    internal static string Unescape(string value) =>
        Uri.UnescapeDataString(value.Replace('+', ' '));

    private static bool IsCorsPreflight(IHttpRequest request) =>
        string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase) &&
        request.Headers.Contains("Access-Control-Request-Method");

    private static bool IsSpecFile(string file)
    {
        var extension = Path.GetExtension(file);
        return extension.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".yml", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<LoadedSpec>> LoadSpecsAsync(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var specs = new List<LoadedSpec>();

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Logger.LogDebug("Loading OpenAPI spec from '{File}'...", file);
            OpenApiDocument? document;
            string? diagnostics;
            var strictNullableEnums = false;
            try
            {
                var fileContents = await File.ReadAllTextAsync(file, cancellationToken);
                fileContents = ProxyUtils.ReplaceVariables(fileContents, ProxyConfiguration.Env, v => $"{{{v}}}");

                var settings = new OpenApiReaderSettings();
                settings.AddYamlReader();
                var readResult = OpenApiDocument.Parse(fileContents, null, settings);
                document = readResult.Document;
                strictNullableEnums = readResult.Diagnostic?.SpecificationVersion >= OpenApiSpecVersion.OpenApi3_1;
                diagnostics = readResult.Diagnostic?.Errors is { Count: > 0 } errors
                    ? string.Join("; ", errors.Select(e => e.ToString()))
                    : null;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to load OpenAPI spec from '{File}'", file);
                continue;
            }

            if (document is null)
            {
                Logger.LogWarning("File '{File}' isn't a valid OpenAPI spec. Skipping. {Diagnostics}", file, diagnostics);
                continue;
            }

            if (diagnostics is not null)
            {
                // the spec was loaded, but parts of it might've been ignored
                Logger.LogWarning("OpenAPI spec '{File}' has errors and might not be validated completely: {Diagnostics}", file, diagnostics);
            }

            var servers = BuildServerScopes(document, file);
            if (servers.Count == 0)
            {
                Logger.LogWarning("OpenAPI spec '{File}' doesn't define any absolute server URLs. Skipping", file);
                continue;
            }

            specs.Add(new LoadedSpec(file, servers, strictNullableEnums, document.Security));
            Logger.LogInformation("Loaded OpenAPI spec '{File}'", file);
        }

        return specs;
    }

    private List<ServerScope> BuildServerScopes(OpenApiDocument document, string file)
    {
        // each operation is served from its effective servers: operation-level
        // servers override path-level servers, which override document-level servers
        var scopes = new Dictionary<string, (Regex Regex, Dictionary<string, CompiledPath> Paths)>(StringComparer.Ordinal);
        var skippedServers = new HashSet<string>(StringComparer.Ordinal);

        (Regex Regex, Dictionary<string, CompiledPath> Paths)? GetScope(OpenApiServer server)
        {
            var url = server.Url;
            if (string.IsNullOrWhiteSpace(url) || !url.Contains("://", StringComparison.Ordinal))
            {
                if (skippedServers.Add(url ?? string.Empty))
                {
                    Logger.LogDebug("Skipping server '{ServerUrl}' in '{File}' because it isn't an absolute URL", url, file);
                }
                return null;
            }

            // servers with the same URL can declare different variable values
            var regex = CompileServerUrl(url.TrimEnd('/'), server.Variables);
            var key = regex.ToString();
            if (!scopes.TryGetValue(key, out var scope))
            {
                scope = (regex, new(StringComparer.Ordinal));
                scopes[key] = scope;
            }
            return scope;
        }

        foreach (var (template, pathItem) in document.Paths ?? [])
        {
            var pathServers = pathItem.Servers is { Count: > 0 } ? pathItem.Servers : document.Servers ?? [];

            // register the path for its servers even if it has no operations
            // there, so that requests with undocumented methods are reported
            foreach (var server in pathServers)
            {
                if (GetScope(server) is { } scope)
                {
                    GetOrAddPath(scope.Paths, template, pathItem);
                }
            }

            foreach (var (method, operation) in pathItem.Operations ?? new Dictionary<HttpMethod, OpenApiOperation>())
            {
                var operationServers = operation.Servers is { Count: > 0 } ? operation.Servers : pathServers;
                foreach (var server in operationServers)
                {
                    if (GetScope(server) is { } scope)
                    {
                        GetOrAddPath(scope.Paths, template, pathItem).Operations[method] = operation;
                    }
                }
            }
        }

        // servers without paths still need to be matched so that requests
        // to undocumented paths are reported
        foreach (var server in document.Servers ?? [])
        {
            _ = GetScope(server);
        }

        return [.. scopes.Values.Select(s => new ServerScope(
            s.Regex,
            [.. s.Paths.Values.OrderBy(p => p.ParameterNames.Count)]))];
    }

    private static CompiledPath GetOrAddPath(Dictionary<string, CompiledPath> paths, string template, IOpenApiPathItem pathItem)
    {
        if (!paths.TryGetValue(template, out var path))
        {
            path = CompilePath(template, pathItem);
            paths[template] = path;
        }
        return path;
    }

    private static Regex CompileServerUrl(string url, IDictionary<string, OpenApiServerVariable>? variables)
    {
        // scheme and host are case-insensitive, but the base path is case-sensitive
        var authorityStart = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var pathStart = url.IndexOf('/', authorityStart, StringComparison.Ordinal);
        var origin = pathStart < 0 ? url : url[..pathStart];
        // request URLs omit default ports, e.g. https://api.contoso.com:443 -> https://api.contoso.com
        origin = Regex.Replace(origin, "^(?:(?<o>https://[^/]*):443|(?<o>http://[^/]*):80)$", "${o}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var basePath = pathStart < 0 ? string.Empty : url[pathStart..];

        // variables match their documented values, which can span multiple path
        // segments (e.g. api/v1), or any other value within a single segment
        string ToVariablePattern(string name)
        {
            var variable = variables?.TryGetValue(name, out var v) == true ? v : null;
            var documentedValues = (variable?.Enum ?? [])
                .Append(variable?.Default)
                .Where(value => !string.IsNullOrEmpty(value))
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(value => value!.Length)
                .Select(value => Regex.Escape(value!));
            return $"(?:{string.Join("|", documentedValues.Append("[^/]*"))})";
        }

        string ToPattern(string value) =>
            Regex.Replace(Regex.Escape(value), @"\\\{([^}]+)\}", m => ToVariablePattern(Regex.Unescape(m.Groups[1].Value)));

        // the server URL must match up to a path segment boundary, which the caller tries
        return new Regex($"^(?i:{ToPattern(origin)}){ToPattern(basePath)}$", RegexOptions.CultureInvariant);
    }

    private static CompiledPath CompilePath(string template, IOpenApiPathItem pathItem)
    {
        var parameterNames = new List<string>();
        var pattern = Regex.Replace(Regex.Escape(template), @"\\\{([^}]+)\}", m =>
        {
            parameterNames.Add(Regex.Unescape(m.Groups[1].Value));
            return "([^/]+)";
        });
        var regex = new Regex($"^{pattern}$", RegexOptions.CultureInvariant);
        return new CompiledPath(template, pathItem, regex, parameterNames, []);
    }

    private sealed record CompiledPath(
        string Template,
        IOpenApiPathItem PathItem,
        Regex Regex,
        List<string> ParameterNames,
        Dictionary<HttpMethod, OpenApiOperation> Operations);

    private sealed record ServerScope(Regex Regex, List<CompiledPath> Paths);

    // OAS 3.1 requires null to be listed in enums, unlike OAS 3.0 nullable enums
    private sealed record LoadedSpec(string FilePath, List<ServerScope> Servers, bool StrictNullableEnums, IList<OpenApiSecurityRequirement>? Security)
    {
        // used to resolve self-relative references, like 'pets.yaml#/components/schemas/Cat'
        public Uri DocumentUri { get; } = new(Path.GetFullPath(FilePath));
    }

    private sealed record OperationMatch(
        LoadedSpec Spec,
        string RelativePath,
        string? PathTemplate,
        IOpenApiPathItem? PathItem,
        OpenApiOperation? Operation,
        Dictionary<string, string> PathValues);

    private sealed record ValidationOutcome(OpenApiValidationResult? Result, IReadOnlyList<string> Notes);

    private sealed record RequestOutcome(OperationMatch? Match, List<OpenApiValidationIssue> Issues, List<string> Notes)
    {
        // reported as a violation before the request was sent
        public bool IsReported { get; set; }
        public bool IsRejected { get; set; }
    }
}
