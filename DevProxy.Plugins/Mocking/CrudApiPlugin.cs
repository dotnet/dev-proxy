// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Specialized;
using System.IdentityModel.Tokens.Jwt;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Web;

namespace DevProxy.Plugins.Mocking;

public enum CrudApiActionType
{
    Create,
    GetAll,
    GetOne,
    GetMany,
    Merge,
    Update,
    Delete
}

public enum CrudApiAuthType
{
    None,
    Entra,
    ApiKey
}

public sealed class CrudApiEntraAuth
{
    public string Audience { get; set; } = string.Empty;
    public string Issuer { get; set; } = string.Empty;
    public IEnumerable<string> Roles { get; set; } = [];
    public IEnumerable<string> Scopes { get; set; } = [];
    public bool ValidateLifetime { get; set; }
    public bool ValidateSigningKey { get; set; }
}

public sealed class CrudApiApiKeyAuth
{
    public string ApiKey { get; set; } = string.Empty;
    public string? HeaderName { get; set; }
    public string? QueryParameterName { get; set; }
}

public sealed class CrudApiAction
{
    [System.Text.Json.Serialization.JsonConverter(typeof(JsonStringEnumConverter))]
    public CrudApiActionType Action { get; set; } = CrudApiActionType.GetAll;
    [System.Text.Json.Serialization.JsonConverter(typeof(JsonStringEnumConverter))]
    public CrudApiAuthType Auth { get; set; } = CrudApiAuthType.None;
    public CrudApiEntraAuth? EntraAuthConfig { get; set; }
    public string? Method { get; set; }
    public string Query { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
}

internal enum CrudApiUpdateResponse
{
    NoContent,
    Resource
}

internal enum CrudApiPaginationStyle
{
    Link
}

internal sealed class CrudApiPagination
{
    public string PageParam { get; set; } = "page";
    public int PageSize { get; set; } = 30;
    public string PerPageParam { get; set; } = "per_page";
    [System.Text.Json.Serialization.JsonConverter(typeof(JsonStringEnumConverter))]
    public CrudApiPaginationStyle Style { get; set; } = CrudApiPaginationStyle.Link;
}

internal sealed class CrudApiUpdateRule
{
    public IReadOnlyDictionary<string, System.Text.Json.JsonElement> Set { get; set; } = new Dictionary<string, System.Text.Json.JsonElement>();
    public IReadOnlyDictionary<string, System.Text.Json.JsonElement>? When { get; set; }
}

public sealed class CrudApiConfiguration
{
    public IEnumerable<CrudApiAction> Actions { get; set; } = [];
    public CrudApiApiKeyAuth? ApiKeyAuthConfig { get; set; }
    public string ApiFile { get; set; } = "api.json";
    [System.Text.Json.Serialization.JsonConverter(typeof(JsonStringEnumConverter))]
    public CrudApiAuthType Auth { get; set; } = CrudApiAuthType.None;
    public string BaseUrl { get; set; } = string.Empty;
    public string DataFile { get; set; } = string.Empty;
    [JsonPropertyName("enableCors")]
    public bool EnableCORS { get; set; } = true;
    public CrudApiEntraAuth? EntraAuthConfig { get; set; }
    // Loaded from the API file, which is the only place where resource rules can be defined
    internal CrudApiResourceOptions Resource { get; set; } = new();
}

/// <summary>
/// Rules that describe how the resource behaves on create, update and read.
/// Defined at the root of the API definition file.
/// </summary>
internal sealed class CrudApiResourceOptions
{
    public IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Defaults { get; set; }
    public IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Errors { get; set; }
    public IReadOnlyDictionary<string, string>? Generated { get; set; }
    public bool LocationHeader { get; set; }
    public CrudApiPagination? Pagination { get; set; }
    public IEnumerable<string> Required { get; set; } = [];
    [System.Text.Json.Serialization.JsonConverter(typeof(JsonStringEnumConverter))]
    public CrudApiUpdateResponse UpdateResponse { get; set; } = CrudApiUpdateResponse.NoContent;
    public IEnumerable<CrudApiUpdateRule> UpdateRules { get; set; } = [];
    public int ValidationErrorStatus { get; set; } = 422;
}

public sealed class CrudApiPlugin(
    HttpClient httpClient,
    ILogger<CrudApiPlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection pluginConfigurationSection) :
    BasePlugin<CrudApiConfiguration>(
        httpClient,
        logger,
        urlsToWatch,
        proxyConfiguration,
        pluginConfigurationSection)
{
    private CrudApiDefinitionLoader? _definitionLoader;
    private CrudApiDataLoader? _dataLoader;
    private JArray? _data;
    private OpenIdConnectConfiguration? _openIdConnectConfiguration;
    private readonly Lock _dataLock = new();

    public override string Name => nameof(CrudApiPlugin);

    public override async Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);

