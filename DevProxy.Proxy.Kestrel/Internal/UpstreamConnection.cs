// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace DevProxy.Proxy.Kestrel.Internal;

internal sealed class UpstreamConnection(IWebProxy proxy, Func<IPEndPoint?> listener) : IDisposable
{
    private readonly HttpClient _tunnelClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        ConnectCallback = (context, ct) => ConnectSocketAsync(context.DnsEndPoint, listener(), ct),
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

        // The request URI selects the socket and its TLS identity; Host supplies the CONNECT authority.
        var proxyAddress = new UriBuilder(upstream) { UserName = "", Password = "" }.Uri;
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

        var response = await _tunnelClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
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
                var wildcard = listenAddress.Equals(IPAddress.Any) || listenAddress.Equals(IPAddress.IPv6Any);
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

    public void Dispose() => _tunnelClient.Dispose();
}
