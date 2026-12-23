// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Text;
using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevProxy.Abstractions.Tests.Utils;

// these tests share the parsed schemas, the schema cache and the trust policy
[Collection("schema-state")]
public sealed class ProxyUtilsSchemaValidationTests : IDisposable
{
    private const string CurrentVersion = "4.2.0";
    private const string SchemaFile = "test.schema.json";
    private const string SchemaUrl = $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{CurrentVersion}/{SchemaFile}";
    private const string RequireNameSchema = """{ "type": "object", "required": ["name"] }""";
    private const string AllowAnythingSchema = """{ "type": "object" }""";
    private const string JsonWithoutName = """{ "other": 1 }""";

    private readonly string _schemasFolder = Directory.CreateTempSubdirectory("devproxy-schemas-").FullName;
    // unique per test, because downloaded schemas are cached per process
    private readonly string _schemaFile = $"{Guid.NewGuid()}.schema.json";

    private string UniqueSchemaUrl(string version = CurrentVersion) =>
        $"https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v{version}/{_schemaFile}";

    public void Dispose() => Directory.Delete(_schemasFolder, true);

    [Theory]
    [InlineData(SchemaUrl, true)]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/V4.2.0/test.schema.json", true)]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.0.0/test.schema.json", false)]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/missing.schema.json", false)]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/../test.schema.json", false)]
    [InlineData("https://example.com/schemas/v4.2.0/test.schema.json", false)]
    [InlineData("", false)]
    public void GetLocalSchemaPath_MapsOnlyCurrentVersionDevProxySchemas(string schemaUrl, bool expectLocal)
    {
        File.WriteAllText(Path.Combine(_schemasFolder, SchemaFile), AllowAnythingSchema);

        var localPath = ProxyUtils.GetLocalSchemaPath(schemaUrl, CurrentVersion, _schemasFolder);

        if (expectLocal)
        {
            Assert.Equal(Path.Combine(_schemasFolder, SchemaFile), localPath);
        }
        else
        {
            Assert.Null(localPath);
        }
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_LocalSchemaValid_DoesNotDownloadSchema()
    {
        WriteLocalSchema(AllowAnythingSchema);
        using var handler = new FakeHandler(_ => throw new InvalidOperationException("Unexpected HTTP call"));

        var (isValid, errors) = await ValidateAsync(JsonWithoutName, UniqueSchemaUrl(), handler);

        Assert.True(isValid);
        Assert.Empty(errors);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_LocalSchemaInvalid_UsesRemoteSchemaResult()
    {
        WriteLocalSchema(RequireNameSchema);
        using var handler = new FakeHandler(_ => Ok(AllowAnythingSchema));

        var (isValid, _) = await ValidateAsync(JsonWithoutName, UniqueSchemaUrl(), handler);

        Assert.True(isValid);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_LocalSchemaInvalidAndRemoteUnavailable_UsesLocalResult()
    {
        WriteLocalSchema(RequireNameSchema);
        using var handler = new FakeHandler(_ => throw new HttpRequestException("offline"));

        var (isValid, errors) = await ValidateAsync(JsonWithoutName, UniqueSchemaUrl(), handler);

        Assert.False(isValid);
        Assert.Contains(errors, e => e.Contains("name", StringComparison.Ordinal));
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_LocalSchemaInvalidAndRemoteTimesOut_UsesLocalResult()
    {
        WriteLocalSchema(RequireNameSchema);
        using var handler = new FakeHandler(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return await Ok(AllowAnythingSchema);
        });

        var (isValid, _) = await ValidateAsync(JsonWithoutName, UniqueSchemaUrl(), handler, TimeSpan.FromMilliseconds(50));

        Assert.False(isValid);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_NoLocalSchema_DownloadsSchema()
    {
        var otherVersionUrl = UniqueSchemaUrl("4.0.0");
        WriteLocalSchema(AllowAnythingSchema);
        using var handler = new FakeHandler(_ => Ok(RequireNameSchema));

        var (isValid, _) = await ValidateAsync(JsonWithoutName, otherVersionUrl, handler);

        Assert.False(isValid);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_StreamWithLocalSchema_DoesNotDownloadSchema()
    {
        WriteLocalSchema(RequireNameSchema);
        using var handler = new FakeHandler(_ => throw new InvalidOperationException("Unexpected HTTP call"));
        using var httpClient = new HttpClient(handler, false);
        using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""{ "name": "a" }"""));

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync(json, UniqueSchemaUrl(), httpClient, NullLogger.Instance, _schemasFolder, CurrentVersion, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(SchemaValidationStatus.Valid, result.Status);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_StreamLocalSchemaInvalid_ValidatesAgainstRemoteSchemaOncePerProcess()
    {
        WriteLocalSchema(RequireNameSchema);
        using var handler = new FakeHandler(_ => Ok(AllowAnythingSchema));
        using var httpClient = new HttpClient(handler, false);
        var schemaUrl = UniqueSchemaUrl();

        for (var i = 0; i < 2; i++)
        {
            using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(JsonWithoutName));
            var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync(json, schemaUrl, httpClient, NullLogger.Instance, _schemasFolder, CurrentVersion, TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.Equal(SchemaValidationStatus.Valid, result.Status);
        }

        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_LocalSchemaWithReference_ResolvesReferenceLocally()
    {
        var referencedFile = $"{Guid.NewGuid()}.schema.json";
        File.WriteAllText(Path.Combine(_schemasFolder, referencedFile), RequireNameSchema);
        WriteLocalSchema($$"""{ "type": "object", "properties": { "config": { "$ref": "{{referencedFile}}" } } }""");
        using var handler = new FakeHandler(_ => throw new HttpRequestException("offline"));

        var (isValid, _) = await ValidateAsync("""{ "config": { "name": "a" } }""", UniqueSchemaUrl(), handler);
        var (isInvalidValid, errors) = await ValidateAsync("""{ "config": { "other": 1 } }""", UniqueSchemaUrl(), handler);

        Assert.True(isValid);
        Assert.False(isInvalidValid);
        Assert.Contains(errors, e => e.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_RemoteSchemaWithReference_DownloadsReference()
    {
        var referencedFile = $"{Guid.NewGuid()}.schema.json";
        var calls = 0;
        // the referenced schema is downloaded after the schema that references it
        using var handler = new FakeHandler(_ => Ok(calls++ == 0
            ? $$"""{ "type": "object", "properties": { "config": { "$ref": "{{referencedFile}}" } } }"""
            : RequireNameSchema));

        var (isValid, _) = await ValidateAsync("""{ "config": { "other": 1 } }""", UniqueSchemaUrl("4.0.0"), handler);

        Assert.False(isValid);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_RemoteSchemaWithReference_ResolvesReferenceAgainstIdAndIgnoresExamples()
    {
        var referencedFile = $"{Guid.NewGuid()}.schema.json";
        using var handler = new FakeHandler((request, _) => Ok(request.RequestUri!.AbsolutePath.EndsWith(referencedFile, StringComparison.Ordinal)
            ? RequireNameSchema
            : $$"""
              {
                "type": "object",
                "properties": {
                  "config": { "$id": "https://example.com/schemas/", "$ref": "{{referencedFile}}" },
                  "default": { "type": "object" }
                },
                "examples": [ { "$ref": "example.json" } ]
              }
              """));

        var (isValid, errors) = await ValidateAsync("""{ "config": { "other": 1 } }""", UniqueSchemaUrl("4.0.0"), handler);

        Assert.False(isValid);
        Assert.Contains(errors, e => e.Contains("name", StringComparison.Ordinal));
        Assert.Equal(2, handler.CallCount);
        Assert.Contains(new Uri($"https://example.com/schemas/{referencedFile}"), handler.RequestUris);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_RemoteSchemaWithMissingReferenceInExtensionKeyword_Validates()
    {
        using var handler = new FakeHandler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("example.json", StringComparison.Ordinal)
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
            : Ok("""{ "type": "object", "required": ["name"], "x-editor": { "sample": { "$ref": "example.json" } } }"""));

        var (isValid, errors) = await ValidateAsync(JsonWithoutName, UniqueSchemaUrl("4.0.0"), handler);

        Assert.False(isValid);
        Assert.Contains(errors, e => e.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_LocalSchemaInvalid_ChecksPublishedReferences()
    {
        var referencedFile = $"{Guid.NewGuid()}.schema.json";
        File.WriteAllText(Path.Combine(_schemasFolder, referencedFile), RequireNameSchema);
        var rootSchema = $$"""{ "type": "object", "properties": { "config": { "$ref": "{{referencedFile}}" } } }""";
        WriteLocalSchema(rootSchema);
        // the published plugin schema was fixed after the release
        using var handler = new FakeHandler((request, _) => Ok(request.RequestUri!.AbsolutePath.EndsWith(referencedFile, StringComparison.Ordinal)
            ? AllowAnythingSchema
            : rootSchema));

        var (isValid, _) = await ValidateAsync("""{ "config": { "other": 1 } }""", UniqueSchemaUrl(), handler);

        Assert.True(isValid);
        Assert.Contains(handler.RequestUris, uri => uri!.AbsolutePath.EndsWith(referencedFile, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_RelativeSchemaUrl_ResolvesAgainstClientBaseAddress()
    {
        var schemaFile = $"{Guid.NewGuid()}.schema.json";
        using var handler = new FakeHandler((request, _) => request.RequestUri!.AbsoluteUri == $"https://example.com/schemas/{schemaFile}"
            ? Ok(RequireNameSchema)
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var httpClient = new HttpClient(handler, false) { BaseAddress = new("https://example.com/schemas/") };

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync(JsonWithoutName, schemaFile, httpClient, NullLogger.Instance, _schemasFolder, CurrentVersion, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_LocalSchemaReferencingEmbeddedResource_DoesNotLoadIt()
    {
        WriteLocalSchema("""
            {
              "type": "object",
              "properties": { "config": { "$ref": "https://example.com/embedded.schema.json" } },
              "$defs": { "embedded": { "$id": "https://example.com/embedded.schema.json", "type": "object", "required": ["name"] } }
            }
            """);
        using var handler = new FakeHandler(_ => throw new HttpRequestException("offline"));

        var (isValid, errors) = await ValidateAsync("""{ "config": { "other": 1 } }""", UniqueSchemaUrl(), handler);

        Assert.False(isValid);
        Assert.Contains(errors, e => e.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_LocalSchemaWithTooManyReferences_IsUnavailableLocally()
    {
        var properties = string.Join(", ", Enumerable.Range(0, ProxyUtils.MaxReferencedSchemas + 1).Select(i =>
        {
            var referencedFile = $"{Guid.NewGuid()}.schema.json";
            File.WriteAllText(Path.Combine(_schemasFolder, referencedFile), RequireNameSchema);
            return $$"""
                "p{{i}}": { "$ref": "{{referencedFile}}" }
                """;
        }));
        WriteLocalSchema($$"""{ "type": "object", "properties": { {{properties}} } }""");
        using var handler = new FakeHandler(_ => throw new HttpRequestException("offline"));
        using var httpClient = new HttpClient(handler, false);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", UniqueSchemaUrl(), httpClient, NullLogger.Instance, _schemasFolder, CurrentVersion, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(SchemaValidationStatus.SchemaUnavailable, result.Status);
    }

    [Fact]
    public async Task ValidateJsonAgainstSchemaAsync_RemoteSchemaLargerThanLimitWithoutLength_IsUnavailable()
    {
        using var handler = new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent(ProxyUtils.MaxSchemasLength + 1)
        }));

        using var httpClient = new HttpClient(handler, false);
        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", UniqueSchemaUrl("4.0.0"), httpClient, NullLogger.Instance, _schemasFolder, CurrentVersion, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(SchemaValidationStatus.SchemaUnavailable, result.Status);
        Assert.Contains(result.Errors, e => e.Contains($"larger than {ProxyUtils.MaxSchemasLength} characters", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("${MIN_DELAY}", true)]
    [InlineData("${env:MIN_DELAY}", true)]
    [InlineData("$${MIN_DELAY}", false)]
    [InlineData("fast", false)]
    public async Task ValidateJsonAgainstSchemaAsync_ConfigurationValueWithPlaceholder_IsAssumedValid(string value, bool expectedIsValid)
    {
        WriteLocalSchema("""{ "type": "object", "properties": { "config": { "type": "object", "properties": { "minMs": { "type": "integer" } } } } }""");
        using var handler = new FakeHandler(_ => throw new HttpRequestException("offline"));
        var json = $$"""{ "config": { "minMs": "{{value}}" } }""";

        var (isValid, errors) = await ValidateAsync(json, UniqueSchemaUrl(), handler, ignorePlaceholders: true);
        // data files are validated after placeholders are resolved, so a placeholder there is invalid
        var (isDataValid, _) = await ValidateAsync(json, UniqueSchemaUrl(), handler);

        Assert.Equal(expectedIsValid, isValid);
        Assert.Equal(expectedIsValid, !errors.Any());
        Assert.False(isDataValid);
    }

    private void WriteLocalSchema(string contents) =>
        File.WriteAllText(Path.Combine(_schemasFolder, _schemaFile), contents);

    private async Task<(bool IsValid, IEnumerable<string> ValidationErrors)> ValidateAsync(string json, string schemaUrl, FakeHandler handler, TimeSpan? timeout = null, bool ignorePlaceholders = false)
    {
        using var httpClient = new HttpClient(handler, false);
        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync(json, schemaUrl, httpClient, NullLogger.Instance, _schemasFolder, CurrentVersion, timeout ?? TimeSpan.FromSeconds(5), CancellationToken.None, ignorePlaceholders);
        return (result.Status == SchemaValidationStatus.Valid, result.Errors);
    }

    private static Task<HttpResponseMessage> Ok(string content) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });

    // a valid schema without a Content-Length header, which must be read to find its length
    private sealed class UnknownLengthContent(int length) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes($$"""{ "description": "{{new string('x', length)}}" }""")).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public FakeHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : this((_, cancellationToken) => respond(cancellationToken))
        {
        }

        public int CallCount => RequestUris.Count;
        public List<Uri?> RequestUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri);
            return respond(request, cancellationToken);
        }
    }
}
