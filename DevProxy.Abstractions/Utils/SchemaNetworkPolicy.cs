// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace DevProxy.Abstractions.Utils;

/// <summary>
/// Thrown when the schema network policy blocks a schema download, so that
/// it's reported as blocked rather than as unavailable.
/// </summary>
internal sealed class SchemaBlockedException : InvalidOperationException
{
    public SchemaBlockedException()
    {
    }

    public SchemaBlockedException(string message)
        : base(message)
    {
    }

    public SchemaBlockedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The network policy for downloading schemas, which config files reference
/// and which can therefore point anywhere: only HTTPS, no credentials or
/// cookies, and no connections to loopback, private, link-local and other
/// internal addresses, unless their host is explicitly allowed. Addresses are
/// checked when connecting, after DNS resolution, and redirects are followed
/// by the policy, so that each redirect is checked too.
/// </summary>
internal static class SchemaNetworkPolicy
{
    internal const int MaxRedirects = 5;

    /// <summary>
    /// Returns the reason why the policy blocks the URL before it's requested,
    /// or null if it can be requested.
    /// </summary>
    internal static string? GetBlockedReason(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
        {
            return $"Schema URL '{uri}' isn't an HTTPS URL";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return $"Schema URL '{uri.GetLeftPart(UriPartial.Authority).Replace(uri.UserInfo + "@", string.Empty, StringComparison.Ordinal)}' contains credentials";
        }

        return null;
    }

    internal static bool IsHostAllowed(string host, IReadOnlyCollection<string> allowedHosts) =>
        allowedHosts.Any(h => string.Equals(h.TrimEnd('.'), host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns whether the address is an internal address: unspecified,
    /// loopback, private, shared (CGNAT), link-local (including cloud metadata
    /// endpoints), multicast, reserved or documentation ranges. IPv4 addresses
    /// embedded in IPv6 addresses are checked as IPv4 addresses.
    /// </summary>
    internal static bool IsInternalAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return IsInternalIPv4(address.MapToIPv4());
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsInternalIPv4(address);
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return true;
        }

        if (IPAddress.IPv6Any.Equals(address) || IPAddress.IPv6Loopback.Equals(address) ||
            address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast ||
            address.IsIPv6UniqueLocal || address.IsIPv6Teredo)
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        // IPv4-compatible (::a.b.c.d), deprecated and never routed publicly
        if (bytes.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
        {
            return true;
        }
        // NAT64 (64:ff9b::/96) and 6to4 (2002::/16) embed an IPv4 address
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b &&
            bytes.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0)
        {
            return IsInternalIPv4(new(bytes.AsSpan(12, 4)));
        }
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
        {
            return IsInternalIPv4(new(bytes.AsSpan(2, 4)));
        }
        // documentation (2001:db8::/32)
        return bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8;
    }

    private static bool IsInternalIPv4(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b[0] switch
        {
            0 or 10 or 127 => true,
            100 => b[1] is >= 64 and <= 127,
            169 => b[1] == 254,
            172 => b[1] is >= 16 and <= 31,
            192 => (b[1] == 168) || (b[1] == 0 && b[2] is 0 or 2) || (b[1] == 88 && b[2] == 99),
            198 => b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100),
            203 => b[1] == 0 && b[2] == 113,
            >= 224 => true,
            _ => false
        };
    }

    /// <summary>
    /// Creates the HTTP client that downloads schemas under the policy.
    /// </summary>
    /// <param name="allowedHosts">Hosts that may resolve to internal addresses,
    /// like a schema server on the company network.</param>
    internal static HttpClient CreateHttpClient(IReadOnlyCollection<string> allowedHosts)
    {
#pragma warning disable CA2000 // The handlers are owned by the returned HttpClient
        var socketsHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            // the address check applies to the connected endpoint, which with a
            // proxy would be the proxy rather than the schema's host
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = (context, cancellationToken) => ConnectAsync(context, allowedHosts, cancellationToken)
        };
        var client = new HttpClient(CreateRedirectHandler(socketsHandler), disposeHandler: true);
#pragma warning restore CA2000
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("dev-proxy", ProxyUtils.ProductVersion));
        return client;
    }

    internal static HttpMessageHandler CreateRedirectHandler(HttpMessageHandler innerHandler) =>
        new RedirectHandler(innerHandler);

    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, IReadOnlyCollection<string> allowedHosts, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        if (!IsHostAllowed(host, allowedHosts))
        {
            var blocked = addresses.FirstOrDefault(IsInternalAddress);
            if (blocked is not null)
            {
                throw new SchemaBlockedException($"Schema host '{host}' resolves to the internal address {blocked}. Add the host to schemaAllowedHosts to allow it");
            }
        }

#pragma warning disable CA2000 // The returned stream owns the socket, which is disposed on failure
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
#pragma warning restore CA2000
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Follows redirects, checking each target against the policy, and keeps
    /// the redirect limit.
    /// </summary>
    private sealed class RedirectHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("Request URI is required");
            for (var redirects = 0; ; redirects++)
            {
                if (GetBlockedReason(uri) is { } reason)
                {
                    throw new SchemaBlockedException(reason);
                }

                using var attempt = new HttpRequestMessage(HttpMethod.Get, uri);
                foreach (var header in request.Headers)
                {
                    _ = attempt.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                var response = await base.SendAsync(attempt, cancellationToken).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is null)
                {
                    return response;
                }

                var location = response.Headers.Location;
                response.Dispose();
                if (redirects >= MaxRedirects)
                {
                    throw new HttpRequestException($"Schema URL '{request.RequestUri}' redirected more than {MaxRedirects} times");
                }
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
            }
        }
    }
}
