// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy.Kestrel;
using DevProxy.Proxy.Kestrel.Internal;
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
}
