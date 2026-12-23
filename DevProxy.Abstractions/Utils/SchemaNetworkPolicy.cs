// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Net.Http.Headers;

namespace DevProxy.Abstractions.Utils;

/// <summary>
/// Thrown when the schema download policy doesn't allow downloading a schema,
/// so that validation is reported as skipped rather than as failed.
/// </summary>
internal sealed class SchemaNotTrustedException : InvalidOperationException
{
    public SchemaNotTrustedException()
    {
    }

    public SchemaNotTrustedException(string message)
        : base(message)
    {
    }

    public SchemaNotTrustedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The policy for downloading schemas, which config files reference and which
/// can therefore point anywhere. Like trusted domains in VS Code, Dev Proxy
/// only downloads schemas, the schemas they reference, and redirects from
/// trusted domains: Dev Proxy's own schemas, and the domains that the config
/// file lists in <see cref="TrustedDomainsKey"/>. Schemas must use HTTPS and
/// URLs can't contain credentials. Requests don't send cookies and use the
/// default proxy settings.
/// </summary>
internal static class SchemaNetworkPolicy
{
    internal const string TrustedDomainsKey = "trustedSchemaDomains";
    internal const int MaxRedirects = 5;
    internal const string DevProxySchemasUrl = "https://raw.githubusercontent.com/dotnet/dev-proxy/";

    /// <summary>
    /// The URLs that a request was redirected to, in order, which the policy
    /// records in the options of the request that its response belongs to.
    /// </summary>
    internal static readonly HttpRequestOptionsKey<IReadOnlyList<Uri>> RedirectsKey = new("DevProxy.SchemaRedirects");

    private static readonly object _clientLock = new();
    private static HttpClient? _client;
    private static IWebProxy? _proxy;

    /// <summary>
    /// The domains that the config file trusts, in addition to Dev Proxy's own schemas.
    /// </summary>
    internal static IReadOnlyList<string> TrustedDomains
    {
        get;
        set
        {
            // passes recorded with other trusted domains don't apply anymore
            // ordinal, because URL prefixes match paths case-sensitively
            if (!field.SequenceEqual(value, StringComparer.Ordinal))
            {
                Plugins.SchemaValidationCache.Invalidate();
            }
            field = value;
        }
    } = [];

    /// <summary>
    /// Domains that are trusted regardless of the config file, which tests use
    /// to serve schemas from test domains.
    /// </summary>
    internal static IReadOnlyList<string> AlwaysTrustedDomains { get; set; } = [];

    private static readonly AsyncLocal<IReadOnlyCollection<string>?> _currentTrustedDomains = new();

    /// <summary>
    /// The trusted domains for the schema downloads of the current validation,
    /// which <see cref="Client"/> uses to check redirects. Flows to background
    /// checks for schema updates that the validation starts.
    /// </summary>
    internal static IReadOnlyCollection<string>? CurrentTrustedDomains
    {
        get => _currentTrustedDomains.Value;
        set => _currentTrustedDomains.Value = value;
    }

    /// <summary>
    /// The domains that Dev Proxy trusts: <see cref="AlwaysTrustedDomains"/>
    /// and the given domains from the config file.
    /// </summary>
    internal static IReadOnlyList<string> GetTrustedDomains(IEnumerable<string> configuredDomains) =>
        [.. AlwaysTrustedDomains, .. configuredDomains];

    /// <summary>
    /// Whether to download schemas with the HTTP client that the caller passes,
    /// rather than <see cref="Client"/>, so that tests can serve schemas.
    /// Schema URLs are checked against the policy either way.
    /// </summary>
    internal static bool DownloadWithCallerClient { get; set; }

    /// <summary>
    /// The proxy for schema downloads, or null to use the default proxy settings.
    /// Setting it creates a new HTTP client for later downloads.
    /// </summary>
    internal static IWebProxy? Proxy
    {
        get => _proxy;
        set
        {
            lock (_clientLock)
            {
                _proxy = value;
                _client = null;
            }
        }
    }

    /// <summary>
    /// The HTTP client for schema downloads, which applies the policy to each
    /// request and redirect.
    /// </summary>
    internal static HttpClient Client
    {
        get
        {
            lock (_clientLock)
            {
                return _client ??= CreateHttpClient(_proxy);
            }
        }
    }

    /// <summary>
    /// Returns why the policy doesn't allow downloading the schema at the URL,
    /// or null if it's allowed.
    /// </summary>
    internal static string? GetBlockedReason(Uri uri) => GetBlockedReason(uri, GetTrustedDomains(TrustedDomains));

    internal static string? GetBlockedReason(Uri uri, IReadOnlyCollection<string> trustedDomains)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
        {
            return $"Schema URL '{RemoveUserInfo(uri)}' isn't an HTTPS URL";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return $"Schema URL '{RemoveUserInfo(uri)}' contains credentials";
        }

        if (!IsTrusted(uri, trustedDomains))
        {
            return $"Domain {uri.IdnHost} of schema '{uri}' isn't trusted. To validate against it, add it to {TrustedDomainsKey} in the config file";
        }

        return null;
    }

