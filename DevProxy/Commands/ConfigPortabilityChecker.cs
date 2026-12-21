// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using DevProxy.Proxy;
using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DevProxy.Commands;

/// <summary>
/// Finds settings that keep a Dev Proxy configuration from working unchanged
/// on another machine, CI runner or coding agent sandbox.
/// </summary>
/// <remarks>
/// Settings that depend on this machine (absolute paths, paths outside the
/// project, missing files, process IDs) are warnings, or errors when
/// <c>portable</c> is set. Settings that are portable but can conflict on
/// other machines (fixed ports and IP addresses) are always warnings.
/// </remarks>
static partial class ConfigPortabilityChecker
{
    internal const string NpmPackageName = "@devproxy/cli";

    internal enum PathKind
    {
        File,
        Folder,
        // created by Dev Proxy if it doesn't exist
        Output
    }

    /// <summary>
    /// Plugin settings that reference files or folders. Dev Proxy resolves
    /// them relative to the configuration file.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, PathKind> PluginPathSettings =
        new Dictionary<string, PathKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["apiFile"] = PathKind.File,
            ["apiSpecsFolderPath"] = PathKind.Folder,
            ["customResponseFile"] = PathKind.File,
            ["errorsFile"] = PathKind.File,
            ["mockFile"] = PathKind.File,
            ["mocksFile"] = PathKind.File,
            ["pricesFile"] = PathKind.File,
            ["rewritesFile"] = PathKind.File,
            ["signingKeyFile"] = PathKind.Output,
            ["specFile"] = PathKind.File,
            ["specFiles"] = PathKind.File,
            ["specsFolder"] = PathKind.Folder,
            ["typesFilePath"] = PathKind.File
        };

    /// <summary>
    /// Plugin settings that point to software installed on this machine.
    /// </summary>
    internal static readonly IReadOnlySet<string> MachineSpecificPluginSettings =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "preferredBrowserPath"
        };

    /// <summary>
    /// Input files that plugins read from a default path, relative to the
    /// configuration file, when the setting is omitted. <c>IsUsed</c> returns
    /// whether the plugin reads the file with its configuration section,
    /// which is null when the plugin has no configSection.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, PluginDefaultInputFile> PluginDefaultInputFiles =
        new Dictionary<string, PluginDefaultInputFile>(StringComparer.Ordinal)
        {
            ["CrudApiPlugin"] = new("apiFile", "api.json", AlwaysUsed),
            ["EntraMockResponsePlugin"] = new("mocksFile", "mocks.json", AreMocksEnabled),
            ["GenericRandomErrorPlugin"] = new("errorsFile", "errors.json", AlwaysUsed),
            ["GraphMockResponsePlugin"] = new("mocksFile", "mocks.json", AreMocksEnabled),
            ["LanguageModelRateLimitingPlugin"] = new("customResponseFile", "token-limit-response.json", IsCustomResponseEnabled),
            ["MockRequestPlugin"] = new("mockFile", "mock-request.json", AlwaysUsed),
            ["MockResponsePlugin"] = new("mocksFile", "mocks.json", AreMocksEnabled),
            ["MockStdioResponsePlugin"] = new("mocksFile", "stdio-mocks.json", AreMocksEnabled),
            ["RateLimitingPlugin"] = new("customResponseFile", "rate-limit-response.json", IsCustomResponseEnabled),
            ["RewritePlugin"] = new("rewritesFile", "rewrites.json", AlwaysUsed),
            ["WebSocketMockResponsePlugin"] = new("mocksFile", "websocket-mocks.json", AreMocksEnabled)
        };

    internal sealed record PluginDefaultInputFile(string Setting, string DefaultValue, Func<IConfigurationSection?, bool> IsUsed);

    private static bool AlwaysUsed(IConfigurationSection? section) => true;

    // --no-mocks and similar options can also disable mocks, but only when starting Dev Proxy
    private static bool AreMocksEnabled(IConfigurationSection? section) =>
        !bool.TryParse(section?["noMocks"], out var noMocks) || !noMocks;

    private static bool IsCustomResponseEnabled(IConfigurationSection? section) =>
        string.Equals(section?["whenLimitExceeded"], "Custom", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] npmDependencySections = ["dependencies", "devDependencies", "optionalDependencies"];

    /// <summary>
    /// A config file and the source reported with its findings: null for the
    /// root config file, otherwise the path of the included config file.
    /// </summary>
    internal sealed record ConfigFile(string Path, IConfiguration Configuration, string? Source);

    /// <summary>
    /// Checks the settings that belong to a config file: its includes, its
    /// plugins and their configuration sections, and its schemas.
    /// </summary>
    /// <param name="requiredVersion">The Dev Proxy version that the composed
    /// configuration requires, which the root config file can set for its
    /// included config files.</param>
    internal static void CheckFile(
        ConfigFile configFile,
        IEnumerable<(int Index, string? Name, string? PluginPath, string? ConfigSection)> enabledPlugins,
        string? requiredVersion,
        bool portable,
        List<ConfigCommand.ValidationMessage> errors,
        List<ConfigCommand.ValidationMessage> warnings)
    {
        var context = CreateContext(configFile, portable, errors, warnings);
        var configuration = configFile.Configuration;

        foreach (var include in configuration.GetSection(ConfigComposition.IncludeKey).GetChildren())
        {
            // a missing included config file is already reported as an error.
            // Dev Proxy treats backslashes in includes as separators on every OS.
            CheckPath(context, $"{ConfigComposition.IncludeKey}[{include.Key}]", include.Value, PathKind.Output, normalizeSeparators: true);
        }

        var configSections = new List<string>();
        foreach (var (index, name, pluginPath, configSectionName) in enabledPlugins)
        {
            // a missing plugin assembly is already reported as an error
            CheckPath(context, $"plugins[{index}].pluginPath", pluginPath, PathKind.Output);
            CheckDefaultInputFile(context, index, name, configSectionName, configuration);

            if (string.IsNullOrWhiteSpace(configSectionName) ||
                configSections.Contains(configSectionName, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }
            configSections.Add(configSectionName);
            CheckPluginSection(context, configSectionName, configuration.GetSection(configSectionName));
        }

        CheckSchemaVersions(context, configuration, configSections, requiredVersion);
    }

    /// <summary>
    /// Checks the global settings of the composed configuration once. Like at
    /// startup, a setting comes from the root config file, unless only an
    /// included config file sets it, and is checked in the context of the
    /// config file that supplies it.
    /// </summary>
    /// <param name="includedSettings">The included config file that supplies
    /// each global setting that the root config file doesn't set.</param>
    internal static void CheckGlobalSettings(
        ConfigFile rootConfigFile,
        IReadOnlyDictionary<string, ConfigFile> includedSettings,
        bool portable,
        List<ConfigCommand.ValidationMessage> errors,
        List<ConfigCommand.ValidationMessage> warnings)
    {
        ConfigFile GetOwner(string setting) => includedSettings.GetValueOrDefault(setting) ?? rootConfigFile;
        CheckContext GetContext(ConfigFile owner) => CreateContext(owner, portable, errors, warnings);

        var reportsFolder = GetOwner("reportsFolder");
        CheckPath(GetContext(reportsFolder), "reportsFolder", reportsFolder.Configuration["reportsFolder"], PathKind.Output);

        var watchPids = GetOwner("watchPids");
        CheckWatchPids(GetContext(watchPids), watchPids.Configuration);
        foreach (var (key, defaultPort, optionName) in new[] { ("port", ProxyConfiguration.DefaultPort, "--port"), ("apiPort", ProxyConfiguration.DefaultApiPort, "--api-port") })
        {
            var owner = GetOwner(key);
            CheckFixedPort(GetContext(owner), owner.Configuration, key, defaultPort, optionName);
        }
        foreach (var key in new[] { "ipAddress", "apiIpAddress" })
        {
            var owner = GetOwner(key);
            CheckFixedIPAddress(GetContext(owner), owner.Configuration, key);
        }

        var requiredVersion = GetOwner(VersionRequirement.ConfigKey);
        if (portable && string.IsNullOrWhiteSpace(requiredVersion.Configuration[VersionRequirement.ConfigKey]))
        {
            GetContext(requiredVersion).AddWarning(VersionRequirement.ConfigKey,
                $"The configuration doesn't specify which Dev Proxy version it needs. Set '{VersionRequirement.ConfigKey}', for example to {GetSuggestedRequiredVersion(ProxyUtils.ProductVersion)}, so that everyone uses a compatible version");
        }

        CheckNpmVersion(GetContext(rootConfigFile), rootConfigFile.Path);
    }

    /// <summary>
    /// Returns the value of a global setting in the composed configuration.
    /// </summary>
    internal static string? GetGlobalSetting(ConfigFile rootConfigFile, IReadOnlyDictionary<string, ConfigFile> includedSettings, string setting) =>
        (includedSettings.GetValueOrDefault(setting) ?? rootConfigFile).Configuration[setting];

    private static CheckContext CreateContext(
        ConfigFile configFile,
        bool portable,
        List<ConfigCommand.ValidationMessage> errors,
        List<ConfigCommand.ValidationMessage> warnings) =>
        new(Path.GetDirectoryName(configFile.Path) ?? ".",
            GetProjectRoot(configFile.Path),
            portable,
            errors,
            warnings,
            configFile.Source);

    /// <summary>
    /// Returns the root folder of the project that contains the config file:
    /// the nearest folder with a .git folder or file, otherwise the folder
    /// that contains .devproxy, otherwise the config file's folder.
    /// </summary>
    internal static string GetProjectRoot(string configFile)
    {
        var configFolder = Path.GetDirectoryName(Path.GetFullPath(configFile))!;

        for (var dir = new DirectoryInfo(configFolder); dir is not null; dir = dir.Parent)
        {
            var git = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
            {
                return dir.FullName;
            }
        }

        for (var dir = new DirectoryInfo(configFolder); dir is not null; dir = dir.Parent)
        {
            if (string.Equals(dir.Name, ConfigCommand.ProjectConfigFolderName, StringComparison.OrdinalIgnoreCase))
            {
                return dir.Parent?.FullName ?? configFolder;
            }
        }

        return configFolder;
    }

    private static void CheckDefaultInputFile(CheckContext context, int index, string? pluginName, string? configSectionName, IConfiguration configuration)
    {
        if (pluginName is null || !PluginDefaultInputFiles.TryGetValue(pluginName, out var input))
        {
            return;
        }

        var section = string.IsNullOrWhiteSpace(configSectionName) ? null : configuration.GetSection(configSectionName);
        var configuredValue = section?[input.Setting];
        if (!input.IsUsed(section))
        {
            return;
        }

        var settingPath = section is null ? $"plugins[{index}]" : $"{configSectionName!.Replace(':', '.')}.{input.Setting}";
        // the plugin always reads this file, so a blank value points at a file that doesn't exist
        if (configuredValue is not null && string.IsNullOrWhiteSpace(configuredValue))
        {
            context.AddMachineDependent(settingPath,
                $"{pluginName} reads the file in '{input.Setting}', but the value is blank, so file not found. Set it to a file in the project or remove it to use '{input.DefaultValue}'");
            return;
        }

        // a configured path is checked with the other plugin settings
        if (configuredValue is not null)
        {
            return;
        }

        var fullPath = Path.GetFullPath(input.DefaultValue, context.ConfigFolder);
        if (!CheckLinkTarget(context, settingPath, input.DefaultValue, fullPath, PathKind.File))
        {
            return;
        }

        if (!File.Exists(fullPath))
        {
            context.AddMachineDependent(settingPath,
                $"{pluginName} reads '{input.DefaultValue}' by default, but file '{fullPath}' not found. Add it to the project or set '{input.Setting}' in the plugin's configuration section");
        }
    }

    private static void CheckPluginSection(CheckContext context, string configSectionName, IConfigurationSection section)
    {
        var settingPathPrefix = configSectionName.Replace(':', '.');
        foreach (var setting in section.GetChildren())
        {
            var settingPath = $"{settingPathPrefix}.{setting.Key}";
            if (PluginPathSettings.TryGetValue(setting.Key, out var kind))
            {
                if (setting.Value is not null)
                {
                    CheckPath(context, settingPath, setting.Value, kind);
                    continue;
                }

                foreach (var item in setting.GetChildren())
                {
                    CheckPath(context, $"{settingPath}[{item.Key}]", item.Value, kind);
                }
            }
            else if (MachineSpecificPluginSettings.Contains(setting.Key) &&
                !string.IsNullOrWhiteSpace(setting.Value))
            {
                context.AddMachineDependent(settingPath,
                    $"'{setting.Value}' refers to software installed on this machine, which might not exist on other machines. Remove it to use the default");
            }
        }
    }

    private static void CheckPath(CheckContext context, string settingPath, string? value, PathKind kind, bool normalizeSeparators = false)
    {
        if (string.IsNullOrWhiteSpace(value) || IsWebUrl(value))
        {
            return;
        }

        // Plugins use the value as-is, so surrounding spaces are part of the path
        var path = normalizeSeparators ? value.Replace('\\', '/') : value;
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            context.AddMachineDependent(settingPath,
                $"'{EscapeControlCharacters(value)}' isn't a valid path because it contains invalid characters. Remove them");
            return;
        }

        // ~appFolder resolves to the Dev Proxy installation on every machine
        if (path.StartsWith("~appFolder", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (path.StartsWith("~dataFolder", StringComparison.OrdinalIgnoreCase))
        {
            context.AddMachineDependent(settingPath,
                $"'{value}' points to the Dev Proxy data folder on this machine, which isn't part of the project. Move it into the project and use a path relative to the config file");
            return;
        }

        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            context.AddMachineDependent(settingPath,
                $"'{value}' points to the home folder on this machine. Move it into the project and use a path relative to the config file");
            return;
        }

        if (IsAbsolutePath(path))
        {
            context.AddMachineDependent(settingPath,
                $"'{value}' is an absolute path, which might not exist on other machines. Move it into the project and use a path relative to the config file");
            return;
        }

        // Plugins load relative paths as-is, and only Windows treats a backslash as a separator
        if (path.Contains('\\', StringComparison.Ordinal))
        {
            context.AddMachineDependent(settingPath,
                $"'{value}' uses backslashes, which work only on Windows. Use forward slashes instead");
        }

        // A name that's valid on this machine can still break the setup on Windows
        if (GetInvalidWindowsName(path) is { } invalidName)
        {
            context.AddMachineDependent(settingPath,
                $"'{EscapeControlCharacters(value)}' contains '{EscapeControlCharacters(invalidName.Name)}', which Windows doesn't allow as a file or folder name because {invalidName.Reason}. Rename it");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path, context.ConfigFolder);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            context.AddMachineDependent(settingPath, $"'{EscapeControlCharacters(value)}' isn't a valid path: {ex.Message}");
            return;
        }

        if (!IsInFolder(fullPath, context.ProjectRoot))
        {
            context.AddMachineDependent(settingPath,
                $"'{value}' resolves to '{fullPath}', outside the project folder '{context.ProjectRoot}'. Move it into the project");
            return;
        }

        if (!CheckLinkTarget(context, settingPath, value, fullPath, kind))
        {
            return;
        }

        var exists = kind switch
        {
            PathKind.File => File.Exists(fullPath),
            PathKind.Folder => Directory.Exists(fullPath),
            _ => true
        };
        if (!exists)
        {
            context.AddMachineDependent(settingPath,
                $"{(kind == PathKind.Folder ? "Folder" : "File")} '{fullPath}' not found. Add it to the project or update the path");
        }
    }

    /// <summary>
    /// Reports a path that goes through a symbolic link to a target outside
    /// the project, or to a target that doesn't exist. Returns false when it
    /// reported a finding.
    /// </summary>
    private static bool CheckLinkTarget(CheckContext context, string settingPath, string value, string fullPath, PathKind kind)
    {
        var resolvedProjectRoot = ResolveLinks(context.ProjectRoot, null).Path;
        var (resolvedPath, isBroken, absoluteLink, escapingLink, _) = ResolveLinks(fullPath, new(context.ProjectRoot, resolvedProjectRoot));
        if (isBroken)
        {
            context.AddMachineDependent(settingPath,
                $"'{value}' goes through a symbolic link to '{resolvedPath}', which doesn't exist. Add the {(kind == PathKind.Folder ? "folder" : "file")} to the project or update the path");
            return false;
        }

        if (string.Equals(resolvedPath, fullPath, StringComparison.Ordinal))
        {
            return true;
        }

        if (!IsInFolder(resolvedPath, resolvedProjectRoot))
        {
            context.AddMachineDependent(settingPath,
                $"'{value}' goes through a symbolic link to '{resolvedPath}', outside the project folder '{context.ProjectRoot}'. Move the target into the project");
            return false;
        }

        // a copied project breaks even when the chain comes back into the project,
        // because the target outside the project isn't copied
        if (escapingLink is { } escape)
        {
            context.AddMachineDependent(settingPath,
                $"'{value}' goes through symbolic link '{escape.Link}', whose target depends on '{escape.Target}', outside the project folder '{context.ProjectRoot}'. Move the target into the project");
            return false;
        }

        if (absoluteLink is not null)
        {
            context.AddMachineDependent(settingPath,
                $"'{value}' goes through symbolic link '{absoluteLink}', which has an absolute target that breaks when the project is in another folder. Recreate the link with a relative target");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves symbolic links in every segment of the path. Segments after
    /// the first one that doesn't exist are appended as-is. Also returns the
    /// first link in the project that has an absolute target, the first link
    /// in the project whose target depends on a location outside the project,
    /// and the first location outside the project that the resolution visited.
    /// Links outside the project, like system links, aren't evaluated.
    /// </summary>
    private static (string Path, bool IsBroken, string? AbsoluteLink, (string Link, string Target)? EscapingLink, string? OutsideLocation) ResolveLinks(
        string fullPath, ProjectRoots? projectRoots, int depth = 0)
    {
        var root = Path.GetPathRoot(fullPath);
        // the limit stops link cycles, like the OS does
        if (string.IsNullOrEmpty(root) || depth > MaxSymbolicLinkDepth)
        {
            return (fullPath, depth > MaxSymbolicLinkDepth, null, null, null);
        }

        string? absoluteLink = null;
        (string Link, string Target)? escapingLink = null;
        string? outsideLocation = null;

        void Visit(string location)
        {
            if (outsideLocation is null && projectRoots is not null && projectRoots.IsOutside(location))
            {
                outsideLocation = location;
            }
        }

        var segments = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            // link targets can contain . and .., which apply to the resolved path
            if (segments[i] == ".")
            {
                continue;
            }
            if (segments[i] == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                Visit(current);
                continue;
            }

            var candidate = Path.Combine(current, segments[i]);
            Visit(candidate);
            var info = new FileInfo(candidate);
            if (info.LinkTarget is null)
            {
                if (!info.Exists && !Directory.Exists(candidate))
                {
                    return (Path.Combine([candidate, .. segments[(i + 1)..]]), false, absoluteLink, escapingLink, outsideLocation);
                }

                current = candidate;
                continue;
            }

            // the project folder itself can be reached through a link, like an alias
            // for the checkout, which isn't part of the project
            var isInProject = projectRoots?.ContainsBelowRoot(candidate) == true;
            if (absoluteLink is null && isInProject && Path.IsPathRooted(info.LinkTarget))
            {
                absoluteLink = candidate;
            }

            // a relative target that goes above the project folder depends on the
            // folder names outside the project, even when it comes back inside
            if (escapingLink is null && isInProject && !Path.IsPathRooted(info.LinkTarget) &&
                projectRoots!.GetTextualEscape(current, info.LinkTarget) is { } textualEscape)
            {
                escapingLink = (candidate, textualEscape);
            }

            // Windows applies .. in a link target to the target text, while macOS and
            // Linux apply it after resolving the links that precede it
            var linkTarget = OperatingSystem.IsWindows()
                ? Path.GetFullPath(info.LinkTarget, current)
                : Path.Combine(current, info.LinkTarget);
            var (targetPath, isBroken, nestedAbsoluteLink, nestedEscapingLink, targetOutsideLocation) = ResolveLinks(linkTarget, projectRoots, depth + 1);
            absoluteLink ??= nestedAbsoluteLink;
            // a copied project breaks when the target depends on anything outside
            // the project, even when the chain comes back into the project
            if (escapingLink is null && isInProject && targetOutsideLocation is not null)
            {
                escapingLink = (candidate, targetOutsideLocation);
            }
            escapingLink ??= nestedEscapingLink;
            outsideLocation ??= targetOutsideLocation;
            if (isBroken || (!File.Exists(targetPath) && !Directory.Exists(targetPath)))
            {
                return (Path.Combine([targetPath, .. segments[(i + 1)..]]), true, absoluteLink, escapingLink, outsideLocation);
            }

            current = targetPath;
        }

        return (current, false, absoluteLink, escapingLink, outsideLocation);
    }

    /// <summary>
    /// The project folder as configured and with its symbolic links resolved.
    /// </summary>
    private sealed record ProjectRoots(string Root, string ResolvedRoot)
    {
        public bool Contains(string location) => IsInFolder(location, Root) || IsInFolder(location, ResolvedRoot);

        public bool ContainsBelowRoot(string location) =>
            Contains(location) && !IsSameFolder(location, Root) && !IsSameFolder(location, ResolvedRoot);

        private static bool IsSameFolder(string location, string folder) =>
            IsInFolder(location, folder) && IsInFolder(folder, location);

        // the folders above the project are part of every path into it
        public bool IsOutside(string location) =>
            !Contains(location) && !IsAncestor(location, Root) && !IsAncestor(location, ResolvedRoot);

        /// <summary>
        /// Reads a relative link target as text from the link's folder and returns
        /// the first location above the project folder that it names, if any.
        /// </summary>
        public string? GetTextualEscape(string linkFolder, string linkTarget)
        {
            var projectRoot = IsInFolder(linkFolder, Root) ? Root : ResolvedRoot;
            var relativeFolder = Path.GetRelativePath(projectRoot, linkFolder);
            var depth = relativeFolder == "." ? 0 : relativeFolder.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length;
            var location = linkFolder;
            foreach (var segment in linkTarget.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == ".")
                {
                    continue;
                }

                if (segment == "..")
                {
                    location = Path.GetDirectoryName(location) ?? location;
                    if (--depth < 0)
                    {
                        return location;
                    }
                    continue;
                }

                location = Path.Combine(location, segment);
                depth++;
            }

            return null;
        }

        private static bool IsAncestor(string location, string folder) =>
            string.Equals(Path.GetPathRoot(location), location, StringComparison.Ordinal) || IsInFolder(folder, location);
    }

    private static (string Name, string Reason)? GetInvalidWindowsName(string relativePath)
    {
        foreach (var name in relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (name is "." or "..")
            {
                continue;
            }

            if (name.Any(c => char.IsControl(c) || WindowsInvalidNameCharacters.Contains(c)))
            {
                return (name, "it contains one of the characters < > : \" | ? * or a control character");
            }

            if (name[^1] is '.' or ' ')
            {
                return (name, "it ends with a dot or a space");
            }

            // reserved device names stay reserved with an extension, like nul.json
            if (WindowsReservedNames.Contains(name.Split('.')[0].TrimEnd(' ')))
            {
                return (name, "it's a reserved device name");
            }
        }

        return null;
    }

    private static string EscapeControlCharacters(string value) =>
        string.Concat(value.Select(c => char.IsControl(c) ? $"\\u{(int)c:x4}" : c.ToString()));

    private static void CheckWatchPids(CheckContext context, IConfiguration configuration)
    {
        if (configuration.GetSection("watchPids").GetChildren().Any(c => !string.IsNullOrWhiteSpace(c.Value)))
        {
            context.AddMachineDependent("watchPids",
                "Process IDs change every time a process starts and differ on other machines. Use watchProcessNames instead");
        }
    }

    private static void CheckFixedPort(CheckContext context, IConfiguration configuration, string key, int defaultPort, string optionName)
    {
        if (int.TryParse(configuration[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) &&
            port != 0 && port != defaultPort)
        {
            context.AddWarning(key,
                $"Port {port} is fixed and might be in use on other machines. Unless your app needs this port, remove the setting or pass {optionName} when starting Dev Proxy");
        }
    }

    private static void CheckFixedIPAddress(CheckContext context, IConfiguration configuration, string key)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value, ProxyConfiguration.DefaultIPAddress, StringComparison.Ordinal) ||
            (IPAddress.TryParse(value, out var address) &&
                (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))))
        {
            return;
        }

        context.AddWarning(key,
            $"'{value}' might be an address of this machine, which other machines don't have. Unless your setup needs it, remove the setting to listen on {ProxyConfiguration.DefaultIPAddress}");
    }

    private static void CheckSchemaVersions(CheckContext context, IConfiguration configuration, List<string> configSections, string? requiredVersion)
    {
        // a missing requiredVersion is reported with the global settings
        if (string.IsNullOrWhiteSpace(requiredVersion))
        {
            return;
        }

        var schemas = new List<(string SettingPath, string? Url)> { ("$schema", configuration["$schema"]) };
        schemas.AddRange(configSections.Select(s => ($"{s.Replace(':', '.')}.$schema", configuration.GetSection(s)["$schema"])));

        foreach (var (settingPath, url) in schemas)
        {
            var schemaVersion = GetSchemaVersion(url);
            // an invalid requiredVersion is already reported as an error
            if (schemaVersion is not null &&
                VersionRequirement.TryIsSatisfiedByAnyBuildOf(requiredVersion, schemaVersion, out var isSatisfied) &&
                !isSatisfied)
            {
                context.AddMachineDependent(settingPath,
                    $"The schema is for Dev Proxy {schemaVersion}, which doesn't satisfy '{VersionRequirement.ConfigKey}' {requiredVersion.Trim()}. Use the schema for the version the configuration requires");
            }
        }
    }

    private static void CheckNpmVersion(CheckContext context, string configFile)
    {
        var packageJsonPath = Path.Combine(context.ProjectRoot, "package.json");
        if (!File.Exists(packageJsonPath))
        {
            return;
        }

        string? versionRange = null;
        try
        {
            using var packageJson = JsonDocument.Parse(File.ReadAllText(packageJsonPath), ProxyUtils.JsonDocumentOptions);
            if (packageJson.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var section in npmDependencySections)
            {
                if (packageJson.RootElement.TryGetProperty(section, out var dependencies) &&
                    dependencies.ValueKind == JsonValueKind.Object &&
                    dependencies.TryGetProperty(NpmPackageName, out var version) &&
                    version.ValueKind == JsonValueKind.String)
                {
                    versionRange = version.GetString();
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            context.AddWarning("package.json", $"Could not read '{packageJsonPath}' to check the {NpmPackageName} version: {ex.Message}");
            return;
        }

        if (string.IsNullOrWhiteSpace(versionRange))
        {
            return;
        }

        var installedVersion = ProxyUtils.ProductVersion;
        if (!VersionRequirement.TryIsSatisfiedBy(versionRange, installedVersion, out var isSatisfied))
        {
            context.AddWarning("package.json",
                $"Could not check the {NpmPackageName} version '{versionRange}' in '{packageJsonPath}'. Only versions like 4.2.0 and ranges like ^4.2.0 are supported");
            return;
        }

        if (!isSatisfied)
        {
            var relativeConfigFile = Path.GetRelativePath(context.ProjectRoot, Path.GetFullPath(configFile)).Replace('\\', '/');
            context.Errors.Add(new("package.json",
                $"The project uses {NpmPackageName} {versionRange.Trim()}, but Dev Proxy {installedVersion} is running. To use the project's version, run from '{context.ProjectRoot}': npm install, then npx devproxy config validate -c \"{relativeConfigFile}\". Without npm install, npx can download the unrelated devproxy package", context.Source));
        }
    }

    // A prerelease doesn't satisfy a range for its stable version, like ^4.2.0
    // for 4.2.0-beta.1, so suggest a range that includes the running version.
    internal static string GetSuggestedRequiredVersion(string productVersion)
    {
        var buildIndex = productVersion.IndexOf('+', StringComparison.Ordinal);
        return $"^{(buildIndex >= 0 ? productVersion[..buildIndex] : productVersion)}";
    }

    // Returns the version from a schema URL like .../schemas/v4.2.0/rc.schema.json
    private static string? GetSchemaVersion(string? schemaUrl)
    {
        if (string.IsNullOrWhiteSpace(schemaUrl) ||
            !Uri.TryCreate(schemaUrl, UriKind.Absolute, out var uri) ||
            uri.Segments.Length < 3)
        {
            return null;
        }

        var match = SchemaVersionSegmentRegex().Match(uri.Segments[^2].TrimEnd('/'));
        return match.Success ? match.Groups[1].Value : null;
    }

    private static bool IsWebUrl(string value) =>
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    // Also detects Windows paths on other operating systems, because the
    // configuration might have been written on Windows.
    private static bool IsAbsolutePath(string path) =>
        Path.IsPathRooted(path) ||
        WindowsDrivePathRegex().IsMatch(path) ||
        path.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool IsInFolder(string fullPath, string folder)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var folderWithSeparator = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(folderWithSeparator, comparison) ||
            string.Equals(Path.TrimEndingDirectorySeparator(fullPath), Path.TrimEndingDirectorySeparator(folder), comparison);
    }

    [GeneratedRegex(@"^v(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)$")]
    private static partial Regex SchemaVersionSegmentRegex();

    private static readonly SearchValues<char> WindowsInvalidNameCharacters = SearchValues.Create("<>:\"|?*");

    private static readonly FrozenSet<string> WindowsReservedNames = new[]
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex WindowsDrivePathRegex();

    private const int MaxSymbolicLinkDepth = 40;

    private sealed record CheckContext(
        string ConfigFolder,
        string ProjectRoot,
        bool Portable,
        List<ConfigCommand.ValidationMessage> Errors,
        List<ConfigCommand.ValidationMessage> Warnings,
        string? Source)
    {
        public void AddMachineDependent(string path, string message) =>
            (Portable ? Errors : Warnings).Add(new(path, message, Source));

        public void AddWarning(string path, string message) =>
            Warnings.Add(new(path, message, Source));
    }
}
