// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.CommandLine;

namespace DevProxy.Abstractions.Plugins;

/// <summary>
/// Plugin that implements all capabilities. Kept for compatibility with
/// existing plugins. New plugins can implement only the capability
/// interfaces they use, like <see cref="IHttpPlugin"/>.
/// </summary>
// Members are redeclared and forwarded to the capability interfaces, so
// that plugins compiled against earlier versions, including those with
// explicit IPlugin implementations, keep working
public interface IPlugin : IHttpPlugin, IOptionsPlugin, ICommandsPlugin
{
    new string Name { get; }
    new bool Enabled { get; }
    new Option[] GetOptions();
    new Command[] GetCommands();

    new Task InitializeAsync(InitArgs e, CancellationToken cancellationToken);
    new void OptionsLoaded(OptionsLoadedArgs e);
    new Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken);
    new Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken);
    new Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken);
    new Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken);
    new Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken);
    new Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken);

    string IProxyPlugin.Name => Name;
    bool IProxyPlugin.Enabled => Enabled;
    Option[] IOptionsPlugin.GetOptions() => GetOptions();
    Command[] ICommandsPlugin.GetCommands() => GetCommands();

    Task IProxyPlugin.InitializeAsync(InitArgs e, CancellationToken cancellationToken) => InitializeAsync(e, cancellationToken);
    void IOptionsPlugin.OptionsLoaded(OptionsLoadedArgs e) => OptionsLoaded(e);
    Task IHttpPlugin.BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => BeforeRequestAsync(e, cancellationToken);
    Task IHttpPlugin.BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => BeforeResponseAsync(e, cancellationToken);
    Task IHttpPlugin.AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => AfterResponseAsync(e, cancellationToken);
    Task IHttpPlugin.AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => AfterRequestLogAsync(e, cancellationToken);
    Task IHttpPlugin.AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => AfterRecordingStopAsync(e, cancellationToken);
    Task IHttpPlugin.MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => MockRequestAsync(e, cancellationToken);
}

public interface IPlugin<TConfiguration> : IPlugin
{
    TConfiguration Configuration { get; }
    IConfigurationSection ConfigurationSection { get; }

    void Register(IServiceCollection services, TConfiguration configuration);
}