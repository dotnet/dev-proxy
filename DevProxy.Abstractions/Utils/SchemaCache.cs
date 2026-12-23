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
    Installed,
    /// <summary>A schema file on the local machine, which is used as-is, without caching.</summary>
    Local
}

/// <summary>
/// A schema document and where it came from. <see cref="Uri"/> is the URL
/// from which it was retrieved, after redirects, which is the base URL of its
/// references. <see cref="Redirects"/> are the URLs that the request was
/// redirected to, which must be trusted to use the document. <see cref="Date"/>
/// is when the copy was last confirmed to match the published schema.
/// </summary>
internal sealed record SchemaDocument(Uri Uri, string Contents, SchemaSource Source, DateTimeOffset? Date)
{
    internal IReadOnlyList<Uri> Redirects { get; init; } = [];

    /// <summary>
    /// The cache file of a downloaded copy that replaces the last working copy
    /// only after it's used successfully, or null for the working copy.
    /// </summary>
    internal string? PendingPath { get; init; }

    internal bool IsPending => PendingPath is not null;

    /// <summary>
    /// Whether this pending copy is an update of a working copy, which can be
    /// used instead if the update doesn't work.
    /// </summary>
    internal bool ReplacesWorkingCopy { get; init; }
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
/// A downloaded schema is stored as a pending copy, in a file specific to its
/// contents, and replaces the last working copy only when it and the schemas
/// it references are parsed successfully (<see cref="Commit"/>), so that a
/// broken update, like a maintenance page, doesn't replace a schema that works.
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
    /// The latest pending copy is used before the last working copy.
    /// </summary>
    /// <exception cref="InvalidDataException">The schema is longer than <paramref name="maxLength"/> characters,
    /// or <paramref name="mode"/> is <see cref="SchemaCacheMode.WorkingCopyOnly"/> and there's no working copy.</exception>
    /// <param name="updateCheckTimeout">The time left for checking for updates, if it's shorter than <see cref="UpdateCheckTimeout"/>.</param>
    internal async Task<SchemaDocument> LoadAsync(Uri uri, HttpClient httpClient, int maxLength, SchemaCacheMode mode, ILogger logger, CancellationToken cancellationToken, TimeSpan? updateCheckTimeout = null)
    {
        var workingCopy = await ReadWorkingCopyAsync(uri, logger, cancellationToken);
        if (mode == SchemaCacheMode.WorkingCopyOnly)
        {
            return workingCopy is null
                ? throw new InvalidDataException($"Schema {uri} doesn't have a working copy")
                : CreateDocument(uri, workingCopy, SchemaSource.Cached, workingCopy.CheckedAt, maxLength, pendingPath: null);
        }

        var pendingCopy = await ReadLatestPendingAsync(uri, logger, cancellationToken);
        // for example, a copy that a check recreated after another Dev Proxy
        // instance committed a newer copy
        if (pendingCopy is not null && workingCopy is not null && pendingCopy.Value.Entry.DownloadedAt < workingCopy.DownloadedAt)
        {
            TryDelete(pendingCopy.Value.Path);
            pendingCopy = null;
        }
        // an update that's too large for this load, for example a reference that
        // gets what's left of the size limit, is kept for loads that it fits
        if (pendingCopy is not null && workingCopy is not null &&
            pendingCopy.Value.Entry.Contents.Length > maxLength && workingCopy.Contents.Length <= maxLength)
        {
            logger.LogDebug("Updated copy of schema {SchemaUrl} is larger than {MaxLength} characters. Using the working copy", uri, maxLength);
            pendingCopy = null;
        }
        var entry = pendingCopy?.Entry ?? workingCopy;
        var pendingPath = pendingCopy?.Path;
        if (entry is null)
        {
            logger.LogDebug("Downloading schema {SchemaUrl}", uri);
            var response = await DownloadAsync(httpClient, uri, null, maxLength, cancellationToken);
            var now = Now();
            var downloaded = new CacheEntry(uri.AbsoluteUri, response.ETag, response.Contents!, now, now) { RedirectedTo = GetUrls(response.Redirects) };
            return CreateDocument(uri, downloaded, SchemaSource.Downloaded, now, maxLength, await WriteAsync(downloaded, isPending: true, logger));
        }

        if (entry.Contents.Length > maxLength)
        {
            throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters");
        }

        if (mode == SchemaCacheMode.CheckForUpdates)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(updateCheckTimeout is { } timeLeft && timeLeft < UpdateCheckTimeout ? timeLeft : UpdateCheckTimeout);
            try
            {
                var checkedDocument = await CheckForUpdateAsync(uri, entry, pendingPath, httpClient, maxLength, logger, timeoutCts.Token);
                return checkedDocument with { ReplacesWorkingCopy = checkedDocument.IsPending && workingCopy is not null };
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // including an update that redirects to a domain that isn't
                // trusted. The redirects of the cached copy are checked when it's used
                logger.LogDebug("Couldn't check schema {SchemaUrl} for updates ({ErrorMessage}). Using the copy cached on {CachedDate:u}", uri, ex.Message, entry.CheckedAt);
                return CreateDocument(uri, entry, SchemaSource.Cached, entry.CheckedAt, maxLength, pendingPath) with { ReplacesWorkingCopy = pendingPath is not null && workingCopy is not null };
            }
        }