    /// <summary>
    /// Returns whether the URL is trusted: whether it's one of Dev Proxy's
    /// schemas or matches a trusted domain. A trusted domain is a host name
    /// like <c>contoso.com</c>, a host name with a wildcard like <c>*.contoso.com</c>,
    /// which matches the domain and its subdomains, a URL prefix like
    /// <c>https://contoso.com/schemas/</c>, or <c>*</c>, which trusts all domains.
    /// </summary>
    internal static bool IsTrusted(Uri uri, IReadOnlyCollection<string> trustedDomains) =>
        IsTrustedPattern(uri, DevProxySchemasUrl) ||
        trustedDomains.Any(pattern => IsTrustedPattern(uri, pattern));

    private static bool IsTrustedPattern(Uri uri, string? pattern)
    {
        // configuration binding can keep null items of the list
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }
        pattern = pattern.Trim();
        if (pattern == "*")
        {
            return true;
        }

        var path = "/";
        var hostPattern = pattern;
        if (pattern.Contains("://", StringComparison.Ordinal))
        {
            // a URL prefix, which can contain a wildcard host
            var schemeEnd = pattern.IndexOf("://", StringComparison.Ordinal);
            if (!string.Equals(pattern[..schemeEnd], uri.Scheme, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var rest = pattern[(schemeEnd + 3)..];
            var pathStart = rest.IndexOf('/', StringComparison.Ordinal);
            hostPattern = pathStart < 0 ? rest : rest[..pathStart];
            path = pathStart < 0 ? "/" : rest[pathStart..];
        }

        var isUrlPrefix = pattern.Contains("://", StringComparison.Ordinal);
        var port = -1;
        var portStart = hostPattern.AsSpan().LastIndexOf(':');
        if (portStart > 0 && int.TryParse(hostPattern[(portStart + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsedPort))
        {
            port = parsedPort;
            hostPattern = hostPattern[..portStart];
        }
        if (port >= 0 && port != uri.Port)
        {
            return false;
        }
        // like an origin, a URL prefix without a port only matches the scheme's default port
        if (port < 0 && isUrlPrefix && !uri.IsDefaultPort)
        {
            return false;
        }

        var host = uri.IdnHost.TrimEnd('.');
        hostPattern = hostPattern.TrimEnd('.');
        var hostMatches = hostPattern.StartsWith("*.", StringComparison.Ordinal)
            ? string.Equals(host, hostPattern[2..], StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(hostPattern[1..], StringComparison.OrdinalIgnoreCase)
            : string.Equals(host, hostPattern, StringComparison.OrdinalIgnoreCase);
        return hostMatches && uri.AbsolutePath.StartsWith(path, StringComparison.Ordinal);
    }

    private static string RemoveUserInfo(Uri uri) =>
        string.IsNullOrEmpty(uri.UserInfo) ? uri.ToString() : uri.ToString().Replace(uri.UserInfo + "@", string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// Removes credentials from a schema URL, so that it can be reported.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(url))]
    internal static string? RemoveUserInfo(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? RemoveUserInfo(uri) : url;

    internal static HttpClient CreateHttpClient(IWebProxy? proxy)
    {
#pragma warning disable CA2000 // The handlers are owned by the returned HttpClient
        var socketsHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PreAuthenticate = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        if (proxy is not null)
        {
            socketsHandler.Proxy = proxy;
        }
        var client = new HttpClient(CreatePolicyHandler(socketsHandler), disposeHandler: true);
#pragma warning restore CA2000
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("dev-proxy", ProxyUtils.ProductVersion));
        return client;
    }

    /// <param name="trustedDomains">The trusted domains, or null for <see cref="TrustedDomains"/>.</param>
    internal static HttpMessageHandler CreatePolicyHandler(HttpMessageHandler innerHandler, IReadOnlyCollection<string>? trustedDomains = null) =>
        new PolicyHandler(innerHandler, trustedDomains);

    /// <summary>
    /// Checks each request against the policy and follows redirects, so that
    /// each redirect is checked too, up to <see cref="MaxRedirects"/>.
    /// </summary>
    private sealed class PolicyHandler(HttpMessageHandler innerHandler, IReadOnlyCollection<string>? trustedDomains) : DelegatingHandler(innerHandler)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("Request URI is required");
            var redirectUris = new List<Uri>();
            for (var redirects = 0; ; redirects++)
            {
                if (GetBlockedReason(uri, trustedDomains ?? CurrentTrustedDomains ?? GetTrustedDomains(TrustedDomains)) is { } reason)
                {
                    throw new SchemaNotTrustedException(reason);
                }

                // the returned response owns the request, which is disposed when redirected
#pragma warning disable CA2000
                var attempt = new HttpRequestMessage(request.Method, uri);
#pragma warning restore CA2000
                foreach (var header in request.Headers)
                {
                    _ = attempt.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                attempt.Options.Set(RedirectsKey, redirectUris.ToArray());

                var response = await base.SendAsync(attempt, cancellationToken).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is null)
                {
                    return response;
                }

                var location = response.Headers.Location;
                response.Dispose();
                attempt.Dispose();
                if (redirects >= MaxRedirects)
                {
                    throw new HttpRequestException($"Schema URL '{request.RequestUri}' redirected more than {MaxRedirects} times");
                }
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                redirectUris.Add(uri);
            }
        }
    }
}
