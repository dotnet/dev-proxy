// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Web;

namespace DevProxy.Plugins.Mocking;

public enum OAuthProviderMockPreset
{
    Generic,
    Auth0,
    Okta,
    Google,
    GitHub
}

public sealed class OAuthProviderMockClient
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public IEnumerable<string>? RedirectUris { get; set; }
}

public sealed class OAuthProviderMockPluginConfiguration
{
    public int AccessTokenLifetimeSeconds { get; set; } = 3600;
    public string? Audience { get; set; }
    public string? AuthorizationEndpoint { get; set; }
    public Dictionary<string, string>? Claims { get; init; }
    public IEnumerable<OAuthProviderMockClient>? Clients { get; set; }
    public string? Issuer { get; set; }
    public bool IssueExpiredTokens { get; set; }
    public string? JwksUri { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public OAuthProviderMockPreset Preset { get; set; } = OAuthProviderMockPreset.Generic;
    public bool RejectRefreshTokens { get; set; }
    public string? RevocationEndpoint { get; set; }
    public string? SigningKeyFile { get; set; }
    public string? TokenEndpoint { get; set; }
    public string? UserinfoEndpoint { get; set; }
    public IEnumerable<Dictionary<string, string>>? Users { get; set; }
}

/// <summary>
/// Simulates an OAuth 2.0 / OpenID Connect provider: discovery, JWKS, authorize
/// (automatic redirect with a code), token (client credentials, authorization code
/// with PKCE, refresh token), userinfo and revocation. Tokens are JWTs signed with
/// an RSA key that is generated per run or persisted to <c>signingKeyFile</c>.
/// </summary>
public sealed class OAuthProviderMockPlugin(
    HttpClient httpClient,
    ILogger<OAuthProviderMockPlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection pluginConfigurationSection) :
    BasePlugin<OAuthProviderMockPluginConfiguration>(
        httpClient,
        logger,
        urlsToWatch,
        proxyConfiguration,
        pluginConfigurationSection)
{
    private enum Endpoint
    {
        Discovery,
        Jwks,
        Authorization,
        Token,
        Userinfo,
        Revocation
    }

    private sealed record ProviderPreset(
        string? Issuer,
        string AuthorizationEndpoint,
        string TokenEndpoint,
        string? UserinfoEndpoint,
        string JwksUri,
        string? RevocationEndpoint,
        bool FormEncodedTokenResponse = false);

    private sealed record AuthorizationCodeGrant(
        string ClientId,
        string RedirectUri,
        bool RedirectUriSupplied,
        string Scope,
        string Audience,
        string? Nonce,
        DateTimeOffset AuthTime,
        string? CodeChallenge,
        string? CodeChallengeMethod,
        IReadOnlyDictionary<string, string> User,
        DateTimeOffset ExpiresAt);

    private sealed record RefreshTokenGrant(
        string ClientId,
        string Scope,
        string Audience,
        IReadOnlyDictionary<string, string> User,
        DateTimeOffset? AuthTime,
        DateTimeOffset CreatedAt);

    // Private control-flow exception to short-circuit request handling with an OAuth error response
#pragma warning disable CA1032, CA1064
    private sealed class OAuthException(HttpStatusCode statusCode, string error, string description) : Exception(description)
#pragma warning restore CA1032, CA1064
    {
        public HttpStatusCode StatusCode { get; } = statusCode;
        public string Error { get; } = error;
    }

    // Endpoint paths are relative to the issuer unless they're absolute URLs.
    private static readonly Dictionary<OAuthProviderMockPreset, ProviderPreset> _presets = new()
    {
        [OAuthProviderMockPreset.Generic] = new(null, "authorize", "token", "userinfo", ".well-known/jwks.json", "revoke"),
        [OAuthProviderMockPreset.Auth0] = new(null, "authorize", "oauth/token", "userinfo", ".well-known/jwks.json", "oauth/revoke"),
        [OAuthProviderMockPreset.Okta] = new(null, "v1/authorize", "v1/token", "v1/userinfo", "v1/keys", "v1/revoke"),
        [OAuthProviderMockPreset.Google] = new(
            "https://accounts.google.com",
            "https://accounts.google.com/o/oauth2/v2/auth",
            "https://oauth2.googleapis.com/token",
            "https://openidconnect.googleapis.com/v1/userinfo",
            "https://www.googleapis.com/oauth2/v3/certs",
            "https://oauth2.googleapis.com/revoke"),
        // GitHub returns form-encoded token responses unless the client asks for JSON
        [OAuthProviderMockPreset.GitHub] = new(
            "https://github.com",
            "https://github.com/login/oauth/authorize",
            "https://github.com/login/oauth/access_token",
            "https://api.github.com/user",
            ".well-known/jwks.json",
            null,
            FormEncodedTokenResponse: true),
    };

    private static readonly Dictionary<string, string> _defaultUser = new(StringComparer.Ordinal)
    {
        ["sub"] = "dev-proxy-user",
        ["name"] = "Dev Proxy User",
        ["preferred_username"] = "dev-proxy-user@example.com",
        ["email"] = "dev-proxy-user@example.com",
    };

    private static readonly TimeSpan _authorizationCodeLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan _idTokenLifetime = TimeSpan.FromHours(1);
    // Larger than the 5-minute default clock skew that token validators allow, so expired tokens are rejected right away
    private static readonly TimeSpan _expiredTokenAge = TimeSpan.FromMinutes(10);
    // Caps the grant stores so that abandoned sign-ins don't grow memory without bound
    private const int MaxStoredGrants = 1000;

    private readonly ConcurrentDictionary<string, AuthorizationCodeGrant> _authorizationCodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RefreshTokenGrant> _refreshTokens = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Endpoint> _endpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly JwtSecurityTokenHandler _tokenHandler = new() { MapInboundClaims = false };

    private RSA? _rsa;
    private SigningCredentials? _signingCredentials;
    private RsaSecurityKey? _validationKey;
    private string _issuer = string.Empty;
    private readonly List<string> _metadataUrls = [];
    private string _discoveryDocument = string.Empty;
    private string _jwksDocument = string.Empty;
    private bool _formEncodedTokenResponse;
    private List<IReadOnlyDictionary<string, string>> _users = [];
    private OpenIdConnectConfiguration? _registeredConfiguration;

    public override string Name => nameof(OAuthProviderMockPlugin);

    public override async Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);

