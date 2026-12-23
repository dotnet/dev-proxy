// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Plugins;
using DevProxy.Proxy;
using System.Collections.Concurrent;

namespace DevProxy.Logging;

/// <summary>
/// Derives the faults and violations in the run summary from the request logs
/// that plugins write. Registered with its own filter, so that the run summary
/// doesn't depend on the configured log level.
/// </summary>
sealed class RunRecorderLoggerProvider(IServiceProvider serviceProvider) : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, RunRecorderLogger> _loggers = new();

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new RunRecorderLogger(name, serviceProvider));

    public void Dispose() => _loggers.Clear();
}

sealed class RunRecorderLogger(string categoryName, IServiceProvider serviceProvider) : ILogger
{
    private string? _pluginName;
    private bool _pluginNameResolved;

    public bool IsEnabled(LogLevel logLevel) => true;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => default;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (state is not RequestLog requestLog ||
            !RunRecorder.TryGetFinding(requestLog, out var type, out var finding) ||
            serviceProvider.GetService<IRunRecorder>() is not RunRecorder runRecorder ||
            GetPluginName() is not { } pluginName)
        {
            return;
        }

        runRecorder.RecordLoggedFinding(pluginName, type, finding, requestLog.Url);
    }

    // Plugins log under their type name. Logs from other categories, such as
    // the proxy engine, don't describe what a plugin did.
    private string? GetPluginName()
    {
        if (!_pluginNameResolved)
        {
            // Resolved lazily, because plugins depend on the logger factory
            var plugin = serviceProvider.GetServices<IProxyPlugin>()
                .FirstOrDefault(p => string.Equals(p.GetType().FullName?.Replace('+', '.'), categoryName, StringComparison.Ordinal));
            // Through IPlugin for IPlugin plugins, which can implement its Name explicitly
            _pluginName = plugin is null ? null : PluginCapabilities.ForHost(plugin).Name;
            _pluginNameResolved = true;
        }
        return _pluginName;
    }
}
