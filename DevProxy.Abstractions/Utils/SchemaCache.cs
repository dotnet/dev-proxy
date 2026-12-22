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
/// A schema document and where it came from. <see cref="Uri"/> is the URL
/// from which it was retrieved, after redirects, which is the base URL of its
/// references. <see cref="Date"/> is when the copy was last confirmed to match
/// the published schema. <see cref="IsPending"/> is true for a downloaded copy
/// that replaces the last working copy only after it's used successfully.
/// </summary>
internal sealed record SchemaDocument(Uri Uri, string Contents, SchemaSource Source, DateTimeOffset? Date)
{
    internal bool IsPending { get; init; }
}

internal enum SchemaCacheMode
{
    /// <summary>Use the cached copy and check it for updates in the background.</summary>
    CheckInBackground,
    /// <summary>Check for updates before using the cached copy.</summary>
    CheckForUpdates,
    /// <summary>Use only the last copy that was used successfully, without downloading.</summary>
    WorkingCopyOnly
}

/// <summary>
/// Caches downloaded schemas on disk with their ETag, so that validation
/// doesn't depend on the network. When the proxy starts, cached schemas are
/// used right away and checked for updates in the background. <c>config validate</c>
/// checks for updates first, with a short timeout, and uses the cached copy
/// if the check fails. Entries are written to a temporary file and renamed,
/// so that Dev Proxy instances that run at the same time don't read partial files.
/// A downloaded schema is stored as pending and replaces the last working copy
/// only when it and the schemas it references are parsed successfully
/// (<see cref="Commit"/>), so that a broken update, like a maintenance
/// page, doesn't replace a schema that works.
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
    /// A pending copy is used before the last working copy.
    /// </summary>
    /// <exception cref="InvalidDataException">The schema is longer than <paramref name="maxLength"/> characters,
    /// or <paramref name="mode"/> is <see cref="SchemaCacheMode.WorkingCopyOnly"/> and there's no working copy.</exception>
    internal async Task<SchemaDocument> LoadAsync(Uri uri, HttpClient httpClient, int maxLength, SchemaCacheMode mode, ILogger logger, CancellationToken cancellationToken)
    {
        var workingCopy = await ReadAsync(uri, isPending: false, logger, cancellationToken);
        if (mode == SchemaCacheMode.WorkingCopyOnly)
        {
            return workingCopy is null
                ? throw new InvalidDataException($"Schema {uri} doesn't have a working copy")
                : CreateDocument(uri, workingCopy, SchemaSource.Cached, workingCopy.CheckedAt, maxLength, isPending: false);
        }

        var pendingCopy = await ReadAsync(uri, isPending: true, logger, cancellationToken);
        var entry = pendingCopy ?? workingCopy;
        var isPending = pendingCopy is not null;
        if (entry is null)
        {
            logger.LogDebug("Downloading schema {SchemaUrl}", uri);
            var response = await DownloadAsync(httpClient, uri, null, maxLength, cancellationToken);
            var now = Now();
            var downloaded = new CacheEntry(uri.AbsoluteUri, response.ETag, response.Contents!, now, now) { RetrievedFrom = response.Uri.AbsoluteUri };
            await WriteAsync(downloaded, isPending: true, logger);
            return CreateDocument(uri, downloaded, SchemaSource.Downloaded, now, maxLength, isPending: true);
        }

        if (entry.Contents.Length > maxLength)
        {
            throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters");
        }

        if (mode == SchemaCacheMode.CheckForUpdates)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(UpdateCheckTimeout);
            try
            {
                return await CheckForUpdateAsync(uri, entry, isPending, httpClient, maxLength, logger, timeoutCts.Token);
            }
            catch (Exception ex) when (ex is not SchemaNotTrustedException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug("Couldn't check schema {SchemaUrl} for updates ({ErrorMessage}). Using the copy cached on {CachedDate:u}", uri, ex.Message, entry.CheckedAt);
                return CreateDocument(uri, entry, SchemaSource.Cached, entry.CheckedAt, maxLength, isPending);
            }
        }

        ScheduleBackgroundCheck(uri, entry, isPending, httpClient, maxLength, logger);
        logger.LogDebug("Using schema {SchemaUrl} cached on {CachedDate:u}", uri, entry.CheckedAt);
        return CreateDocument(uri, entry, SchemaSource.Cached, entry.CheckedAt, maxLength, isPending);
    }

    /// <summary>
    /// Replaces the working copy of the schema with its pending copy, after
    /// the pending copy was used successfully.
    /// </summary>
    internal void Commit(Uri uri, ILogger logger) => MovePendingCopy(uri, discard: false, logger);

    /// <summary>
    /// Removes the pending copy of the schema, after it couldn't be used, so
    /// that the working copy is used instead.
    /// </summary>
    internal void Discard(Uri uri, ILogger logger) => MovePendingCopy(uri, discard: true, logger);

    private void MovePendingCopy(Uri uri, bool discard, ILogger logger)
    {
        var pendingPath = GetEntryPath(uri, isPending: true);
        try
        {
            if (discard)
            {
                File.Delete(pendingPath);
            }
            else
            {
                File.Move(pendingPath, GetEntryPath(uri), overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // for example, when another Dev Proxy instance already moved it
            logger.LogDebug(ex, "Couldn't update cached schema {SchemaUrl}", uri);
        }
    }

    private static SchemaDocument CreateDocument(Uri uri, CacheEntry entry, SchemaSource source, DateTimeOffset date, int maxLength, bool isPending) =>
        entry.Contents.Length > maxLength
            ? throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters")
            : new(entry.RetrievedFrom is not null && Uri.TryCreate(entry.RetrievedFrom, UriKind.Absolute, out var retrievedFrom) ? retrievedFrom : uri, entry.Contents, source, date)
            {
                IsPending = isPending
            };

    /// <summary>
    /// Waits until the background checks that are running complete.
    /// </summary>
    internal Task WhenBackgroundChecksCompleteAsync() => Task.WhenAll(_backgroundChecks.Values);

    private void ScheduleBackgroundCheck(Uri uri, CacheEntry entry, bool isPending, HttpClient httpClient, int maxLength, ILogger logger)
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
                var document = await CheckForUpdateAsync(uri, entry, isPending, httpClient, maxLength, logger, timeoutCts.Token);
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

    /// <returns>The updated schema, which is pending, or the cached schema if it didn't change.</returns>
    private async Task<SchemaDocument> CheckForUpdateAsync(Uri uri, CacheEntry entry, bool isPending, HttpClient httpClient, int maxLength, ILogger logger, CancellationToken cancellationToken)
    {
        logger.LogDebug("Checking schema {SchemaUrl} for updates", uri);
        var response = await DownloadAsync(httpClient, uri, entry.ETag, maxLength, cancellationToken);
        var now = Now();
        if (response.Contents is null || response.Contents == entry.Contents)
        {
            var checkedEntry = entry with { CheckedAt = now, ETag = response.ETag ?? entry.ETag };
            await WriteAsync(checkedEntry, isPending, logger);
            return CreateDocument(uri, checkedEntry, SchemaSource.Cached, now, maxLength, isPending);
        }

        logger.LogDebug("Downloaded updated schema {SchemaUrl}", uri);
        var updated = new CacheEntry(uri.AbsoluteUri, response.ETag, response.Contents, now, now) { RetrievedFrom = response.Uri.AbsoluteUri };
        await WriteAsync(updated, isPending: true, logger);
        return CreateDocument(uri, updated, SchemaSource.Downloaded, now, maxLength, isPending: true);
    }

    /// <returns>The schema, or null contents if the server reports that the cached copy
    /// is current, and the URL from which it was retrieved, after redirects.</returns>
    /// <exception cref="InvalidDataException">The schema is longer than <paramref name="maxLength"/> characters.</exception>
    internal static async Task<(string? Contents, string? ETag, Uri Uri)> DownloadAsync(HttpClient httpClient, Uri uri, string? etag, int maxLength, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (etag is not null)
        {
            _ = request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var responseETag = response.Headers.ETag?.ToString();
        var retrievedFrom = response.RequestMessage?.RequestUri is { IsAbsoluteUri: true } finalUri ? finalUri : uri;
        if (etag is not null && response.StatusCode == HttpStatusCode.NotModified)
        {
            return (null, responseETag, retrievedFrom);
        }

        _ = response.EnsureSuccessStatusCode();
        // a UTF-8 character is at least one byte
        if (response.Content.Headers.ContentLength > maxLength)
        {
            throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters");
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        // like HttpClient.GetStringAsync: a BOM wins over the declared charset, which wins over UTF-8
        using var reader = new StreamReader(stream, GetEncoding(response.Content.Headers.ContentType?.CharSet), detectEncodingFromByteOrderMarks: true);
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
        return (contents.ToString(), responseETag, retrievedFrom);
    }

    private static Encoding GetEncoding(string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (ArgumentException)
            {
            }
        }
        return Encoding.UTF8;
    }

    internal string GetEntryPath(Uri uri, bool isPending = false) =>
        Path.Combine(Folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))) + (isPending ? ".pending.json" : ".json"));

    private async Task<CacheEntry?> ReadAsync(Uri uri, bool isPending, ILogger logger, CancellationToken cancellationToken)
    {
        var path = GetEntryPath(uri, isPending);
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

    private async Task WriteAsync(CacheEntry entry, bool isPending, ILogger logger)
    {
        var path = GetEntryPath(new(entry.Url), isPending);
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

    internal sealed record CacheEntry(string Url, string? ETag, string Contents, DateTimeOffset DownloadedAt, DateTimeOffset CheckedAt)
    {
        // the URL after redirects, if it differs from Url
        public string? RetrievedFrom { get; init; }
    }
}
