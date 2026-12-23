// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Commands;
using DevProxy.Logging;
using DevProxy.Plugins;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace DevProxy.Proxy;

/// <summary>
/// Host-side interactive console: prints the startup banner, honors the
/// <c>--record</c> flag, and (in an interactive terminal) listens for hotkeys
/// to drive recording and mock requests.
///
/// <para>This lives in the host — not the Kestrel engine — on purpose. The engine
/// is intentionally headless (it depends only on the HTTP/proxy abstractions and
/// must not reach into host concerns like <see cref="IProxyStateController"/>).
/// The legacy Titanium engine owned this loop only because it happened to live in
/// the host assembly; the canonical home is here.</para>
///
/// <para>Startup sequence (after the host has fully started, so the banner appears
/// below the engine's "listening on ..." log):</para>
/// <code>
///   ApplicationStarted
///        │
///        ├─ --record set?           ──► controller.StartRecording()
///        │
///        ├─ summary mode?           ──► print nothing (console shows only the startup line)
///        ├─ Output == Json?         ──► print API instructions (even non-interactive,
///        │                              so agents can drive the HTTP API)
///        ├─ else interactive?       ──► print hotkeys
///        │
///        └─ interactive? ── no ──► return (no key loop when piped/daemon/CI)
///                       └─ yes ─► poll KeyAvailable → ReadKey → HandleKeyAsync
/// </code>
/// </summary>
internal sealed class InteractiveConsoleService(
    IProxyStateController controller,
    IProxyConfiguration configuration,
    ISystemConsole console,
    IServer server,
    IHostApplicationLifetime lifetime,
    IEnumerable<IPlugin> plugins,
    RunRecorder runRecorder,
    ILogger<InteractiveConsoleService> logger) : BackgroundService
{
    // Matches the legacy engine's poll cadence; small enough to feel instant,
    // large enough to keep the idle CPU cost negligible.
    private static readonly TimeSpan _keyPollInterval = TimeSpan.FromMilliseconds(10);

    private readonly ConsoleHotkeyHandler _handler = new(controller, configuration, console);
    // Direct console output must wait until queued startup logs have been submitted.
    private readonly TaskCompletionSource _startupMessagesCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void CompleteStartupMessages() => _startupMessagesCompleted.TrySetResult();

    internal bool? ResumeRecording { get; set; }
    internal bool WasRecordingAtShutdown { get; private set; }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (ResumeRecording is { } resume)
        {
            configuration.Record = resume;
        }
        return base.StartAsync(cancellationToken);
    }

    /// <summary>
    /// Hotkeys are only usable from a real terminal driven by a human. Skip the
    /// loop under devproxy run, when stdin is redirected (piped/tests), when running as the internal
    /// detached daemon, or under CI — reading keys there would either throw or
    /// busy-spin against an input that never produces a human key press.
    /// </summary>
    private bool IsInteractive =>
        !DevProxyCommand.IsRunCommand &&
        !console.IsInputRedirected &&
        !DevProxyCommand.IsInternalDaemon &&
        Environment.GetEnvironmentVariable("CI") is null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await WaitForApplicationStartedAsync(stoppingToken))
        {
            return;
        }

        // When --api-port 0 is used, the OS assigns a random port. Resolve it from
        // the bound server address now that the host has started, so the banner's
        // curl commands reference the actual API port rather than the literal 0.
        var apiAddress = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        if (Uri.TryCreate(apiAddress, UriKind.Absolute, out var apiUri) && apiUri.Port > 0)
        {
            configuration.ApiPort = apiUri.Port;
        }

        if (configuration.Record)
        {
            controller.StartRecording();
        }

        try
        {
            await _startupMessagesCompleted.Task.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // devproxy run leaves stdin and stdout to the command it runs
        if (DevProxyCommand.IsRunCommand)
        {
            return;
        }

        // Summary mode keeps the console to the startup line, so the
        // hotkeys still work but aren't listed.
        if (SummaryOutput.Shared.Enabled)
        {
            logger.LogDebug("Summary mode: not listing API instructions and hotkeys.");
        }
        else if (configuration.Output == OutputFormat.Json)
        {
            // Always print API instructions in machine mode so LLMs/agents can use
            // the HTTP API even when there's no interactive terminal.
            _handler.PrintApiInstructions();
        }
        else if (IsInteractive)
        {
            _handler.PrintHotkeys();
        }

        if (!IsInteractive)
        {
            return;
        }

        logger.LogDebug("Interactive hotkeys enabled.");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                while (!console.KeyAvailable)
                {
                    await Task.Delay(_keyPollInterval, stoppingToken);
                }

                await _handler.HandleKeyAsync(console.ReadKey(), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    /// <summary>
    /// Flushes an active recording on shutdown (Ctrl+C, <c>devproxy stop</c>, API stop)
    /// so plugins like HarGeneratorPlugin still process the recorded requests.
    /// Hosted services stop in reverse registration order, so normal shutdown
    /// stops the proxy engine before this service flushes the recording.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Stop the hotkey loop first so a concurrent 'S' press can't race this flush.
        await base.StopAsync(cancellationToken);

        WasRecordingAtShutdown = controller.ProxyState.IsRecording;
        if (WasRecordingAtShutdown)
        {
            await controller.StopRecordingAsync(cancellationToken);
        }

        WarnAboutReportsWithoutRecording();
    }

    // Reporting plugins only produce reports for recorded requests. Hot reload
    // restarts Dev Proxy, which can still record afterwards, so only warn
    // when Dev Proxy exits.
    private void WarnAboutReportsWithoutRecording()
    {
        if (ConfigFileWatcher.IsRestarting || !runRecorder.Started || runRecorder.RecordingStarted)
        {
            return;
        }

        var reportingPlugins = plugins
            .Where(p => p.Enabled && PluginOrderLint.IsReportingPlugin(p.GetType()))
            .Select(p => p.Name)
            .ToArray();
        if (reportingPlugins.Length == 0)
        {
            return;
        }

        logger.LogWarning(
            "Recording never started, so {Plugins} didn't produce a report. To get a report, start recording with --record, by pressing r or with POST /proxy {RequestBody}.",
            string.Join(", ", reportingPlugins),
            "{\"recording\": true}");
    }

    /// <summary>
    /// Waits for the host to finish starting so the banner is printed after the
    /// engine's startup logs (and the bound port is known). Returns <c>false</c>
    /// if shutdown was requested before the host started.
    /// </summary>
    private async Task<bool> WaitForApplicationStartedAsync(CancellationToken stoppingToken)
    {
        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => startedTcs.TrySetResult());
        try
        {
            await startedTcs.Task.WaitAsync(stoppingToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
