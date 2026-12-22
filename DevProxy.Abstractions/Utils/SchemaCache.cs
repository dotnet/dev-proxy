// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DevProxy.Abstractions.Utils;

internal enum SchemaSource
{
    Downloaded,
    Cached,
    Installed
}

/// <summary>
/// A schema document and where it came from. <see cref="Date"/> is when the
/// copy was last confirmed to match the published schema.
/// </summary>
internal sealed record SchemaDocument(Uri Uri, string Contents, SchemaSource Source, DateTimeOffset? Date);

/// <summary>
/// Caches downloaded schemas on disk with their ETag, so that validation
/// doesn't depend on the network. When the proxy starts, cached schemas are
/// used right away and checked for updates in the background. <c>config validate</c>
/// checks for updates first, with a short timeout, and uses the cached copy
/// if the check fails. Entries are written to a temporary file and renamed,
/// so that Dev Proxy instances that run at the same time don't read partial files.
/// </summary>
internal sealed class SchemaCache(string folder)
{
    internal static readonly TimeSpan MinimumCheckInterval = TimeSpan.FromHours(1);
    internal static readonly TimeSpan UpdateCheckTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _backgroundCheckTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The cache that Dev Proxy uses, or null to download schemas without caching them on disk.
    /// </summary>
    internal static SchemaCache? Default { get; set; } = new(Path.Combine(ProxyUtils.DataFolder, "schemas"));

    /// <summary>
    /// Raised when a background check downloads a changed schema, so that
    /// schemas parsed from the previous copy are parsed again.
    /// </summary>
    internal static event EventHandler? SchemaUpdated;

    private readonly ConcurrentDictionary<string, Task> _backgroundChecks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastBackgroundCheckAttempts = new(StringComparer.Ordinal);

    internal string Folder { get; } = folder;

    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// Loads a schema from the cache, or downloads and caches it if it isn't cached.
    /// </summary>
    /// <param name="checkForUpdates">Whether to check for an updated schema
    /// before using the cached copy, rather than in the background.</param>
    /// <exception cref="InvalidDataException">The schema is longer than <paramref name="maxLength"/> characters.</exception>
    internal async Task<SchemaDocument> LoadAsync(Uri uri, HttpClient httpClient, int maxLength, bool checkForUpdates, ILogger logger, CancellationToken cancellationToken)
    {
        var entry = await ReadAsync(uri, logger, cancellationToken);
        if (entry is null)
        {
            logger.LogDebug("Downloading schema {SchemaUrl}", uri);
            var response = await DownloadAsync(httpClient, uri, null, maxLength, cancellationToken);
            var now = Now();
            await WriteAsync(new(uri.AbsoluteUri, response.ETag, response.Contents!, now, now), logger);
            return new(uri, response.Contents!, SchemaSource.Downloaded, now);
        }

        if (entry.Contents.Length > maxLength)
        {
            throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters");
        }

        if (checkForUpdates)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(UpdateCheckTimeout);
            try
            {
                return await CheckForUpdateAsync(uri, entry, httpClient, maxLength, logger, timeoutCts.Token);
            }
            catch (Exception ex) when (ex is not SchemaNotTrustedException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug("Couldn't check schema {SchemaUrl} for updates ({ErrorMessage}). Using the copy cached on {CachedDate:u}", uri, ex.Message, entry.CheckedAt);
                return new(uri, entry.Contents, SchemaSource.Cached, entry.CheckedAt);
            }
        }

