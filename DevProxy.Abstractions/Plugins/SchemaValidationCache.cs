// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;

namespace DevProxy.Abstractions.Plugins;

/// <summary>
/// Remembers, per process, which files passed schema validation so that
/// unchanged files aren't validated again on every load or hot reload.
/// Only passes are stored. A file is considered unchanged when its size,
/// last write time and (optionally) a hash of the validated contents match.
/// Passes don't apply after a schema is updated or the trusted schema
/// domains change (<see cref="Invalidate"/>), and passes against downloaded
/// schemas expire, so that the schemas are checked for updates again.
/// </summary>
internal static class SchemaValidationCache
{
    internal readonly record struct Key(string FilePath, string SchemaUrl, string? Section);
    // Generation is the schema generation when the version was taken, so that a
    // pass recorded while a schema is updated doesn't apply to the updated schema
    internal readonly record struct FileVersion(long Length, long LastWriteTimeUtcTicks, string? ContentHash, int Generation);

    // one entry per file, schema and section, so the cache doesn't grow when files change
    private static readonly ConcurrentDictionary<Key, (FileVersion Version, DateTimeOffset? ExpiresAt)> _passed = new();
    private static int _generation;

    internal static Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// Makes the passes recorded so far not apply anymore, for example after
    /// a schema was updated.
    /// </summary>
    public static void Invalidate() => Interlocked.Increment(ref _generation);

    public static Key CreateKey(string filePath, string schemaUrl, string? section = null) =>
        new(Path.GetFullPath(filePath), schemaUrl, section);

    public static FileVersion? GetFileVersion(string filePath, string? contentHash = null)
    {
        var fileInfo = new FileInfo(filePath);
        return fileInfo.Exists
            ? new(fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks, contentHash, Volatile.Read(ref _generation))
            : null;
    }

    /// <summary>
    /// Returns true if the contents read after <paramref name="versionBefore"/> was
    /// taken already passed validation. Call after reading the contents: the file
    /// must still match <paramref name="versionBefore"/>, so that an edit made while
    /// it was being read isn't mistaken for the version that passed.
    /// </summary>
    public static bool HasPassed(Key key, FileVersion? versionBefore) =>
        versionBefore is { } before &&
        _passed.TryGetValue(key, out var passed) &&
        passed.Version == before &&
        (passed.ExpiresAt is null || Now() < passed.ExpiresAt) &&
        GetFileVersion(key.FilePath, before.ContentHash) == before;

    /// <summary>
    /// Records the validation result. A pass is stored only if the file didn't
    /// change while it was being validated (<paramref name="versionBefore"/> is
    /// read before reading the file and compared with the current version).
    /// </summary>
    /// <param name="lifetime">How long the pass applies, or null if it applies until the file changes.</param>
    public static void SetResult(Key key, FileVersion? versionBefore, bool isValid, TimeSpan? lifetime = null)
    {
        if (isValid &&
            versionBefore is { } before &&
            GetFileVersion(key.FilePath, before.ContentHash) == before)
        {
            _passed[key] = (before, lifetime is null ? null : Now() + lifetime);
        }
        else
        {
            _ = _passed.TryRemove(key, out _);
        }
    }
}