        await base.InitializeAsync(e, cancellationToken);

        // Disable by default to support early exits on configuration errors
        Enabled = false;

        var preset = _presets[Configuration.Preset];
        var issuer = string.IsNullOrWhiteSpace(Configuration.Issuer) ? preset.Issuer : Configuration.Issuer;
        if (string.IsNullOrWhiteSpace(issuer) || !IsHttpUrl(issuer))
        {
            Logger.LogError("issuer is required and must be an absolute http(s) URL, for example https://login.contoso.com");
            return;
        }
        _issuer = issuer;

        if (Configuration.AccessTokenLifetimeSeconds <= 0)
        {
            Logger.LogError("accessTokenLifetimeSeconds must be greater than 0");
            return;
        }

        if (Configuration.Clients?.Any(c => string.IsNullOrWhiteSpace(c.ClientId)) == true)
        {
            Logger.LogError("Each client in clients must have a clientId");
            return;
        }

        _users = Configuration.Users?.Any() == true
            ? [.. Configuration.Users.Select(u => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(u, StringComparer.Ordinal))]
            : [_defaultUser];
        if (_users.Any(u => !u.TryGetValue("sub", out var sub) || string.IsNullOrWhiteSpace(sub)))
        {
            Logger.LogError("Each user in users must have a sub claim");
            return;
        }

        var endpoints = new Dictionary<Endpoint, string?>
        {
            [Endpoint.Discovery] = $"{_issuer.TrimEnd('/')}/.well-known/openid-configuration",
            [Endpoint.Authorization] = ResolveEndpoint(Configuration.AuthorizationEndpoint ?? preset.AuthorizationEndpoint),
            [Endpoint.Token] = ResolveEndpoint(Configuration.TokenEndpoint ?? preset.TokenEndpoint),
            [Endpoint.Userinfo] = ResolveEndpoint(Configuration.UserinfoEndpoint ?? preset.UserinfoEndpoint),
            [Endpoint.Jwks] = ResolveEndpoint(Configuration.JwksUri ?? preset.JwksUri),
            [Endpoint.Revocation] = ResolveEndpoint(Configuration.RevocationEndpoint ?? preset.RevocationEndpoint),
        };
        var invalidEndpoint = endpoints.Values.FirstOrDefault(u => u is not null && !IsHttpUrl(u));
        if (invalidEndpoint is not null)
        {
            Logger.LogError("Endpoint {Endpoint} is not a valid http(s) URL", invalidEndpoint);
            return;
        }
        _formEncodedTokenResponse = preset.FormEncodedTokenResponse;

        if (!e.IsProxyCommand)
        {
            return;
        }

        try
        {
            _rsa = await LoadOrCreateSigningKeyAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            Logger.LogError(ex, "Couldn't load or create the signing key {SigningKeyFile}", Configuration.SigningKeyFile);
            return;
        }

