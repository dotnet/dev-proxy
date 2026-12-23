// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;

namespace DevProxy.Proxy;

internal sealed class OutboundEnvironmentProxy(Uri? http, Uri? https, string? noProxy) : IWebProxy, ICredentials
{
    private readonly string[] _bypass = noProxy?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    public ICredentials? Credentials { get; set; }

    public Uri? GetProxy(Uri destination) =>
        destination.Scheme is "https" or "wss" ? https : http;

    public bool IsBypassed(Uri host) =>
        GetProxy(host) is null || Array.Exists(_bypass, entry => Matches(entry, host));

    public NetworkCredential? GetCredential(Uri uri, string authType)
    {
        if (uri.UserInfo.Length == 0)
        {
            return null;
        }

        var parts = uri.UserInfo.Split(':', 2);
        return new NetworkCredential(Uri.UnescapeDataString(parts[0]), parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : "");
    }

    internal static IWebProxy? Create(Func<string, string?> read)
    {
        var http = ReadProxy(OperatingSystem.IsWindows() ? null : "http_proxy",
            read("GATEWAY_INTERFACE") is null ? "HTTP_PROXY" : null);
        var https = ReadProxy(OperatingSystem.IsWindows() ? null : "https_proxy", "HTTPS_PROXY");
        if (http is null && https is null)
        {
            return null;
        }

        var proxy = new OutboundEnvironmentProxy(http, https, read("no_proxy") ?? read("NO_PROXY"));
        proxy.Credentials = proxy;
        return proxy;

        Uri? ReadProxy(string? lower, string? upper)
        {
            var value = lower is null ? null : read(lower);
            var name = lower;
            if (string.IsNullOrWhiteSpace(value) && upper is not null)
            {
                name = upper;
                value = read(upper);
            }
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var address = value.Trim();
            if (!address.Contains("://", StringComparison.Ordinal))
            {
                address = $"http://{address}";
            }
            if (!Uri.TryCreate(address, UriKind.Absolute, out var proxy) ||
                proxy.Scheme is not ("http" or "https") || proxy.Host.Length == 0 || proxy.Port == 0 ||
                proxy.AbsolutePath != "/" || proxy.Query.Length > 0 || proxy.Fragment.Length > 0)
            {
                throw new InvalidOperationException($"{name} must specify an HTTP or HTTPS proxy address.");
            }
            return proxy;
        }
    }

    private static bool Matches(string entry, Uri destination)
    {
        if (entry == "*")
        {
            return true;
        }

        var host = destination.IdnHost.Trim('[', ']', '.');
        if (IPAddress.TryParse(host, out var address))
        {
            return (IPAddress.TryParse(entry.Trim('[', ']'), out var excluded) && address.Equals(excluded)) ||
                (IPNetwork.TryParse(entry, out var network) && network.Contains(address));
        }

        var domain = entry.Trim('.');
        return domain.Length > 0 && (host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase));
    }
}
