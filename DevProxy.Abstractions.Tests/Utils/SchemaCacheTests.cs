// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Http.Headers;
using Xunit;

namespace DevProxy.Abstractions.Tests.Utils;

// these tests share the parsed schemas, the schema cache and the trust policy
[Collection("schema-state")]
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
        Assert.Empty(cache.GetPendingPaths(_schemaUri));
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
        Assert.Empty(cache.GetPendingPaths(_schemaUri));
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
    public async Task CommitsAndDiscardsOnlyTheParsedPendingCopy()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        var first = await LoadAsync(cache, client, checkForUpdates: false);
        handler.Respond = _ => Ok(AllowAnythingSchema, "\"v2\"");
        _now += TimeSpan.FromMinutes(1);
        var second = await LoadAsync(cache, client, checkForUpdates: true);
        Assert.NotEqual(first.PendingPath, second.PendingPath);

        SchemaCache.Discard(_schemaUri, first, NullLogger.Instance);

        Assert.Equal([second.PendingPath!], cache.GetPendingPaths(_schemaUri));
        cache.Commit(_schemaUri, second, NullLogger.Instance);
        Assert.Empty(cache.GetPendingPaths(_schemaUri));
        Assert.Equal(AllowAnythingSchema, (await LoadWorkingCopyAsync(cache, client)).Contents);
    }

    [Fact]
    public async Task DoesNotUseCachedSchemaRedirectedToDomainThatIsNoLongerTrusted()
    {
        var redirectedUri = new Uri($"https://other.example/{Guid.NewGuid():N}/schema.json");
        using var handler = new Handler(request =>
        {
            if (request.RequestUri == _schemaUri)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = redirectedUri;
                return redirect;
            }
            return Ok(RequireNameSchema, "\"v1\"");
        });
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(handler, ["*"]));
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateAsync(cache, client)).Status);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: cache, trustedDomains: ["example.com"]);

        Assert.Equal(SchemaValidationStatus.SchemaNotTrusted, result.Status);
        Assert.Contains(result.Errors, e => e.Contains("other.example", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadsSchemaAgainWhenRedirectedToAnotherUrl()
    {
        var firstTarget = new Uri(_schemaUri, "v1/schema.json");
        var secondTarget = new Uri(_schemaUri, "v2/schema.json");
        var target = firstTarget;
        using var handler = new Handler(request =>
        {
            if (request.RequestUri == _schemaUri)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = target;
                return redirect;
            }
            // both servers use the same ETag
            return request.Headers.IfNoneMatch.Count > 0
                ? new HttpResponseMessage(HttpStatusCode.NotModified)
                : Ok(request.RequestUri == firstTarget ? RequireNameSchema : AllowAnythingSchema, "\"v1\"");
        });
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(handler, ["*"]));
        var cache = CreateCache();
        _ = await LoadAsync(cache, client, checkForUpdates: false);
        target = secondTarget;

        var document = await LoadAsync(cache, client, checkForUpdates: true);

        Assert.Equal(SchemaSource.Downloaded, document.Source);
        Assert.Equal(secondTarget, document.Uri);
        Assert.Equal(AllowAnythingSchema, document.Contents);
    }

    [Fact]
    public async Task IgnoresUnusedReferenceThatIsNotJson()
    {
        var extensionUri = new Uri(_schemaUri, "extension.json");
        using var handler = new Handler(request => request.RequestUri == extensionUri
            ? Ok("<html>Not found</html>", "\"v1\"")
            : Ok($$"""{ "type": "object", "required": ["name"], "x-editor": { "$ref": "{{extensionUri}}" } }""", "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();

        var result = await ValidateAsync(cache, client);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Empty(cache.GetPendingPaths(extensionUri));
        Assert.False(File.Exists(cache.GetEntryPath(extensionUri)));
    }

    [Fact]
    public async Task ResolvesRelativeIdOfRedirectedReferenceAgainstItsUrl()
    {
        var pluginUri = new Uri(_schemaUri, "latest/plugin.json");
        var redirectedUri = new Uri(_schemaUri, "v4/plugin.json");
        var definitionsUri = new Uri(_schemaUri, "v4/defs/definitions.json");
        using var handler = new Handler(request =>
        {
            if (request.RequestUri == pluginUri)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = redirectedUri;
                return redirect;
            }
            if (request.RequestUri == redirectedUri)
            {
                return Ok("""{ "$id": "defs/plugin.json", "$ref": "definitions.json" }""", "\"v1\"");
            }
            if (request.RequestUri == definitionsUri)
            {
                return Ok(RequireNameSchema, "\"v1\"");
            }
            return request.RequestUri == _schemaUri
                ? Ok($$"""{ "properties": { "config": { "$ref": "{{pluginUri}}" } } }""", "\"v1\"")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(handler, ["*"]));

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("""{ "config": {} }""", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: CreateCache());

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Contains(result.Errors, e => e.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolvesReferencesRelativeToDraft4Id()
    {
        var definitionsUri = new Uri(_schemaUri, "defs/definitions.json");
        using var handler = new Handler(request =>
        {
            if (request.RequestUri == definitionsUri)
            {
                return Ok(RequireNameSchema, "\"v1\"");
            }
            return request.RequestUri == _schemaUri
                ? Ok($$"""
                    {
                      "$schema": "http://json-schema.org/draft-04/schema#",
                      "properties": { "config": { "id": "{{new Uri(_schemaUri, "defs/config.json")}}", "allOf": [{ "$ref": "definitions.json" }] } }
                    }
                    """, "\"v1\"")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("""{ "config": {} }""", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: CreateCache());

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Contains(result.Errors, e => e.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DoesNotLetDownloadedSchemaReferenceLocalFiles()
    {
        var localSchema = Path.Combine(_tempDir, "local.schema.json");
        await File.WriteAllTextAsync(localSchema, RequireNameSchema);
        using var handler = new Handler(_ => Ok($$"""{ "$ref": "{{new Uri(localSchema).AbsoluteUri}}" }""", "\"v1\""));
        using var client = new HttpClient(handler);

        var result = await ValidateAsync(CreateCache(), client);

        Assert.Equal(SchemaValidationStatus.SchemaNotTrusted, result.Status);
        Assert.Contains(result.Errors, e => e.Contains("Only local schemas can reference local files", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IgnoresMissingReferenceOfUnusedReference()
    {
        var extensionUri = new Uri(_schemaUri, "extension.json");
        using var handler = new Handler(request =>
        {
            if (request.RequestUri == extensionUri)
            {
                return Ok("""{ "$ref": "missing.json" }""", "\"v1\"");
            }
            return request.RequestUri == _schemaUri
                ? Ok($$"""{ "type": "object", "required": ["name"], "x-editor": { "$ref": "{{extensionUri}}" } }""", "\"v1\"")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler);

        var result = await ValidateAsync(CreateCache(), client);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
    }

    [Fact]
    public async Task UnchangedCheckDoesNotOverwriteWorkingCopyReplacedByAnotherInstance()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        _ = await ValidateAsync(cache, client);
        _now += TimeSpan.FromDays(2);
        var replacedAt = _now - TimeSpan.FromDays(1);
        handler.Respond = _ =>
        {
            // another Dev Proxy instance commits an update while the request is in flight
            File.WriteAllText(cache.GetEntryPath(_schemaUri), System.Text.Json.JsonSerializer.Serialize(
                new SchemaCache.CacheEntry(_schemaUri.AbsoluteUri, "\"v2\"", AllowAnythingSchema, replacedAt, replacedAt), ProxyUtils.JsonSerializerOptions));
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        };

        var checkedDocument = await LoadAsync(cache, client, checkForUpdates: true);
        var workingCopy = await LoadWorkingCopyAsync(cache, client);

        Assert.Equal(_now, checkedDocument.Date);
        Assert.Equal(AllowAnythingSchema, workingCopy.Contents);
        Assert.Equal(replacedAt, workingCopy.Date);
    }

    [Fact]
    public async Task DoesNotCommitPendingCopyOverNewerWorkingCopy()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        var pending = await LoadAsync(cache, client, checkForUpdates: false);
        // another Dev Proxy instance commits a newer copy
        var newerAt = _now + TimeSpan.FromMinutes(5);
        await File.WriteAllTextAsync(cache.GetEntryPath(_schemaUri), System.Text.Json.JsonSerializer.Serialize(
            new SchemaCache.CacheEntry(_schemaUri.AbsoluteUri, "\"v2\"", AllowAnythingSchema, newerAt, newerAt), ProxyUtils.JsonSerializerOptions));

        cache.Commit(_schemaUri, pending, NullLogger.Instance);

        Assert.Equal(AllowAnythingSchema, (await LoadWorkingCopyAsync(cache, client)).Contents);
        Assert.Empty(cache.GetPendingPaths(_schemaUri));
    }

    [Fact]
    public async Task SavesChangedRedirectChainOfUnchangedSchema()
    {
        var finalUri = new Uri(_schemaUri, "v1/schema.json");
        var firstHop = new Uri("https://first.example/schema.json");
        var secondHop = new Uri("https://second.example/schema.json");
        var hop = firstHop;
        using var handler = new Handler(request =>
        {
            if (request.RequestUri == _schemaUri || request.RequestUri == firstHop || request.RequestUri == secondHop)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = request.RequestUri == _schemaUri ? hop : finalUri;
                return redirect;
            }
            return request.Headers.IfNoneMatch.Count > 0
                ? new HttpResponseMessage(HttpStatusCode.NotModified)
                : Ok(RequireNameSchema, "\"v1\"");
        });
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(handler, ["*"]));
        var cache = CreateCache();
        _ = await LoadAsync(cache, client, checkForUpdates: false);
        hop = secondHop;

        var document = await LoadAsync(cache, client, checkForUpdates: true);

        Assert.Equal(SchemaSource.Downloaded, document.Source);
        Assert.Equal([secondHop, finalUri], document.Redirects);
        Assert.Equal(RequireNameSchema, document.Contents);
    }

    [Fact]
    public async Task SharesUpdateCheckTimeBetweenReferencedSchemas()
    {
        // more references than fit in the load deadline at one update check timeout each
        var references = Enumerable.Range(0, 20).Select(i => new Uri(_schemaUri, $"r{i}.json")).ToList();
        var rootSchema = $$"""{ "required": ["name"], "allOf": [{{string.Join(", ", references.Select(r => $"{{ \"$ref\": \"{r}\" }}"))}}] }""";
        using var handler = new Handler(request => Ok(request.RequestUri == _schemaUri ? rootSchema : AllowAnythingSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateAsync(cache, client)).Status);
        handler.RespondAsync = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        };
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: CreateCache(), checkForUpdates: true, trustedDomains: ["example.com"]);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task ValidatesWhenOptionalReferenceStalls()
    {
        var stalledUri = new Uri(_schemaUri, "docs.json");
        var rootSchema = $$"""{ "required": ["name"], "x-docs": { "$ref": "{{stalledUri}}" } }""";
        using var handler = new Handler(_ => Ok(rootSchema, "\"v1\""))
        {
            RespondAsync = async (request, cancellationToken) =>
            {
                if (request.RequestUri != stalledUri)
                {
                    return Ok(rootSchema, "\"v1\"");
                }
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException();
            }
        };
        using var client = new HttpClient(handler);

        var result = await ValidateAsync(CreateCache(), client);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
    }

    [Fact]
    public async Task DoesNotRevalidateUpdatedContentsWithoutETagWithOldETag()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        _ = await LoadAsync(cache, client, checkForUpdates: false);
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AllowAnythingSchema) };
        _now += TimeSpan.FromDays(2);
        cache.Commit(_schemaUri, await LoadAsync(cache, client, checkForUpdates: true), NullLogger.Instance);
        _now += TimeSpan.FromDays(2);

        _ = await LoadAsync(cache, client, checkForUpdates: true);

        Assert.Empty(handler.Requests[^1].Headers.IfNoneMatch);
    }

    [Fact]
    public async Task UsesWorkingCopyWhenUpdateReferencesUntrustedDomain()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateTrustingExampleComAsync(cache, client, checkForUpdates: false)).Status);
        handler.Respond = _ => Ok("""{ "type": "object", "required": ["name"], "allOf": [{ "$ref": "https://untrusted.example/schema.json" }] }""", "\"v2\"");

        var result = await ValidateTrustingExampleComAsync(cache, client, checkForUpdates: true);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Equal(SchemaSource.Cached, result.Origin!.Source);
        // kept for configurations that trust the domain
        Assert.NotEmpty(cache.GetPendingPaths(_schemaUri));
    }

    [Fact]
    public async Task UsesWorkingCopyWhenUpdateReferencesSchemaThatStalls()
    {
        var newUri = new Uri(_schemaUri, "new.json");
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateAsync(cache, client)).Status);
        handler.RespondAsync = async (request, cancellationToken) =>
        {
            if (request.RequestUri != newUri)
            {
                return Ok($$"""{ "required": ["name"], "allOf": [{ "$ref": "{{newUri}}" }] }""", "\"v2\"");
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        };
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var result = await ValidateAsync(cache, client, checkForUpdates: true);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Equal(SchemaSource.Cached, result.Origin!.Source);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Took {stopwatch.Elapsed}");
        // kept, so that a later check can load the schema it references
        Assert.NotEmpty(cache.GetPendingPaths(_schemaUri));
    }

    [Fact]
    public async Task ReportsUntrustedSchemaThatPointerIntoUnknownKeywordRequires()
    {
        using var handler = new Handler(_ => Ok("""{ "allOf": [{ "$ref": "#/x-editor/name" }], "x-editor": { "name": { "$ref": "https://untrusted.example/schema.json" } } }""", "\"v1\""));
        using var client = new HttpClient(handler);

        var result = await ValidateTrustingExampleComAsync(CreateCache(), client, checkForUpdates: false);

        Assert.Equal(SchemaValidationStatus.SchemaNotTrusted, result.Status);
    }

    [Fact]
    public async Task KeepsSchemaThatPointerIntoUnknownKeywordRequires()
    {
        var requiredUri = new Uri(_schemaUri, "required.json");
        using var handler = new Handler(request => request.RequestUri == requiredUri
            ? Ok(RequireNameSchema, "\"v1\"")
            : Ok($$"""{ "allOf": [{ "$ref": "#/x-editor/name" }], "x-editor": { "name": { "$ref": "{{requiredUri}}" } } }""", "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();

        var result = await ValidateTrustingExampleComAsync(cache, client, checkForUpdates: false);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        _ = await cache.LoadAsync(requiredUri, client, ProxyUtils.MaxSchemasLength, SchemaCacheMode.WorkingCopyOnly, NullLogger.Instance, CancellationToken.None);
    }

    [Fact]
    public async Task UsesSchemaDownloadedForFirstTimeWhenUpdateOfReferenceIsNotTrusted()
    {
        var rootUri = new Uri(_schemaUri, "root.json");
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateTrustingExampleComAsync(cache, client, checkForUpdates: false)).Status);
        handler.Respond = request => request.RequestUri == rootUri
            ? Ok($$"""{ "allOf": [{ "$ref": "{{_schemaUri}}" }] }""", "\"r1\"")
            : Ok("""{ "allOf": [{ "$ref": "https://untrusted.example/schema.json" }] }""", "\"v2\"");
        _now += TimeSpan.FromDays(2);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", rootUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: cache, checkForUpdates: true, trustedDomains: ["example.com"]);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        // used, so it's the working copy now
        _ = await cache.LoadAsync(rootUri, client, ProxyUtils.MaxSchemasLength, SchemaCacheMode.WorkingCopyOnly, NullLogger.Instance, CancellationToken.None);
    }

    [Fact]
    public async Task UsesWorkingCopyAtStartupWhenPendingUpdateReferencesSchemaThatStalls()
    {
        var newUri = new Uri(_schemaUri, "new.json");
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateAsync(cache, client)).Status);
        handler.Respond = _ => Ok($$"""{ "required": ["name"], "allOf": [{ "$ref": "{{newUri}}" }] }""", "\"v2\"");
        _now += TimeSpan.FromDays(2);
        // an update that a background check stores, but that isn't used yet
        _ = await LoadAsync(cache, client, checkForUpdates: true);
        handler.RespondAsync = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        };

        // other trusted domains, so that the schema parsed before isn't reused, like after a restart
        var result = await ValidateTrustingExampleComAsync(cache, client, checkForUpdates: false);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Equal(SchemaSource.Cached, result.Origin!.Source);
    }

    [Fact]
    public async Task LoadsReferencesOfSchemaDownloadedForFirstTimeWithinTimeForLoadingSchemas()
    {
        var refUri = new Uri(_schemaUri, "ref.json");
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        handler.RespondAsync = async (request, cancellationToken) =>
        {
            if (request.RequestUri != refUri)
            {
                return Ok($$"""{ "allOf": [{ "$ref": "{{refUri}}" }] }""", "\"v1\"");
            }
            // longer than the time for checking for updates
            await Task.Delay(SchemaCache.UpdateCheckTimeout + TimeSpan.FromSeconds(1), cancellationToken);
            return Ok(RequireNameSchema, "\"v1\"");
        };
        using var client = new HttpClient(handler);

        var result = await ValidateAsync(CreateCache(), client, checkForUpdates: true);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
    }

    [Fact]
    public async Task SendsNewETagOfSchemaWhoseContentsDidNotChange()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        _ = await LoadAsync(cache, client, checkForUpdates: false);
        handler.Respond = _ => Ok(RequireNameSchema, "\"v2\"");
        _now += TimeSpan.FromDays(2);
        cache.Commit(_schemaUri, await LoadAsync(cache, client, checkForUpdates: true), NullLogger.Instance);
        _now += TimeSpan.FromDays(2);

        _ = await LoadAsync(cache, client, checkForUpdates: true);

        Assert.Equal("\"v2\"", handler.Requests[^1].Headers.IfNoneMatch.Single().Tag);
    }

    [Fact]
    public async Task ReplacesPendingCopyWithNewerUpdate()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        _ = await LoadAsync(cache, client, checkForUpdates: false);
        handler.Respond = _ => Ok(AllowAnythingSchema, "\"v2\"");
        _now += TimeSpan.FromDays(2);
        _ = await LoadAsync(cache, client, checkForUpdates: true);
        handler.Respond = _ => Ok("""{ "type": "object" }""", "\"v3\"");
        _now += TimeSpan.FromDays(2);

        var document = await LoadAsync(cache, client, checkForUpdates: true);

        Assert.Equal("""{ "type": "object" }""", document.Contents);
        Assert.Single(cache.GetPendingPaths(_schemaUri));
    }

    [Fact]
    public async Task DoesNotCommitUpdatedOptionalReference()
    {
        var sharedUri = new Uri(_schemaUri, "shared.json");
        using var handler = new Handler(request => request.RequestUri == sharedUri
            ? Ok(AllowAnythingSchema, "\"v1\"")
            : Ok($$"""{ "required": ["name"], "allOf": [{ "$ref": "{{sharedUri}}" }] }""", "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateAsync(cache, client)).Status);
        handler.Respond = request => request.RequestUri == sharedUri
            ? Ok("""{ "type": 5 }""", "\"v2\"")
            : Ok($$"""{ "required": ["name"], "x-docs": { "$ref": "{{sharedUri}}" } }""", "\"v2\"");

        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateAsync(cache, client, checkForUpdates: true)).Status);

        var shared = await cache.LoadAsync(sharedUri, client, ProxyUtils.MaxSchemasLength, SchemaCacheMode.WorkingCopyOnly, NullLogger.Instance, CancellationToken.None);
        Assert.Equal(AllowAnythingSchema, shared.Contents);
    }

    [Fact]
    public async Task LoadsRequiredReferenceThatIsAlsoAnOptionalReference()
    {
        var aUri = new Uri(_schemaUri, "a.json");
        var bUri = new Uri(_schemaUri, "b.json");
        var sharedUri = new Uri(_schemaUri, "shared.json");
        var bRequested = false;
        using var handler = new Handler(request =>
        {
            if (request.RequestUri == aUri)
            {
                return Ok($$"""{ "allOf": [{ "$ref": "{{bUri}}" }] }""", "\"v1\"");
            }
            if (request.RequestUri == bUri)
            {
                bRequested = true;
                return Ok($$"""{ "allOf": [{ "$ref": "{{sharedUri}}" }] }""", "\"v1\"");
            }
            if (request.RequestUri == sharedUri)
            {
                // fails when it's loaded as an optional reference before it's known to be required
                return bRequested ? Ok(RequireNameSchema, "\"v1\"") : new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
            return Ok($$"""{ "x-docs": { "$ref": "{{sharedUri}}" }, "allOf": [{ "$ref": "{{aUri}}" }] }""", "\"v1\"");
        });
        using var client = new HttpClient(handler);

        var result = await ValidateAsync(CreateCache(), client);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Contains(result.Errors, e => e.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UsesCachedCopyWhenUpdateRedirectsToUntrustedDomain()
    {
        var untrustedUri = new Uri($"https://untrusted.example/{Guid.NewGuid():N}/schema.json");
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(handler, ["example.com"]));
        var cache = CreateCache();
        Assert.Equal(SchemaValidationStatus.Invalid, (await ValidateTrustingExampleComAsync(cache, client, checkForUpdates: false)).Status);
        handler.Respond = request =>
        {
            if (request.RequestUri == untrustedUri)
            {
                return Ok(AllowAnythingSchema, "\"v2\"");
            }
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = untrustedUri;
            return redirect;
        };

        var result = await ValidateTrustingExampleComAsync(cache, client, checkForUpdates: true);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Equal(SchemaSource.Cached, result.Origin!.Source);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri == untrustedUri);
    }

    [Fact]
    public async Task SkipsOptionalReferencesBeyondTheLimits()
    {
        var references = Enumerable.Range(0, ProxyUtils.MaxReferencedSchemas).Select(i => new Uri(_schemaUri, $"r{i}.json")).ToList();
        var docsUri = new Uri(_schemaUri, "docs.json");
        var rootSchema = $$"""{ "required": ["name"], "x-docs": { "$ref": "{{docsUri}}" }, "allOf": [{{string.Join(", ", references.Select(r => $"{{ \"$ref\": \"{r}\" }}"))}}] }""";
        using var handler = new Handler(request => Ok(request.RequestUri == _schemaUri ? rootSchema : AllowAnythingSchema, "\"v1\""));
        using var client = new HttpClient(handler);

        var result = await ValidateAsync(CreateCache(), client);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri == docsUri);
    }

    [Fact]
    public async Task DoesNotReadSchemaFromNetworkShare()
    {
        using var handler = new Handler(_ => throw new InvalidOperationException());
        using var client = new HttpClient(handler);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", "file://server/share/schema.json", client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: CreateCache());

        Assert.Equal(SchemaValidationStatus.SchemaNotTrusted, result.Status);
    }

    [Fact]
    public async Task DoesNotLetDownloadedSchemaReuseLocalFileLoadedByLocalSchema()
    {
        var localSchema = Path.Combine(_tempDir, "project.schema.json");
        var localReference = Path.Combine(_tempDir, "local.schema.json");
        var remoteUri = new Uri(_schemaUri, "remote.json");
        await File.WriteAllTextAsync(localReference, AllowAnythingSchema);
        await File.WriteAllTextAsync(localSchema, $$"""{ "allOf": [{ "$ref": "local.schema.json" }, { "$ref": "{{remoteUri}}" }] }""");
        using var handler = new Handler(_ => Ok($$"""{ "$ref": "{{new Uri(localReference)}}" }""", "\"v1\""));
        using var client = new HttpClient(handler);

        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", new Uri(localSchema).AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: CreateCache());

        Assert.Equal(SchemaValidationStatus.SchemaNotTrusted, result.Status);
    }

    [Fact]
    public async Task ChecksContentLengthAgainstTheMaximumBytesOfTheCharacterLimit()
    {
        const string schema = "\"éééé\"";
        using var handler = new Handler(_ => Ok(schema, "\"v1\""));
        using var client = new HttpClient(handler);

        var downloaded = await SchemaCache.DownloadAsync(client, _schemaUri, null, schema.Length, CancellationToken.None);

        Assert.Equal(schema, downloaded.Contents);
    }

    [Fact]
    public async Task UsesWorkingCopyWhenPendingUpdateRedirectsToUntrustedDomain()
    {
        var redirectedUri = new Uri($"https://other.example/{Guid.NewGuid():N}/schema.json");
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(SchemaNetworkPolicy.CreatePolicyHandler(handler, ["*"]));
        var cache = CreateCache();
        cache.Commit(_schemaUri, await LoadAsync(cache, client, checkForUpdates: false), NullLogger.Instance);
        // downloaded for a configuration that trusts the other domain
        handler.Respond = request =>
        {
            if (request.RequestUri == redirectedUri)
            {
                return Ok(AllowAnythingSchema, "\"v2\"");
            }
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = redirectedUri;
            return redirect;
        };
        _now += TimeSpan.FromDays(2);
        Assert.True((await LoadAsync(cache, client, checkForUpdates: true)).IsPending);

        var result = await ValidateTrustingExampleComAsync(cache, client, checkForUpdates: false);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.NotEmpty(cache.GetPendingPaths(_schemaUri));
    }

    [Fact]
    public async Task DoesNotCommitUpdateThatFinishedAfterAnotherInstanceUpdatedTheWorkingCopy()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        cache.Commit(_schemaUri, await LoadAsync(cache, client, checkForUpdates: false), NullLogger.Instance);
        _now += TimeSpan.FromDays(2);
        var slowResponseReceived = new TaskCompletionSource();
        var releaseSlowResponse = new TaskCompletionSource();
        handler.RespondAsync = async (_, _) =>
        {
            slowResponseReceived.SetResult();
            await releaseSlowResponse.Task;
            return Ok("""{ "type": "object", "description": "older" }""", "\"v2\"");
        };
        var slowCheck = LoadAsync(cache, client, checkForUpdates: true);
        await slowResponseReceived.Task;
        // another instance checks and commits a newer copy in the meantime
        handler.RespondAsync = null;
        handler.Respond = _ => Ok(AllowAnythingSchema, "\"v3\"");
        _now += TimeSpan.FromMinutes(1);
        var otherCache = CreateCache();
        otherCache.Commit(_schemaUri, await LoadAsync(otherCache, client, checkForUpdates: true), NullLogger.Instance);
        _now += TimeSpan.FromMinutes(1);
        releaseSlowResponse.SetResult();

        cache.Commit(_schemaUri, await slowCheck, NullLogger.Instance);

        Assert.Equal(AllowAnythingSchema, (await LoadWorkingCopyAsync(cache, client)).Contents);
        Assert.Empty(cache.GetPendingPaths(_schemaUri));
    }

    [Fact]
    public async Task DoesNotReuseSchemaParsedForDifferentTrustedDomains()
    {
        using var handler = new Handler(_ => Ok(RequireNameSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        var trusted = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: cache, trustedDomains: ["example.com", "contoso.com"]);

        // one entry that doesn't match either domain
        var result = await ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: cache, trustedDomains: ["example.com\ncontoso.com"]);

        Assert.Equal(SchemaValidationStatus.Invalid, trusted.Status);
        Assert.Equal(SchemaValidationStatus.SchemaNotTrusted, result.Status);
    }

    [Fact]
    public async Task ResolvesReferenceToSchemaEmbeddedInReferencedBundle()
    {
        var bundleUri = new Uri(_schemaUri, "bundle.json");
        var embeddedUri = new Uri(_schemaUri, "embedded.json");
        using var handler = new Handler(request =>
        {
            if (request.RequestUri == bundleUri)
            {
                return Ok($$"""{ "definitions": { "embedded": { "$id": "{{embeddedUri}}", "required": ["name"] } } }""", "\"v1\"");
            }
            return request.RequestUri == _schemaUri
                ? Ok($$"""{ "allOf": [{ "$ref": "{{embeddedUri}}" }, { "$ref": "{{bundleUri}}" }] }""", "\"v1\"")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler);

        var result = await ValidateAsync(CreateCache(), client);

        Assert.Equal(SchemaValidationStatus.Invalid, result.Status);
        Assert.Contains(result.Errors, e => e.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UsesWorkingCopyWhenPendingUpdateIsLargerThanTheLimitOfTheLoad()
    {
        using var handler = new Handler(_ => Ok(AllowAnythingSchema, "\"v1\""));
        using var client = new HttpClient(handler);
        var cache = CreateCache();
        cache.Commit(_schemaUri, await LoadAsync(cache, client, checkForUpdates: false), NullLogger.Instance);
        var largerSchema = $$"""{ "type": "object", "description": "{{new string('x', 100)}}" }""";
        handler.Respond = _ => Ok(largerSchema, "\"v2\"");
        _now += TimeSpan.FromDays(2);
        Assert.True((await LoadAsync(cache, client, checkForUpdates: true)).IsPending);

        var document = await cache.LoadAsync(_schemaUri, client, AllowAnythingSchema.Length, SchemaCacheMode.CheckInBackground, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(AllowAnythingSchema, document.Contents);
        Assert.NotEmpty(cache.GetPendingPaths(_schemaUri));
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

    private Task<SchemaValidationResult> ValidateTrustingExampleComAsync(SchemaCache cache, HttpClient client, bool checkForUpdates) =>
        ProxyUtils.ValidateJsonAgainstSchemaAsync("{}", _schemaUri.AbsoluteUri, client, NullLogger.Instance,
            null, "0.0.0", TimeSpan.FromSeconds(5), CancellationToken.None, schemaCache: cache, checkForUpdates: checkForUpdates, trustedDomains: ["example.com"]);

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