        var publicKey = new RsaSecurityKey(_rsa.ExportParameters(false));
        var keyId = Base64UrlEncoder.Encode(publicKey.ComputeJwkThumbprint());
        publicKey.KeyId = keyId;
        _validationKey = publicKey;
        _signingCredentials = new SigningCredentials(new RsaSecurityKey(_rsa) { KeyId = keyId }, SecurityAlgorithms.RsaSha256)
        {
            // The shared provider cache is keyed by the key's thumbprint, so after hot reload it'd return a provider with the disposed RSA instance
            CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false },
        };

        _endpoints.Clear();
        foreach (var (endpoint, url) in endpoints)
        {
            if (url is not null)
            {
                _endpoints[NormalizeUrl(url)] = endpoint;
            }
        }
        var discoveryUrls = GetDiscoveryUrls(endpoints[Endpoint.Discovery]!);
        foreach (var url in discoveryUrls)
        {
            _endpoints[NormalizeUrl(url)] = Endpoint.Discovery;
        }

        _discoveryDocument = BuildDiscoveryDocument(endpoints);
        _jwksDocument = BuildJwksDocument(keyId);

        foreach (var url in endpoints.Values.OfType<string>().Where(u => !ProxyUtils.MatchesUrlToWatch(UrlsToWatch, u)))
        {
            Logger.LogWarning("{Url} isn't in urlsToWatch so Dev Proxy won't intercept it. Add it to urlsToWatch to simulate this endpoint", url);
        }

        _registeredConfiguration = OpenIdConnectConfiguration.Create(_discoveryDocument);
        _registeredConfiguration.JsonWebKeySet = new JsonWebKeySet(_jwksDocument);
        foreach (var key in _registeredConfiguration.JsonWebKeySet.GetSigningKeys())
        {
            _registeredConfiguration.SigningKeys.Add(key);
        }
        _metadataUrls.Clear();
        _metadataUrls.AddRange(discoveryUrls);
        foreach (var url in _metadataUrls)
        {
            SimulatedIdentityProviders.Register(url, _registeredConfiguration);
        }

        Logger.LogInformation("Simulating OAuth 2.0 / OpenID Connect provider {Issuer}. Metadata: {MetadataUrl}", _issuer, endpoints[Endpoint.Discovery]);

        Enabled = true;
    }

    public override Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(BeforeRequestAsync));

        ArgumentNullException.ThrowIfNull(e);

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

        var request = e.ProxySession.Request;
        if (!_endpoints.TryGetValue(NormalizeUrl(request.RequestUri.AbsoluteUri), out var endpoint))
        {
            Logger.LogRequest("Not an OAuth provider endpoint", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }

        if (request.Method == "OPTIONS")
        {
            SendPreflightResponse(e.ProxySession);
        }
        else
        {
            try
            {
                HandleEndpoint(endpoint, e);
            }
            catch (OAuthException ex)
            {
                SendError(e, ex, endpoint == Endpoint.Token);
            }
        }

        e.ResponseState.HasBeenSet = true;

        Logger.LogTrace("Left {Name}", nameof(BeforeRequestAsync));
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_registeredConfiguration is not null)
            {
                foreach (var url in _metadataUrls)
                {
                    SimulatedIdentityProviders.Unregister(url, _registeredConfiguration);
                }
            }
            _rsa?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void HandleEndpoint(Endpoint endpoint, ProxyRequestArgs e)
    {
        var method = e.ProxySession.Request.Method;
        var allowedMethods = endpoint switch
        {
            Endpoint.Discovery or Endpoint.Jwks => (string[])["GET", "HEAD"],
            Endpoint.Authorization or Endpoint.Userinfo => ["GET", "POST"],
            _ => ["POST"],
        };
        if (!allowedMethods.Contains(method, StringComparer.Ordinal))
        {
            throw new OAuthException(HttpStatusCode.MethodNotAllowed, "invalid_request", $"{method} isn't supported on this endpoint. Use {string.Join(" or ", allowedMethods)}.");
        }

        switch (endpoint)
        {
            case Endpoint.Discovery:
                SendJson(e, _discoveryDocument, HttpStatusCode.OK, "Served OpenID Connect discovery document");
                break;
            case Endpoint.Jwks:
                SendJson(e, _jwksDocument, HttpStatusCode.OK, "Served JSON Web Key Set");
                break;
            case Endpoint.Authorization:
                HandleAuthorize(e);
                break;
            case Endpoint.Token:
                HandleToken(e);
                break;
            case Endpoint.Userinfo:
                HandleUserinfo(e);
                break;
            case Endpoint.Revocation:
                HandleRevocation(e);
                break;
            default:
                break;
        }
    }

    private void HandleAuthorize(ProxyRequestArgs e)
    {
        var request = e.ProxySession.Request;
        var parameters = request.Method == "POST"
            ? ParseBody(request)
            : HttpUtility.ParseQueryString(request.RequestUri.Query);

        var clientId = parameters["client_id"];
        if (string.IsNullOrEmpty(clientId))
        {
            throw new OAuthException(HttpStatusCode.BadRequest, "invalid_request", "client_id is required.");
        }

        var client = FindClient(clientId);
        if (Configuration.Clients?.Any() == true && client is null)
        {
            throw new OAuthException(HttpStatusCode.BadRequest, "invalid_client", $"Unknown client {clientId}.");
        }

        var redirectUri = parameters["redirect_uri"];
        var redirectUriSupplied = !string.IsNullOrEmpty(redirectUri);
        if (!redirectUriSupplied && client?.RedirectUris?.Count() == 1)
        {
            redirectUri = client.RedirectUris.First();
        }
        // Control characters, such as CR/LF, would let the redirect inject response headers
        if (string.IsNullOrEmpty(redirectUri) || redirectUri.Any(char.IsControl) || !Uri.TryCreate(redirectUri, UriKind.Absolute, out _))
        {
            throw new OAuthException(HttpStatusCode.BadRequest, "invalid_request", "redirect_uri is required and must be an absolute URL.");
        }
        if (client?.RedirectUris?.Any() == true && !client.RedirectUris.Contains(redirectUri, StringComparer.Ordinal))
        {
            throw new OAuthException(HttpStatusCode.BadRequest, "invalid_request", $"redirect_uri {redirectUri} isn't registered for client {clientId}.");
        }

        // From here on, errors are returned to the client through the redirect URI
        var state = parameters["state"];
        // GitHub's web flow doesn't send response_type and implies the authorization code flow
        var responseType = parameters["response_type"] ?? (Configuration.Preset == OAuthProviderMockPreset.GitHub ? "code" : null);
        if (responseType != "code")
        {
            Redirect(e, redirectUri, new() { ["error"] = "unsupported_response_type", ["error_description"] = "Only the authorization code flow (response_type=code) is supported.", ["state"] = state });
            return;
        }

        var codeChallenge = parameters["code_challenge"];
        var codeChallengeMethod = parameters["code_challenge_method"] ?? (codeChallenge is null ? null : "plain");
        if (codeChallenge is not null && codeChallengeMethod is not ("S256" or "plain"))
        {
            Redirect(e, redirectUri, new() { ["error"] = "invalid_request", ["error_description"] = $"Unsupported code_challenge_method {codeChallengeMethod}. Use S256 or plain.", ["state"] = state });
            return;
        }

        var code = CreateOpaqueToken();
        var now = DateTimeOffset.UtcNow;
        EvictAuthorizationCodes(now);
        _authorizationCodes[code] = new(
            clientId,
            redirectUri,
            redirectUriSupplied,
            parameters["scope"] ?? string.Empty,
            GetAudience(parameters, clientId),
            parameters["nonce"],
            now,
            codeChallenge,
            codeChallengeMethod,
            FindUser(parameters["login_hint"]),
            now.Add(_authorizationCodeLifetime));

        Redirect(e, redirectUri, new() { ["code"] = code, ["state"] = state, ["iss"] = _issuer });
    }

    private void HandleToken(ProxyRequestArgs e)
    {
        var request = e.ProxySession.Request;
        var form = ParseBody(request);
        var (clientId, clientSecret) = GetClientCredentials(request, form);

        var grantType = form["grant_type"];
        // GitHub's code exchange doesn't send grant_type
        if (grantType is null && Configuration.Preset == OAuthProviderMockPreset.GitHub && form["code"] is not null)
        {
            grantType = "authorization_code";
        }
        JsonObject response;
        switch (grantType)
        {
            case "client_credentials":
                {
                    var client = AuthenticateClient(clientId, clientSecret);
                    if (client is not null && client.ClientSecret is null)
                    {
                        throw new OAuthException(HttpStatusCode.BadRequest, "unauthorized_client", "Public clients can't use the client credentials grant.");
                    }
                    var scope = form["scope"] ?? string.Empty;
                    response = CreateTokenResponse(clientId!, scope, GetAudience(form, clientId!), user: null, nonce: null, authTime: null, includeRefreshToken: false);
                    break;
                }
            case "authorization_code":
                {
                    _ = AuthenticateClient(clientId, clientSecret);
                    var code = form["code"];
                    if (code is null || !_authorizationCodes.TryRemove(code, out var grant))
                    {
                        throw new OAuthException(HttpStatusCode.BadRequest, "invalid_grant", "The authorization code is invalid or has already been used.");
                    }
                    if (grant.ExpiresAt < DateTimeOffset.UtcNow)
                    {
                        throw new OAuthException(HttpStatusCode.BadRequest, "invalid_grant", "The authorization code has expired.");
                    }
                    if (!string.Equals(grant.ClientId, clientId, StringComparison.Ordinal))
                    {
                        throw new OAuthException(HttpStatusCode.BadRequest, "invalid_grant", "The authorization code was issued to another client.");
                    }
                    // Per RFC 6749 4.1.3, redirect_uri is required only if it was included in the authorization request
                    var tokenRedirectUri = form["redirect_uri"];
                    if ((grant.RedirectUriSupplied || tokenRedirectUri is not null) &&
                        !string.Equals(grant.RedirectUri, tokenRedirectUri, StringComparison.Ordinal))
                    {
                        throw new OAuthException(HttpStatusCode.BadRequest, "invalid_grant", "redirect_uri doesn't match the one used in the authorization request.");
                    }
                    if (grant.CodeChallenge is not null && !VerifyCodeChallenge(grant.CodeChallenge, grant.CodeChallengeMethod, form["code_verifier"]))
                    {
                        throw new OAuthException(HttpStatusCode.BadRequest, "invalid_grant", "PKCE verification failed: code_verifier doesn't match code_challenge.");
                    }
                    response = CreateTokenResponse(grant.ClientId, grant.Scope, grant.Audience, grant.User, grant.Nonce, grant.AuthTime, includeRefreshToken: true);
                    break;
                }
            case "refresh_token":
                {
                    _ = AuthenticateClient(clientId, clientSecret);
                    if (Configuration.RejectRefreshTokens)
                    {
                        throw new OAuthException(HttpStatusCode.BadRequest, "invalid_grant", "The refresh token is invalid or has expired (simulated by rejectRefreshTokens).");
                    }
                    var refreshToken = form["refresh_token"];
                    if (refreshToken is null || !_refreshTokens.TryGetValue(refreshToken, out var grant))
                    {
                        throw new OAuthException(HttpStatusCode.BadRequest, "invalid_grant", "The refresh token is invalid or has been revoked.");
                    }
                    if (!string.Equals(grant.ClientId, clientId, StringComparison.Ordinal))
                    {
                        throw new OAuthException(HttpStatusCode.BadRequest, "invalid_grant", "The refresh token was issued to another client.");
                    }
                    // Per RFC 6749 section 6, the requested scope must not include scopes that weren't originally granted
                    var scope = grant.Scope;
                    var requestedScope = form["scope"];
                    if (requestedScope is not null)
                    {
                        var grantedScopes = SplitScope(grant.Scope);
                        var invalidScopes = SplitScope(requestedScope).Where(s => !grantedScopes.Contains(s)).ToArray();
                        if (invalidScopes.Length > 0)
                        {
                            throw new OAuthException(HttpStatusCode.BadRequest, "invalid_scope", $"Scopes {string.Join(' ', invalidScopes)} weren't granted to this refresh token.");
                        }
                        scope = requestedScope;
                    }
                    response = CreateTokenResponse(grant.ClientId, scope, grant.Audience, grant.User, nonce: null, grant.AuthTime, includeRefreshToken: false);
                    response["refresh_token"] = refreshToken;
                    break;
                }
            default:
                throw new OAuthException(HttpStatusCode.BadRequest, "unsupported_grant_type", $"Unsupported grant_type {grantType}. Supported: authorization_code, client_credentials, refresh_token.");
        }

        SendTokenResponse(e, response, $"Issued tokens for client {clientId} using {grantType}");
    }

    private void HandleUserinfo(ProxyRequestArgs e)
    {
        var request = e.ProxySession.Request;
        var authorization = request.Headers.GetFirst("Authorization")?.Value;
        // GitHub also accepts its legacy "token" authorization scheme
        var scheme = authorization?.Split(' ', 2)[0];
        var token = scheme is not null && (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                (Configuration.Preset == OAuthProviderMockPreset.GitHub && scheme.Equals("token", StringComparison.OrdinalIgnoreCase)))
            ? authorization![scheme.Length..].Trim()
            : request.Method == "POST" ? ParseBody(request)["access_token"] : null;

        string? subject = null;
        if (!string.IsNullOrEmpty(token))
        {
            try
            {
                var principal = _tokenHandler.ValidateToken(token, new TokenValidationParameters
                {
                    IssuerSigningKey = _validationKey,
                    ValidIssuer = _issuer,
                    // Access tokens target APIs rather than the userinfo endpoint, so any audience issued by this provider is fine
                    AudienceValidator = (audiences, _, _) => audiences.Any(),
                }, out _);
                // Only access tokens carry client_id; ID tokens and tokens without a signed-in user aren't valid for userinfo
                subject = principal.HasClaim(c => c.Type == "client_id") && !principal.HasClaim("gty", "client-credentials")
                    ? principal.FindFirst("sub")?.Value
                    : null;
            }
            catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
            {
                Logger.LogDebug(ex, "Userinfo access token validation failed");
            }
        }

        if (subject is null)
        {
            var headers = new List<IHttpHeader> { new HttpHeader("www-authenticate", "Bearer error=\"invalid_token\"") };
            AddCorsHeaders(request, headers);
            e.ProxySession.Respond(new JsonObject { ["error"] = "invalid_token", ["error_description"] = "The access token is missing, invalid or expired." }.ToJsonString(), HttpStatusCode.Unauthorized, headers.Append(new HttpHeader("content-type", "application/json")));
            Logger.LogRequest("401 Userinfo access token is missing, invalid or expired", MessageType.Failed, new LoggingContext(e.ProxySession));
            return;
        }

        var user = _users.FirstOrDefault(u => u["sub"] == subject);
        var body = new JsonObject();
        foreach (var (name, value) in user ?? new Dictionary<string, string> { ["sub"] = subject })
        {
            body[name] = value;
        }
        if (Configuration.Preset == OAuthProviderMockPreset.GitHub)
        {
            AddGitHubProfileFields(body, subject);
        }
        SendJson(e, body.ToJsonString(), HttpStatusCode.OK, $"Served userinfo for {subject}");
    }

    private void HandleRevocation(ProxyRequestArgs e)
    {
        var request = e.ProxySession.Request;
        var form = ParseBody(request);
        var (clientId, clientSecret) = GetClientCredentials(request, form);
        _ = AuthenticateClient(clientId, clientSecret);

        var token = form["token"];
        // Per RFC 7009, unknown tokens aren't an error, but clients can only revoke their own tokens
        if (token is not null && _refreshTokens.TryGetValue(token, out var grant))
        {
            if (!string.Equals(grant.ClientId, clientId, StringComparison.Ordinal))
            {
                throw new OAuthException(HttpStatusCode.BadRequest, "unauthorized_client", "The token was issued to another client.");
            }
            _ = _refreshTokens.TryRemove(token, out _);
        }

        var headers = new List<IHttpHeader>();
        AddCorsHeaders(e.ProxySession.Request, headers);
        e.ProxySession.Respond(string.Empty, HttpStatusCode.OK, headers);
        Logger.LogRequest("200 Token revoked", MessageType.Mocked, new LoggingContext(e.ProxySession));
    }

    private JsonObject CreateTokenResponse(string clientId, string scope, string audience, IReadOnlyDictionary<string, string>? user, string? nonce, DateTimeOffset? authTime, bool includeRefreshToken)
    {
        var now = DateTimeOffset.UtcNow;
        var lifetime = TimeSpan.FromSeconds(Configuration.AccessTokenLifetimeSeconds);
        // Expired tokens let apps test how they handle 401s from APIs and recover by refreshing
        var accessTokenExpires = Configuration.IssueExpiredTokens ? now.Subtract(_expiredTokenAge) : now.Add(lifetime);
        var accessTokenIssued = accessTokenExpires.Subtract(lifetime);

        var accessTokenClaims = new Dictionary<string, object>(StringComparer.Ordinal);
        if (Configuration.Claims is not null)
        {
            foreach (var (name, value) in Configuration.Claims)
            {
                accessTokenClaims[name] = value;
            }
        }
        accessTokenClaims["sub"] = user?["sub"] ?? clientId;
        accessTokenClaims["aud"] = audience;
        accessTokenClaims["client_id"] = clientId;
        accessTokenClaims["azp"] = clientId;
        accessTokenClaims["jti"] = Guid.NewGuid().ToString();
        if (user is null)
        {
            // Marks tokens without a signed-in user, like Auth0 does, so userinfo can reject them
            accessTokenClaims["gty"] = "client-credentials";
        }
        if (!string.IsNullOrEmpty(scope))
        {
            accessTokenClaims["scope"] = scope;
        }

        var response = new JsonObject
        {
            ["access_token"] = CreateJwt(accessTokenClaims, accessTokenIssued, accessTokenExpires),
            ["token_type"] = "Bearer",
            ["expires_in"] = Configuration.AccessTokenLifetimeSeconds,
        };
        if (!string.IsNullOrEmpty(scope))
        {
            response["scope"] = scope;
        }

        if (user is not null && HasScope(scope, "openid"))
        {
            var idTokenClaims = user.ToDictionary(c => c.Key, c => (object)c.Value, StringComparer.Ordinal);
            idTokenClaims["aud"] = clientId;
            idTokenClaims["azp"] = clientId;
            idTokenClaims["auth_time"] = (authTime ?? now).ToUnixTimeSeconds();
            if (nonce is not null)
            {
                idTokenClaims["nonce"] = nonce;
            }
            response["id_token"] = CreateJwt(idTokenClaims, now, now.Add(_idTokenLifetime));
        }

        if (includeRefreshToken)
        {
            var refreshToken = CreateOpaqueToken();
            EvictRefreshTokens();
            _refreshTokens[refreshToken] = new(clientId, scope, audience, user ?? new Dictionary<string, string>(), authTime, now);
            response["refresh_token"] = refreshToken;
        }

        return response;
    }

    private string CreateJwt(Dictionary<string, object> claims, DateTimeOffset issuedAt, DateTimeOffset expires)
    {
        var payload = new JwtPayload();
        foreach (var (name, value) in claims)
        {
            payload[name] = value;
        }
        payload["iss"] = _issuer;
        payload["iat"] = issuedAt.ToUnixTimeSeconds();
        payload["nbf"] = issuedAt.ToUnixTimeSeconds();
        payload["exp"] = expires.ToUnixTimeSeconds();

        return _tokenHandler.WriteToken(new JwtSecurityToken(new JwtHeader(_signingCredentials), payload));
    }

    private OAuthProviderMockClient? AuthenticateClient(string? clientId, string? clientSecret)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            throw new OAuthException(HttpStatusCode.Unauthorized, "invalid_client", "Client authentication failed: client_id is missing.");
        }

        // Without configured clients, any client id and secret is accepted
        if (Configuration.Clients?.Any() != true)
        {
            return null;
        }

        var client = FindClient(clientId) ??
            throw new OAuthException(HttpStatusCode.Unauthorized, "invalid_client", $"Client authentication failed: unknown client {clientId}.");
        if (client.ClientSecret is not null && !string.Equals(client.ClientSecret, clientSecret, StringComparison.Ordinal))
        {
            throw new OAuthException(HttpStatusCode.Unauthorized, "invalid_client", "Client authentication failed: invalid client secret.");
        }

        return client;
    }

    private OAuthProviderMockClient? FindClient(string clientId) =>
        Configuration.Clients?.FirstOrDefault(c => string.Equals(c.ClientId, clientId, StringComparison.Ordinal));

    private IReadOnlyDictionary<string, string> FindUser(string? loginHint)
    {
        if (!string.IsNullOrEmpty(loginHint))
        {
            var user = _users.FirstOrDefault(u =>
                u.TryGetValue("sub", out var sub) && sub == loginHint ||
                u.TryGetValue("email", out var email) && string.Equals(email, loginHint, StringComparison.OrdinalIgnoreCase) ||
                u.TryGetValue("preferred_username", out var username) && string.Equals(username, loginHint, StringComparison.OrdinalIgnoreCase));
            if (user is not null)
            {
                return user;
            }
        }

        return _users[0];
    }

    private string GetAudience(NameValueCollection parameters, string clientId) =>
        Configuration.Audience ?? parameters["audience"] ?? parameters["resource"] ?? clientId;

    private static (string? ClientId, string? ClientSecret) GetClientCredentials(IHttpRequest request, NameValueCollection form)
    {
        var authorization = request.Headers.GetFirst("Authorization")?.Value;
        if (authorization is not null && authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization["Basic ".Length..].Trim()));
                var separator = decoded.IndexOf(':', StringComparison.Ordinal);
                if (separator > 0)
                {
                    // RFC 6749 section 2.3.1: credentials are form-urlencoded before base64 encoding
                    return (HttpUtility.UrlDecode(decoded[..separator]), HttpUtility.UrlDecode(decoded[(separator + 1)..]));
                }
            }
            catch (FormatException)
            {
                throw new OAuthException(HttpStatusCode.Unauthorized, "invalid_client", "Client authentication failed: malformed Basic authorization header.");
            }
        }

        return (form["client_id"], form["client_secret"]);
    }

    private static bool VerifyCodeChallenge(string codeChallenge, string? method, string? codeVerifier)
    {
        if (string.IsNullOrEmpty(codeVerifier))
        {
            return false;
        }

        var expected = method == "S256"
            ? Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)))
            : codeVerifier;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(codeChallenge));
    }

    // GitHub clients build the signed-in identity from the numeric id and login of GET /user
    private static void AddGitHubProfileFields(JsonObject body, string subject)
    {
        var login = body["login"]?.ToString() ?? body["preferred_username"]?.ToString()?.Split('@')[0] ?? subject;
        body["login"] = login;
        body["id"] = long.TryParse(body["id"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
            ? id
            : BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(subject))) & int.MaxValue;
    }

    private static HashSet<string> SplitScope(string scope) =>
        new(scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);

    private void EvictAuthorizationCodes(DateTimeOffset now)
    {
        foreach (var (code, grant) in _authorizationCodes)
        {
            if (grant.ExpiresAt < now)
            {
                _ = _authorizationCodes.TryRemove(code, out _);
            }
        }
        EvictOldest(_authorizationCodes, g => g.ExpiresAt);
    }

    private void EvictRefreshTokens() => EvictOldest(_refreshTokens, g => g.CreatedAt);

    private static void EvictOldest<TGrant>(ConcurrentDictionary<string, TGrant> store, Func<TGrant, DateTimeOffset> orderBy)
    {
        var excess = store.Count - MaxStoredGrants + 1;
        if (excess <= 0)
        {
            return;
        }
        foreach (var key in store.OrderBy(p => orderBy(p.Value)).Take(excess).Select(p => p.Key).ToArray())
        {
            _ = store.TryRemove(key, out _);
        }
    }

    private static bool HasScope(string scope, string value) =>
        scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(value, StringComparer.Ordinal);

    private static string CreateOpaqueToken() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    private async Task<RSA> LoadOrCreateSigningKeyAsync(CancellationToken cancellationToken)
    {
        var rsa = RSA.Create(2048);
        if (string.IsNullOrWhiteSpace(Configuration.SigningKeyFile))
        {
            return rsa;
        }

        try
        {
            var path = ProxyUtils.GetFullPath(Configuration.SigningKeyFile, ProxyConfiguration.ConfigFile);
            if (File.Exists(path))
            {
                rsa.ImportFromPem(await File.ReadAllTextAsync(path, cancellationToken));
                Logger.LogDebug("Loaded signing key from {Path}", path);
                return rsa;
            }

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                _ = Directory.CreateDirectory(directory);
            }
            await File.WriteAllTextAsync(path, rsa.ExportPkcs8PrivateKeyPem(), cancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            Logger.LogInformation("Created signing key {Path}. Don't commit it to source control", path);
            return rsa;
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    private string? ResolveEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        return Uri.TryCreate(endpoint, UriKind.Absolute, out _) && endpoint.Contains("://", StringComparison.Ordinal)
            ? endpoint
            : $"{_issuer.TrimEnd('/')}/{endpoint.TrimStart('/')}";
    }

    private string BuildDiscoveryDocument(Dictionary<Endpoint, string?> endpoints)
    {
        var claims = new SortedSet<string>(StringComparer.Ordinal) { "iss", "sub", "aud", "exp", "iat", "auth_time", "nonce" };
        claims.UnionWith(_users.SelectMany(u => u.Keys));

        var document = new JsonObject
        {
            ["issuer"] = _issuer,
            ["authorization_endpoint"] = endpoints[Endpoint.Authorization],
            ["token_endpoint"] = endpoints[Endpoint.Token],
            ["jwks_uri"] = endpoints[Endpoint.Jwks],
            ["response_types_supported"] = new JsonArray("code"),
            ["response_modes_supported"] = new JsonArray("query"),
            ["grant_types_supported"] = new JsonArray("authorization_code", "client_credentials", "refresh_token"),
            ["subject_types_supported"] = new JsonArray("public"),
            ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
            ["token_endpoint_auth_methods_supported"] = new JsonArray("client_secret_basic", "client_secret_post", "none"),
            ["code_challenge_methods_supported"] = new JsonArray("S256", "plain"),
            ["scopes_supported"] = new JsonArray("openid", "profile", "email", "offline_access"),
            ["claims_supported"] = new JsonArray([.. claims.Select(c => JsonValue.Create(c))]),
        };
        if (endpoints[Endpoint.Userinfo] is { } userinfo)
        {
            document["userinfo_endpoint"] = userinfo;
        }
        if (endpoints[Endpoint.Revocation] is { } revocation)
        {
            document["revocation_endpoint"] = revocation;
        }

        return document.ToJsonString();
    }

    private string BuildJwksDocument(string keyId)
    {
        var parameters = _rsa!.ExportParameters(false);
        return new JsonObject
        {
            ["keys"] = new JsonArray(new JsonObject
            {
                ["kty"] = "RSA",
                ["use"] = "sig",
                ["alg"] = "RS256",
                ["kid"] = keyId,
                ["n"] = Base64UrlEncoder.Encode(parameters.Modulus),
                ["e"] = Base64UrlEncoder.Encode(parameters.Exponent),
            })
        }.ToJsonString();
    }

    private void Redirect(ProxyRequestArgs e, string redirectUri, Dictionary<string, string?> parameters)
    {
        var query = string.Join('&', parameters
            .Where(p => p.Value is not null)
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!)}"));
        var location = $"{redirectUri}{(redirectUri.Contains('?', StringComparison.Ordinal) ? '&' : '?')}{query}";

        e.ProxySession.Respond(string.Empty, HttpStatusCode.Found, [new HttpHeader("location", location), new HttpHeader("cache-control", "no-store")]);
        Logger.LogRequest($"302 Redirecting to {redirectUri}", MessageType.Mocked, new LoggingContext(e.ProxySession));
    }

    private void SendTokenResponse(ProxyRequestArgs e, JsonObject response, string message)
    {
        var request = e.ProxySession.Request;
        var headers = new List<IHttpHeader> { new HttpHeader("cache-control", "no-store"), new HttpHeader("pragma", "no-cache") };
        AddCorsHeaders(request, headers);

        if (UseFormEncodedTokenResponse(request))
        {
            headers.Add(new HttpHeader("content-type", "application/x-www-form-urlencoded; charset=utf-8"));
            e.ProxySession.Respond(ToFormEncoded(response), HttpStatusCode.OK, headers);
        }
        else
        {
            headers.Add(new HttpHeader("content-type", "application/json; charset=utf-8"));
            e.ProxySession.Respond(response.ToJsonString(), HttpStatusCode.OK, headers);
        }

        Logger.LogRequest($"200 {message}", MessageType.Mocked, new LoggingContext(e.ProxySession));
    }

    private void SendJson(ProxyRequestArgs e, string body, HttpStatusCode statusCode, string message)
    {
        var headers = new List<IHttpHeader> { new HttpHeader("content-type", "application/json; charset=utf-8") };
        AddCorsHeaders(e.ProxySession.Request, headers);
        e.ProxySession.Respond(body, statusCode, headers);
        Logger.LogRequest($"{(int)statusCode} {message}", MessageType.Mocked, new LoggingContext(e.ProxySession));
    }

    private void SendError(ProxyRequestArgs e, OAuthException ex, bool isTokenEndpoint)
    {
        var formEncoded = isTokenEndpoint && UseFormEncodedTokenResponse(e.ProxySession.Request);
        var headers = new List<IHttpHeader>
        {
            new HttpHeader("content-type", formEncoded ? "application/x-www-form-urlencoded; charset=utf-8" : "application/json; charset=utf-8"),
            new HttpHeader("cache-control", "no-store"),
        };
        if (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            headers.Add(new HttpHeader("www-authenticate", "Basic realm=\"Dev Proxy\""));
        }
        AddCorsHeaders(e.ProxySession.Request, headers);

        var body = new JsonObject { ["error"] = ex.Error, ["error_description"] = ex.Message };
        e.ProxySession.Respond(formEncoded ? ToFormEncoded(body) : body.ToJsonString(), ex.StatusCode, headers);
        Logger.LogRequest($"{(int)ex.StatusCode} {ex.Error}: {ex.Message}", MessageType.Failed, new LoggingContext(e.ProxySession));
    }

    private void SendPreflightResponse(IProxySession session)
    {
        var requestedHeaders = session.Request.Headers.GetFirst("Access-Control-Request-Headers")?.Value ?? "authorization, content-type";
        session.Respond(string.Empty, HttpStatusCode.NoContent,
        [
            new HttpHeader("access-control-allow-origin", "*"),
            new HttpHeader("access-control-allow-methods", "GET, POST, OPTIONS"),
            new HttpHeader("access-control-allow-headers", requestedHeaders),
            new HttpHeader("access-control-max-age", "3600"),
        ]);
        Logger.LogRequest("204 CORS preflight", MessageType.Mocked, new LoggingContext(session));
    }

    private bool UseFormEncodedTokenResponse(IHttpRequest request) =>
        _formEncodedTokenResponse &&
        request.Headers.GetFirst("Accept")?.Value.Contains("application/json", StringComparison.OrdinalIgnoreCase) != true;

    private static string ToFormEncoded(JsonObject values) =>
        string.Join('&', values.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value?.ToString() ?? string.Empty)}"));

    // Some providers' SDKs (like Auth0's) send JSON bodies instead of form-encoded ones
    private static NameValueCollection ParseBody(IHttpRequest request)
    {
        var contentType = request.Headers.GetFirst("Content-Type")?.Value;
        if (contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
        {
            return HttpUtility.ParseQueryString(request.BodyString);
        }

        var values = new NameValueCollection();
        if (string.IsNullOrWhiteSpace(request.BodyString))
        {
            return values;
        }
        try
        {
            if (JsonNode.Parse(request.BodyString) is not JsonObject body)
            {
                throw new OAuthException(HttpStatusCode.BadRequest, "invalid_request", "The request body must be a JSON object.");
            }
            foreach (var (name, value) in body)
            {
                if (value is JsonValue)
                {
                    values[name] = value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
                }
            }
        }
        catch (JsonException ex)
        {
            throw new OAuthException(HttpStatusCode.BadRequest, "invalid_request", $"The request body isn't valid JSON: {ex.Message}");
        }
        return values;
    }

    // Serves both OIDC discovery and RFC 8414 metadata. For issuers with a path, RFC 8414
    // inserts the well-known suffix before the path; the appended form is kept for clients that use it.
    private List<string> GetDiscoveryUrls(string openIdConfigurationUrl)
    {
        var issuer = new Uri(_issuer);
        var issuerPath = issuer.AbsolutePath.TrimEnd('/');
        var urls = new List<string>
        {
            openIdConfigurationUrl,
            $"{issuer.GetLeftPart(UriPartial.Authority)}/.well-known/oauth-authorization-server{issuerPath}",
        };
        if (issuerPath.Length > 0)
        {
            urls.Add($"{_issuer.TrimEnd('/')}/.well-known/oauth-authorization-server");
        }
        return urls;
    }

    private static void AddCorsHeaders(IHttpRequest request, List<IHttpHeader> headers)
    {
        if (request.Headers.Contains("Origin"))
        {
            headers.Add(new HttpHeader("access-control-allow-origin", "*"));
        }
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string NormalizeUrl(string url) =>
        new Uri(url).GetLeftPart(UriPartial.Path).TrimEnd('/');
}
