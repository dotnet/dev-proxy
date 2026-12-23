// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevProxy.Tests;

/// <summary>
/// Verifies that shutting down the proxy (Ctrl+C, <c>devproxy stop</c>) flushes an
/// active recording so recording plugins still run (dotnet/dev-proxy#1945).
/// </summary>
[Collection("console-output")]
public sealed class InteractiveConsoleServiceTests
{
    private static (InteractiveConsoleService service, FakeProxyStateController controller) CreateService(
        IEnumerable<IPlugin>? plugins = null,
        RunRecorder? runRecorder = null,
        ILogger<InteractiveConsoleService>? logger = null,
        FakeProxyConfiguration? configuration = null)
    {
        var controller = new FakeProxyStateController();
        var service = new InteractiveConsoleService(
            controller,
            configuration ?? new FakeProxyConfiguration(),
            new RecordingConsole { IsInputRedirected = true },
            new FakeServer(),
            new FakeLifetime(),
            plugins ?? [],
            runRecorder ?? new(),
            logger ?? NullLogger<InteractiveConsoleService>.Instance);
        return (service, controller);
    }

    private static RunRecorder StartedRunRecorder()
    {
        var runRecorder = new RunRecorder();
        runRecorder.MarkStarted(OutputFormat.Text);
        return runRecorder;
    }

    [Fact]
    public async Task StopAsync_WhileRecording_StopsRecording()
    {
        var (service, controller) = CreateService();
        controller.ProxyState.IsRecording = true;

        await service.StopAsync(CancellationToken.None);

        Assert.True(service.WasRecordingAtShutdown);
        Assert.Equal(1, controller.StopRecordingCalls);
    }

    [Fact]
    public async Task StopAsync_NotRecording_DoesNotStopRecording()
    {
        var (service, controller) = CreateService();

        await service.StopAsync(CancellationToken.None);

        Assert.False(service.WasRecordingAtShutdown);
        Assert.Equal(0, controller.StopRecordingCalls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task StartAsync_AfterReload_UsesPreviousRecordingState(bool wasRecording, bool configuredRecord)
    {
        var configuration = new FakeProxyConfiguration { Record = configuredRecord };
        var (service, _) = CreateService(configuration: configuration);
        service.ResumeRecording = wasRecording;

        using (service)
        {
            await service.StartAsync(CancellationToken.None);
            Assert.Equal(wasRecording, configuration.Record);
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task StopAsync_ReportingPluginWithoutRecording_Warns()
    {
        var logger = new RecordingLogger<InteractiveConsoleService>();
        var (service, _) = CreateService([new TestReportingPlugin(), new TestPlugin()], StartedRunRecorder(), logger);

        await service.StopAsync(CancellationToken.None);

        var (level, _, message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.StartsWith($"Recording never started, so {nameof(TestReportingPlugin)} didn't produce a report.", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopAsync_ReportingPluginAfterRecording_DoesNotWarn()
    {
        var logger = new RecordingLogger<InteractiveConsoleService>();
        var runRecorder = StartedRunRecorder();
        runRecorder.MarkRecordingStarted();
        var (service, _) = CreateService([new TestReportingPlugin()], runRecorder, logger);

        await service.StopAsync(CancellationToken.None);

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task StopAsync_NoReportingPluginWithoutRecording_DoesNotWarn()
    {
        var logger = new RecordingLogger<InteractiveConsoleService>();
        var (service, _) = CreateService([new TestPlugin()], StartedRunRecorder(), logger);

        await service.StopAsync(CancellationToken.None);

        Assert.Empty(logger.Entries);
    }

    private sealed class TestReportingPlugin() : BaseReportingPlugin(NullLogger.Instance, new HashSet<UrlToWatch>())
    {
        public override string Name => nameof(TestReportingPlugin);
    }

    private sealed class TestPlugin() : BasePlugin(NullLogger.Instance, new HashSet<UrlToWatch>())
    {
        public override string Name => nameof(TestPlugin);
    }

    private sealed class FakeServer : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public void Dispose() { }
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