        ScheduleBackgroundCheck(uri, entry, pendingPath, httpClient, maxLength, logger);
        logger.LogDebug("Using schema {SchemaUrl} cached on {CachedDate:u}", uri, entry.CheckedAt);
        return CreateDocument(uri, entry, SchemaSource.Cached, entry.CheckedAt, maxLength, pendingPath) with { ReplacesWorkingCopy = pendingPath is not null && workingCopy is not null };
    }

    /// <summary>
    /// Replaces the working copy of the schema at <paramref name="uri"/> with
    /// the pending copy <paramref name="document"/>, after it was used
    /// successfully, and removes the pending copies that are older than it.
    /// </summary>
    internal void Commit(Uri uri, SchemaDocument document, ILogger logger)
    {
        if (document.PendingPath is not { } pendingPath)
        {
            return;
        }

        try
        {
            // compared and replaced under a lock, so that Dev Proxy instances
            // that run at the same time don't replace a newer copy with an older one
            using var cacheLock = AcquireLock(uri);
            var pending = ReadEntry(uri, pendingPath);
            if (pending is null)
            {
                // another instance already committed or discarded it
                return;
            }
            var workingCopy = ReadEntry(uri, GetEntryPath(uri));
            // a response that finishes last isn't necessarily the newest, so an
            // update only replaces the working copy that it was checked against
            if (workingCopy is not null &&
                (GetVersion(workingCopy) != pending.BasedOn || workingCopy.DownloadedAt > pending.DownloadedAt))
            {
                logger.LogDebug("Cached schema {SchemaUrl} was updated by another Dev Proxy instance. Keeping its copy", uri);
                TryDelete(pendingPath);
                return;
            }
            File.Move(pendingPath, GetEntryPath(uri), overwrite: true);
            foreach (var path in GetPendingPaths(uri))
            {
                if (path == pendingPath || ReadEntry(uri, path) is not { } other || other.DownloadedAt <= pending.DownloadedAt)
                {
                    TryDelete(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Couldn't update cached schema {SchemaUrl}", uri);
        }
    }

    // a file that only one Dev Proxy instance can open at a time
    private FileStream AcquireLock(Uri uri)
    {
        _ = Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, GetHash(uri.AbsoluteUri) + ".lock");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 50)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static CacheEntry? ReadEntry(Uri uri, string path)
    {
        try
        {
            var entry = JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(path), ProxyUtils.JsonSerializerOptions);
            return entry is not null && entry.Url == uri.AbsoluteUri && entry.Contents is not null ? entry : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Removes the pending copy <paramref name="document"/> after it couldn't
    /// be used, so that the working copy is used instead.
    /// </summary>
    internal static void Discard(Uri uri, SchemaDocument document, ILogger logger)
    {
        if (document.PendingPath is not { } pendingPath)
        {
            return;
        }

        try
        {
            File.Delete(pendingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Couldn't remove cached schema {SchemaUrl}", uri);
        }
    }

    private static SchemaDocument CreateDocument(Uri uri, CacheEntry entry, SchemaSource source, DateTimeOffset date, int maxLength, string? pendingPath)
    {
        if (entry.Contents.Length > maxLength)
        {
            throw new InvalidDataException($"Schema {uri} is larger than {maxLength} characters");
        }

        var redirects = (entry.RedirectedTo ?? [])
            .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var redirect) ? redirect : null)
            .OfType<Uri>()
            .ToArray();
        return new(redirects.Length > 0 ? redirects[^1] : uri, entry.Contents, source, date)
        {
            Redirects = redirects,
            PendingPath = pendingPath
        };
    }

    /// <summary>
    /// Waits until the background checks that are running complete.
    /// </summary>
    internal Task WhenBackgroundChecksCompleteAsync() => Task.WhenAll(_backgroundChecks.Values);

    private void ScheduleBackgroundCheck(Uri uri, CacheEntry entry, string? pendingPath, HttpClient httpClient, int maxLength, ILogger logger)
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
                var document = await CheckForUpdateAsync(uri, entry, pendingPath, httpClient, maxLength, logger, timeoutCts.Token);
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
    private async Task<SchemaDocument> CheckForUpdateAsync(Uri uri, CacheEntry entry, string? pendingPath, HttpClient httpClient, int maxLength, ILogger logger, CancellationToken cancellationToken)
    {
        logger.LogDebug("Checking schema {SchemaUrl} for updates", uri);
        // the update replaces the working copy that the checked copy is based on,
        // only if it's still the working copy
        var basedOn = pendingPath is null ? GetVersion(entry) : entry.BasedOn;
        var retrievedFrom = entry.RedirectedTo is [.., var lastRedirect] ? lastRedirect : entry.Url;
        var response = await DownloadAsync(httpClient, uri, entry.ETag, maxLength, cancellationToken);
        if (response.Contents is null && response.Uri.AbsoluteUri != retrievedFrom)
        {
            // the ETag is of the schema at the URL that the request was redirected to before
            response = await DownloadAsync(httpClient, uri, null, maxLength, cancellationToken);
        }

        var now = Now();
        var redirects = GetUrls(response.Redirects);
        // a redirect chain through other hosts is an update, because the
        // hosts must be trusted to use the copy
        var redirectsChanged = !(entry.RedirectedTo ?? []).SequenceEqual(redirects ?? [], StringComparer.Ordinal);
        // the same contents with a new ETag are stored as an update, so that
        // the next check sends the new ETag
        if ((response.Contents is null || (response.Contents == entry.Contents && response.ETag == entry.ETag)) && !redirectsChanged)
        {
            // another Dev Proxy instance can replace the copy in the meantime,
            // so record the check separately for these contents instead of
            // rewriting the copy
            await WriteFileAsync(GetCheckPath(uri), new CheckRecord(entry.Url, GetHash(entry.Contents), now), entry.Url, logger);
            return CreateDocument(uri, entry with { CheckedAt = now }, SchemaSource.Cached, now, maxLength, pendingPath);
        }

        logger.LogDebug("Downloaded updated schema {SchemaUrl}", uri);
        // new contents without an ETag mustn't be revalidated with the ETag of the old contents
        var etag = response.Contents is null ? response.ETag ?? entry.ETag : response.ETag;
        var updated = new CacheEntry(uri.AbsoluteUri, etag, response.Contents ?? entry.Contents, now, now) { RedirectedTo = redirects, BasedOn = basedOn };
        var updatedPath = await WriteAsync(updated, isPending: true, logger);
        // the update replaces the pending copy that it was checked against,
        // so that pending copies that are never committed, like those of
        // optional references, don't pile up. Pending copies with the same
        // contents share a file
        if (pendingPath is not null && pendingPath != updatedPath)
        {
            TryDelete(pendingPath);
        }
        return CreateDocument(uri, updated, SchemaSource.Downloaded, now, maxLength, updatedPath);
    }

    private static List<string>? GetUrls(IReadOnlyList<Uri> uris) =>
        uris.Count == 0 ? null : [.. uris.Select(uri => uri.AbsoluteUri)];

    /// <returns>The schema, or null contents if the server reports that the cached copy
    /// is current, the URL from which it was retrieved, after redirects, and the URLs
    /// that the request was redirected to.</returns>
    /// <exception cref="InvalidDataException">The schema is longer than <paramref name="maxLength"/> characters.</exception>
    internal static async Task<(string? Contents, string? ETag, Uri Uri, IReadOnlyList<Uri> Redirects)> DownloadAsync(HttpClient httpClient, Uri uri, string? etag, int maxLength, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (etag is not null)
        {
            _ = request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var responseETag = response.Headers.ETag?.ToString();
        var retrievedFrom = response.RequestMessage?.RequestUri is { IsAbsoluteUri: true } finalUri ? finalUri : uri;
        // the policy's client records the redirects. Other clients only report where they ended up
        IReadOnlyList<Uri> redirects = response.RequestMessage?.Options.TryGetValue(SchemaNetworkPolicy.RedirectsKey, out var recordedRedirects) == true
            ? recordedRedirects
            : retrievedFrom == uri ? [] : [retrievedFrom];
        if (etag is not null && response.StatusCode == HttpStatusCode.NotModified)
        {
            return (null, responseETag, retrievedFrom, redirects);
        }

        _ = response.EnsureSuccessStatusCode();
        // Content-Length counts bytes and a character takes at most 4 bytes
        if (response.Content.Headers.ContentLength > maxLength * 4L)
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
        return (contents.ToString(), responseETag, retrievedFrom, redirects);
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

    private static string? GetVersion(CacheEntry? entry) =>
        entry is null ? null : $"{entry.DownloadedAt.UtcTicks}:{GetHash(entry.Contents)}";

    private static string GetHash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal string GetEntryPath(Uri uri) => Path.Combine(Folder, GetHash(uri.AbsoluteUri) + ".json");

    // specific to the contents and where they came from, so that committing or
    // discarding a pending copy doesn't affect another one
    private string GetPendingPath(CacheEntry entry) =>
        Path.Combine(Folder, $"{GetHash(entry.Url)}.pending.{GetHash($"{entry.Contents}\n{string.Join('\n', entry.RedirectedTo ?? [])}")[..16]}.json");

    private string GetCheckPath(Uri uri) => Path.Combine(Folder, GetHash(uri.AbsoluteUri) + ".checked.json");

    // the working copy, with the time of the last check that confirmed its contents
    private async Task<CacheEntry?> ReadWorkingCopyAsync(Uri uri, ILogger logger, CancellationToken cancellationToken)
    {
        var entry = await ReadAsync(uri, GetEntryPath(uri), logger, cancellationToken);
        return entry is null ? null : await ApplyCheckRecordAsync(uri, entry, cancellationToken);
    }

    private async Task<CacheEntry> ApplyCheckRecordAsync(Uri uri, CacheEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(GetCheckPath(uri));
            var check = await JsonSerializer.DeserializeAsync<CheckRecord>(stream, ProxyUtils.JsonSerializerOptions, cancellationToken);
            return check is not null && check.Url == entry.Url && check.CheckedAt > entry.CheckedAt && check.ContentsHash == GetHash(entry.Contents)
                ? entry with { CheckedAt = check.CheckedAt }
                : entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return entry;
        }
    }

    internal IEnumerable<string> GetPendingPaths(Uri uri)
    {
        try
        {
            return Directory.GetFiles(Folder, $"{GetHash(uri.AbsoluteUri)}.pending.*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task<(CacheEntry Entry, string Path)?> ReadLatestPendingAsync(Uri uri, ILogger logger, CancellationToken cancellationToken)
    {
        (CacheEntry Entry, string Path)? latest = null;
        foreach (var path in GetPendingPaths(uri))
        {
            if (await ReadAsync(uri, path, logger, cancellationToken) is { } entry &&
                (latest is null || entry.DownloadedAt > latest.Value.Entry.DownloadedAt))
            {
                latest = (entry, path);
            }
        }
        return latest is { } pending ? (await ApplyCheckRecordAsync(uri, pending.Entry, cancellationToken), pending.Path) : null;
    }

    private static async Task<CacheEntry?> ReadAsync(Uri uri, string path, ILogger logger, CancellationToken cancellationToken)
    {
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

    /// <returns>The path of the entry, which is written even if it couldn't be cached.</returns>
    private async Task<string> WriteAsync(CacheEntry entry, bool isPending, ILogger logger)
    {
        var path = isPending ? GetPendingPath(entry) : GetEntryPath(new(entry.Url));
        await WriteFileAsync(path, entry, entry.Url, logger);
        return path;
    }

    private async Task WriteFileAsync<T>(string path, T value, string url, ILogger logger)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            _ = Directory.CreateDirectory(Folder);
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, value, ProxyUtils.JsonSerializerOptions);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the cache is an optimization, so validation continues without it
            logger.LogDebug(ex, "Couldn't cache schema {SchemaUrl} in {CachePath}", url, path);
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception deleteEx) when (deleteEx is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed record CheckRecord(string Url, string ContentsHash, DateTimeOffset CheckedAt);

    internal sealed record CacheEntry(string Url, string? ETag, string Contents, DateTimeOffset DownloadedAt, DateTimeOffset CheckedAt)
    {
        // the URLs that the request was redirected to, in order
        public List<string>? RedirectedTo { get; init; }

        // the version of the working copy that an update was checked against
        public string? BasedOn { get; init; }
    }
}
