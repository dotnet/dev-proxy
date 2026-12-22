// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;

namespace DevProxy.Plugins;

static class PluginCapabilities
{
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
