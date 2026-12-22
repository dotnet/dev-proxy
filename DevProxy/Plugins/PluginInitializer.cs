// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Commands;

namespace DevProxy.Plugins;

/// <summary>
/// Initializes the loaded plugins. Constructing a plugin is enough to get its
/// options and commands, so plugins are initialized only for commands that run them.
/// </summary>
sealed class PluginInitializer(IEnumerable<IProxyPlugin> plugins, IServiceProvider serviceProvider, ILoggerFactory loggerFactory)
{
    private bool _initialized;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }
        _initialized = true;

        var initArgs = new InitArgs
        {
            ServiceProvider = serviceProvider,
            IsProxyCommand = DevProxyCommand.IsProxyCommand
        };
        foreach (var plugin in plugins)
        {
            try
            {
                await PluginCapabilities.ForHost(plugin).InitializeAsync(initArgs, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var docsLink = DocsLinks.ForPlugin(plugin.GetType());
                if (docsLink is not null)
                {
                    var logger = loggerFactory.CreateLogger("Plugins");
                    logger.LogError("Failed to initialize plugin {PluginName}: {ErrorMessage}. Docs: {DocsUrl}", plugin.Name, ex.Message.TrimEnd('.'), docsLink);
                }
                throw;
            }
        }
    }
}
