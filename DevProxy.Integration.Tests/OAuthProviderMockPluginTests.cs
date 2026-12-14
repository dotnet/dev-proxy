// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using DevProxy.Plugins.Mocking;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace DevProxy.Integration.Tests;

public sealed class OAuthProviderMockPluginTests
{
    private const string RedirectUri = "http://localhost:3000/callback";

    [Fact]
    public async Task ClientCredentials_IssuesTokenThatValidatesAgainstDiscoveredJwks()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, """
            {
              "audience": "api://contoso",
              "users": [ { "sub": "app", "name": "Not the app" } ]
            }
            """);
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        var configuration = await GetConfigurationAsync(client, origin.Host);
        Assert.Equal($"http://{origin.Host}", configuration.Issuer);
        Assert.Contains("S256", configuration.CodeChallengeMethodsSupported);
        var key = Assert.Single(configuration.JsonWebKeySet.Keys);
        Assert.Equal("RSA", key.Kty);
        // Only the public key is published
        Assert.Null(key.D);

        using var response = await PostFormAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "app",
            ["client_secret"] = "secret",
            ["scope"] = "api.read",
            // The configured audience takes precedence over request parameters
            ["audience"] = "api://other",
            ["resource"] = "api://another",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var tokenResponse = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(tokenResponse.RootElement.TryGetProperty("refresh_token", out _));

        var accessToken = tokenResponse.RootElement.GetProperty("access_token").GetString()!;
        var jwt = await ValidateTokenAsync(accessToken, configuration, "api://contoso");
        Assert.Equal("app", jwt.Subject);
        Assert.Equal("api.read", jwt.Claims.Single(c => c.Type == "scope").Value);
        Assert.Equal(key.Kid, jwt.Header.Kid);

        // Tokens without a signed-in user can't read a user's profile, even when the client ID matches a user's subject
        using var userinfoRequest = new HttpRequestMessage(HttpMethod.Get, configuration.UserInfoEndpoint);
        userinfoRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var userinfo = await client.SendAsync(userinfoRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, userinfo.StatusCode);
    }

    [Fact]
    public async Task AuthorizationCodeWithPkce_IssuesTokensAndRefreshes()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, """
            {
              "claims": { "roles": "admin" },
              "users": [
                { "sub": "alice", "name": "Alice", "email": "alice@contoso.com" },
                { "sub": "bob", "name": "Bob", "email": "bob@contoso.com" }
              ]
            }
            """);
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();
        var configuration = await GetConfigurationAsync(client, origin.Host);

        var (verifier, challenge) = CreatePkce();
        var code = await AuthorizeAsync(client, configuration, challenge, loginHint: "bob@contoso.com", nonce: "n-123");

        using var response = await PostFormAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "spa",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var tokens = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var accessToken = await ValidateTokenAsync(tokens.RootElement.GetProperty("access_token").GetString()!, configuration, "spa");
        Assert.Equal("bob", accessToken.Subject);
        Assert.Equal("admin", accessToken.Claims.Single(c => c.Type == "roles").Value);

        var idToken = await ValidateTokenAsync(tokens.RootElement.GetProperty("id_token").GetString()!, configuration, "spa");
        Assert.Equal("bob@contoso.com", idToken.Claims.Single(c => c.Type == "email").Value);
        Assert.Equal("n-123", idToken.Claims.Single(c => c.Type == "nonce").Value);
        var authTime = idToken.Claims.Single(c => c.Type == "auth_time").Value;

        // The code is single use
        using var replay = await PostFormAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "spa",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
        });
        await AssertOAuthErrorAsync(replay, HttpStatusCode.BadRequest, "invalid_grant");

        var refreshToken = tokens.RootElement.GetProperty("refresh_token").GetString()!;
        using var ungrantedScope = await PostFormAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "spa",
            ["refresh_token"] = refreshToken,
            ["scope"] = "openid api.write",
        });
        await AssertOAuthErrorAsync(ungrantedScope, HttpStatusCode.BadRequest, "invalid_scope");

        // Ensures the refreshed ID token keeps the original auth_time instead of the refresh time
        await Task.Delay(TimeSpan.FromSeconds(1.1));
        using var refreshed = await PostFormAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "spa",
            ["refresh_token"] = refreshToken,
            ["scope"] = "openid profile",
        });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        using var refreshedTokens = JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync());
        Assert.Equal("openid profile", refreshedTokens.RootElement.GetProperty("scope").GetString());
        var refreshedAccessToken = await ValidateTokenAsync(refreshedTokens.RootElement.GetProperty("access_token").GetString()!, configuration, "spa");
        Assert.Equal("bob", refreshedAccessToken.Subject);
        Assert.Equal("openid profile", refreshedAccessToken.Claims.Single(c => c.Type == "scope").Value);
        var refreshedIdToken = await ValidateTokenAsync(refreshedTokens.RootElement.GetProperty("id_token").GetString()!, configuration, "spa");
        Assert.Equal(authTime, refreshedIdToken.Claims.Single(c => c.Type == "auth_time").Value);

        using var userinfoRequest = new HttpRequestMessage(HttpMethod.Get, configuration.UserInfoEndpoint);
        userinfoRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedTokens.RootElement.GetProperty("access_token").GetString());
        using var userinfo = await client.SendAsync(userinfoRequest);
        Assert.Equal(HttpStatusCode.OK, userinfo.StatusCode);
        using var userinfoBody = JsonDocument.Parse(await userinfo.Content.ReadAsStringAsync());
        Assert.Equal("Bob", userinfoBody.RootElement.GetProperty("name").GetString());

        using var idTokenUserinfoRequest = new HttpRequestMessage(HttpMethod.Get, configuration.UserInfoEndpoint);
        idTokenUserinfoRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedTokens.RootElement.GetProperty("id_token").GetString());
        using var idTokenUserinfo = await client.SendAsync(idTokenUserinfoRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, idTokenUserinfo.StatusCode);
    }

    [Fact]
    public async Task AuthorizationCode_WrongPkceVerifier_ReturnsInvalidGrant()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, "{}");
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();
        var configuration = await GetConfigurationAsync(client, origin.Host);

        var (_, challenge) = CreatePkce();
        var code = await AuthorizeAsync(client, configuration, challenge);

        using var response = await PostFormAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "spa",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = CreatePkce().Verifier,
        });

        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task RejectRefreshTokens_ReturnsInvalidGrant()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, """{ "rejectRefreshTokens": true }""");
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();
        var configuration = await GetConfigurationAsync(client, origin.Host);

        var (verifier, challenge) = CreatePkce();
        var code = await AuthorizeAsync(client, configuration, challenge);
        using var tokenResponse = await PostFormAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "spa",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
        });
        using var tokens = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());

        using var response = await PostFormAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "spa",
            ["refresh_token"] = tokens.RootElement.GetProperty("refresh_token").GetString()!,
        });

        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task ConfiguredClients_RejectUnknownClientAndWrongSecret()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, """
            { "clients": [ { "clientId": "app", "clientSecret": "secret" } ] }
            """);
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();
        var tokenEndpoint = $"http://{origin.Host}/token";

        using var wrongSecret = await PostFormAsync(client, tokenEndpoint, new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "app",
            ["client_secret"] = "wrong",
        });
        await AssertOAuthErrorAsync(wrongSecret, HttpStatusCode.Unauthorized, "invalid_client");

        using var unknownClient = await PostFormAsync(client, tokenEndpoint, new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "other",
            ["client_secret"] = "secret",
        });
        await AssertOAuthErrorAsync(unknownClient, HttpStatusCode.Unauthorized, "invalid_client");

        using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("app:secret")));
        using var basicAuth = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, basicAuth.StatusCode);
    }

    [Fact]
    public async Task IssueExpiredTokens_IssuesTokensThatFailLifetimeValidation()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, """{ "issueExpiredTokens": true }""");
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();
        var configuration = await GetConfigurationAsync(client, origin.Host);

        using var response = await PostFormAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "app",
        });
        using var tokens = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        _ = await Assert.ThrowsAsync<SecurityTokenExpiredException>(() =>
            ValidateTokenAsync(tokens.RootElement.GetProperty("access_token").GetString()!, configuration, "app"));
    }

    [Theory]
    [InlineData(".well-known/openid-configuration")]
    [InlineData(".well-known/oauth-authorization-server")]
    public async Task AuthPlugin_AcceptsTokensIssuedBySimulatedProvider(string metadataPath)
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var mockPlugin = await CreatePluginAsync(origin.Host, "{}");

        var authConfig = PluginConfig.FromJson($$"""
            {
              "type": "oauth2",
              "oauth2": {
                "metadataUrl": "http://{{origin.Host}}/{{metadataPath}}",
                "issuer": "http://{{origin.Host}}",
                "allowedAudiences": [ "app" ],
                "validateLifetime": true
              }
            }
            """);
        using var authPlugin = new AuthPlugin(
            TestDefaults.HttpClient,
            NullLogger<AuthPlugin>.Instance,
            new HashSet<DevProxy.Abstractions.Proxy.UrlToWatch>(
            [
                new(new System.Text.RegularExpressions.Regex($"^http://{System.Text.RegularExpressions.Regex.Escape(origin.Host)}/get$")),
            ]),
            new TestProxyConfiguration(),
            authConfig);
        using var host = new PluginTestHost(new TestProxyConfiguration());
        await authPlugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);
        Assert.True(authPlugin.Enabled);

        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [mockPlugin, authPlugin]);
        using var client = proxy.CreateHttpClient();

        using var tokenResponse = await PostFormAsync(client, $"http://{origin.Host}/token", new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "app",
        });
        using var tokens = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());

        using var unauthorized = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{origin.Host}/get");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.RootElement.GetProperty("access_token").GetString());
        using var authorized = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
        Assert.Equal("hello get", await authorized.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GitHubPreset_ReturnsFormEncodedTokenResponseUnlessJsonIsRequested()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, $$"""
            {
              "preset": "github",
              "issuer": "http://{{origin.Host}}",
              "tokenEndpoint": "login/oauth/access_token"
            }
            """);
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();
        var tokenEndpoint = $"http://{origin.Host}/login/oauth/access_token";
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "app",
        };

        using var formResponse = await PostFormAsync(client, tokenEndpoint, form);
        Assert.Equal("application/x-www-form-urlencoded", formResponse.Content.Headers.ContentType?.MediaType);
        var parsed = HttpUtility.ParseQueryString(await formResponse.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(parsed["access_token"]));
        Assert.Equal("Bearer", parsed["token_type"]);

        using var jsonRequest = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        jsonRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var jsonResponse = await client.SendAsync(jsonRequest);
        Assert.Equal("application/json", jsonResponse.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task GitHubPreset_SupportsWebFlowWithoutResponseTypeGrantTypeOrRedirectUri()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, $$"""
            {
              "preset": "github",
              "issuer": "http://{{origin.Host}}",
              "authorizationEndpoint": "login/oauth/authorize",
              "tokenEndpoint": "login/oauth/access_token",
              "userinfoEndpoint": "user",
              "users": [ { "sub": "octocat", "name": "Octo Cat" } ],
              "clients": [ { "clientId": "app", "clientSecret": "secret", "redirectUris": [ "{{RedirectUri}}" ] } ]
            }
            """);
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        using var authorize = await client.GetAsync(new Uri($"http://{origin.Host}/login/oauth/authorize?client_id=app&state=xyz"));
        Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"];
        Assert.False(string.IsNullOrEmpty(code));

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, $"http://{origin.Host}/login/oauth/access_token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = "app",
                ["client_secret"] = "secret",
                ["code"] = code,
            }),
        };
        tokenRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var tokenResponse = await client.SendAsync(tokenRequest);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        using var tokens = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
        var accessToken = tokens.RootElement.GetProperty("access_token").GetString();
        Assert.False(string.IsNullOrEmpty(accessToken));

        using var userRequest = new HttpRequestMessage(HttpMethod.Get, $"http://{origin.Host}/user");
        userRequest.Headers.Authorization = new AuthenticationHeaderValue("token", accessToken);
        using var userResponse = await client.SendAsync(userRequest);
        using var user = JsonDocument.Parse(await userResponse.Content.ReadAsStringAsync());
        Assert.Equal("octocat", user.RootElement.GetProperty("login").GetString());
        Assert.Equal(JsonValueKind.Number, user.RootElement.GetProperty("id").ValueKind);

        // Errors follow the same format negotiation as successful token responses
        using var reusedCode = await PostFormAsync(client, $"http://{origin.Host}/login/oauth/access_token", new()
        {
            ["client_id"] = "app",
            ["client_secret"] = "secret",
            ["code"] = code,
        });
        Assert.Equal(HttpStatusCode.BadRequest, reusedCode.StatusCode);
        Assert.Equal("application/x-www-form-urlencoded", reusedCode.Content.Headers.ContentType?.MediaType);
        Assert.Equal("invalid_grant", HttpUtility.ParseQueryString(await reusedCode.Content.ReadAsStringAsync())["error"]);
    }

    [Fact]
    public async Task Auth0Preset_AcceptsJsonBodiesForTokenAndRevocation()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, $$"""{ "preset": "auth0", "issuer": "http://{{origin.Host}}" }""");
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();
        var configuration = await GetConfigurationAsync(client, origin.Host);

        var (verifier, challenge) = CreatePkce();
        var code = await AuthorizeAsync(client, configuration, challenge);
        using var tokenResponse = await PostJsonAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "spa",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
        });
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        using var tokens = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
        var refreshToken = tokens.RootElement.GetProperty("refresh_token").GetString()!;

        using var otherClientRevoke = await PostJsonAsync(client, $"http://{origin.Host}/oauth/revoke", new()
        {
            ["client_id"] = "other",
            ["token"] = refreshToken,
        });
        await AssertOAuthErrorAsync(otherClientRevoke, HttpStatusCode.BadRequest, "unauthorized_client");

        using var revoke = await PostJsonAsync(client, $"http://{origin.Host}/oauth/revoke", new()
        {
            ["client_id"] = "spa",
            ["token"] = refreshToken,
        });
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

        using var refreshed = await PostJsonAsync(client, configuration.TokenEndpoint, new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "spa",
            ["refresh_token"] = refreshToken,
        });
        await AssertOAuthErrorAsync(refreshed, HttpStatusCode.BadRequest, "invalid_grant");

        using var malformed = await client.PostAsync(new Uri(configuration.TokenEndpoint), new StringContent("{", Encoding.UTF8, "application/json"));
        await AssertOAuthErrorAsync(malformed, HttpStatusCode.BadRequest, "invalid_request");
    }

    [Fact]
    public async Task IssuerWithPath_ServesRfc8414MetadataWithWellKnownBeforePath()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, $$"""{ "issuer": "http://{{origin.Host}}/oauth2/default" }""");
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        using var response = await client.GetAsync(new Uri($"http://{origin.Host}/.well-known/oauth-authorization-server/oauth2/default"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var metadata = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal($"http://{origin.Host}/oauth2/default", metadata.RootElement.GetProperty("issuer").GetString());
    }

    [Fact]
    public async Task SigningKeyFile_PersistsKeyAcrossInstances()
    {
        var dir = Directory.CreateTempSubdirectory("devproxy-oauth-");
        try
        {
            await using var origin = await FakeOrigin.StartAsync();
            var proxyConfig = new TestProxyConfiguration { ConfigFile = Path.Combine(dir.FullName, "devproxyrc.json") };
            var configJson = """{ "signingKeyFile": "keys/signing.pem" }""";

            string kid1;
            using (var first = await CreatePluginAsync(origin.Host, configJson, proxyConfig))
            {
                kid1 = GetKeyId();
                await IssueTokenAsync(first);
            }
            Assert.True(File.Exists(Path.Combine(dir.FullName, "keys", "signing.pem")));

            // Simulates hot reload: the reloaded key must not reuse signing state from the disposed instance
            using var second = await CreatePluginAsync(origin.Host, configJson, proxyConfig);
            Assert.Equal(kid1, GetKeyId());
            await IssueTokenAsync(second);

            string GetKeyId() =>
                SimulatedIdentityProviders.Get($"http://{origin.Host}/.well-known/openid-configuration")!.JsonWebKeySet.Keys[0].Kid;

            async Task IssueTokenAsync(OAuthProviderMockPlugin plugin)
            {
                await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
                using var client = proxy.CreateHttpClient();
                using var response = await PostFormAsync(client, $"http://{origin.Host}/token", new()
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = "app",
                });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Authorize_RejectsRedirectUriWithControlCharacters()
    {
        await using var origin = await FakeOrigin.StartAsync();
        using var plugin = await CreatePluginAsync(origin.Host, "{}");
        await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        var redirectUri = Uri.EscapeDataString("https://app.contoso.com/cb\r\nSet-Cookie: injected=1");
        using var response = await client.GetAsync(new Uri($"http://{origin.Host}/authorize?response_type=code&client_id=spa&redirect_uri={redirectUri}"));
        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request");
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task MissingIssuer_DisablesPlugin()
    {
        using var plugin = await CreatePluginAsync("example.com", """{ "preset": "auth0" }""", issuer: null);
        Assert.False(plugin.Enabled);
    }

    private static async Task<OAuthProviderMockPlugin> CreatePluginAsync(
        string host,
        string configJson,
        TestProxyConfiguration? proxyConfiguration = null,
        string? issuer = "")
    {
        var config = PluginConfig.FromJson(configJson);
        // Default the issuer to the fake origin so requests route through the test harness
        if (issuer is not null && config["issuer"] is null && config["preset"] is null)
        {
            config["issuer"] = $"http://{host}";
        }

        proxyConfiguration ??= new TestProxyConfiguration();
        var plugin = new OAuthProviderMockPlugin(
            TestDefaults.HttpClient,
            NullLogger<OAuthProviderMockPlugin>.Instance,
            KestrelProxyHarness.BuildUrlsToWatch(host),
            proxyConfiguration,
            config);
        using var testHost = new PluginTestHost(proxyConfiguration);
        await plugin.InitializeAsync(testHost.CreateInitArgs(), CancellationToken.None);
        return plugin;
    }

    private static async Task<OpenIdConnectConfiguration> GetConfigurationAsync(HttpClient client, string host)
    {
        var manager = new ConfigurationManager<OpenIdConnectConfiguration>(
            $"http://{host}/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever(client) { RequireHttps = false });
        return await manager.GetConfigurationAsync(CancellationToken.None);
    }

    private static async Task<JwtSecurityToken> ValidateTokenAsync(
        string token,
        OpenIdConnectConfiguration configuration,
        string audience)
    {
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            IssuerSigningKeys = configuration.SigningKeys,
            ValidIssuer = configuration.Issuer,
            ValidAudience = audience,
            ClockSkew = TimeSpan.FromMinutes(5),
        });
        if (!result.IsValid)
        {
            throw result.Exception;
        }
        return (JwtSecurityToken)result.SecurityToken;
    }

    private static async Task<string> AuthorizeAsync(
        HttpClient client,
        OpenIdConnectConfiguration configuration,
        string codeChallenge,
        string? loginHint = null,
        string? nonce = null)
    {
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = "spa",
            ["redirect_uri"] = RedirectUri,
            ["scope"] = "openid profile email offline_access",
            ["state"] = "xyz",
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["login_hint"] = loginHint,
            ["nonce"] = nonce,
        };
        var url = configuration.AuthorizationEndpoint + "?" + string.Join('&', query
            .Where(p => p.Value is not null)
            .Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value!)}"));

        using var response = await client.GetAsync(new Uri(url));
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(RedirectUri, location.AbsoluteUri, StringComparison.Ordinal);
        var parameters = HttpUtility.ParseQueryString(location.Query);
        Assert.Equal("xyz", parameters["state"]);
        Assert.Equal(configuration.Issuer, parameters["iss"]);
        return parameters["code"]!;
    }

    private static Task<HttpResponseMessage> PostFormAsync(HttpClient client, string url, Dictionary<string, string> form) =>
        client.PostAsync(new Uri(url), new FormUrlEncodedContent(form));

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string url, Dictionary<string, string> body) =>
        client.PostAsync(new Uri(url), new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    private static async Task AssertOAuthErrorAsync(HttpResponseMessage response, HttpStatusCode statusCode, string error)
    {
        Assert.Equal(statusCode, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(error, body.RootElement.GetProperty("error").GetString());
    }

    private static (string Verifier, string Challenge) CreatePkce()
    {
        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }
}
