// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Text.Json;
using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevProxy.Abstractions.Tests.Utils;

public class ProxyUtilsTests
{
    // unique per test, because downloaded schemas are cached per process
    private readonly string _schemaUrl = $"https://schemas.example.test/{Guid.NewGuid()}.json";
    private const string Schema = """{ "properties": { "name": { "type": "string" } } }""";

    [Theory]
    [InlineData("/users?$top=1")]
    [InlineData("users?$top=1")]
    public void GetAbsoluteRequestUrlFromBatch_ResolvesUrlAgainstGraphVersion(string relativeUrl) =>
        Assert.Equal(
            new Uri("https://graph.microsoft.com/v1.0/users?$top=1"),
            ProxyUtils.GetAbsoluteRequestUrlFromBatch(new Uri("https://graph.microsoft.com/v1.0/$batch"), relativeUrl));

    [Fact]
    public void AddCorsHeaders_OriginPresent_ReflectsOriginAndAllowsCredentials()
    {
        const string origin = "https://app.example.test";
        var responseHeaders = new List<MockResponseHeader>
        {
            new("Vary", "Accept-Encoding"),
            new("Access-Control-Allow-Origin", "*"),
            new("Access-Control-Allow-Credentials", "false")
        };
        var requestHeaders = new HeaderCollection([new HttpHeader("Origin", origin)]);

        ProxyUtils.AddCorsHeaders(requestHeaders, responseHeaders);

        Assert.Equal(origin, responseHeaders.Single(h => h.Name.Equals("Access-Control-Allow-Origin", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.Equal("true", responseHeaders.Single(h => h.Name.Equals("Access-Control-Allow-Credentials", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.Equal("Accept-Encoding, Origin", responseHeaders.Single(h => h.Name.Equals("Vary", StringComparison.OrdinalIgnoreCase)).Value);
    }

    [Fact]
    public void AddCorsHeaders_HttpHeaders_ReflectsOriginAndMergesVary()
    {
        const string origin = "https://app.example.test";
        var responseHeaders = new List<IHttpHeader> { new HttpHeader("vary", "Origin, Accept-Encoding") };
        var requestHeaders = new HeaderCollection([new HttpHeader("origin", origin)]);

        ProxyUtils.AddCorsHeaders(requestHeaders, responseHeaders);

        Assert.Equal(origin, responseHeaders.Single(h => h.Name.Equals("Access-Control-Allow-Origin", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.Equal("true", responseHeaders.Single(h => h.Name.Equals("Access-Control-Allow-Credentials", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.Equal("Origin, Accept-Encoding", responseHeaders.Single(h => h.Name.Equals("Vary", StringComparison.OrdinalIgnoreCase)).Value);
    }

    [Fact]
    public void AddCorsHeaders_HttpHeaderList_ReflectsOrigin()
    {
        const string origin = "https://app.example.test";
        var responseHeaders = new List<HttpHeader>();

        ProxyUtils.AddCorsHeaders(new HeaderCollection([new HttpHeader("Origin", origin)]), responseHeaders);

        Assert.Equal(origin, responseHeaders.Single(h => h.Name.Equals("Access-Control-Allow-Origin", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.Equal("true", responseHeaders.Single(h => h.Name.Equals("Access-Control-Allow-Credentials", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.Contains(responseHeaders, h => h.Name.Equals("Vary", StringComparison.OrdinalIgnoreCase) && h.Value == "Origin");
    }

    [Fact]
    public void AddCorsHeaders_OriginMissing_LeavesResponseHeadersUnchanged()
    {
        var responseHeaders = new List<MockResponseHeader> { new("Content-Type", "application/json") };

        ProxyUtils.AddCorsHeaders(new HeaderCollection(), responseHeaders);

        var header = Assert.Single(responseHeaders);
        Assert.Equal("Content-Type", header.Name);
        Assert.Equal("application/json", header.Value);
    }

    [Fact]
    public void MergeHeaders_Vary_PreservesExistingDirectives()
    {
        var headers = new List<MockResponseHeader> { new("Vary", "Accept-Language") };

        ProxyUtils.MergeHeaders(headers, [new("Vary", "Origin")]);

        Assert.Equal("Accept-Language, Origin", Assert.Single(headers).Value);
    }

    [Fact]
    public void MergeHeaders_VaryWildcard_RemainsWildcard()
    {
        var headers = new List<MockResponseHeader> { new("Vary", "Accept-Language") };

        ProxyUtils.MergeHeaders(headers, [new("Vary", "*")]);

        Assert.Equal("*", Assert.Single(headers).Value);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_SchemaDownloadFails_ReturnsSchemaUnavailable()
    {
        using var handler = new StubHttpMessageHandler(_ => throw new HttpRequestException("Connection refused"));
        using var httpClient = new HttpClient(handler);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("""{ "name": 1 }""", _schemaUrl, httpClient, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(SchemaValidationStatus.SchemaUnavailable, result.Status);
        Assert.Equal(["Connection refused"], result.Errors);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_Canceled_Throws()
    {
        using var handler = new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Schema) });
        using var httpClient = new HttpClient(handler);

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProxyUtils.ValidateJsonAgainstSchemaAsync("""{ "name": 1 }""", _schemaUrl, httpClient, NullLogger.Instance, new CancellationToken(true)));
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_CanceledWithCachedSchema_Throws()
    {
        using var handler = new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Schema) });
        using var httpClient = new HttpClient(handler);
        _ = await ProxyUtils.ValidateJsonAgainstSchemaAsync("""{ "name": "a" }""", _schemaUrl, httpClient, NullLogger.Instance, CancellationToken.None);

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProxyUtils.ValidateJsonAgainstSchemaAsync("""{ "name": "a" }""", _schemaUrl, httpClient, NullLogger.Instance, new CancellationToken(true)));
    }

    [Fact]
    public async Task ValidateJsonAsync_Canceled_ReturnsInvalid()
    {
        using var handler = new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Schema) });
        using var httpClient = new HttpClient(handler);

        var (isValid, errors) = await ProxyUtils.ValidateJsonAsync("""{ "name": "a" }""", _schemaUrl, httpClient, NullLogger.Instance, new CancellationToken(true));

        Assert.False(isValid);
        Assert.NotEmpty(errors);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "404: Not Found")]
    [InlineData(HttpStatusCode.OK, "<html><body>Sign in to continue</body></html>")]
    public async Task ValidateJsonAgainstSchemaAsync_ResponseIsNotSchema_ReturnsSchemaUnavailable(HttpStatusCode statusCode, string content)
    {
        using var handler = new StubHttpMessageHandler(_ => new(statusCode) { Content = new StringContent(content) });
        using var httpClient = new HttpClient(handler);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("""{ "name": 1 }""", _schemaUrl, httpClient, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(SchemaValidationStatus.SchemaUnavailable, result.Status);
    }

    [Theory]
    [InlineData("""{ "name": "Contoso" }""", SchemaValidationStatus.Valid)]
    [InlineData("""{ "name": 1 }""", SchemaValidationStatus.Invalid)]
    public async Task ValidateJsonAgainstSchemaAsync_SchemaRetrieved_ValidatesJson(string json, SchemaValidationStatus expectedStatus)
    {
        using var handler = new StubHttpMessageHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Schema) });
        using var httpClient = new HttpClient(handler);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync(json, _schemaUrl, httpClient, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(expectedStatus, result.Status);
    }

    [Theory]
    [InlineData("wss://ws.example.test/socket", "https://ws.example.test/socket")]
    [InlineData("ws://ws.example.test/socket", "http://ws.example.test/socket")]
    [InlineData("WSS://ws.example.test/*", "https://ws.example.test/*")]
    [InlineData("Ws://ws.example.test/*", "http://ws.example.test/*")]
    public void NormalizeWebSocketScheme_RewritesWebSocketSchemes(string input, string expected) =>
        Assert.Equal(expected, ProxyUtils.NormalizeWebSocketScheme(input));

    [Theory]
    [InlineData("https://api.contoso.com/v1")]
    [InlineData("http://api.contoso.com/v1")]
    [InlineData("api.contoso.com/*")]
    [InlineData("")]
    public void NormalizeWebSocketScheme_LeavesOtherSchemesUntouched(string input) =>
        Assert.Equal(input, ProxyUtils.NormalizeWebSocketScheme(input));

    [Fact]
    public void NormalizeWebSocketScheme_DoesNotRewriteSchemeInPath() =>
        // only a leading ws(s):// is a scheme; an embedded one must survive
        Assert.Equal(
            "https://host/redirect?to=ws://other",
            ProxyUtils.NormalizeWebSocketScheme("https://host/redirect?to=ws://other"));

    [Fact]
    public void NormalizeWebSocketScheme_NullThrows() =>
        Assert.Throws<System.ArgumentNullException>(() => ProxyUtils.NormalizeWebSocketScheme(null!));

    [Fact]
    public void ReplacePathTokens_ExpandsLeadingTildeSlashToHomeDirectory()
    {
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        Assert.Equal(System.IO.Path.Join(home, "mocks/mocks.json"), ProxyUtils.ReplacePathTokens("~/mocks/mocks.json"));
    }

    [Fact]
    public void ReplacePathTokens_ExpandsTildeSlashOnlyToHomeDirectory()
    {
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        Assert.Equal(home, ProxyUtils.ReplacePathTokens("~/"));
    }

    [Fact]
    public void ReplacePathTokens_ExpandsLeadingTildeBackslashOnWindowsOnly()
    {
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        var expected = System.OperatingSystem.IsWindows()
            ? System.IO.Path.Join(home, @"mocks\mocks.json")
            : @"~\mocks\mocks.json";
        Assert.Equal(expected, ProxyUtils.ReplacePathTokens(@"~\mocks\mocks.json"));
    }

    [Theory]
    [InlineData("~mocks/mocks.json")]
    [InlineData("mocks/~/mocks.json")]
    [InlineData("~")]
    public void ReplacePathTokens_DoesNotExpandNonLeadingOrBareTilde(string input) =>
        Assert.Equal(input, ProxyUtils.ReplacePathTokens(input));

    [Fact]
    public void GetFullPath_ResolvesTildeSlashToHomeDirectoryInsteadOfConfigFolder()
    {
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        var configFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "devproxyrc.json");
        Assert.Equal(
            System.IO.Path.GetFullPath(System.IO.Path.Combine(home, "mocks", "mocks.json")),
            ProxyUtils.GetFullPath("~/mocks/mocks.json", configFile));
    }

    [Fact]
    public void SerializeBody_NullReturnsEmptyString() =>
        Assert.Equal(string.Empty, ProxyUtils.SerializeBody(null));

    [Fact]
    public void SerializeBody_StringIsReturnedAsIs() =>
        Assert.Equal("hello", ProxyUtils.SerializeBody("hello"));

    [Fact]
    public void SerializeBody_JsonStringElementIsReturnedAsIs() =>
        Assert.Equal("hello", ProxyUtils.SerializeBody(JsonSerializer.Deserialize<object>("\"hello\"")));

    [Fact]
    public void SerializeBody_ObjectIsSerializedAsJson()
    {
        var body = ProxyUtils.SerializeBody(JsonSerializer.Deserialize<object>("""{ "message": "hello" }"""));

        using var doc = JsonDocument.Parse(body);
        Assert.Equal("hello", doc.RootElement.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("""{ "$schema": "https://example.test/schema.json", "mocks": [] }""")]
    [InlineData("""{ "mocks": [{ "$schema": "nested" }], "$schema": "https://example.test/schema.json" }""")]
    [InlineData("""
        // comment
        {
          "mocks": [],
          "$schema": "https://example.test/schema.json",
        }
        """)]
    public void ReadSchemaReference_ReturnsTopLevelSchema(string json)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.Equal("https://example.test/schema.json", ProxyUtils.ReadSchemaReference(stream));
    }

    [Theory]
    [InlineData("""{ "mocks": [{ "$schema": "nested" }] }""")]
    [InlineData("""[{ "$schema": "https://example.test/schema.json" }]""")]
    [InlineData("""{ "$schema": null }""")]
    public void ReadSchemaReference_ReturnsNullWithoutTopLevelSchema(string json)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.Null(ProxyUtils.ReadSchemaReference(stream));
    }

    [Fact]
    public void ReadSchemaReference_StopsReadingAfterSchema()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            """{ "$schema": "https://example.test/schema.json", "mocks": [ invalid"""));
        Assert.Equal("https://example.test/schema.json", ProxyUtils.ReadSchemaReference(stream));
    }

    [Fact]
    public void ReadSchemaReference_ReadsTokensLargerThanBufferInSmallChunks()
    {
        var json = $$"""{ "body": "{{new string('a', 20_000)}}", "$schema": "https://example.test/schema.json" }""";
        var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(json)).ToArray();
        using var stream = new OneByteStream(bytes);
        Assert.Equal("https://example.test/schema.json", ProxyUtils.ReadSchemaReference(stream));
    }

    [Theory]
    [InlineData("""[{ "id": 1 }] { "extra": true }""")]
    [InlineData("""{ "mocks": [] } { "extra": true }""")]
    public void ReadSchemaReference_ThrowsOnInvalidJsonWithoutSchema(string json)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.ThrowsAny<JsonException>(() => ProxyUtils.ReadSchemaReference(stream));
    }

    [Fact]
    public void ReadSchemaReference_ThrowsOnInvalidJsonBeforeSchema()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""{ "mocks": [ invalid ], "$schema": "x" }"""));
        Assert.ThrowsAny<JsonException>(() => ProxyUtils.ReadSchemaReference(stream));
    }

    private sealed class OneByteStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1)]);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
