// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DevProxy.Plugins;

/// <summary>
/// Finds plugin orders that keep first-party plugins from verifying or
/// reporting on a run. Used both at startup and by <c>config validate</c>.
/// </summary>
static class PluginOrderLint
{
    /// <param name="Index">The plugin's index in the plugins list of its config file.</param>
    /// <param name="Configuration">The plugin's configuration section, or null when it's unknown.</param>
    /// <param name="ConfigFile">The included config file that declares the plugin, or null for the root config file.</param>
    internal readonly record struct PluginInfo(int Index, string Name, Type? Type, IConfiguration? Configuration = null, string? ConfigFile = null);

    // Returns a warning when the plugin at the given position of the enabled
    // plugins is out of order, otherwise null
    private delegate string? Rule(IReadOnlyList<PluginInfo> plugins, int position);

    private const string RetryAfterPluginName = "RetryAfterPlugin";
    private const string OpenApiValidationPluginName = "OpenApiValidationPlugin";
    private const string BaseReporterTypeName = "DevProxy.Plugins.Reporters.BaseReporter";
    private const string BaseReportingPluginTypeName = "DevProxy.Abstractions.Plugins.BaseReportingPlugin";

    // plugins that answer requests instead of forwarding them to the API
    private static readonly HashSet<string> _mockingPlugins = new(StringComparer.Ordinal)
    {
        "CrudApiPlugin",
        "EntraMockResponsePlugin",
        "GraphMockResponsePlugin",
        "MockResponsePlugin",
        "OAuthProviderMockPlugin",
        "OpenAIMockResponsePlugin",
        "OpenApiMockResponsePlugin"
    };

    private static readonly Rule[] _rules =
    [
        RetryAfterPluginFirst,
        ReportersAfterReportingPlugins,
        ReporterForReportingPlugin,
        RejectingOpenApiValidationBeforeMocks
    ];

    /// <summary>
    /// Returns a warning for each enabled plugin whose position keeps it, or
    /// another plugin, from doing its job. <paramref name="plugins"/> must
    /// contain the enabled plugins in the order in which they run: the plugins
    /// of included config files, in the order of the includes, followed by the
    /// plugins of the root config file.
    /// </summary>
    internal static IEnumerable<(int Index, string? ConfigFile, string Message)> GetWarnings(IReadOnlyList<PluginInfo> plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);

        for (var i = 0; i < plugins.Count; i++)
        {
            foreach (var rule in _rules)
            {
                if (rule(plugins, i) is { } message)
                {
                    yield return (plugins[i].Index, plugins[i].ConfigFile, message);
                }
            }
        }
    }

    internal static void LogWarnings(ILogger logger, IReadOnlyList<PluginInfo> plugins)
    {
        ArgumentNullException.ThrowIfNull(logger);

        foreach (var (index, configFile, message) in GetWarnings(plugins))
        {
            if (configFile is null)
            {
                logger.LogWarning("plugins[{Index}]: {Message}", index, message);
            }
            else
            {
                logger.LogWarning("{ConfigFile}: plugins[{Index}]: {Message}", configFile, index, message);
            }
        }
    }

    // Names the other plugin and, when it's in another config file, that file
    private static string Describe(PluginInfo other, PluginInfo plugin) =>
        other.ConfigFile == plugin.ConfigFile
            ? other.Name
            : $"{other.Name} in {other.ConfigFile ?? "the root config file"}";

    private static string GetIncludeOrderNote(PluginInfo other, PluginInfo plugin) =>
        other.ConfigFile == plugin.ConfigFile
            ? string.Empty
            : " Plugins from included config files run before the plugins of the root config file, in the order of the includes.";

    // RetryAfterPlugin checks for early retries when a request arrives. A
    // plugin before it can delay a request, and if the client cancels the
    // request meanwhile, or the plugin fails, RetryAfterPlugin never checks it.
    private static string? RetryAfterPluginFirst(IReadOnlyList<PluginInfo> plugins, int position) =>
        position > 0 && plugins[position].Name == RetryAfterPluginName
            ? $"{RetryAfterPluginName} comes after {Describe(plugins[0], plugins[position])}. Plugins before {RetryAfterPluginName} can delay, answer or fail requests before it checks them, so an early retry can go unnoticed and the run verdict can report a false pass. Move {RetryAfterPluginName} to the top of the plugins list.{GetIncludeOrderNote(plugins[0], plugins[position])}"
            : null;

    // OpenApiValidationPlugin can only reject invalid requests that no plugin
    // before it answered
    private static string? RejectingOpenApiValidationBeforeMocks(IReadOnlyList<PluginInfo> plugins, int position)
    {
        var plugin = plugins[position];
        if (plugin.Name != OpenApiValidationPluginName || !RejectsInvalidRequests(plugin.Configuration))
        {
            return null;
        }
        var mock = plugins.Take(position).FirstOrDefault(p => _mockingPlugins.Contains(p.Name));
        return mock.Name is not null
            ? $"{OpenApiValidationPluginName} comes after {Describe(mock, plugin)}. {OpenApiValidationPluginName} can't reject invalid requests that a plugin before it already answered, so they get mocked responses. Move {OpenApiValidationPluginName} before mocking plugins.{GetIncludeOrderNote(mock, plugin)}"
            : null;
    }

    private static bool RejectsInvalidRequests(IConfiguration? configuration) =>
        configuration is not null &&
        bool.TryParse(configuration["validateRequests"], out var validateRequests) && validateRequests &&
        string.Equals(configuration["onInvalidRequest"], "reject", StringComparison.OrdinalIgnoreCase);

    private static string? ReportersAfterReportingPlugins(IReadOnlyList<PluginInfo> plugins, int position)
    {
        var plugin = plugins[position];
        if (!IsSubclassOf(plugin.Type, BaseReporterTypeName))
        {
            return null;
        }
        var producer = plugins.Skip(position + 1).FirstOrDefault(p => IsReportingPlugin(p.Type));
        return producer.Name is not null
            ? $"{plugin.Name} comes before {Describe(producer, plugin)}. Reporters only write reports from plugins before them, so the report from {producer.Name} will be missing. Move reporters to the end of the plugins list.{GetIncludeOrderNote(producer, plugin)}"
            : null;
    }

    // Reporting plugins only store their reports, so without a reporter after
    // them, nothing writes the reports. When a reporter comes before them,
    // ReportersAfterReportingPlugins already warns about it.
    private static string? ReporterForReportingPlugin(IReadOnlyList<PluginInfo> plugins, int position)
    {
        var plugin = plugins[position];
        return IsReportingPlugin(plugin.Type) && !plugins.Any(p => IsSubclassOf(p.Type, BaseReporterTypeName))
            ? $"{plugin.Name} produces a report, but no reporter comes after it, so the report won't be written. Add MarkdownReporter, PlainTextReporter or JsonReporter after it."
            : null;
    }

    internal static bool IsReportingPlugin(Type? type) => IsSubclassOf(type, BaseReportingPluginTypeName);

    // Compare by name because plugins load in their own load context
    private static bool IsSubclassOf(Type? type, string baseTypeFullName)
    {
        for (var baseType = type?.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            var name = baseType.IsGenericType ? baseType.GetGenericTypeDefinition().FullName : baseType.FullName;
            if (name is not null && (name == baseTypeFullName || name.StartsWith(baseTypeFullName + "`", StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }
}
