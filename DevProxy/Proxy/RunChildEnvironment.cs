// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.State;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DevProxy.Proxy;

/// <summary>
/// Environment variables that <c>devproxy run</c> sets for the command it runs, so that
/// common HTTP clients send their requests through Dev Proxy and trust its root certificate:
/// <list type="bullet">
/// <item><c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c>, <c>http_proxy</c>, <c>https_proxy</c>: the Dev Proxy URL. Existing values are replaced.</item>
/// <item><c>NO_PROXY</c>, <c>no_proxy</c>: the existing value with <c>localhost,127.0.0.1,::1</c> added, so local services aren't proxied.</item>
/// <item><c>NODE_EXTRA_CA_CERTS</c>: the Dev Proxy root certificate. Node.js adds it to its bundled roots.</item>
/// <item><c>NODE_USE_ENV_PROXY</c>: <c>1</c>, so Node.js (v24+) built-in HTTP clients use the proxy variables.</item>
/// <item><c>SSL_CERT_FILE</c>, <c>REQUESTS_CA_BUNDLE</c>, <c>CURL_CA_BUNDLE</c>: a bundle with the trusted roots and the
/// Dev Proxy root certificate. These variables replace the roots a client trusts, so the bundle starts from the file
/// in an existing <c>SSL_CERT_FILE</c>, or from the system root store when it isn't set.</item>
/// </list>
/// The certificate files are written to a private temporary folder that's deleted on dispose.
/// </summary>
internal sealed class RunChildEnvironment : IDisposable
{
    internal static readonly string[] ProxyVariables = ["HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"];
    internal static readonly string[] NoProxyVariables = ["NO_PROXY", "no_proxy"];
    internal static readonly string[] CaBundleVariables = ["SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE"];
    internal static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "::1"];
    internal const string NodeExtraCaCertsVariable = "NODE_EXTRA_CA_CERTS";
    internal const string NodeUseEnvProxyVariable = "NODE_USE_ENV_PROXY";
    internal const string RootCertificateFileName = "devproxy-ca.pem";
    internal const string CaBundleFileName = "ca-bundle.pem";

    private readonly string _directory;

    public IReadOnlyDictionary<string, string> Variables { get; }

    private RunChildEnvironment(string directory, IReadOnlyDictionary<string, string> variables)
    {
        _directory = directory;
        Variables = variables;
    }

    public static RunChildEnvironment Create(string proxyUrl, X509Certificate2 rootCertificate, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(rootCertificate);
        ArgumentNullException.ThrowIfNull(logger);

        var directory = Path.Combine(Path.GetTempPath(), $"devproxy-run-{Environment.ProcessId}-{Guid.NewGuid():N}");
        PrivateFiles.EnsureDirectory(directory);
        try
        {
            var rootCertificatePem = rootCertificate.ExportCertificatePem() + "\n";
            var rootCertificatePath = Path.Combine(directory, RootCertificateFileName);
            File.WriteAllText(rootCertificatePath, rootCertificatePem, Encoding.ASCII);

            var bundle = BuildCaBundle(
                rootCertificatePem,
                Environment.GetEnvironmentVariable("SSL_CERT_FILE"),
                () => ExportSystemRoots(logger));
            var bundlePath = Path.Combine(directory, CaBundleFileName);
            File.WriteAllText(bundlePath, bundle, Encoding.ASCII);

            var variables = GetVariables(proxyUrl, rootCertificatePath, bundlePath, Environment.GetEnvironmentVariable);
            return new(directory, variables);
        }
        catch
        {
            DeleteDirectory(directory);
            throw;
        }
    }

    internal static Dictionary<string, string> GetVariables(
        string proxyUrl,
        string rootCertificatePath,
        string caBundlePath,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in ProxyVariables)
        {
            variables[name] = proxyUrl;
        }

        var noProxy = MergeNoProxy(NoProxyVariables
            .Select(getEnvironmentVariable)
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)));
        foreach (var name in NoProxyVariables)
        {
            variables[name] = noProxy;
        }

        variables[NodeExtraCaCertsVariable] = rootCertificatePath;
        variables[NodeUseEnvProxyVariable] = "1";
        foreach (var name in CaBundleVariables)
        {
            variables[name] = caBundlePath;
        }

        return variables;
    }

    internal static string MergeNoProxy(string? existing)
    {
        var entries = (existing ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        foreach (var host in LoopbackHosts)
        {
            if (!entries.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                entries.Add(host);
            }
        }
        return string.Join(',', entries);
    }

    /// <summary>
    /// Builds the CA bundle from the user's existing <c>SSL_CERT_FILE</c> when it points
    /// to a readable file, otherwise from the system roots, and appends the Dev Proxy root.
    /// </summary>
    internal static string BuildCaBundle(string rootCertificatePem, string? existingBundlePath, Func<string> getSystemRootsPem)
    {
        ArgumentNullException.ThrowIfNull(getSystemRootsPem);

        var trustedRoots = !string.IsNullOrWhiteSpace(existingBundlePath) && File.Exists(existingBundlePath)
            ? File.ReadAllText(existingBundlePath)
            : getSystemRootsPem();

        var builder = new StringBuilder(trustedRoots);
        if (builder.Length > 0 && builder[^1] != '\n')
        {
            _ = builder.Append('\n');
        }
        return builder.Append(rootCertificatePem).ToString();
    }

    // Reads the system root store without changing it. On macOS and Linux, .NET maps
    // this store to the system keychain and the OpenSSL certificate store.
    private static string ExportSystemRoots(ILogger logger)
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var builder = new StringBuilder();
            foreach (var certificate in store.Certificates)
            {
                using (certificate)
                {
                    _ = builder.Append(certificate.ExportCertificatePem()).Append('\n');
                }
            }
            return builder.ToString();
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Couldn't read the system root certificates: {Error}. Clients that use SSL_CERT_FILE, REQUESTS_CA_BUNDLE, or CURL_CA_BUNDLE will trust only the Dev Proxy root certificate.", ex.Message);
            return string.Empty;
        }
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the folder is in the temp folder and holds only public certificates.
        }
    }

    public void Dispose() => DeleteDirectory(_directory);
}