        await base.InitializeAsync(e, cancellationToken);

        Configuration.ApiFile = ProxyUtils.GetFullPath(Configuration.ApiFile, ProxyConfiguration.ConfigFile);

        _definitionLoader = ActivatorUtilities.CreateInstance<CrudApiDefinitionLoader>(e.ServiceProvider, Configuration);
        await _definitionLoader.InitFileWatcherAsync(cancellationToken);

        if (Configuration.Auth == CrudApiAuthType.Entra &&
            Configuration.EntraAuthConfig is null)
        {
            Logger.LogError("Entra auth is enabled but no configuration is provided. API will work anonymously.");
            Configuration.Auth = CrudApiAuthType.None;
        }

        if (Configuration.Auth == CrudApiAuthType.ApiKey &&
            Configuration.ApiKeyAuthConfig is null)
        {
            Logger.LogError("API Key auth is enabled but no configuration is provided. API will work anonymously.");
            Configuration.Auth = CrudApiAuthType.None;
        }

        if (Configuration.Auth == CrudApiAuthType.ApiKey &&
            Configuration.ApiKeyAuthConfig is not null &&
            string.IsNullOrEmpty(Configuration.ApiKeyAuthConfig.ApiKey))
        {
            Logger.LogError("API Key auth is enabled but no API key is configured. API will work anonymously.");
            Configuration.Auth = CrudApiAuthType.None;
        }

        if (!ProxyUtils.MatchesUrlToWatch(UrlsToWatch, Configuration.BaseUrl, true))
        {
            Logger.LogWarning(
                "The base URL of the API {BaseUrl} does not match any URL to watch. The {Plugin} plugin will be disabled. To enable it, add {Url}* to the list of URLs to watch and restart Dev Proxy.",
                Configuration.BaseUrl,
                Name,
                Configuration.BaseUrl
            );
            Enabled = false;
            return;
        }

        _dataLoader = ActivatorUtilities.CreateInstance<CrudApiDataLoader>(
            e.ServiceProvider,
            Configuration,
            (Action<JArray?>)(data =>
            {
                lock (_dataLock)
                {
                    _data = data;
                }
            })
        );
        await _dataLoader.InitFileWatcherAsync(cancellationToken);

