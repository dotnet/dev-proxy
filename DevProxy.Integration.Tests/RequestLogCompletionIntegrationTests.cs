// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevProxy.Integration.Tests;

/// <summary>
/// Every watched request must end with <see cref="MessageType.FinishedProcessingRequest"/>,
/// also when it fails or is cancelled: the console formatter buffers a request's lines
/// until then, so a missing terminator leaks the buffer and never prints the lines.
/// </summary>
public sealed class RequestLogCompletionIntegrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnreachableUpstream_OnlyTracksWatchedTraffic(bool watched)
    {
        using var originSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        originSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var host = originSocket.LocalEndPoint!.ToString()!;
        var factory = new CapturingLoggerFactory(captureDiagnostics: true);
        var recorder = new RunRecorder();
        await using var proxy = await KestrelProxyHarness.StartAsync(
            watched ? host : "unrelated.example.test", loggerFactory: factory, runRecorder: recorder);
        using var client = proxy.CreateHttpClient();

        for (var i = 0; i < 2; i++)
        {
            using var response = await client.GetAsync(new Uri($"http://{host}/unreachable"));
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        }

        Assert.Equal(watched ? 2 : 0, factory.LogsOfType(MessageType.InterceptedRequest).Count);
        if (!watched)
        {
            Assert.Empty(recorder.GetSummary().ProxyFailures);
            return;
        }

        Assert.Equal(2, factory.LogsOfType(MessageType.FinishedProcessingRequest).Count);
        var error = Assert.Single(factory.Diagnostics, log => log.Level == LogLevel.Error);
        Assert.Contains("127.0.0.1: Could not connect", error.Message, StringComparison.Ordinal);
        Assert.Null(error.Exception);
        Assert.Equal(2, factory.Diagnostics.Count(log => log.Level == LogLevel.Debug && log.Exception is HttpRequestException));
        Assert.Equal(2, Assert.Single(recorder.GetSummary().ProxyFailures).Count);
    }

    [Fact]
    public async Task ClientHandshakeAlert_ExplainsNoTrafficInRunSummary()
    {
        const string host = "api.example.test";
        var factory = new CapturingLoggerFactory(captureDiagnostics: true);
        var recorder = new RunRecorder { FailOn = FailOn.NoTraffic };
        await using var proxy = await KestrelProxyHarness.StartAsync(host, loggerFactory: factory, runRecorder: recorder);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port, timeout.Token);
        using var stream = tcp.GetStream();
        await stream.WriteAsync("CONNECT api.example.test:443 HTTP/1.1\r\nHost: api.example.test:443\r\n\r\n"u8.ToArray(), timeout.Token);
        var established = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
        var response = new byte[established.Length];
        await stream.ReadExactlyAsync(response, timeout.Token);
        Assert.Equal(established, response);

        // Send the peer's fatal unknown_ca alert explicitly. A client-side validation
        // callback doesn't guarantee the platform sends a handshake-time alert.
        await stream.WriteAsync(new byte[] { 21, 3, 3, 0, 2, 2, 48 }, timeout.Token);

        while (!factory.Diagnostics.Any(log => log.Exception is AuthenticationException))
        {
            await Task.Delay(25, timeout.Token);
        }

        var error = Assert.Single(factory.Diagnostics, log => log.Level == LogLevel.Error);
        Assert.Contains(host, error.Message, StringComparison.Ordinal);
        Assert.Null(error.Exception);
        Assert.Contains(OperatingSystem.IsLinux() ? "devproxy cert export" : "devproxy cert ensure", error.Message, StringComparison.Ordinal);
        var summary = recorder.GetSummary();
        Assert.Equal("no-traffic", summary.Verdict);
        Assert.Equal(4, summary.ExitCode);
        Assert.Equal(0, summary.Faults);
        Assert.Equal(host, Assert.Single(summary.ProxyFailures).Host);
        var text = RunSummaryFormatter.FormatText(summary);
        Assert.Contains(error.Message, text, StringComparison.Ordinal);
        Assert.Contains("urlsToWatch", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientCancelsDuringRequestPhase_FinishesRequestLog()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urlsToWatch = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);
        var blocking = new BlockingPlugin(urlsToWatch, blockBeforeRequest: true);
        IPlugin[] plugins = [blocking, new BlockingPlugin(urlsToWatch)];

        await AssertFinishedAfterClientCancelsAsync(origin.Host, plugins, blocking);
    }

    [Fact]
    public async Task ClientCancelsDuringResponsePhase_FinishesRequestLog()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urlsToWatch = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);
        var blocking = new BlockingPlugin(urlsToWatch, blockBeforeResponse: true);
        IPlugin[] plugins = [new MockShortCircuitPlugin(urlsToWatch), blocking, new BlockingPlugin(urlsToWatch)];

        await AssertFinishedAfterClientCancelsAsync(origin.Host, plugins, blocking);
    }

    private static async Task AssertFinishedAfterClientCancelsAsync(string host, IPlugin[] plugins, BlockingPlugin blocking)
    {
        var factory = new CapturingLoggerFactory();
        await using var proxy = await KestrelProxyHarness.StartAsync(host, plugins, factory);
        using var client = proxy.CreateHttpClient();
        using var cts = new CancellationTokenSource();

        var request = client.GetAsync(new Uri($"http://{host}/get"), cts.Token);
        await blocking.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (factory.LogsOfType(MessageType.FinishedProcessingRequest).Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        _ = Assert.Single(factory.LogsOfType(MessageType.FinishedProcessingRequest));
    }

    /// <summary>
    /// Blocks in the chosen phase until the connection is cancelled. Exceptions from a
    /// plugin are swallowed by the pipeline, so the cancellation surfaces at the
    /// pipeline's own check before the next plugin runs.
    /// </summary>
    private sealed class BlockingPlugin(
        ISet<UrlToWatch> urlsToWatch, bool blockBeforeRequest = false, bool blockBeforeResponse = false)
        : BasePlugin(NullLogger.Instance, urlsToWatch)
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public override string Name => nameof(BlockingPlugin);

        public override Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) =>
            blockBeforeRequest ? BlockAsync(cancellationToken) : Task.CompletedTask;

        public override Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) =>
            blockBeforeResponse ? BlockAsync(cancellationToken) : Task.CompletedTask;

        private Task BlockAsync(CancellationToken cancellationToken)
        {
            _ = _entered.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
