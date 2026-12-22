// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Configuration.Memory;

namespace DevProxy.Proxy;

/// <summary>
/// A config file included by the root config file through its <c>include</c> property.
/// </summary>
sealed record IncludedConfig(string FilePath, IConfigurationRoot Configuration);

/// <summary>
/// Two included config files that set the same global setting to different values.
/// </summary>
sealed record IncludedSettingConflict(string Setting, string FirstSource, string SecondSource)
{
    public string Message =>
        $"Setting '{Setting}' has different values in included config files '{FirstSource}' and '{SecondSource}'. Set '{Setting}' in the root config file to choose the value to use.";
}

/// <summary>
/// Composes the root config file with the config files it includes.
/// Each included config keeps its own plugins, URLs to watch and plugin
/// config sections. Global settings from included configs are merged and
/// settings defined in the root config file take precedence.
/// </summary>
static class ConfigComposition
{
    internal const string IncludeKey = "include";

    private static readonly HashSet<string> _nonGlobalKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "$schema",
        "plugins",
        "urlsToWatch",
        // An included config file's env only resolves placeholders in that file
        "env",
        // Dev Proxy ignores this legacy setting, so different values don't conflict
        "requiredVersion",
        IncludeKey
    };

    // Global settings that contain paths relative to the config file that defines them
    private static readonly HashSet<string> _pathSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "reportsFolder"
    };

    internal static bool HasIncludes(IConfiguration configuration) =>
        configuration.GetSection(IncludeKey).Exists();

    /// <summary>
    /// Returns the full paths of the config files included by the root config file.
    /// </summary>
    /// <exception cref="InvalidOperationException">The include list is invalid.</exception>
    internal static List<string> GetIncludePaths(IConfiguration configuration, string rootConfigFile)
    {
        var section = configuration.GetSection(IncludeKey);
        if (!section.Exists())
        {
            return [];
        }

        // Config providers represent empty arrays with an empty value
        if (section.Value is { Length: 0 })
        {
            return [];
        }

        if (section.Value is not null)
        {
            throw new InvalidOperationException($"The '{IncludeKey}' property in '{rootConfigFile}' must be an array of config file paths.");
        }

        var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var rootFullPath = Path.GetFullPath(rootConfigFile);
        var seen = new HashSet<string>(comparer);
        var paths = new List<string>();
        foreach (var entry in section.GetChildren())
        {
            var value = entry.Value;
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException($"The '{IncludeKey}' property in '{rootConfigFile}' contains an empty path.");
            }

            var fullPath = ProxyUtils.GetFullPath(value.Replace('\\', Path.DirectorySeparatorChar), rootFullPath);
            if (comparer.Equals(fullPath, rootFullPath))
            {
                throw new InvalidOperationException($"Config file '{rootConfigFile}' can't include itself.");
            }
            if (!seen.Add(fullPath))
            {
                throw new InvalidOperationException($"Config file '{fullPath}' is included more than once in '{rootConfigFile}'.");
            }
            if (!File.Exists(fullPath))
            {
                throw new InvalidOperationException($"Included config file '{value}' not found. Resolved path: '{fullPath}'.");
            }

            paths.Add(fullPath);
        }

        return paths;
    }

    /// <summary>
    /// Loads a config file included by the root config file.
    /// </summary>
    /// <exception cref="InvalidOperationException">The included config file includes other config files.</exception>
    internal static IncludedConfig LoadInclude(string filePath, IReadOnlyDictionary<string, string>? environmentVariables)
    {
        var configuration = new ConfigurationBuilder()
            .AddConfigFile(filePath, optional: false, reloadOnChange: false, environmentVariables: environmentVariables)
            .Build();

        if (HasIncludes(configuration))
        {
            throw new InvalidOperationException($"Included config file '{filePath}' can't include other config files. Add all includes to the root config file.");
        }

        return new(filePath, configuration);
    }

    /// <summary>
    /// Loads all config files included by the root config file.
    /// </summary>
    /// <exception cref="InvalidOperationException">An include is invalid.</exception>
    internal static List<IncludedConfig> LoadIncludes(IConfiguration configuration, string rootConfigFile, IReadOnlyDictionary<string, string>? environmentVariables)
    {
        var includeEnvironmentVariables = GetIncludeEnvironmentVariables(configuration, environmentVariables);
        return [.. GetIncludePaths(configuration, rootConfigFile).Select(p => LoadInclude(p, includeEnvironmentVariables))];
    }

    /// <summary>
    /// Returns the variables to resolve placeholders in included config files:
    /// the <c>env</c> section of the root config file, overridden by the
    /// variables passed with <c>--env</c>.
    /// </summary>
    internal static Dictionary<string, string> GetIncludeEnvironmentVariables(IConfiguration configuration, IReadOnlyDictionary<string, string>? environmentVariables)
    {
        var variables = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var variable in configuration.GetSection("env").GetChildren())
        {
            if (variable.Value is not null)
            {
                variables[variable.Key] = variable.Value;
            }
        }
        foreach (var (name, value) in environmentVariables ?? new Dictionary<string, string>())
        {
            variables[name] = value;
        }
        return variables;
    }

    /// <summary>
    /// Merges the global settings of the included config files. Settings that the
    /// root config file defines are skipped because the root config wins. Settings
    /// that different included configs define with different values are reported
    /// as conflicts.
    /// </summary>
    internal static Dictionary<string, string?> MergeGlobalSettings(
        IConfiguration rootConfiguration,
        IEnumerable<IncludedConfig> includes,
        out List<IncludedSettingConflict> conflicts) =>
        MergeGlobalSettings(rootConfiguration, includes, out conflicts, out _);

    /// <inheritdoc cref="MergeGlobalSettings(IConfiguration, IEnumerable{IncludedConfig}, out List{IncludedSettingConflict})"/>
    /// <param name="sources">The included config file that supplies each merged
    /// top-level setting, by setting name.</param>
    internal static Dictionary<string, string?> MergeGlobalSettings(
        IConfiguration rootConfiguration,
        IEnumerable<IncludedConfig> includes,
        out List<IncludedSettingConflict> conflicts,
        out Dictionary<string, IncludedConfig> sources)
    {
        conflicts = [];
        sources = new(StringComparer.OrdinalIgnoreCase);
        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var settingSources = new Dictionary<string, (string Source, Dictionary<string, string?> Values)>(StringComparer.OrdinalIgnoreCase);
        // Exists() is false for settings that the root config clears, for
        // example with 'null', so check which settings the root declares
        var rootSettings = rootConfiguration.AsEnumerable()
            .Select(kvp => kvp.Key.Split(ConfigurationPath.KeyDelimiter)[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var include in includes)
        {
            var pluginSections = GetPluginConfigSections(include.Configuration);
            foreach (var setting in include.Configuration.GetChildren())
            {
                if (_nonGlobalKeys.Contains(setting.Key) ||
                    pluginSections.Contains(setting.Key) ||
                    rootSettings.Contains(setting.Key))
                {
                    continue;
                }

                // Plugin config sections can be nested in other settings, for
                // example 'settings:latency'. They belong to the included file.
                var values = GetLeafValues(setting, include.FilePath)
                    .Where(kvp => !pluginSections.Any(section => IsInSection(kvp.Key, section)))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
                if (values.Count == 0)
                {
                    continue;
                }

                if (settingSources.TryGetValue(setting.Key, out var existing))
                {
                    if (!AreEqual(existing.Values, values))
                    {
                        conflicts.Add(new(setting.Key, existing.Source, include.FilePath));
                    }
                    continue;
                }

                settingSources[setting.Key] = (include.FilePath, values);
                sources[setting.Key] = include;
                foreach (var (key, value) in values)
                {
                    merged[key] = value;
                }
            }
        }

        return merged;
    }

    /// <summary>
    /// Adds global settings from the config files included by the root config
    /// file to the configuration with a lower priority than the root config file.
    /// </summary>
    /// <exception cref="InvalidOperationException">The includes are invalid or conflict.</exception>
    internal static void AddIncludedGlobalSettings(ConfigurationManager configuration, string rootConfigFile, IReadOnlyDictionary<string, string>? environmentVariables)
    {
        if (!HasIncludes(configuration))
        {
            return;
        }

        var includes = LoadIncludes(configuration, rootConfigFile, environmentVariables);
        // Report unresolved placeholders in included config files the same way
        // as those in the root config file. Added before checking for conflicts,
        // so that they're also reported when startup fails.
        foreach (var include in includes)
        {
            var unresolved = GetUnresolvedEnvironmentVariables(include.Configuration);
            if (unresolved.Count > 0)
            {
                configuration.Sources.Add(new UnresolvedPlaceholdersSource(include.FilePath, unresolved));
            }
        }

        var settings = MergeGlobalSettings(configuration, includes, out var conflicts);
        if (conflicts.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, conflicts.Select(c => c.Message)));
        }

        if (settings.Count > 0)
        {
            configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = settings });
        }
    }

    /// <summary>
    /// Returns the names of environment variables referenced in the configuration
    /// that couldn't be resolved, without duplicates.
    /// </summary>
    internal static List<string> GetUnresolvedEnvironmentVariables(IConfiguration configuration) =>
        configuration is IConfigurationRoot root
            ? [.. root.Providers.OfType<IEnvironmentVariablePlaceholderProvider>()
                .SelectMany(p => p.UnresolvedEnvironmentVariables)
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)]
            : [];

    internal static HashSet<string> GetPluginConfigSections(IConfiguration configuration) =>
        configuration.GetSection("plugins").GetChildren()
            .Select(p => p["configSection"])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, string?> GetLeafValues(IConfigurationSection setting, string configFile)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (setting.Value is not null)
        {
            // Blank paths mean that the setting is unset, so keep them as-is
            values[setting.Path] = _pathSettings.Contains(setting.Key) && !string.IsNullOrWhiteSpace(setting.Value)
                ? ProxyUtils.GetFullPath(setting.Value, configFile)
                : setting.Value;
            return values;
        }

        AddLeafValues(setting, values);
        return values;
    }

    // Keeps leaves without a value, like empty arrays, so that they're
    // compared with the values of other included config files
    private static void AddLeafValues(IConfigurationSection section, Dictionary<string, string?> values)
    {
        var children = section.GetChildren().ToList();
        if (children.Count == 0)
        {
            values[section.Path] = section.Value;
            return;
        }

        foreach (var child in children)
        {
            AddLeafValues(child, values);
        }
    }

    private static bool IsInSection(string key, string section) =>
        key.Equals(section, StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith(section + ConfigurationPath.KeyDelimiter, StringComparison.OrdinalIgnoreCase);

    private static bool AreEqual(Dictionary<string, string?> first, Dictionary<string, string?> second) =>
        first.Count == second.Count &&
        first.All(kvp => second.TryGetValue(kvp.Key, out var value) && AreEqual(kvp.Value, value));

    // JSON and YAML config files represent booleans with different casing
    private static bool AreEqual(string? first, string? second) =>
        string.Equals(first, second, StringComparison.Ordinal) ||
        (bool.TryParse(first, out var firstBool) && bool.TryParse(second, out var secondBool) && firstBool == secondBool);
}

/// <summary>
/// A configuration source without values that reports the unresolved environment
/// variable placeholders of an included config file, so that they're logged with
/// those of the root config file.
/// </summary>
sealed class UnresolvedPlaceholdersSource(string path, IReadOnlyCollection<string> unresolvedEnvironmentVariables) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new UnresolvedPlaceholdersProvider(path, unresolvedEnvironmentVariables);
}

sealed class UnresolvedPlaceholdersProvider(string path, IReadOnlyCollection<string> unresolvedEnvironmentVariables) :
    ConfigurationProvider, IEnvironmentVariablePlaceholderProvider
{
    public string? Path => path;
    public IReadOnlyCollection<string> UnresolvedEnvironmentVariables => unresolvedEnvironmentVariables;
}
