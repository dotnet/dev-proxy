// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using System.CommandLine;

namespace DevProxy.Abstractions.Plugins;

/// <summary>
/// Base contract for every Dev Proxy plugin. Dev Proxy loads public classes
/// that implement this interface. Implement the capability interfaces that
/// the plugin uses: <see cref="IHttpPlugin"/>, <see cref="IStdioPlugin"/>,
/// <see cref="IOptionsPlugin"/> and <see cref="ICommandsPlugin"/>. Except for
/// <see cref="IStdioPlugin"/>, they extend this interface.
/// </summary>
public interface IProxyPlugin
{
    /// <summary>
    /// Gets the name of the plugin.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets whether the plugin is enabled.
    /// </summary>
    bool Enabled { get; }

    /// <summary>
    /// Called once after the plugin is created.
    /// </summary>
    Task InitializeAsync(InitArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Plugin that participates in HTTP proxying.
/// </summary>
public interface IHttpPlugin : IProxyPlugin
{
    Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken);
    Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken);
    Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken);
    Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken);
    Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken);
    Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken);
}

/// <summary>
/// Plugin that adds command-line options to Dev Proxy.
/// </summary>
public interface IOptionsPlugin : IProxyPlugin
{
    Option[] GetOptions();

    /// <summary>
    /// Called after Dev Proxy parsed the command line, so that the plugin
    /// can read the values of its options.
    /// </summary>
    void OptionsLoaded(OptionsLoadedArgs e);
}

/// <summary>
/// Plugin that adds commands to Dev Proxy.
/// </summary>
public interface ICommandsPlugin : IProxyPlugin
{
    Command[] GetCommands();
}
