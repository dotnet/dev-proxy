// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;

namespace DevProxy.Plugins;

internal sealed class PluginReference
{
    internal const string BuiltInPluginsPath = "~appFolder/plugins/DevProxy.Plugins.dll";
    internal const string InlineConfigKey = "config";

    public bool Enabled { get; set; } = true;
    public string? ConfigSection { get; set; }
    public string Name { get; set; } = string.Empty;
    // Built-in plugins don't need a path
    public string? PluginPath { get; set; }
    public List<string>? UrlsToWatch { get; set; }

    // The configuration path of the plugin reference, like plugins:0, if it
    // comes from the configuration. Internal, so that it isn't bound
    internal string? SectionPath { get; private set; }
    internal int? Index => int.TryParse(ConfigurationPath.GetSectionKey(SectionPath ?? string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : null;

    internal static PluginReference? FromSection(IConfigurationSection section)
    {
        var reference = section.Get<PluginReference>();
        if (reference is not null)
        {
            reference.SectionPath = section.Path;
        }
        return reference;
    }

    internal static string GetPluginPath(string? pluginPath) =>
        string.IsNullOrWhiteSpace(pluginPath) ? BuiltInPluginsPath : pluginPath;

    internal static string GetInlineConfigPath(int index) =>
        GetInlineConfigPath(ConfigurationPath.Combine("plugins", index.ToString(CultureInfo.InvariantCulture)));

    internal static string GetInlineConfigPath(string pluginSectionPath) =>
        ConfigurationPath.Combine(pluginSectionPath, InlineConfigKey);

    /// <summary>
    /// Returns whether the plugin reference at <paramref name="pluginSectionPath"/>
    /// has a <c>config</c> property, including an empty or null one.
    /// </summary>
    internal static bool HasInlineConfig(IConfiguration configuration, string pluginSectionPath) =>
        SectionExists(configuration, GetInlineConfigPath(pluginSectionPath));

    /// <summary>
    /// Returns whether the configuration has the key at <paramref name="path"/>.
    /// Unlike <see cref="ConfigurationExtensions.Exists"/>, it's also true for
    /// an empty object or a null value.
    /// </summary>
    internal static bool SectionExists(IConfiguration configuration, string path)
    {
        if (configuration.GetSection(path).Exists())
        {
            return true;
        }

        var parentPath = ConfigurationPath.GetParentPath(path);
        var parent = parentPath is null ? configuration : configuration.GetSection(parentPath);
        var key = ConfigurationPath.GetSectionKey(path);
        return parent.GetChildren().Any(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
    }
}