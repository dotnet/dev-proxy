// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using Xunit;

namespace DevProxy.Abstractions.Tests.Utils;

// these tests share the parsed schemas, the schema cache and the trust policy
[Collection("schema-state")]
public sealed class SchemaNetworkPolicyTests
{
    [Fact]
    public void IgnoresNullTrustedDomain() =>
        Assert.True(SchemaNetworkPolicy.IsTrusted(new Uri("https://contoso.com/schema.json"), [null!, "contoso.com"]));

    [Fact]
    public void ChangingCaseOfTrustedPathInvalidatesValidationPasses()
    {
        var file = Path.GetTempFileName();
        try
        {
            SchemaNetworkPolicy.TrustedDomains = ["https://contoso.com/Schemas/"];
            var key = DevProxy.Abstractions.Plugins.SchemaValidationCache.CreateKey(file, "https://contoso.com/Schemas/plugin.schema.json");
            var version = DevProxy.Abstractions.Plugins.SchemaValidationCache.GetFileVersion(file);
            DevProxy.Abstractions.Plugins.SchemaValidationCache.SetResult(key, version, isValid: true);

            SchemaNetworkPolicy.TrustedDomains = ["https://contoso.com/schemas/"];

            Assert.False(DevProxy.Abstractions.Plugins.SchemaValidationCache.HasPassed(key, version));
        }
        finally
        {
            SchemaNetworkPolicy.TrustedDomains = [];
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json")]
    [InlineData("https://contoso.com/rc.schema.json", "contoso.com")]
    [InlineData("https://contoso.com/rc.schema.json", "CONTOSO.com.")]
    [InlineData("https://contoso.com/rc.schema.json", "*.contoso.com")]
    [InlineData("https://schemas.contoso.com/rc.schema.json", "*.contoso.com")]
    [InlineData("https://contoso.com/schemas/rc.schema.json", "https://contoso.com/schemas/")]
    [InlineData("https://schemas.contoso.com/rc.schema.json", "https://*.contoso.com")]
    [InlineData("https://contoso.com:8443/rc.schema.json", "contoso.com:8443")]
    [InlineData("https://contoso.com:8443/schemas/rc.schema.json", "https://contoso.com:8443/schemas/")]
    [InlineData("https://fabrikam.com/rc.schema.json", "*")]
    public void TrustsDevProxySchemasAndTrustedDomains(string url, params string[] trustedDomains) =>
        Assert.Null(SchemaNetworkPolicy.GetBlockedReason(new(url), trustedDomains));

    [Theory]
    [InlineData("https://raw.githubusercontent.com/contoso/plugins/main/rc.schema.json")]
    [InlineData("https://contoso.com/rc.schema.json")]
    [InlineData("https://notcontoso.com/rc.schema.json", "*.contoso.com")]
    [InlineData("https://contoso.com.fabrikam.com/rc.schema.json", "contoso.com")]
    [InlineData("https://contoso.com/other/rc.schema.json", "https://contoso.com/schemas/")]
    [InlineData("https://contoso.com:8443/rc.schema.json", "contoso.com:443")]
    [InlineData("https://contoso.com:8443/schemas/rc.schema.json", "https://contoso.com/schemas/")]
    public void DoesNotTrustOtherDomains(string url, params string[] trustedDomains)
    {
        var reason = SchemaNetworkPolicy.GetBlockedReason(new(url), trustedDomains);

        Assert.NotNull(reason);
        Assert.Contains("isn't trusted", reason, StringComparison.Ordinal);
        Assert.Contains("trustedSchemaDomains", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://contoso.com/schema.json", "isn't an HTTPS URL")]
    [InlineData("file:///etc/passwd", "isn't an HTTPS URL")]
    [InlineData("https://user:secret@contoso.com/schema.json", "contains credentials")]
    public void BlocksInsecureUrlsOnTrustedDomains(string url, string reason)
    {
        var blockedReason = SchemaNetworkPolicy.GetBlockedReason(new(url), ["*"]);

        Assert.NotNull(blockedReason);
        Assert.Contains(reason, blockedReason, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", blockedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FollowsRedirectsToTrustedDomains()
    {
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(
            new Handler(request => request.RequestUri!.Host == "contoso.com"
                ? Redirect("https://schemas.contoso.com/schema.json")
                : new HttpResponseMessage(HttpStatusCode.OK)), ["*.contoso.com"]));

        using var response = await client.GetAsync(new Uri("https://contoso.com/schema.json"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("https://fabrikam.com/schema.json")]
    [InlineData("http://contoso.com/schema.json")]
    public async Task BlocksRedirectsToUntrustedOrInsecureUrls(string location)
    {
        var handler = new Handler(_ => Redirect(location));
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(handler, ["contoso.com"]));

        _ = await Assert.ThrowsAsync<SchemaNotTrustedException>(() => client.GetAsync(new Uri("https://contoso.com/start.json"), CancellationToken.None));
        // the redirect target isn't requested
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LimitsRedirects()
    {
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(
            new Handler(_ => Redirect("https://contoso.com/again.json")), ["contoso.com"]));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri("https://contoso.com/start.json"), CancellationToken.None));

        Assert.Contains("redirected more than", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SkipsValidationAgainstUntrustedSchemas()
    {
        var handler = new Handler(_ => throw new InvalidOperationException("The schema mustn't be downloaded"));
        using var client = new HttpClient(handler);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", "https://fabrikam.com/rc.schema.json", client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, trustedDomains: ["contoso.com"]);

        Assert.Equal(SchemaValidationStatus.SchemaNotTrusted, result.Status);
        Assert.Contains("fabrikam.com", Assert.Single(result.Errors), StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SkipsValidationWhenTrustedSchemaReferencesUntrustedSchema()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{ "allOf": [{ "$ref": "https://fabrikam.com/plugin.schema.json" }] }""")
        });
        using var client = new HttpClient(handler);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", $"https://contoso.com/{Guid.NewGuid():N}.schema.json", client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, trustedDomains: ["contoso.com"]);

        Assert.Equal(SchemaValidationStatus.SchemaNotTrusted, result.Status);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AppliesTheTrustedDomainsOfTheValidationToRedirects()
    {
        var handler = new Handler(request => request.RequestUri!.Host == "contoso.com"
            ? Redirect("https://fabrikam.com/schema.json")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        // like the client that Dev Proxy uses, which doesn't know the trusted domains of the config file
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(handler));

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", $"https://contoso.com/{Guid.NewGuid():N}.schema.json", client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, trustedDomains: ["contoso.com"]);

        Assert.Equal(SchemaValidationStatus.SchemaNotTrusted, result.Status);
        Assert.Single(handler.Requests);
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new(location);
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri?> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            return Task.FromResult(respond(request));
        }
    }
}
