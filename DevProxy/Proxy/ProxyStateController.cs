// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Commands;

namespace DevProxy.Proxy;

sealed class ProxyStateController(
    IProxyState proxyState,
    IEnumerable<IHttpPlugin> plugins,
    IHostApplicationLifetime hostApplicationLifetime,
    IProxyConfiguration proxyConfiguration,
    ILogger<ProxyStateController> logger) : IProxyStateController
{
    private static readonly Lock consoleLock = new();

    public IProxyState ProxyState { get; } = proxyState;

    private readonly IEnumerable<IHttpPlugin> _plugins = plugins;
    private readonly IHostApplicationLifetime _hostApplicationLifetime = hostApplicationLifetime;
    private readonly IProxyConfiguration _proxyConfiguration = proxyConfiguration;
    private readonly ILogger _logger = logger;
    private Action<Exception> ExceptionHandler => ex => _logger.LogError(ex, "An error occurred in a plugin");

    public void StartRecording()
    {
        if (ProxyState.IsRecording)
        {
            return;
        }

        ProxyState.IsRecording = true;
        PrintRecordingIndicator(ProxyState.IsRecording);
    }

    public async Task<IReadOnlyList<string>> StopRecordingAsync(CancellationToken cancellationToken)
    {
        if (!ProxyState.IsRecording)
        {
            return [];
        }

        ProxyState.IsRecording = false;
        PrintRecordingIndicator(ProxyState.IsRecording);

        // clone the list so that we can clear the original
        // list in case a new recording is started, and
        // we let plugins handle previously recorded requests
        var clonedLogs = ProxyState.RequestLogs.ToArray();
        ProxyState.RequestLogs.Clear();
        var recordingArgs = new RecordingArgs(clonedLogs)
        {
            GlobalData = ProxyState.GlobalData
        };
        foreach (var plugin in _plugins.Where(p => p.Enabled))
        {
            try
            {
                await plugin.AfterRecordingStopAsync(recordingArgs, cancellationToken);
            }
            catch (Exception ex)
            {
                ExceptionHandler(ex);
            }
        }
        _logger.LogInformation("DONE");

        return [.. recordingArgs.ReportFiles];
    }

    public async Task MockRequestAsync(CancellationToken cancellationToken)
    {
        var eventArgs = EventArgs.Empty;

        foreach (var plugin in _plugins.Where(p => p.Enabled))
        {
            try
            {
                await plugin.MockRequestAsync(eventArgs, cancellationToken);
            }
            catch (Exception ex)
            {
                ExceptionHandler(ex);
            }
        }
    }

    public void StopProxy()
    {
        _hostApplicationLifetime.StopApplication();
    }

    private void PrintRecordingIndicator(bool isRecording)
    {
        // In JSON output, stderr carries JSONL records, so the indicator
        // goes through the logger to stay machine-readable.
        if (_proxyConfiguration.Output == OutputFormat.Json)
        {
            if (isRecording)
            {
                _logger.LogInformation("Recording started");
            }
            else
            {
                _logger.LogInformation("Recording stopped");
            }
            return;
        }

        lock (consoleLock)
        {
            if (isRecording)
            {
                if (!DevProxyCommand.NoColor)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                }
                Console.Error.Write("◉");
                if (!DevProxyCommand.NoColor)
                {
                    Console.ResetColor();
                }
                Console.Error.WriteLine(" Recording... ");
            }
            else
            {
                Console.Error.WriteLine("○ Stopped recording");
            }
        }
    }
}
