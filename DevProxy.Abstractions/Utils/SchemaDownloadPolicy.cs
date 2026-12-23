// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Headers;

namespace DevProxy.Abstractions.Utils;

/// <summary>
/// Thrown when a schema, a schema that it references, or a redirect points to
/// a URL that isn't trusted, so that validation is skipped rather than failed.
/// </summary>
internal sealed class SchemaNotTrustedException : HttpRequestException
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
/// Decides which URLs Dev Proxy downloads schemas from. Schemas, the schemas
/// they reference with <c>$ref</c>, and redirects are only downloaded from
/// trusted URL prefixes: Dev Proxy's own schemas, and the prefixes that the
/// user lists in <see cref="UserSettings.TrustedSchemaDomains"/>. A config file can't trust URLs itself, because the schemas it
/// points to choose which URLs Dev Proxy requests from the user's machine.
/// </summary>
internal static class SchemaDownloadPolicy
{
    internal const string DevProxySchemasUrlPrefix = "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/";

    // same as the default of HttpClientHandler.MaxAutomaticRedirections
    internal const int MaxRedirects = 50;

    private static readonly Lock _httpClientLock = new();
    private static HttpClient? _httpClient;

    /// <summary>
    /// The user settings file with the trusted URL prefixes, which tests
    /// change so that they don't depend on the settings of the current user.
    /// </summary>
    internal static string SettingsFilePath { get; set; } = UserSettings.DefaultFilePath;

    /// <summary>
    /// URL prefixes that are trusted in addition to Dev Proxy's own schemas and
    /// the user settings, which tests use to serve schemas from test URLs.
    /// </summary>
    internal static IReadOnlyCollection<string> AdditionalTrustedUrlPrefixes { get; set; } = [];

    /// <summary>
    /// Whether to download schemas with the HTTP client that the caller passes
    /// rather than <see cref="HttpClient"/>, so that tests can serve schemas.
    /// The client must not follow redirects, so that each one is checked.
    /// </summary>
    internal static bool UseCallerHttpClient { get; set; }

    /// <summary>
    /// Creates the proxy for schema downloads, or returns null for the default
    /// proxy. It's called when the HTTP client is created, so that it reads the
    /// proxy settings when they're needed. Setting it creates a new HTTP client
    /// for later downloads.
    /// </summary>
    internal static Func<IWebProxy?>? ProxyFactory
    {
        get;
        set
        {
            lock (_httpClientLock)
            {
                field = value;
                _httpClient = null;
            }
        }
    }

    /// <summary>
    /// The HTTP client for schema downloads. It doesn't follow redirects, so
    /// that each redirect can be checked before it's followed.
    /// </summary>
    internal static HttpClient HttpClient
    {
        get
        {
            lock (_httpClientLock)
            {
                return _httpClient ??= CreateHttpClient(ProxyFactory?.Invoke());
            }
        }
    }

    internal static IReadOnlyCollection<string> GetTrustedUrlPrefixes(ILogger logger) =>
        [DevProxySchemasUrlPrefix, .. UserSettings.Load(SettingsFilePath, logger).TrustedSchemaDomains, .. AdditionalTrustedUrlPrefixes];

    /// <exception cref="SchemaNotTrustedException">The URL isn't trusted.</exception>
    internal static void EnsureTrusted(Uri uri, IReadOnlyCollection<string> trustedUrlPrefixes)
    {
        if (uri.IsAbsoluteUri && !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new SchemaNotTrustedException($"Schema URL {RemoveUserInfo(uri)} contains credentials, so Dev Proxy didn't download it. Remove the credentials from the URL");
        }
        if (!IsTrusted(uri, trustedUrlPrefixes))
        {
            throw new SchemaNotTrustedException($"Schema URL {RemoveUserInfo(uri)} isn't trusted, so Dev Proxy didn't download it. To trust it, add a URL prefix that it starts with, like {GetSuggestedPrefix(uri)}, to {UserSettings.SchemaDomainsSettingName} in {SettingsFilePath}");
        }
    }

    /// <summary>
    /// Returns whether the URL starts with one of the trusted URL prefixes.
    /// A prefix is an absolute HTTPS URL without credentials, query or fragment.
    /// The scheme and host are compared case-insensitively, the port must be
    /// the same, and the path must start with the prefix's path, compared
    /// case-sensitively. URLs with credentials aren't trusted.
    /// </summary>
    internal static bool IsTrusted(Uri uri, IReadOnlyCollection<string> trustedUrlPrefixes)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(trustedUrlPrefixes);

        return uri.IsAbsoluteUri &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            trustedUrlPrefixes.Any(prefix => MatchesPrefix(uri, prefix));
    }

    private static bool MatchesPrefix(Uri uri, string? prefix)
    {
        if (!UserSettings.IsValidUrlPrefix(prefix?.Trim()))
        {
            return false;
        }
        var prefixUri = new Uri(prefix!.Trim());

        return uri.Scheme == prefixUri.Scheme &&
            string.Equals(uri.IdnHost.TrimEnd('.'), prefixUri.IdnHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) &&
            uri.Port == prefixUri.Port &&
            uri.AbsolutePath.StartsWith(prefixUri.AbsolutePath, StringComparison.Ordinal);
    }

    private static string GetSuggestedPrefix(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps ? $"{uri.Scheme}://{uri.Authority}/" : "https://contoso.com/schemas/";

    private static string RemoveUserInfo(Uri uri) =>
        !uri.IsAbsoluteUri || string.IsNullOrEmpty(uri.UserInfo)
            ? uri.ToString()
            : new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri.ToString();

    private static HttpClient CreateHttpClient(IWebProxy? proxy)
    {
#pragma warning disable CA2000 // the handler is owned by the returned HttpClient
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };
        if (proxy is not null)
        {
            handler.Proxy = proxy;
        }
        var client = new HttpClient(handler, disposeHandler: true);
#pragma warning restore CA2000
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("dev-proxy", ProxyUtils.ProductVersion));
        return client;
    }
}
