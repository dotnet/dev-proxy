// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy;
using DevProxy.Proxy.Kestrel.Internal;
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
    private const string ClientValidatesAfterHandshakeOnWindows =
        "On Windows, the .NET client validates the server certificate after the TLS handshake completes, so the proxy sees a closed connection instead of a handshake failure.";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnreachableUpstream_ReportsOnlyWatchedTraffic(bool watched)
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
            Assert.DoesNotContain(factory.Diagnostics, log => log.Level >= LogLevel.Warning);
            Assert.Equal(2, factory.Diagnostics.Count(log => log.Level == LogLevel.Debug && log.Exception is HttpRequestException));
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
    public async Task UnreachableWebSocketUpstream_ExplainsFailure()
    {
        using var originSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        originSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var host = originSocket.LocalEndPoint!.ToString()!;
        var factory = new CapturingLoggerFactory(captureDiagnostics: true);
        var recorder = new RunRecorder();
        await using var proxy = await KestrelProxyHarness.StartAsync(host, loggerFactory: factory, runRecorder: recorder);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port, timeout.Token);
        using var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET http://{host}/socket HTTP/1.1\r\nHost: {host}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n"), timeout.Token);

        var statusLine = "HTTP/1.1 502"u8.ToArray();
        var response = new byte[statusLine.Length];
        await stream.ReadExactlyAsync(response, timeout.Token);
        Assert.Equal(statusLine, response);

        var error = Assert.Single(factory.Diagnostics, log => log.Level == LogLevel.Error);
        Assert.Contains("127.0.0.1: Could not connect", error.Message, StringComparison.Ordinal);
        Assert.Null(error.Exception);
        _ = Assert.Single(factory.Diagnostics, log => log.Exception is SocketException);
        Assert.Equal("127.0.0.1", Assert.Single(recorder.GetSummary().ProxyFailures).Host);
    }

    [SkipOnWindowsFact(ClientValidatesAfterHandshakeOnWindows)]
    public async Task ClientRejectsCertificate_ExplainsNoTrafficInRunSummary()
    {
        const string host = "api.example.test";
        var factory = new CapturingLoggerFactory(captureDiagnostics: true);
        var recorder = new RunRecorder { FailOn = FailOn.NoTraffic };
        using var certificates = new TemporaryCertificateAuthority();
        await using var proxy = await KestrelProxyHarness.StartAsync(
            host, loggerFactory: factory, runRecorder: recorder, certificateAuthority: certificates.Authority);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stream = await ConnectTunnelAsync(proxy.Port, host, timeout.Token);

        // The client receives the proxy's certificate and rejects it, as it would when the
        // Dev Proxy root certificate isn't trusted. Machine trust stays unchanged.
        var certificateValidated = false;
        using var tls = new SslStream(stream, leaveInnerStreamOpen: true, (_, _, _, _) =>
        {
            certificateValidated = true;
            return false;
        });
        _ = await Assert.ThrowsAsync<AuthenticationException>(() => tls.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token));
        Assert.True(certificateValidated);

        await AssertCertificateRejectionReportedAsync(factory, recorder, host, timeout.Token);
    }

    [Fact]
    public async Task ClientHandshakeAlert_ExplainsNoTrafficInRunSummary()
    {
        const string host = "api.example.test";
        var factory = new CapturingLoggerFactory(captureDiagnostics: true);
        var recorder = new RunRecorder { FailOn = FailOn.NoTraffic };
        using var certificates = new TemporaryCertificateAuthority();
        await using var proxy = await KestrelProxyHarness.StartAsync(
            host, loggerFactory: factory, runRecorder: recorder, certificateAuthority: certificates.Authority);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stream = await ConnectTunnelAsync(proxy.Port, host, timeout.Token);

        // Send the peer's fatal unknown_ca alert explicitly, so the handshake failure is
        // covered on every platform.
        await stream.WriteAsync(new byte[] { 21, 3, 3, 0, 2, 2, 48 }, timeout.Token);

        await AssertCertificateRejectionReportedAsync(factory, recorder, host, timeout.Token);
    }

    [Fact]
    public async Task ClientHandshakeAlert_UnsavedRoot_PointsToWritableCertificatePath()
    {
        const string host = "api.example.test";
        // A file where the root's folder should be keeps the root from being saved.
        using var certificates = new TemporaryCertificateAuthority(rootSaveBlocked: true);
        var factory = new CapturingLoggerFactory(captureDiagnostics: true);
        await using var proxy = await KestrelProxyHarness.StartAsync(
            host, loggerFactory: factory, runRecorder: new RunRecorder(), certificateAuthority: certificates.Authority);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stream = await ConnectTunnelAsync(proxy.Port, host, timeout.Token);

        await stream.WriteAsync(new byte[] { 21, 3, 3, 0, 2, 2, 48 }, timeout.Token);
        while (!factory.Diagnostics.Any(log => log.Exception is AuthenticationException))
        {
            await Task.Delay(25, timeout.Token);
        }

        var error = Assert.Single(factory.Diagnostics, log => log.Level == LogLevel.Error);
        Assert.Contains("DEV_PROXY_CERT_PATH to the absolute path of a .pfx file", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("devproxy cert", error.Message, StringComparison.Ordinal);
    }

    private static async Task<NetworkStream> ConnectTunnelAsync(int proxyPort, string host, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        NetworkStream? stream = null;
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, proxyPort, cancellationToken);
            stream = new NetworkStream(socket, ownsSocket: true);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n\r\n"), cancellationToken);
            var established = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
            var response = new byte[established.Length];
            await stream.ReadExactlyAsync(response, cancellationToken);
            Assert.Equal(established, response);
            return stream;
        }
        catch
        {
            if (stream is null)
            {
                socket.Dispose();
            }
            else
            {
                await stream.DisposeAsync();
            }
            throw;
        }
    }

    private static async Task AssertCertificateRejectionReportedAsync(
        CapturingLoggerFactory factory, RunRecorder recorder, string host, CancellationToken cancellationToken)
    {
        while (!factory.Diagnostics.Any(log => log.Exception is AuthenticationException))
        {
            await Task.Delay(25, cancellationToken);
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
    /// A certificate authority with its root and leaf certificates in a temporary folder,
    /// so that tests don't read or replace the shared Dev Proxy certificates.
    /// </summary>
    private sealed class TemporaryCertificateAuthority : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("devproxy-test-ca-");

        public TemporaryCertificateAuthority(bool rootSaveBlocked = false)
        {
            var rootFolder = _folder.FullName;
            if (rootSaveBlocked)
            {
                rootFolder = Path.Combine(rootFolder, "blocker");
                File.WriteAllText(rootFolder, string.Empty);
            }
            Authority = new CertificateAuthority(
                Path.Combine(rootFolder, "rootCert.pfx"), Path.Combine(_folder.FullName, "leaves"));
        }

        public CertificateAuthority Authority { get; }

        public void Dispose()
        {
            Authority.Dispose();
            _folder.Delete(recursive: true);
        }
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
