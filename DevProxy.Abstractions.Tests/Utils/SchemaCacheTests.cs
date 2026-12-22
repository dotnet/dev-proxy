// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Http.Headers;
using Xunit;

namespace DevProxy.Abstractions.Tests.Utils;

public sealed class SchemaCacheTests : IDisposable
{
    private const string RequireNameSchema = """{ "type": "object", "required": ["name"] }""";
    private const string AllowAnythingSchema = """{ "type": "object" }""";

    private readonly string _tempDir = Directory.CreateTempSubdirectory("devproxy-schema-cache-tests").FullName;
    private readonly Uri _schemaUri = new($"https://example.com/{Guid.NewGuid():N}/plugin.schema.json");
    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(_tempDir, true);

    [Fact]
    public async Task DownloadsAndCachesSchemas()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();

        var downloaded = await LoadAsync(cache, client, checkForUpdates: false);
        var cached = await LoadAsync(CreateCache(), client, checkForUpdates: false);

        Assert.Equal(SchemaSource.Downloaded, downloaded.Source);
        Assert.Equal(SchemaSource.Cached, cached.Source);
        Assert.Equal(RequireNameSchema, cached.Contents);
        Assert.Equal(_now, cached.Date);
        // the cached copy was checked less than the minimum interval ago
        Assert.Single(handler.Requests);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public async Task UsesCachedSchemaRightAwayAndUpdatesItInTheBackground()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        _ = await LoadAsync(CreateCache(), client, checkForUpdates: false);
        _now += SchemaCache.MinimumCheckInterval;
        handler.Respond = _ => Ok(AllowAnythingSchema, "\"v2\"");
        var updated = 0;
        void OnUpdated(object? sender, EventArgs e) => updated++;
        SchemaCache.SchemaUpdated += OnUpdated;
        try
        {
            var cache = CreateCache();
            var document = await LoadAsync(cache, client, checkForUpdates: false);
            await cache.WhenBackgroundChecksCompleteAsync();

            Assert.Equal(SchemaSource.Cached, document.Source);
            Assert.Equal(RequireNameSchema, document.Contents);
            Assert.Equal("\"v1\"", handler.Requests[^1].Headers.IfNoneMatch.Single().ToString());
            Assert.Equal(AllowAnythingSchema, (await LoadAsync(cache, client, checkForUpdates: false)).Contents);
            Assert.True(updated >= 1);
        }
        finally
        {
            SchemaCache.SchemaUpdated -= OnUpdated;
        }
    }

    [Fact]
    public async Task DoesNotRepeatFailedBackgroundChecks()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        _ = await LoadAsync(CreateCache(), client, checkForUpdates: false);
        _now += SchemaCache.MinimumCheckInterval;
        handler.Respond = _ => throw new HttpRequestException("offline");
        var cache = CreateCache();

        for (var i = 0; i < 3; i++)
        {
            var document = await LoadAsync(cache, client, checkForUpdates: false);
            await cache.WhenBackgroundChecksCompleteAsync();
            Assert.Equal(RequireNameSchema, document.Contents);
        }

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ChecksForUpdatesBeforeUsingCachedSchema()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        _ = await LoadAsync(CreateCache(), client, checkForUpdates: false);
        handler.Respond = _ => Ok(AllowAnythingSchema, "\"v2\"");

        var document = await LoadAsync(CreateCache(), client, checkForUpdates: true);

        Assert.Equal(SchemaSource.Downloaded, document.Source);
        Assert.Equal(AllowAnythingSchema, document.Contents);
    }

    [Fact]
    public async Task KeepsCachedSchemaWhenItIsCurrent()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        _ = await LoadAsync(CreateCache(), client, checkForUpdates: false);
        _now += TimeSpan.FromDays(2);
        handler.Respond = request => request.Headers.IfNoneMatch.Single().Tag == "\"v1\""
            ? new HttpResponseMessage(HttpStatusCode.NotModified)
            : throw new InvalidOperationException("Expected a conditional request");

        var document = await LoadAsync(CreateCache(), client, checkForUpdates: true);

        Assert.Equal(SchemaSource.Cached, document.Source);
        Assert.Equal(RequireNameSchema, document.Contents);
        // the date when the copy was last confirmed to be current
        Assert.Equal(_now, document.Date);
    }

    [Fact]
    public async Task FallsBackToCachedSchemaWhenUpdateCheckFails()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        _ = await LoadAsync(CreateCache(), client, checkForUpdates: false);
        var cachedOn = _now;
        _now += TimeSpan.FromDays(2);
        handler.Respond = _ => throw new HttpRequestException("offline");

        var document = await LoadAsync(CreateCache(), client, checkForUpdates: true);

        Assert.Equal(SchemaSource.Cached, document.Source);
        Assert.Equal(cachedOn, document.Date);
    }

    [Fact]
    public async Task FallsBackToCachedSchemaWhenUpdateCheckTimesOut()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        _ = await LoadAsync(CreateCache(), client, checkForUpdates: false);
        handler.RespondAsync = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        };

        var document = await LoadAsync(CreateCache(), client, checkForUpdates: true);

        Assert.Equal(SchemaSource.Cached, document.Source);
    }

    [Fact]
    public async Task DownloadsSchemaAgainWhenCacheEntryIsCorrupt()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        await File.WriteAllTextAsync(cache.GetEntryPath(_schemaUri), "{ not json");

        var document = await LoadAsync(cache, client, checkForUpdates: false);

        Assert.Equal(SchemaSource.Downloaded, document.Source);
        Assert.Equal(RequireNameSchema, (await LoadAsync(CreateCache(), client, checkForUpdates: false)).Contents);
    }

    [Fact]
    public async Task ValidatesAgainstCachedSchemaWhenOffline()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        _ = await LoadAsync(cache, client, checkForUpdates: false);
        handler.Respond = _ => throw new HttpRequestException("offline");

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: cache, checkForUpdates: true);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
    }

    [Fact]
    public async Task UsesInstalledCopyOfReferencedDevProxySchemas()
    {
        var installedFolder = Directory.CreateDirectory(Path.Combine(_tempDir, "installed")).FullName;
        await File.WriteAllTextAsync(Path.Combine(installedFolder, "rc.schema.json"), RequireNameSchema);
        var extendedSchema = """
            { "allOf": [{ "$ref": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v9.9.9/rc.schema.json" }] }
            """;
        using var handler = new Handler(request => request.RequestUri == _schemaUri
            ? Ok(extendedSchema, "\"v1\"")
            : throw new InvalidOperationException($"Unexpected request {request.RequestUri}"));
        using var client = new HttpClient(handler);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            installedFolder, "9.9.9", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: CreateCache());

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ChecksForUpdatesOfSchemaParsedWithoutCheck()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateAsync(cache, client)).Status);
        handler.Respond = _ => Ok(AllowAnythingSchema, "\"v2\"");

        var result = await ValidateAsync(cache, client, checkForUpdates: true);

        Assert.Equal(SchemaValidationStatus.Valid, result.Status);
    }

    [Fact]
    public async Task KeepsWorkingSchemaWhenUpdateCannotBeParsed()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateAsync(cache, client)).Status);
        handler.Respond = _ => Ok("<html>Maintenance</html>", "\"v2\"");

        var result = await ValidateAsync(cache, client, checkForUpdates: true);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Equal(SchemaSource.Cached, result.Origin!.Source);
        Assert.False(File.Exists(cache.GetEntryPath(_schemaUri, isPending: true)));
        Assert.Equal(RequireNameSchema, (await LoadWorkingCopyAsync(cache, client)).Contents);
    }

    [Fact]
    public async Task ReplacesWorkingSchemaWithUpdateThatIsParsed()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        _ = await ValidateAsync(cache, client);
        handler.Respond = _ => Ok(AllowAnythingSchema, "\"v2\"");

        var result = await ValidateAsync(cache, client, checkForUpdates: true);

        Assert.Equal(SchemaValidationStatus.Valid, result.Status);
        Assert.False(File.Exists(cache.GetEntryPath(_schemaUri, isPending: true)));
        Assert.Equal(AllowAnythingSchema, (await LoadWorkingCopyAsync(cache, client)).Contents);
    }

    [Fact]
    public async Task ResolvesReferencesRelativeToRedirectedSchemaUrl()
    {
        var latestUri = new Uri(_schemaUri, "latest/schema.json");
        var versionedUri = new Uri(_schemaUri, "v4/schema.json");
        var pluginUri = new Uri(versionedUri, "plugin.json");
        using var handler = new Handler(request =>
        {
            if (request.RequestUri == latestUri)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = versionedUri;
                return redirect;
            }
            if (request.RequestUri == versionedUri)
            {
                return Ok("""{ "type": "object", "properties": { "config": { "$ref": "plugin.json" } } }""", "\"v1\"");
            }
            return request.RequestUri == pluginUri
                ? Ok(RequireNameSchema, "\"v1\"")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        // follows redirects like Dev Proxy's schema client
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(handler, ["*"]));

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("""{ "config": {} }""", latestUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: CreateCache());

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Contains(result.Errors, e => e.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadsSchemaInDeclaredCharset()
    {
        using var handler = new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(System.Text.Encoding.Unicode.GetBytes(RequireNameSchema)) };
            response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json; charset=utf-16");
            return response;
        });
        using var client = new HttpClient(handler);

        var document = await LoadAsync(CreateCache(), client, checkForUpdates: false);

        Assert.Equal(RequireNameSchema, document.Contents);
    }

    private SchemaCache CreateCache() => new(_tempDir) { Now = () => _now };

    private Task<SchemaDocument> LoadAsync(SchemaCache cache, HttpClient client, bool checkForUpdates) =>
        cache.LoadAsync(_schemaUri, client, ProxyUtils.MaxSchemasLength, checkForUpdates ? SchemaCacheMode.CheckForUpdates : SchemaCacheMode.CheckInBackground, NullLogger.Instance, CancellationToken.None);

    private Task<SchemaDocument> LoadWorkingCopyAsync(SchemaCache cache, HttpClient client) =>
        cache.LoadAsync(_schemaUri, client, ProxyUtils.MaxSchemasLength, SchemaCacheMode.WorkingCopyOnly, NullLogger.Instance, CancellationToken.None);

    private Task<SchemaValidationResult> ValidateAsync(SchemaCache cache, HttpClient client, bool checkForUpdates = false) =>
        ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: cache, checkForUpdates: checkForUpdates);

    private static HttpResponseMessage Ok(string contents, string etag)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(contents) };
        response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = respond;
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? RespondAsync { get; set; }
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }
            if (RespondAsync is not null)
            {
                return RespondAsync(request, cancellationToken);
            }
            var response = Respond(request);
            // like SocketsHttpHandler
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }
}