        await SetupOpenIdConnectConfigurationAsync();
    }

    public override Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(BeforeRequestAsync));

        ArgumentNullException.ThrowIfNull(e);

        var request = e.ProxySession.Request;
        var state = e.ResponseState;

        if (!e.HasRequestUrlMatch(UrlsToWatch))
        {
            Logger.LogRequest("URL not matched", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }
        if (e.ResponseState.HasBeenSet)
        {
            Logger.LogRequest("Response already set", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }

        if (IsCORSPreflightRequest(request) && Configuration.EnableCORS)
        {
            SendEmptyResponse(HttpStatusCode.NoContent, e.ProxySession);
            Logger.LogRequest("CORS preflight request", MessageType.Mocked, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }

        if (!AuthorizeRequest(e))
        {
            SendUnauthorizedResponse(e.ProxySession);
            state.HasBeenSet = true;
            return Task.CompletedTask;
        }

        var actionAndParams = GetMatchingActionHandler(request);
        if (actionAndParams is not null)
        {
            if (!AuthorizeRequest(e, actionAndParams.Value.action))
            {
                SendUnauthorizedResponse(e.ProxySession);
                state.HasBeenSet = true;
                return Task.CompletedTask;
            }

            actionAndParams.Value.handler(e, actionAndParams.Value.action, actionAndParams.Value.parameters);
            state.HasBeenSet = true;
        }
        else
        {
            Logger.LogRequest("Did not match any action", MessageType.Skipped, new LoggingContext(e.ProxySession));
        }

        Logger.LogTrace("Left {Name}", nameof(BeforeRequestAsync));
        return Task.CompletedTask;
    }

    private async Task SetupOpenIdConnectConfigurationAsync()
    {
        try
        {
            var retriever = new OpenIdConnectConfigurationRetriever();
            var configurationManager = new ConfigurationManager<OpenIdConnectConfiguration>("https://login.microsoftonline.com/organizations/v2.0/.well-known/openid-configuration", retriever);
            _openIdConnectConfiguration = await configurationManager.GetConfigurationAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An error has occurred while loading OpenIdConnectConfiguration");
        }
    }

    private (Action<ProxyRequestArgs, CrudApiAction, IDictionary<string, string>> handler, CrudApiAction action, IDictionary<string, string> parameters)? GetMatchingActionHandler(IHttpRequest request)
    {
        if (Configuration.Actions is null ||
            !Configuration.Actions.Any())
        {
            return null;
        }

        var requestPath = request.RequestUri.GetLeftPart(UriPartial.Path);
        var requestQuery = HttpUtility.ParseQueryString(request.RequestUri.Query.TrimStart('?'));

        Dictionary<string, string> parameters = [];
        var action = Configuration.Actions.FirstOrDefault(candidate =>
        {
            if (TryMatchAction(request, requestPath, requestQuery, candidate, out var candidateParameters))
            {
                parameters = candidateParameters;
                return true;
            }

            return false;
        });

        if (action is null)
        {
            return null;
        }

        return (handler: action.Action switch
        {
            CrudApiActionType.Create => Create,
            CrudApiActionType.GetAll => GetAll,
            CrudApiActionType.GetOne => GetOne,
            CrudApiActionType.GetMany => GetMany,
            CrudApiActionType.Merge => Merge,
            CrudApiActionType.Update => Update,
            CrudApiActionType.Delete => Delete,
            _ => throw new NotImplementedException()
        }, action, parameters);
    }

    private bool TryMatchAction(IHttpRequest request, string requestPath, NameValueCollection requestQuery, CrudApiAction action, out Dictionary<string, string> parameters)
    {
        parameters = [];

        if (action.Method != request.Method)
        {
            return false;
        }

        var actionUrl = action.Url;
        string actionPath;
        string? actionQuery = null;
        var queryIndex = actionUrl.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex >= 0)
        {
            actionPath = actionUrl[..queryIndex];
            actionQuery = actionUrl[(queryIndex + 1)..];
        }
        else
        {
            actionPath = actionUrl;
        }

        var absoluteActionPath = (Configuration.BaseUrl + actionPath).Replace("//", "/", 8);

        if (!TryMatchPath(absoluteActionPath, requestPath, parameters))
        {
            return false;
        }

        if (string.IsNullOrEmpty(actionQuery))
        {
            return true;
        }

        var actionQueryParams = HttpUtility.ParseQueryString(actionQuery);
        foreach (var key in actionQueryParams.AllKeys)
        {
            if (key is null)
            {
                continue;
            }

            var actionValues = actionQueryParams.GetValues(key) ?? [];
            var requestValues = requestQuery.GetValues(key);

            if (requestValues is null || requestValues.Length < actionValues.Length)
            {
                return false;
            }

            for (var i = 0; i < actionValues.Length; i++)
            {
                var paramMatch = Regex.Match(actionValues[i], "^{([^}]+)}$");
                if (paramMatch.Success)
                {
                    parameters[paramMatch.Groups[1].Value.Replace('-', '_')] = requestValues[i] ?? string.Empty;
                }
                else if (!requestValues.Contains(actionValues[i], StringComparer.Ordinal))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryMatchPath(string actionPath, string requestPath, Dictionary<string, string> parameters)
    {
        if (actionPath == requestPath)
        {
            return true;
        }

        if (!actionPath.Contains('{', StringComparison.Ordinal))
        {
            return false;
        }

        var pattern = Regex.Replace(
            Regex.Escape(actionPath).Replace("\\{", "{", StringComparison.Ordinal),
            "({[^}]+})",
            m => $"(?<{m.Value.Trim('{', '}').Replace('-', '_')}>[^/&]+)");
        var match = Regex.Match(requestPath, $"^{pattern}$");
        if (!match.Success)
        {
            return false;
        }

        foreach (var groupName in match.Groups.Keys)
        {
            if (groupName == "0")
            {
                continue;
            }
            parameters[groupName] = Uri.UnescapeDataString(match.Groups[groupName].Value);
        }

        return true;
    }

    private void AddCORSHeaders(IHttpRequest request, List<HttpHeader> headers)
    {
        var origin = request.Headers.FirstOrDefault(h => h.Name.Equals("Origin", StringComparison.OrdinalIgnoreCase))?.Value;
        if (string.IsNullOrEmpty(origin))
        {
            return;
        }

        headers.Add(new HttpHeader("access-control-allow-origin", origin));

        var allowHeaders = new List<string> { "content-type" };

        if (Configuration.EntraAuthConfig is not null ||
            Configuration.Actions.Any(a => a.Auth == CrudApiAuthType.Entra))
        {
            allowHeaders.Add("authorization");
        }

        if (Configuration.ApiKeyAuthConfig is not null &&
            !string.IsNullOrEmpty(Configuration.ApiKeyAuthConfig.HeaderName))
        {
            if (!allowHeaders.Contains(Configuration.ApiKeyAuthConfig.HeaderName, StringComparer.OrdinalIgnoreCase))
            {
                allowHeaders.Add(Configuration.ApiKeyAuthConfig.HeaderName);
            }
        }

        headers.Add(new HttpHeader("access-control-allow-headers", string.Join(", ", allowHeaders)));

        var methods = string.Join(", ", Configuration.Actions
            .Where(a => a.Method is not null)
            .Select(a => a.Method)
            .Distinct());

        headers.Add(new HttpHeader("access-control-allow-methods", methods));

        var exposeHeaders = new List<string>();
        if (Configuration.Resource.LocationHeader)
        {
            exposeHeaders.Add("location");
        }
        if (Configuration.Resource.Pagination is not null)
        {
            exposeHeaders.Add("link");
        }
        if (exposeHeaders.Count > 0)
        {
            headers.Add(new HttpHeader("access-control-expose-headers", string.Join(", ", exposeHeaders)));
        }
    }

    private bool AuthorizeRequest(ProxyRequestArgs e, CrudApiAction? action = null)
    {
        var authType = action is null ? Configuration.Auth : action.Auth;

        if (authType == CrudApiAuthType.None)
        {
            if (action is null)
            {
                Logger.LogDebug("No auth is required for this API.");
            }
            return true;
        }

        if (authType == CrudApiAuthType.ApiKey)
        {
            return AuthorizeApiKeyRequest(e);
        }

        return AuthorizeEntraRequest(e, action);
    }

    private bool AuthorizeApiKeyRequest(ProxyRequestArgs e)
    {
        var apiKeyAuthConfig = Configuration.ApiKeyAuthConfig;

        Debug.Assert(apiKeyAuthConfig is not null, "ApiKeyAuthConfig is null when API key auth is required.");

        // Check header
        if (!string.IsNullOrEmpty(apiKeyAuthConfig.HeaderName))
        {
            var headerValue = e.ProxySession.Request.Headers
                .FirstOrDefault(h => h.Name.Equals(apiKeyAuthConfig.HeaderName, StringComparison.OrdinalIgnoreCase))?.Value;

            if (!string.IsNullOrEmpty(headerValue) && headerValue == apiKeyAuthConfig.ApiKey)
            {
                return true;
            }
        }

        // Check query parameter
        if (!string.IsNullOrEmpty(apiKeyAuthConfig.QueryParameterName))
        {
            var requestUrl = e.ProxySession.Request.RequestUri;
            var queryString = requestUrl.Query;
            if (!string.IsNullOrEmpty(queryString))
            {
                var queryParams = System.Web.HttpUtility.ParseQueryString(queryString);
                var queryValue = queryParams[apiKeyAuthConfig.QueryParameterName];
                if (!string.IsNullOrEmpty(queryValue) && queryValue == apiKeyAuthConfig.ApiKey)
                {
                    return true;
                }
            }
        }

        Logger.LogRequest("401 Unauthorized. The specified API key is not valid.", MessageType.Failed, new LoggingContext(e.ProxySession));
        return false;
    }

    private bool AuthorizeEntraRequest(ProxyRequestArgs e, CrudApiAction? action = null)
    {
        var authConfig = action is null ? Configuration.EntraAuthConfig : action.EntraAuthConfig;

        Debug.Assert(authConfig is not null, "EntraAuthConfig is null when auth is required.");

        var token = e.ProxySession.Request.Headers.FirstOrDefault(h => h.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))?.Value;
        // is there a token
        if (string.IsNullOrEmpty(token))
        {
            Logger.LogRequest("401 Unauthorized. No token found on the request.", MessageType.Failed, new LoggingContext(e.ProxySession));
            return false;
        }

        // does the token has a valid format
        var tokenHeaderParts = token.Split(' ');
        if (tokenHeaderParts.Length != 2 || tokenHeaderParts[0] != "Bearer")
        {
            Logger.LogRequest("401 Unauthorized. The specified token is not a valid Bearer token.", MessageType.Failed, new LoggingContext(e.ProxySession));
            return false;
        }

        var handler = new JwtSecurityTokenHandler();
        var validationParameters = new TokenValidationParameters
        {
            IssuerSigningKeys = _openIdConnectConfiguration?.SigningKeys,
            ValidateIssuer = !string.IsNullOrEmpty(authConfig.Issuer),
            ValidIssuer = authConfig.Issuer,
            ValidateAudience = !string.IsNullOrEmpty(authConfig.Audience),
            ValidAudience = authConfig.Audience,
            ValidateLifetime = authConfig.ValidateLifetime,
            ValidateIssuerSigningKey = authConfig.ValidateSigningKey
        };
        if (!authConfig.ValidateSigningKey)
        {
            // suppress token validation
            validationParameters.SignatureValidator = delegate (string token, TokenValidationParameters parameters)
            {
                var jwt = new JwtSecurityToken(token);
                return jwt;
            };
        }

        try
        {
            var claimsPrincipal = handler.ValidateToken(tokenHeaderParts[1], validationParameters, out _);

            // does the token has valid roles/scopes
            if (authConfig.Roles.Any())
            {
                var rolesFromTheToken = string.Join(' ', claimsPrincipal.Claims
                    .Where(c => c.Type == ClaimTypes.Role)
                    .Select(c => c.Value));

                if (!authConfig.Roles.Any(r => HasPermission(r, rolesFromTheToken)))
                {
                    var rolesRequired = string.Join(", ", authConfig.Roles);

                    Logger.LogRequest($"401 Unauthorized. The specified token does not have the necessary role(s). Required one of: {rolesRequired}, found: {rolesFromTheToken}", MessageType.Failed, new LoggingContext(e.ProxySession));
                    return false;
                }

                return true;
            }
            if (authConfig.Scopes.Any())
            {
                var scopesFromTheToken = string.Join(' ', claimsPrincipal.Claims
                    .Where(c => c.Type == "http://schemas.microsoft.com/identity/claims/scope")
                    .Select(c => c.Value));

                if (!authConfig.Scopes.Any(s => HasPermission(s, scopesFromTheToken)))
                {
                    var scopesRequired = string.Join(", ", authConfig.Scopes);

                    Logger.LogRequest($"401 Unauthorized. The specified token does not have the necessary scope(s). Required one of: {scopesRequired}, found: {scopesFromTheToken}", MessageType.Failed, new LoggingContext(e.ProxySession));
                    return false;
                }

                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.LogRequest($"401 Unauthorized. The specified token is not valid: {ex.Message}", MessageType.Failed, new LoggingContext(e.ProxySession));
            return false;
        }

        return true;
    }

    private void SendUnauthorizedResponse(IProxySession session) =>
        SendErrorResponse(HttpStatusCode.Unauthorized, "Unauthorized", null, session);

    private void SendNotFoundResponse(IProxySession session) =>
        SendErrorResponse(HttpStatusCode.NotFound, "Not found", null, session);

    private void SendErrorResponse(HttpStatusCode statusCode, string message, IDictionary<string, string>? placeholders, IProxySession session)
    {
        string body;
        if (Configuration.Resource.Errors is not null &&
            Configuration.Resource.Errors.TryGetValue(((int)statusCode).ToString(CultureInfo.InvariantCulture), out var template))
        {
            var token = CrudApiResourceRules.ToJToken(template);
            var values = new Dictionary<string, string>(placeholders ?? new Dictionary<string, string>(), StringComparer.Ordinal)
            {
                ["message"] = message
            };
            ReplacePlaceholders(token, values);
            body = JsonConvert.SerializeObject(token, Formatting.Indented);
        }
        else
        {
            body = System.Text.Json.JsonSerializer.Serialize(new { error = new { message } }, ProxyUtils.JsonSerializerOptions);
        }
        SendJsonResponse(body, statusCode, session);
    }

    private static void ReplacePlaceholders(JToken token, IDictionary<string, string> placeholders)
    {
        foreach (var value in (token is JContainer container ? container.DescendantsAndSelf() : [token]).OfType<JValue>().Where(v => v.Type == JTokenType.String).ToArray())
        {
            var s = value.Value<string>()!;
            foreach (var (name, replacement) in placeholders)
            {
                s = s.Replace($"{{{name}}}", replacement, StringComparison.Ordinal);
            }
            value.Value = s;
        }
    }

    private void SendEmptyResponse(HttpStatusCode statusCode, IProxySession session)
    {
        var headers = new List<HttpHeader>();
        AddCORSHeaders(session.Request, headers);
        session.Respond("", statusCode, headers);
    }

    private void SendJsonResponse(string body, HttpStatusCode statusCode, IProxySession session, IEnumerable<HttpHeader>? additionalHeaders = null)
    {
        var headers = new List<HttpHeader> {
            new("content-type", "application/json; charset=utf-8")
        };
        if (additionalHeaders is not null)
        {
            headers.AddRange(additionalHeaders);
        }
        AddCORSHeaders(session.Request, headers);
        session.Respond(body, statusCode, headers);
    }

    private void SendItems(ProxyRequestArgs e, Func<IEnumerable<JToken>?> selectItems)
    {
        var pagination = Configuration.Resource.Pagination;
        string body;
        string? linkHeader = null;
        lock (_dataLock)
        {
            var items = selectItems();
            if (pagination is null)
            {
                body = JsonConvert.SerializeObject(items, Formatting.Indented);
            }
            else
            {
                var allItems = items?.ToArray() ?? [];
                var requestUri = e.ProxySession.Request.RequestUri;
                var (page, perPage) = CrudApiResourceRules.GetPage(requestUri, pagination);
                var pageItems = allItems.Skip((int)Math.Min((long)(page - 1) * perPage, int.MaxValue)).Take(perPage);
                linkHeader = CrudApiResourceRules.BuildLinkHeader(requestUri, pagination, page, perPage, allItems.Length);
                body = JsonConvert.SerializeObject(pageItems, Formatting.Indented);
            }
        }

        SendJsonResponse(body, HttpStatusCode.OK, e.ProxySession, linkHeader is null ? null : [new("link", linkHeader)]);
    }

    private void GetAll(ProxyRequestArgs e, CrudApiAction action, IDictionary<string, string> parameters)
    {
        SendItems(e, () => _data);
        Logger.LogRequest($"200 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
    }

    private void GetOne(ProxyRequestArgs e, CrudApiAction action, IDictionary<string, string> parameters)
    {
        try
        {
            string? body = null;
            lock (_dataLock)
            {
                if (TryResolveQuery(action.Query, parameters, out var query) &&
                    SelectTokenSafe(query) is JToken item)
                {
                    body = JsonConvert.SerializeObject(item, Formatting.Indented);
                }
            }

            if (body is null)
            {
                SendNotFoundResponse(e.ProxySession);
                Logger.LogRequest($"404 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
                return;
            }

            SendJsonResponse(body, HttpStatusCode.OK, e.ProxySession);
            Logger.LogRequest($"200 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
        }
        catch (Exception ex)
        {
            SendJsonResponse(JsonConvert.SerializeObject(ex, Formatting.Indented), HttpStatusCode.InternalServerError, e.ProxySession);
            Logger.LogRequest($"500 {action.Url}", MessageType.Failed, new LoggingContext(e.ProxySession));
        }
    }

    private void GetMany(ProxyRequestArgs e, CrudApiAction action, IDictionary<string, string> parameters)
    {
        try
        {
            if (!TryResolveQuery(action.Query, parameters, out var query))
            {
                SendJsonResponse("[]", HttpStatusCode.OK, e.ProxySession);
                Logger.LogRequest($"200 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
                return;
            }
            SendItems(e, () => SelectTokensSafe(query));
            Logger.LogRequest($"200 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
        }
        catch (Exception ex)
        {
            SendJsonResponse(JsonConvert.SerializeObject(ex, Formatting.Indented), HttpStatusCode.InternalServerError, e.ProxySession);
            Logger.LogRequest($"500 {action.Url}", MessageType.Failed, new LoggingContext(e.ProxySession));
        }
    }

    private void Create(ProxyRequestArgs e, CrudApiAction action, IDictionary<string, string> parameters)
    {
        try
        {
            var data = JObject.Parse(e.ProxySession.Request.BodyString);
            if (!ValidateRequired(e, action, data))
            {
                return;
            }

            List<HttpHeader>? headers = null;
            string body;
            lock (_dataLock)
            {
                CrudApiResourceRules.ApplyDefaults(data, Configuration.Resource.Defaults, _data);
                CrudApiResourceRules.ApplyGenerated(data, Configuration.Resource.Generated, _data);
                _data?.Add(data);

                if (Configuration.Resource.LocationHeader && GetItemUrl(data, parameters) is string location)
                {
                    headers = [new("location", location)];
                }
                body = JsonConvert.SerializeObject(data, Formatting.Indented);
            }

            SendJsonResponse(body, HttpStatusCode.Created, e.ProxySession, headers);
            Logger.LogRequest($"201 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
        }
        catch (Exception ex)
        {
            SendJsonResponse(JsonConvert.SerializeObject(ex, Formatting.Indented), HttpStatusCode.InternalServerError, e.ProxySession);
            Logger.LogRequest($"500 {action.Url}", MessageType.Failed, new LoggingContext(e.ProxySession));
        }
    }

    private void Merge(ProxyRequestArgs e, CrudApiAction action, IDictionary<string, string> parameters)
    {
        try
        {
            JToken? response = null;
            lock (_dataLock)
            {
                if (TryResolveQuery(action.Query, parameters, out var query) &&
                    SelectTokenSafe(query) is JToken item)
                {
                    var update = JObject.Parse(e.ProxySession.Request.BodyString);
                    if (item is JObject existing)
                    {
                        var before = (JObject)existing.DeepClone();
                        CrudApiResourceRules.PreserveGenerated(update, existing, Configuration.Resource.Generated);
                        existing.Merge(update);
                        CrudApiResourceRules.ApplyUpdateRules(existing, before, Configuration.Resource.UpdateRules, _data);
                    }
                    else
                    {
                        ((JContainer)item).Merge(update);
                    }
                    response = item.DeepClone();
                }
            }

            if (response is null)
            {
                SendNotFoundResponse(e.ProxySession);
                Logger.LogRequest($"404 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
                return;
            }
            SendUpdateResponse(e, action, response);
        }
        catch (Exception ex)
        {
            SendJsonResponse(JsonConvert.SerializeObject(ex, Formatting.Indented), HttpStatusCode.InternalServerError, e.ProxySession);
            Logger.LogRequest($"500 {action.Url}", MessageType.Failed, new LoggingContext(e.ProxySession));
        }
    }

    private void Update(ProxyRequestArgs e, CrudApiAction action, IDictionary<string, string> parameters)
    {
        try
        {
            JToken? response = null;
            lock (_dataLock)
            {
                if (TryResolveQuery(action.Query, parameters, out var query) &&
                    SelectTokenSafe(query) is JToken item)
                {
                    var update = JObject.Parse(e.ProxySession.Request.BodyString);
                    if (!ValidateRequired(e, action, update))
                    {
                        return;
                    }
                    if (item is JObject existing)
                    {
                        CrudApiResourceRules.PreserveGenerated(update, existing, Configuration.Resource.Generated);
                        CrudApiResourceRules.ApplyDefaults(update, Configuration.Resource.Defaults, _data);
                        CrudApiResourceRules.ApplyUpdateRules(update, existing, Configuration.Resource.UpdateRules, _data);
                    }
                    item.Replace(update);
                    response = update.DeepClone();
                }
            }

            if (response is null)
            {
                SendNotFoundResponse(e.ProxySession);
                Logger.LogRequest($"404 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
                return;
            }
            SendUpdateResponse(e, action, response);
        }
        catch (Exception ex)
        {
            SendJsonResponse(JsonConvert.SerializeObject(ex, Formatting.Indented), HttpStatusCode.InternalServerError, e.ProxySession);
            Logger.LogRequest($"500 {action.Url}", MessageType.Failed, new LoggingContext(e.ProxySession));
        }
    }

    private void SendUpdateResponse(ProxyRequestArgs e, CrudApiAction action, JToken item)
    {
        if (Configuration.Resource.UpdateResponse == CrudApiUpdateResponse.Resource)
        {
            SendJsonResponse(JsonConvert.SerializeObject(item, Formatting.Indented), HttpStatusCode.OK, e.ProxySession);
            Logger.LogRequest($"200 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
            return;
        }

        SendEmptyResponse(HttpStatusCode.NoContent, e.ProxySession);
        Logger.LogRequest($"204 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
    }

    private bool ValidateRequired(ProxyRequestArgs e, CrudApiAction action, JObject item)
    {
        var missing = CrudApiResourceRules.GetMissingRequired(item, Configuration.Resource.Required);
        if (missing.Length == 0)
        {
            return true;
        }

        var fields = string.Join(", ", missing);
        SendErrorResponse(
            (HttpStatusCode)Configuration.Resource.ValidationErrorStatus,
            $"Missing required properties: {fields}",
            new Dictionary<string, string>
            {
                ["field"] = missing[0],
                ["fields"] = fields
            },
            e.ProxySession);
        Logger.LogRequest($"{Configuration.Resource.ValidationErrorStatus} {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
        return false;
    }

    /// <summary>
    /// Builds the absolute URL of an item from the base URL and the first getOne action,
    /// filling URL parameters from the request's route parameters and the item's properties.
    /// A parameter maps to the property that the getOne query compares it with
    /// (for example <c>@.id == {customer-id}</c>) or to the property with the same name.
    /// </summary>
    private string? GetItemUrl(JObject item, IDictionary<string, string> parameters)
    {
        var getOne = Configuration.Actions.FirstOrDefault(a => a.Action == CrudApiActionType.GetOne);
        if (getOne is null)
        {
            Logger.LogWarning("Can't build the Location header because the API doesn't define a getOne action");
            return null;
        }

        var propertiesByParameter = Regex.Matches(getOne.Query, @"@\.([A-Za-z_$][\w$-]*)\s*==\s*'?{([^}]+)}")
            .GroupBy(m => m.Groups[2].Value, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Groups[1].Value, StringComparer.Ordinal);

        var unresolved = false;
        var url = Regex.Replace(Configuration.BaseUrl + getOne.Url, "{([^}]+)}", m =>
        {
            var name = m.Groups[1].Value;
            // the stored item is authoritative for query-mapped properties, because generated values replace request values
            if (propertiesByParameter.TryGetValue(name, out var mappedProperty) && item[mappedProperty] is JValue { Value: not null } mappedValue)
            {
                return Uri.EscapeDataString(Convert.ToString(mappedValue.Value, CultureInfo.InvariantCulture) ?? string.Empty);
            }
            if (parameters.TryGetValue(name.Replace('-', '_'), out var value))
            {
                return Uri.EscapeDataString(value);
            }
            if (item[name] is JValue { Value: not null } itemValue)
            {
                return Uri.EscapeDataString(Convert.ToString(itemValue.Value, CultureInfo.InvariantCulture) ?? string.Empty);
            }
            unresolved = true;
            return m.Value;
        });

        if (unresolved)
        {
            Logger.LogWarning("Can't build the Location header because not all parameters in {Url} could be resolved", Configuration.BaseUrl + getOne.Url);
            return null;
        }

        var queryIndex = url.IndexOf('?', StringComparison.Ordinal);
        var path = queryIndex >= 0 ? url[..queryIndex] : url;
        var queryString = queryIndex >= 0 ? url[queryIndex..] : string.Empty;
        return path.Replace("//", "/", 8) + queryString;
    }

    private void Delete(ProxyRequestArgs e, CrudApiAction action, IDictionary<string, string> parameters)
    {
        try
        {
            JToken? item = null;
            lock (_dataLock)
            {
                if (TryResolveQuery(action.Query, parameters, out var query))
                {
                    item = SelectTokenSafe(query);
                    item?.Remove();
                }
            }

            if (item is null)
            {
                SendNotFoundResponse(e.ProxySession);
                Logger.LogRequest($"404 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
                return;
            }

            SendEmptyResponse(HttpStatusCode.NoContent, e.ProxySession);
            Logger.LogRequest($"204 {action.Url}", MessageType.Mocked, new LoggingContext(e.ProxySession));
        }
        catch (Exception ex)
        {
            SendJsonResponse(JsonConvert.SerializeObject(ex, Formatting.Indented), HttpStatusCode.InternalServerError, e.ProxySession);
            Logger.LogRequest($"500 {action.Url}", MessageType.Failed, new LoggingContext(e.ProxySession));
        }
    }

    private static bool IsCORSPreflightRequest(IHttpRequest request)
    {
        return request.Method == "OPTIONS" &&
               request.Headers.Any(h => h.Name.Equals("Origin", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasPermission(string permission, string permissionString)
    {
        if (string.IsNullOrEmpty(permissionString))
        {
            return false;
        }

        var permissions = permissionString.Split(' ');
        return permissions.Contains(permission, StringComparer.OrdinalIgnoreCase);
    }

    private static bool TryResolveQuery(string query, IDictionary<string, string> parameters, out string result)
    {
        var unresolved = false;
        result = Regex.Replace(query, "{([^}]+)}", new MatchEvaluator(m =>
        {
            var name = m.Groups[1].Value.Replace('-', '_');
            if (parameters.TryGetValue(name, out var value))
            {
                return EscapeForJsonPath(value);
            }
            unresolved = true;
            return m.Value;
        }));
        return !unresolved;
    }

    private static string EscapeForJsonPath(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);

    private IEnumerable<JToken> SelectTokensSafe(string query)
    {
        try
        {
            return _data?.SelectTokens(query) ?? [];
        }
        catch (JsonException ex)
        {
            Logger.LogError(ex, "Invalid JSONPath query '{Query}'", query);
            return [];
        }
    }

    private JToken? SelectTokenSafe(string query)
    {
        try
        {
            return _data?.SelectToken(query);
        }
        catch (JsonException ex)
        {
            Logger.LogError(ex, "Invalid JSONPath query '{Query}'", query);
            return null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _dataLoader?.Dispose();
            _definitionLoader?.Dispose();
        }
        base.Dispose(disposing);
    }
}
