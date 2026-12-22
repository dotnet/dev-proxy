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
    /// <param name="Configuration">The plugin's configuration section, or null when it's unknown.</param>
    internal readonly record struct PluginInfo(int Index, string Name, Type? Type, IConfiguration? Configuration = null);

    // Returns a warning when the plugin at the given position of the enabled
    // plugins is out of order, otherwise null
    private delegate string? Rule(IReadOnlyList<PluginInfo> plugins, int position);

    private const string RetryAfterPluginName = "RetryAfterPlugin";
    private const string OpenApiValidationPluginName = "OpenApiValidationPlugin";
    private const string AuthPluginName = "AuthPlugin";
    private const string OAuthProviderMockPluginName = "OAuthProviderMockPlugin";
    private const string LatencyPluginName = "LatencyPlugin";
    private const string MockStdioResponsePluginName = "MockStdioResponsePlugin";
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
        RejectingOpenApiValidationBeforeMocks,
        OAuthProviderMockBeforeAuth,
        AuthBeforeMocks,
        LatencyBeforeStdioMocks
    ];

    /// <summary>
    /// Returns a warning for each enabled plugin whose position keeps it, or
    /// another plugin, from doing its job. <paramref name="plugins"/> must
    /// contain the enabled plugins in configuration order.
    /// </summary>
    internal static IEnumerable<(int Index, string Message)> GetWarnings(IReadOnlyList<PluginInfo> plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);

        for (var i = 0; i < plugins.Count; i++)
        {
            foreach (var rule in _rules)
            {
                if (rule(plugins, i) is { } message)
                {
                    yield return (plugins[i].Index, message);
                }
            }
        }
    }

    internal static void LogWarnings(ILogger logger, IReadOnlyList<PluginInfo> plugins)
    {
        ArgumentNullException.ThrowIfNull(logger);

        foreach (var (index, message) in GetWarnings(plugins))
        {
            logger.LogWarning("plugins[{Index}]: {Message}", index, message);
        }
    }

    // RetryAfterPlugin checks for early retries when a request arrives. A
    // plugin before it can delay a request, and if the client cancels the
    // request meanwhile, or the plugin fails, RetryAfterPlugin never checks it.
    private static string? RetryAfterPluginFirst(IReadOnlyList<PluginInfo> plugins, int position) =>
        position > 0 && plugins[position].Name == RetryAfterPluginName
            ? $"{RetryAfterPluginName} comes after {plugins[0].Name}. Plugins before {RetryAfterPluginName} can delay, answer or fail requests before it checks them, so an early retry can go unnoticed and the run verdict can report a false pass. Move {RetryAfterPluginName} to the top of the plugins list."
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
        var mock = FirstBefore(plugins, position, p => _mockingPlugins.Contains(p.Name));
        return mock is not null
            ? $"{OpenApiValidationPluginName} comes after {mock}. {OpenApiValidationPluginName} can't reject invalid requests that a plugin before it already answered, so they get mocked responses. Move {OpenApiValidationPluginName} before mocking plugins."
            : null;
    }

    // AuthPlugin answers requests without valid credentials with 401, so
    // token requests to the simulated provider must reach the mock first
    private static string? OAuthProviderMockBeforeAuth(IReadOnlyList<PluginInfo> plugins, int position)
    {
        if (plugins[position].Name != OAuthProviderMockPluginName)
        {
            return null;
        }
        return FirstBefore(plugins, position, p => p.Name == AuthPluginName) is not null
            ? $"{OAuthProviderMockPluginName} comes after {AuthPluginName}. {AuthPluginName} rejects requests to the simulated provider's endpoints that it watches, such as token requests, because they don't have the credentials it requires, so the app can't sign in. Move {OAuthProviderMockPluginName} before {AuthPluginName}."
            : null;
    }

    // AuthPlugin can only reject unauthorized requests that no plugin before
    // it answered. OAuthProviderMockPlugin is the exception, see above.
    private static string? AuthBeforeMocks(IReadOnlyList<PluginInfo> plugins, int position)
    {
        if (plugins[position].Name != AuthPluginName)
        {
            return null;
        }
        var mock = FirstBefore(plugins, position, p => p.Name != OAuthProviderMockPluginName && _mockingPlugins.Contains(p.Name));
        return mock is not null
            ? $"{AuthPluginName} comes after {mock}. {AuthPluginName} can't reject unauthorized requests that a plugin before it already answered, so they get mocked responses instead of 401 Unauthorized. Move {AuthPluginName} before mocking plugins."
            : null;
    }

    // LatencyPlugin doesn't delay stdio messages that already have a response
    private static string? LatencyBeforeStdioMocks(IReadOnlyList<PluginInfo> plugins, int position)
    {
        if (plugins[position].Name != LatencyPluginName)
        {
            return null;
        }
        return FirstBefore(plugins, position, p => p.Name == MockStdioResponsePluginName) is not null
            ? $"{LatencyPluginName} comes after {MockStdioResponsePluginName}. {LatencyPluginName} doesn't delay stdin messages that a plugin before it already answered, so mocked responses come back without latency. Move {LatencyPluginName} before {MockStdioResponsePluginName}."
            : null;
    }

    private static string? FirstBefore(IReadOnlyList<PluginInfo> plugins, int position, Func<PluginInfo, bool> predicate) =>
        plugins.Take(position).Where(predicate).Select(p => p.Name).FirstOrDefault();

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
        var producer = plugins.Skip(position + 1).FirstOrDefault(p => IsSubclassOf(p.Type, BaseReportingPluginTypeName));
        return producer.Name is not null
            ? $"{plugin.Name} comes before {producer.Name}. Reporters only write reports from plugins before them, so the report from {producer.Name} will be missing. Move reporters to the end of the plugins list."
            : null;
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
