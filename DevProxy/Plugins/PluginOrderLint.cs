// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Plugins;

/// <summary>
/// Finds plugin orders that keep plugins from verifying or reporting on a run.
/// </summary>
static class PluginOrderLint
{
    internal readonly record struct PluginInfo(int Index, string Name, Type? Type);

    private const string RetryAfterPluginName = "RetryAfterPlugin";
    private const string BaseReporterTypeName = "DevProxy.Plugins.Reporters.BaseReporter";
    private const string BaseReportingPluginTypeName = "DevProxy.Abstractions.Plugins.BaseReportingPlugin";

    // Built-in plugins that respond to requests before they reach the server
    private static readonly HashSet<string> _respondingPlugins = new(StringComparer.Ordinal)
    {
        "AuthPlugin",
        "CrudApiPlugin",
        "EntraMockResponsePlugin",
        "GenericRandomErrorPlugin",
        "GraphMockResponsePlugin",
        "GraphRandomErrorPlugin",
        "LanguageModelFailurePlugin",
        "LanguageModelRateLimitingPlugin",
        "MockResponsePlugin",
        "OpenAIMockResponsePlugin",
        "OpenApiMockResponsePlugin",
        "RateLimitingPlugin"
    };

    /// <summary>
    /// Returns a warning for each enabled plugin whose position keeps it, or
    /// another plugin, from doing its job. <paramref name="plugins"/> must be
    /// in configuration order.
    /// </summary>
    internal static IEnumerable<(int Index, string Message)> GetWarnings(IReadOnlyList<PluginInfo> plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);

        for (var i = 0; i < plugins.Count; i++)
        {
            var plugin = plugins[i];

            if (plugin.Name == RetryAfterPluginName)
            {
                var responder = plugins.Take(i).FirstOrDefault(p => _respondingPlugins.Contains(p.Name));
                if (responder.Name is not null)
                {
                    yield return (plugin.Index, $"{RetryAfterPluginName} comes after {responder.Name}. {RetryAfterPluginName} skips requests that a plugin before it already responded to, so it can't check if your app waits for the Retry-After period. Move {RetryAfterPluginName} before {responder.Name}.");
                }
            }

            if (IsSubclassOf(plugin.Type, BaseReporterTypeName))
            {
                var producer = plugins.Skip(i + 1).FirstOrDefault(p => IsSubclassOf(p.Type, BaseReportingPluginTypeName));
                if (producer.Name is not null)
                {
                    yield return (plugin.Index, $"{plugin.Name} comes before {producer.Name}. Reporters only write reports from plugins before them, so the report from {producer.Name} will be missing. Move reporters to the end of the plugins list.");
                }
            }
        }
    }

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
