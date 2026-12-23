// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy.Kestrel;
using DevProxy.Proxy.Kestrel.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevProxy.Integration.Tests;

public sealed class OutboundProxyIntegrationTests
{
    [Fact]
    public async Task Connect_RejectsAnUntrustedHttpsProxy()
    {
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var paths = Directory.CreateTempSubdirectory("devproxy-upstream-tls-");
        try
        {
            using var ca = new CertificateAuthority(Path.Combine(paths.FullName, "root.pfx"), Path.Combine(paths.FullName, "leaves"));
            using var connection = new UpstreamConnection(new WebProxy($"https://{upstream.LocalEndpoint}"), () => null);
            var connect = connection.ConnectAsync(new Uri("https://127.0.0.2"), ct);
            using var upstreamClient = await upstream.AcceptTcpClientAsync(ct);
            await using var ssl = new SslStream(upstreamClient.GetStream());
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = ca.GetCertificateForHost("127.0.0.1"),
                }, ct);
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                // Depending on the TLS implementation, the client can reject the certificate
                // before or after server-side authentication completes.
            }

            var error = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                await using var tunnel = await connect;
            });
            Assert.Equal(HttpRequestError.SecureConnectionError, error.HttpRequestError);
        }
        finally
        {
            paths.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Connect_AuthenticatesHttpsProxyByItsOwnHostname()
    {
        var upstream = TcpListener.Create(0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var paths = Directory.CreateTempSubdirectory("devproxy-upstream-tls-");
        try
        {
            using var ca = new CertificateAuthority(Path.Combine(paths.FullName, "root.pfx"), Path.Combine(paths.FullName, "leaves"));
            var port = ((IPEndPoint)upstream.LocalEndpoint).Port;
            using var connection = new UpstreamConnection(new WebProxy($"https://localhost:{port}"), () => null, TrustOnly(ca));
            var connect = connection.ConnectAsync(new Uri("https://dest.devproxy.invalid"), ct);

            using var upstreamClient = await upstream.AcceptTcpClientAsync(ct);
            await using var ssl = new SslStream(upstreamClient.GetStream());
            string? serverName = null;
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (_, name) =>
                {
                    serverName = name;
                    return ca.GetCertificateForHost("localhost");
                },
            }, ct);
            var request = await new Http1ConnectionReader(ssl).ReadHeadAsync(ct);
            Assert.Equal("localhost", serverName);
            Assert.Equal("CONNECT", request?.Method);
            Assert.Equal("dest.devproxy.invalid:443", request?.Target);
            await ssl.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\nready"u8.ToArray(), ct);

            await using var tunnel = await connect;
            var buffer = new byte[5];
            await tunnel.ReadExactlyAsync(buffer, ct);
            Assert.Equal("ready", Encoding.ASCII.GetString(buffer));
        }
        finally
        {
            upstream.Stop();
            paths.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.ProxyAuthenticationRequired)]
    public async Task InterceptedHttps_ReachesOriginThroughTrustedHttpsProxy(HttpStatusCode originStatus)
    {
        const string origin = "dest.devproxy.invalid";
        var upstream = TcpListener.Create(0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var paths = Directory.CreateTempSubdirectory("devproxy-upstream-https-");
        try
        {
            using var ca = new CertificateAuthority(Path.Combine(paths.FullName, "root.pfx"), Path.Combine(paths.FullName, "leaves"));
            var port = ((IPEndPoint)upstream.LocalEndpoint).Port;
            var config = new TestProxyConfiguration { Port = 0, IPAddress = "127.0.0.1", AsSystemProxy = false };
            using var engine = new KestrelProxyEngine(ca, [], KestrelProxyHarness.BuildUrlsToWatch(origin), config, [], NullLoggerFactory.Instance)
            {
                OutboundProxy = new WebProxy($"https://localhost:{port}"),
                UpstreamCertificateValidation = TrustOnly(ca),
            };
            await engine.StartAsync(ct);
            try
            {
                Assert.True(await engine.Started.WaitAsync(ct));
                string? proxyName = null, originName = null;
                var server = Task.Run(async () =>
                {
                    using var upstreamClient = await upstream.AcceptTcpClientAsync(ct);
                    await using var proxyTls = new SslStream(upstreamClient.GetStream());
                    await proxyTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateSelectionCallback = (_, name) =>
                        {
                            proxyName = name;
                            return ca.GetCertificateForHost("localhost");
                        },
                    }, ct);
                    var connect = await new Http1ConnectionReader(proxyTls).ReadHeadAsync(ct);
                    Assert.Equal(("CONNECT", $"{origin}:443"), (connect?.Method, connect?.Target));
                    await proxyTls.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct);

                    await using var originTls = new SslStream(proxyTls);
                    await originTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateSelectionCallback = (_, name) =>
                        {
                            originName = name;
                            return ca.GetCertificateForHost(origin);
                        },
                    }, ct);
                    var request = await new Http1ConnectionReader(originTls).ReadHeadAsync(ct);
                    Assert.Equal(("GET", "/hello"), (request?.Method, request?.Target));
                    await originTls.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {(int)originStatus} Origin\r\nContent-Length: 6\r\nConnection: close\r\n\r\norigin"), ct);
                }, ct);

                using var handler = new HttpClientHandler
                {
                    Proxy = new WebProxy($"http://127.0.0.1:{config.Port}"),
                    // The test client trusts Dev Proxy's interception certificate.
                    ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                };
                using var client = new HttpClient(handler);
                using var response = await client.GetAsync(new Uri($"https://{origin}/hello"), ct);
                // A 407 from the origin inside the tunnel is the client's to handle.
                Assert.Equal(originStatus, response.StatusCode);
                Assert.Equal("origin", await response.Content.ReadAsStringAsync(ct));
                await server;
                Assert.Equal(("localhost", origin), (proxyName, originName));
            }
            finally
            {
                await engine.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            upstream.Stop();
            paths.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Connect_TunnelsThroughProxyEvenToTheProxyAddress()
    {
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var address = new Uri($"http://{upstream.LocalEndpoint}/");
        using var connection = new UpstreamConnection(new FixedProxy(address), () => null);
        var server = Task.Run(async () =>
        {
            using var upstreamClient = await upstream.AcceptTcpClientAsync(ct);
            await using var stream = upstreamClient.GetStream();
            var request = await new Http1ConnectionReader(stream).ReadHeadAsync(ct);
            Assert.Equal(("CONNECT", upstream.LocalEndpoint.ToString()), (request?.Method, request?.Target));
            await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct);
        }, ct);

        await using var tunnel = await connection.ConnectAsync(address, ct);
        await server;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task PlainHttp_ReportsUpstreamProxyAuthenticationFailureAsBadGateway(bool bypassed, bool watched)
    {
        // Answers every request with 407, acting as the upstream proxy or, when bypassed, the origin.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var paths = Directory.CreateTempSubdirectory("devproxy-upstream-407-");
        var serving = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await server.AcceptTcpClientAsync(ct);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        while (await new Http1ConnectionReader(stream).ReadHeadAsync(ct) is not null)
                        {
                            await stream.WriteAsync(
                                "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), ct);
                        }
                    }
                }, ct);
            }
        }, ct);
        try
        {
            using var ca = new CertificateAuthority(Path.Combine(paths.FullName, "root.pfx"), Path.Combine(paths.FullName, "leaves"));
            var config = new TestProxyConfiguration { Port = 0, IPAddress = "127.0.0.1", AsSystemProxy = false };
            var logs = new ExceptionCapturingLoggerFactory();
            var failures = new FailureRecorder();
            var origin = bypassed ? new Uri($"http://{server.LocalEndpoint}/") : new Uri("http://plain.devproxy.invalid/");
            using var engine = new KestrelProxyEngine(ca, [], KestrelProxyHarness.BuildUrlsToWatch(watched ? origin.Authority : "unwatched.devproxy.invalid"), config, [], logs, runRecorder: failures)
            {
                OutboundProxy = new FixedProxy(new Uri($"http://{server.LocalEndpoint}"), bypassed)
                {
                    Credentials = new NetworkCredential("test-user", "test-password"),
                },
            };
            await engine.StartAsync(ct);
            try
            {
                Assert.True(await engine.Started.WaitAsync(ct));
                using var handler = new HttpClientHandler { Proxy = new WebProxy($"http://127.0.0.1:{config.Port}") };
                using var client = new HttpClient(handler);
                for (var i = 0; i < 2; i++)
                {
                    using var response = await client.GetAsync(origin, ct);
                    Assert.Equal(bypassed ? HttpStatusCode.ProxyAuthenticationRequired : HttpStatusCode.BadGateway, response.StatusCode);
                }
            }
            finally
            {
                await engine.StopAsync(CancellationToken.None);
            }

            // Like other failures, only watched requests surface at error level and in the run summary.
            var diagnostics = logs.Entries.Where(entry => entry.Contains(UpstreamFailure.ProxyAuthenticationDiagnostic, StringComparison.Ordinal)).ToList();
            Assert.Equal(!bypassed && watched ? 1 : 0, diagnostics.Count(entry => entry.StartsWith("Error", StringComparison.Ordinal)));
            Assert.Equal(!bypassed && !watched ? 2 : 0, diagnostics.Count(entry => entry.StartsWith("Debug", StringComparison.Ordinal)));
            Assert.Equal(!bypassed && watched ? 2 : 0, failures.Count(UpstreamFailure.ProxyAuthenticationDiagnostic));
        }
        finally
        {
            await deadline.CancelAsync();
            server.Stop();
            _ = await Record.ExceptionAsync(() => serving);
            paths.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("::1", true)]
    [InlineData("127.0.0.1", false)]
    public async Task Connect_RejectsOnlyUpstreamsThatReachTheIPv4WildcardListener(string upstreamAddress, bool allowed)
    {
        using var upstream = new TcpListener(IPAddress.Parse(upstreamAddress), 0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var endpoint = (IPEndPoint)upstream.LocalEndpoint;
        // Dev Proxy listens on 0.0.0.0 at the upstream's port.
        using var connection = new UpstreamConnection(new WebProxy($"http://{endpoint}"), () => new IPEndPoint(IPAddress.Any, endpoint.Port));
        var connect = connection.ConnectAsync(new Uri("https://dest.devproxy.invalid"), ct);
        using var upstreamClient = await upstream.AcceptTcpClientAsync(ct);
        await using var upstreamStream = upstreamClient.GetStream();

        if (allowed)
        {
            Assert.Equal("CONNECT", (await new Http1ConnectionReader(upstreamStream).ReadHeadAsync(ct))?.Method);
            await upstreamStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct);
            await using var tunnel = await connect;
        }
        else
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                await using var tunnel = await connect;
            });
            Assert.Contains("own listener", error.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlindTunnel_UsesUpstreamAndDoesNotFallBackToOrigin(bool allowTunnel)
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var paths = Directory.CreateTempSubdirectory("devproxy-upstream-test-");
        try
        {
            using var ca = new CertificateAuthority(Path.Combine(paths.FullName, "root.pfx"), Path.Combine(paths.FullName, "leaves"));
            var config = new TestProxyConfiguration { Port = 0, AsSystemProxy = false };
            using var engine = new KestrelProxyEngine(ca, [], new HashSet<UrlToWatch>(), config, [], NullLoggerFactory.Instance)
            {
                OutboundProxy = new WebProxy($"http://{upstream.LocalEndpoint}")
                {
                    Credentials = new NetworkCredential("test-user", "test-password"),
                },
            };
            await engine.StartAsync(ct);
            try
            {
                Assert.True(await engine.Started.WaitAsync(ct));
                using var handler = new SocketsHttpHandler { UseProxy = false };
                using var client = new HttpClient(handler);
                using var connect = new HttpRequestMessage(HttpMethod.Connect, $"http://127.0.0.1:{config.Port}");
                connect.Headers.Host = origin.LocalEndpoint.ToString();
                connect.Headers.ProxyAuthorization = new AuthenticationHeaderValue("Basic", "client-credential");
                using var response = await client.SendAsync(connect, HttpCompletionOption.ResponseHeadersRead, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await using var tunnel = await response.Content.ReadAsStreamAsync(ct);
                await tunnel.WriteAsync("hello"u8.ToArray(), ct);

                using var upstreamClient = await upstream.AcceptTcpClientAsync(ct);
                await using var upstreamStream = upstreamClient.GetStream();
                var request = await new Http1ConnectionReader(upstreamStream).ReadHeadAsync(ct);
                Assert.NotNull(request);
                Assert.Equal("CONNECT", request.Method);
                Assert.Equal(origin.LocalEndpoint.ToString(), request.Target);
                Assert.Contains(("Host", request.Target), request.Headers);
                Assert.Equal($"Basic {Convert.ToBase64String("test-user:test-password"u8)}",
                    Assert.Single(request.Headers, header => header.Name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)).Value);

                if (allowTunnel)
                {
                    await upstreamStream.WriteAsync("HTTP/1.1 201 Created\r\n\r\nready"u8.ToArray(), ct);
                    var buffer = new byte[5];
                    await tunnel.ReadExactlyAsync(buffer, ct);
                    Assert.Equal("ready", Encoding.ASCII.GetString(buffer));
                    await upstreamStream.ReadExactlyAsync(buffer, ct);
                    Assert.Equal("hello", Encoding.ASCII.GetString(buffer));
                }
                else
                {
                    await upstreamStream.WriteAsync(
                        "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                    Assert.Equal(0, await tunnel.ReadAsync(new byte[1], ct));
                }
                Assert.False(origin.Pending());
            }
            finally
            {
                await engine.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            paths.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ForwardError_DoesNotLogProxyCredentials()
    {
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var paths = Directory.CreateTempSubdirectory("devproxy-upstream-redaction-");
        try
        {
            using var ca = new CertificateAuthority(Path.Combine(paths.FullName, "root.pfx"), Path.Combine(paths.FullName, "leaves"));
            var config = new TestProxyConfiguration { Port = 0, IPAddress = "127.0.0.1", AsSystemProxy = false };
            var logs = new ExceptionCapturingLoggerFactory();
            using var engine = new KestrelProxyEngine(ca, [], KestrelProxyHarness.BuildUrlsToWatch("127.0.0.2"), config, [], logs)
            {
                OutboundProxy = new FixedProxy(new Uri($"http://test-user:s%40cret-pass@{upstream.LocalEndpoint}")),
            };
            await engine.StartAsync(ct);
            try
            {
                Assert.True(await engine.Started.WaitAsync(ct));
                var rejection = RejectConnectAsync(upstream, ct);
                using var handler = new HttpClientHandler
                {
                    Proxy = new WebProxy($"http://127.0.0.1:{config.Port}"),
                    ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                };
                using var client = new HttpClient(handler);
                using var response = await client.GetAsync(new Uri("https://127.0.0.2/"), ct);
                Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
                await rejection;
            }
            finally
            {
                await engine.StopAsync(CancellationToken.None);
            }

            var logged = logs.Entries;
            Assert.Contains(logged, entry => entry.Contains("407", StringComparison.Ordinal) &&
                entry.Contains(upstream.LocalEndpoint.ToString()!, StringComparison.Ordinal));
            Assert.All(logged, entry =>
            {
                Assert.DoesNotContain("test-user", entry, StringComparison.Ordinal);
                Assert.DoesNotContain("cret-pass", entry, StringComparison.Ordinal);
            });
        }
        finally
        {
            paths.Delete(recursive: true);
        }

        static async Task RejectConnectAsync(TcpListener listener, CancellationToken ct)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            await using var stream = client.GetStream();
            var request = await new Http1ConnectionReader(stream).ReadHeadAsync(ct);
            Assert.Equal("CONNECT", request?.Method);
            await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
        }
    }

    [Fact]
    public async Task WebSocket_RelaysThroughUpstreamProxy()
    {
        const string origin = "ws.devproxy.invalid";
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var paths = Directory.CreateTempSubdirectory("devproxy-upstream-ws-");
        try
        {
            using var ca = new CertificateAuthority(Path.Combine(paths.FullName, "root.pfx"), Path.Combine(paths.FullName, "leaves"));
            var config = new TestProxyConfiguration { Port = 0, IPAddress = "127.0.0.1", AsSystemProxy = false };
            using var engine = new KestrelProxyEngine(ca, [], KestrelProxyHarness.BuildUrlsToWatch(origin), config, [], NullLoggerFactory.Instance)
            {
                OutboundProxy = new WebProxy($"http://{upstream.LocalEndpoint}"),
            };
            await engine.StartAsync(ct);
            try
            {
                Assert.True(await engine.Started.WaitAsync(ct));
                var server = ServeWebSocketThroughConnectAsync(upstream, ct);

                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, config.Port, ct);
                await using var stream = client.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"GET http://{origin}/chat HTTP/1.1\r\nHost: {origin}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n"), ct);
                Assert.StartsWith("HTTP/1.1 101", await ReadHeadAsync(stream, ct), StringComparison.Ordinal);

                using var socket = WebSocket.CreateFromStream(stream, isServer: false, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
                await socket.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, ct);
                var buffer = new byte[16];
                var received = await socket.ReceiveAsync(buffer, ct);
                Assert.Equal("echo:ping", Encoding.UTF8.GetString(buffer, 0, received.Count));
                await server;
            }
            finally
            {
                await engine.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            paths.Delete(recursive: true);
        }

        static async Task ServeWebSocketThroughConnectAsync(TcpListener listener, CancellationToken ct)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            await using var stream = client.GetStream();
            var connect = await ReadHeadAsync(stream, ct);
            Assert.StartsWith($"CONNECT {origin}:80 HTTP/1.1", connect, StringComparison.Ordinal);
            await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct);

            var handshake = await ReadHeadAsync(stream, ct);
            Assert.StartsWith("GET /chat HTTP/1.1", handshake, StringComparison.Ordinal);
            await stream.WriteAsync(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n"u8.ToArray(), ct);

            using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
            var buffer = new byte[16];
            var received = await socket.ReceiveAsync(buffer, ct);
            await socket.SendAsync(Encoding.UTF8.GetBytes($"echo:{Encoding.UTF8.GetString(buffer, 0, received.Count)}"),
                WebSocketMessageType.Text, endOfMessage: true, ct);
        }
    }

    private static async Task<string> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var head = new List<byte>();
        var next = new byte[1];
        while (head.Count < 4 || head[^4] != '\r' || head[^3] != '\n' || head[^2] != '\r' || head[^1] != '\n')
        {
            if (await stream.ReadAsync(next, ct) == 0)
            {
                throw new EndOfStreamException();
            }
            head.Add(next[0]);
        }
        return Encoding.ASCII.GetString([.. head]);
    }

    // Trusts only the test CA, keeping the default hostname and chain checks.
    private static RemoteCertificateValidationCallback TrustOnly(CertificateAuthority ca) =>
        (_, certificate, _, errors) =>
        {
            if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None || certificate is null)
            {
                return false;
            }
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            _ = chain.ChainPolicy.CustomTrustStore.Add(ca.RootCertificate);
            using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            return chain.Build(leaf);
        };

    private sealed class FixedProxy(Uri address, bool bypass = false) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => address;

        public bool IsBypassed(Uri host) => bypass;
    }

    private sealed class FailureRecorder : IRunRecorder, IProxyFailureRecorder
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _failures = new();

        public int Count(string diagnostic) => _failures.Count(failure => failure == diagnostic);

        public bool RecordProxyFailure(string host, string diagnostic)
        {
            _failures.Enqueue(diagnostic);
            return _failures.Count(failure => failure == diagnostic) == 1;
        }

        public void RecordWatchedRequest()
        {
        }

        public void RecordFault(string pluginName, string finding, string? url)
        {
        }

        public void RecordCheck(string pluginName)
        {
        }

        public void ExpectCheck(string pluginName, object expectation, DateTime monitoredFrom, Func<DateTime> deadline)
        {
        }

        public IDisposable BeginRequestChecks(DateTime requestReceivedAt) => new Scope();

        public void RecordViolation(string pluginName, string finding, string? url, object? expectation = null)
        {
        }

        private sealed class Scope : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class ExceptionCapturingLoggerFactory : ILoggerFactory, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();

        public IReadOnlyList<string> Entries => [.. _entries];

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue($"{logLevel} {formatter(state, exception)} {exception} {exception?.Message} {exception?.StackTrace}");
    }
}