        ScheduleBackgroundCheck(uri, entry, httpClient, maxLength, logger);
        logger.LogDebug("Using schema {SchemaUrl} cached on {CachedDate:u}", uri, entry.CheckedAt);
        return new(uri, entry.Contents, SchemaSource.Cached, entry.CheckedAt);
    }

    /// <summary>
    /// Waits until the background checks that are running complete.
    /// </summary>
    internal Task WhenBackgroundChecksCompleteAsync() => Task.WhenAll(_backgroundChecks.Values);

    private void ScheduleBackgroundCheck(Uri uri, CacheEntry entry, HttpClient httpClient, int maxLength, ILogger logger)
    {
        var now = Now();
        // skip checks if one ran recently, including one that failed, for
        // example because the machine is offline
        if (now - entry.CheckedAt < MinimumCheckInterval ||
            (_lastBackgroundCheckAttempts.TryGetValue(uri.AbsoluteUri, out var lastAttempt) && now - lastAttempt < MinimumCheckInterval))
        {
            return;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_backgroundChecks.TryAdd(uri.AbsoluteUri, completion.Task))
        {
            return;
        }
        _lastBackgroundCheckAttempts[uri.AbsoluteUri] = now;

        _ = Task.Run(async () =>
        {
            try
            {
                using var timeoutCts = new CancellationTokenSource(_backgroundCheckTimeout);
                var document = await CheckForUpdateAsync(uri, entry, httpClient, maxLength, logger, timeoutCts.Token);
                if (document.Source == SchemaSource.Downloaded)
                {
                    SchemaUpdated?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Couldn't check schema {SchemaUrl} for updates", uri);
            }
            finally
            {
                _ = _backgroundChecks.TryRemove(uri.AbsoluteUri, out _);
                completion.SetResult();
            }
        });
    }

    /// <returns>The updated schema, or the cached schema if it didn't change.</returns>
    private async Task<SchemaDocument> CheckForUpdateAsync(Uri uri, CacheEntry entry, HttpClient httpClient, int maxLength, ILogger logger, CancellationToken cancellationToken)
    {
        logger.LogDebug("Checking schema {SchemaUrl} for updates", uri);
        var response = await DownloadAsync(httpClient, uri, entry.ETag, maxLength, cancellationToken);
        var now = Now();
        if (response.Contents is null || response.Contents == entry.Contents)
        {
            await WriteAsync(entry with { CheckedAt = now, ETag = response.ETag ?? entry.ETag }, logger);
            return new(uri, entry.Contents, SchemaSource.Cached, now);
        }

        logger.LogDebug("Downloaded updated schema {SchemaUrl}", uri);
        await WriteAsync(new(uri.AbsoluteUri, response.ETag, response.Contents, now, now), logger);
        return new(uri, response.Contents, SchemaSource.Downloaded, now);
    }

    /// <returns>The schema, or null contents if the server reports that the cached copy is current.</returns>
    /// <exception cref="InvalidDataException">The schema is longer than <paramref name="maxLength"/> characters.</exception>
    internal static async Task<(string? Contents, string? ETag)> DownloadAsync(HttpClient httpClient, Uri uri, string? etag, int maxLength, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (etag is not null)
        {
            _ = request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var responseETag = response.Headers.ETag?.ToString();
        if (etag is not null && response.StatusCode == HttpStatusCode.NotModified)
        {
            return (null, responseETag);
        }

        _ = response.EnsureSuccessStatusCode();
        // a UTF-8 character is at least one byte
        if (response.Content.Headers.ContentLength > maxLength)
        {
            throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters");
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var contents = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (contents.Length + read > maxLength)
            {
                throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters");
            }
            _ = contents.Append(buffer, 0, read);
        }
        return (contents.ToString(), responseETag);
    }

    internal string GetEntryPath(Uri uri) =>
        Path.Combine(Folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))) + ".json");

    private async Task<CacheEntry?> ReadAsync(Uri uri, ILogger logger, CancellationToken cancellationToken)
    {
        var path = GetEntryPath(uri);
        try
        {
            await using var stream = File.OpenRead(path);
            var entry = await JsonSerializer.DeserializeAsync<CacheEntry>(stream, ProxyUtils.JsonSerializerOptions, cancellationToken);
            // guards against hash collisions and entries that aren't complete
            return entry is not null && entry.Url == uri.AbsoluteUri && entry.Contents is not null ? entry : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug(ex, "Couldn't read cached schema {SchemaUrl} from {CachePath}", uri, path);
            return null;
        }
    }

    private async Task WriteAsync(CacheEntry entry, ILogger logger)
    {
        var path = GetEntryPath(new(entry.Url));
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            _ = Directory.CreateDirectory(Folder);
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, entry, ProxyUtils.JsonSerializerOptions);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the cache is an optimization, so validation continues without it
            logger.LogDebug(ex, "Couldn't cache schema {SchemaUrl} in {CachePath}", entry.Url, path);
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception deleteEx) when (deleteEx is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal sealed record CacheEntry(string Url, string? ETag, string Contents, DateTimeOffset DownloadedAt, DateTimeOffset CheckedAt);
}
