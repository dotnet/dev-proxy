// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;

namespace DevProxy.Proxy.Kestrel.Internal;

/// <param name="validateProxyCertificate">
/// Replaces the default certificate validation of HTTPS proxies. Only tests set it.
/// </param>
internal sealed class UpstreamConnection(IWebProxy proxy, Func<IPEndPoint?> listener,
    RemoteCertificateValidationCallback? validateProxyCertificate = null) : IDisposable
{
    private readonly HttpClient _tunnelClient = CreateTunnelClient((context, ct) => ConnectSocketAsync(context.DnsEndPoint, listener(), ct));

    // CONNECT requests to an HTTPS proxy are sent as plain HTTP over a TLS connection to the
    // proxy, so TLS authenticates the proxy's hostname instead of the CONNECT authority, which
    // SocketsHttpHandler would otherwise take from the Host header.
    private readonly HttpClient _tlsTunnelClient = CreateTunnelClient(async (context, ct) =>
    {
        var network = await ConnectSocketAsync(context.DnsEndPoint, listener(), ct).ConfigureAwait(false);
        var tls = new SslStream(network, leaveInnerStreamOpen: false, validateProxyCertificate);
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = context.DnsEndPoint.Host,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            }, ct).ConfigureAwait(false);
            return tls;
        }
        catch (Exception ex)
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            throw new HttpRequestException(HttpRequestError.SecureConnectionError, "The TLS connection to the upstream proxy failed.", ex);
        }
    });

    public ValueTask<Stream> ConnectHttpAsync(SocketsHttpConnectionContext context, CancellationToken ct) =>
        ConnectSocketAsync(context.DnsEndPoint, listener(), ct);

    public async Task<Stream> ConnectAsync(Uri destination, CancellationToken ct)
    {
        var upstream = proxy.IsBypassed(destination) ? null : proxy.GetProxy(destination);
        if (upstream is null || upstream == destination)
        {
            return await ConnectDirectAsync(destination, ct).ConfigureAwait(false);
        }

        // The request URI selects the proxy connection; Host supplies the CONNECT authority.
        var tls = upstream.Scheme == Uri.UriSchemeHttps;
        var proxyAddress = new UriBuilder(upstream) { Scheme = Uri.UriSchemeHttp, Port = upstream.Port, UserName = "", Password = "" }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Connect, proxyAddress);
        var host = destination.IdnHost;
        if (destination.HostNameType == UriHostNameType.IPv6)
        {
            host = $"[{host.Trim('[', ']')}]";
        }
        request.Headers.Host = string.Create(CultureInfo.InvariantCulture, $"{host}:{destination.Port}");
        if (proxy.Credentials?.GetCredential(upstream, "Basic") is { } credential)
        {
            request.Headers.ProxyAuthorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credential.UserName}:{credential.Password}")));
        }

        HttpResponseMessage response;
        try
        {
            response = await (tls ? _tlsTunnelClient : _tunnelClient).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } tlsError)
        {
            // SocketsHttpHandler reports any ConnectCallback failure as a connection error.
            ExceptionDispatchInfo.Throw(tlsError);
            throw;
        }
        try
        {
            _ = response.EnsureSuccessStatusCode();
            // SocketsHttpHandler gives successful CONNECTs an owning duplex stream, including
            // any tunnel data already read along with the HTTP response head.
            return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public static ValueTask<Stream> ConnectDirectAsync(Uri destination, CancellationToken ct) =>
        ConnectSocketAsync(new DnsEndPoint(destination.IdnHost.Trim('[', ']'), destination.Port), null, ct);

    private static async ValueTask<Stream> ConnectSocketAsync(DnsEndPoint endpoint, IPEndPoint? listener, CancellationToken ct)
    {
#pragma warning disable CA2000 // The returned NetworkStream owns this socket.
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
#pragma warning restore CA2000
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            if (listener is not null && socket.RemoteEndPoint is IPEndPoint peer && listener.Port == peer.Port)
            {
                var address = Normalize(peer.Address);
                var listenAddress = Normalize(listener.Address);
                // 0.0.0.0 accepts only IPv4 connections; :: accepts both address families.
                var wildcard = listenAddress.Equals(IPAddress.IPv6Any) ||
                    (listenAddress.Equals(IPAddress.Any) && address.AddressFamily == AddressFamily.InterNetwork);
                if (listenAddress.Equals(address) ||
                    (wildcard && (IPAddress.IsLoopback(address) ||
                     (socket.LocalEndPoint is IPEndPoint local && Normalize(local.Address).Equals(address)))))
                {
                    throw new HttpRequestException("The upstream connection points to Dev Proxy's own listener.");
                }
            }

            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

#pragma warning disable CA2000 // The HttpClient owns and disposes the handler.
    private static HttpClient CreateTunnelClient(Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect) =>
        new(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectCallback = connect,
        });
#pragma warning restore CA2000

    public void Dispose()
    {
        _tunnelClient.Dispose();
        _tlsTunnelClient.Dispose();
    }
}
