// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using System.CommandLine;

namespace DevProxy.Plugins;

static class PluginCapabilities
{
    /// <summary>
    /// Returns the object through which Dev Proxy calls the plugin's
    /// capabilities. Plugins that implement <see cref="IPlugin"/> are called
    /// through <see cref="IPlugin"/>, like before the capability interfaces
    /// existed. Otherwise, a class that inherits public methods, for example
    /// from <see cref="BasePlugin"/>, and implements <see cref="IPlugin"/>
    /// members explicitly would have the inherited methods called instead.
    /// </summary>
    public static IProxyPlugin ForHost(IProxyPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return plugin is IPlugin legacyPlugin ? new LegacyPluginAdapter(legacyPlugin) : plugin;
    }

    /// <summary>
    /// Returns the type of the plugin, also when it's wrapped by <see cref="ForHost"/>.
    /// </summary>
    public static Type GetPluginType(IProxyPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return plugin is LegacyPluginAdapter adapter ? adapter.Plugin.GetType() : plugin.GetType();
    }

    /// <summary>
    /// Whether the plugin handles stdio messages. Every plugin that derives
    /// from <see cref="BasePlugin"/> implements <see cref="IStdioPlugin"/>,
    /// but only those that override a stdio method handle stdio messages.
    /// </summary>
    public static bool HandlesStdio(IStdioPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);

        if (plugin is not BasePlugin)
        {
            return true;
        }

        var map = plugin.GetType().GetInterfaceMap(typeof(IStdioPlugin));
        for (var i = 0; i < map.InterfaceMethods.Length; i++)
        {
            if (map.InterfaceMethods[i].ReturnType == typeof(Task) &&
                map.TargetMethods[i].DeclaringType != typeof(BasePlugin))
            {
                return true;
            }
        }

        return false;
    }
}

sealed class LegacyPluginAdapter(IPlugin plugin) : IHttpPlugin, IOptionsPlugin, ICommandsPlugin
{
    public IPlugin Plugin { get; } = plugin;

    public string Name => Plugin.Name;
    public bool Enabled => Plugin.Enabled;

    public Task InitializeAsync(InitArgs e, CancellationToken cancellationToken) => Plugin.InitializeAsync(e, cancellationToken);
    public Option[] GetOptions() => Plugin.GetOptions();
    public void OptionsLoaded(OptionsLoadedArgs e) => Plugin.OptionsLoaded(e);
    public Command[] GetCommands() => Plugin.GetCommands();
    public Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Plugin.BeforeRequestAsync(e, cancellationToken);
    public Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Plugin.BeforeResponseAsync(e, cancellationToken);
    public Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Plugin.AfterResponseAsync(e, cancellationToken);
    public Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Plugin.AfterRequestLogAsync(e, cancellationToken);
    public Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Plugin.AfterRecordingStopAsync(e, cancellationToken);
    public Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Plugin.MockRequestAsync(e, cancellationToken);
}
