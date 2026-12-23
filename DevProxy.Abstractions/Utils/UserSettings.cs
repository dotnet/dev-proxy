// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Text.Json;

namespace DevProxy.Abstractions.Utils;

/// <summary>
/// Dev Proxy settings of the current user, stored in <c>settings.json</c> in
/// the Dev Proxy data folder. Unlike config files, which can be shared, these
/// settings apply only to the user's machine, so they can hold settings that a
/// config file must not control, like which URLs schemas are downloaded from.
/// </summary>
internal sealed class UserSettings
{
    internal const string FileName = "settings.json";
    internal const string SchemaDomainsSettingName = "trustedSchemaDomains";

    private static readonly Lock _cacheLock = new();
    private static (string Path, DateTime LastWriteTimeUtc, long Length, UserSettings Settings)? _cache;

    internal static UserSettings Default { get; } = new();

    // Like ProxyUtils.DataFolder, but also when the folder doesn't exist yet.
    // Otherwise the path would be relative and resolve against the current
    // folder, where a config file's repository could put its own settings.
    internal static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(
            OperatingSystem.IsWindows() ? Environment.SpecialFolder.LocalApplicationData : Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolderOption.DoNotVerify),
        "dev-proxy",
        FileName);

    /// <summary>
    /// URL prefixes that schemas can be downloaded from, in addition to Dev Proxy's own schemas.
    /// </summary>
    public IReadOnlyList<string> TrustedSchemaDomains { get; private init; } = [];

    /// <summary>
    /// Loads the settings from <paramref name="path"/>. The settings are
    /// reloaded when the file changes. A missing file has the default
    /// settings. A file that can't be read or isn't valid is reported with a
    /// warning and has the default settings, so that it doesn't grant anything.
    /// Invalid entries of <see cref="TrustedSchemaDomains"/> are reported with a
    /// warning and skipped, and the other entries apply.
    /// </summary>
    internal static UserSettings Load(string path, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(logger);

        // only the user's own settings file can grant anything
        if (!Path.IsPathFullyQualified(path))
        {
            logger.LogDebug("Ignoring Dev Proxy settings in {SettingsFile}, because the path isn't absolute", path);
            return Default;
        }

        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return Default;
        }

        lock (_cacheLock)
        {
            if (_cache is { } cache &&
                cache.Path == path &&
                cache.LastWriteTimeUtc == file.LastWriteTimeUtc &&
                cache.Length == file.Length)
            {
                return cache.Settings;
            }

            var settings = Read(path, logger);
            _cache = (path, file.LastWriteTimeUtc, file.Length, settings);
            return settings;
        }
    }

    private static UserSettings Read(string path, ILogger logger)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream, ProxyUtils.JsonDocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Invalid(path, "the root must be an object", logger);
            }

            List<string> trustedSchemaDomains = [];
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, SchemaDomainsSettingName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (property.Value.ValueKind != JsonValueKind.Array)
                {
                    return Invalid(path, $"{SchemaDomainsSettingName} must be an array of URL prefixes", logger);
                }
                var position = 0;
                foreach (var item in property.Value.EnumerateArray())
                {
                    position++;
                    if (item.ValueKind != JsonValueKind.String || !IsValidUrlPrefix(item.GetString()))
                    {
                        // the other entries still apply, so that one mistake doesn't untrust all of them
                        logger.LogWarning("Ignoring {Entry} of {SettingName} in {SettingsFile}. Use an absolute https:// URL prefix without credentials, query or fragment, like https://contoso.com/schemas/", DescribeInvalidEntry(item, position), SchemaDomainsSettingName, path);
                        continue;
                    }
                    trustedSchemaDomains.Add(item.GetString()!);
                }
            }

            return new() { TrustedSchemaDomains = trustedSchemaDomains };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Invalid(path, ex.Message, logger);
        }
    }

    internal static bool IsValidUrlPrefix(string? prefix) =>
        Uri.TryCreate(prefix, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment);

    // entries that might contain credentials, like objects, arrays or strings
    // with '@', are identified only by their position
    private static string DescribeInvalidEntry(JsonElement item, int position) =>
        item.ValueKind is JsonValueKind.Object or JsonValueKind.Array ||
        (item.ValueKind == JsonValueKind.String && item.GetString()!.Contains('@', StringComparison.Ordinal))
            ? string.Create(CultureInfo.InvariantCulture, $"entry {position}, which might contain credentials,")
            : string.Create(CultureInfo.InvariantCulture, $"entry {position} ({item.GetRawText()})");

    private static UserSettings Invalid(string path, string reason, ILogger logger)
    {
        logger.LogWarning("Ignoring Dev Proxy settings in {SettingsFile} because they're not valid: {Reason}", path, reason);
        return Default;
    }
}
