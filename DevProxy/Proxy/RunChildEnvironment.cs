// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.State;
using System.Formats.Asn1;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DevProxy.Proxy;

/// <summary>
/// Environment variables that <c>devproxy run</c> sets for the command it runs, so that
/// common HTTP clients send their requests through Dev Proxy and trust its root certificate:
/// <list type="bullet">
/// <item><c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c>, <c>http_proxy</c>, <c>https_proxy</c>: the Dev Proxy URL. Existing values are replaced.</item>
/// <item><c>NO_PROXY</c>, <c>no_proxy</c>: the entries of both existing values with <c>localhost,127.0.0.1,::1</c> added, so local services aren't proxied.</item>
/// <item><c>NODE_EXTRA_CA_CERTS</c>: the Dev Proxy root certificate. Node.js adds it to its bundled roots.</item>
/// <item><c>NODE_USE_ENV_PROXY</c>: <c>1</c>, so Node.js (v24+) built-in HTTP clients use the proxy variables.</item>
/// <item><c>SSL_CERT_FILE</c>, <c>REQUESTS_CA_BUNDLE</c>, <c>CURL_CA_BUNDLE</c>: a bundle with the trusted roots and the
/// Dev Proxy root certificate. These variables replace the roots a client trusts, so the bundle starts from the file
/// in an existing <c>SSL_CERT_FILE</c>, or from the system root store when it isn't set.</item>
/// <item><c>GIT_SSL_CAINFO</c>, <c>AWS_CA_BUNDLE</c>: a bundle with the Dev Proxy root certificate. It starts from the file in
/// the variable's existing value, so a custom CA keeps working, or is the bundle above when the variable isn't set.</item>
/// <item><c>JAVA_TOOL_OPTIONS</c>: the existing value with proxy system properties and a PKCS12 trust store with the roots
/// of the bundle above appended, because the JVM ignores the proxy and CA environment variables. Options that Dev Proxy
/// appends take precedence over the same options in the existing value.</item>
/// <item><c>CURL_HOME</c> (Windows only): the private folder, with a <c>.curlrc</c> and <c>_curlrc</c> that contain the
/// curl config file curl would otherwise read, followed by <c>cacert</c> with the bundle above and <c>ssl-revoke-best-effort</c>.
/// curl on Windows uses Schannel, which ignores <c>CURL_CA_BUNDLE</c> and fails the revocation check for the Dev Proxy
/// certificates, because they have no revocation endpoint.</item>
/// </list>
/// The certificate files are written to a private temporary folder that's deleted on dispose.
/// </summary>
internal sealed class RunChildEnvironment : IDisposable
{
    internal static readonly string[] ProxyVariables = ["HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"];
    internal static readonly string[] NoProxyVariables = ["NO_PROXY", "no_proxy"];
    internal static readonly string[] CaBundleVariables = ["SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE"];
    internal static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "::1"];
    internal static readonly string[] ToolCaBundleVariables = ["GIT_SSL_CAINFO", "AWS_CA_BUNDLE"];
    internal const string NodeExtraCaCertsVariable = "NODE_EXTRA_CA_CERTS";
    internal const string JavaToolOptionsVariable = "JAVA_TOOL_OPTIONS";
    internal const string JavaTrustStoreFileName = "truststore.p12";
    // The trust store holds only public certificates. Java requires a password to check the
    // integrity of a PKCS12 file, so this uses the well-known default of the JDK trust store.
    internal const string JavaTrustStorePassword = "changeit";
    // Oracle's trusted key usage attribute. Java loads a certificate without a private key
    // from a PKCS12 file as a trusted certificate only when it has this attribute.
    private const string JavaTrustedKeyUsageOid = "2.16.840.1.113894.746875.1.1";
    private const string AnyExtendedKeyUsageOid = "2.5.29.37.0";
    private const string FriendlyNameOid = "1.2.840.113549.1.9.20";
    internal const string NodeUseEnvProxyVariable = "NODE_USE_ENV_PROXY";
    internal const string RootCertificateFileName = "devproxy-ca.pem";
    internal const string CaBundleFileName = "ca-bundle.pem";
    internal const string CurlHomeVariable = "CURL_HOME";
    // curl on Windows reads .curlrc and falls back to _curlrc, which older versions require.
    internal static readonly string[] CurlrcFileNames = [".curlrc", "_curlrc"];

    private readonly string _directory;

    public IReadOnlyDictionary<string, string> Variables { get; }

    private RunChildEnvironment(string directory, IReadOnlyDictionary<string, string> variables)
    {
        _directory = directory;
        Variables = variables;
    }

    /// <param name="commandPath">
    /// On Windows, the resolved path of the command, or <see langword="null"/> when it wasn't resolved.
    /// When the command is curl, the curl config file next to it is kept.
    /// </param>
    public static RunChildEnvironment Create(string proxyUrl, X509Certificate2 rootCertificate, ILogger logger, string? commandPath = null)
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

            var toolCaBundlePaths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in ToolCaBundleVariables)
            {
                var existingBundlePath = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrWhiteSpace(existingBundlePath) || !File.Exists(existingBundlePath))
                {
                    toolCaBundlePaths[name] = bundlePath;
                    continue;
                }

                string toolBundle;
                try
                {
                    toolBundle = BuildCaBundle(rootCertificatePem, existingBundlePath, () => bundle);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Couldn't read the file in {Variable} ({Path}), so the command gets the Dev Proxy CA bundle instead. {Error}", name, existingBundlePath, ex.Message);
                    toolCaBundlePaths[name] = bundlePath;
                    continue;
                }

                var toolBundlePath = Path.Combine(directory, $"{name.ToLowerInvariant()}.pem");
                File.WriteAllText(toolBundlePath, toolBundle, Encoding.ASCII);
                toolCaBundlePaths[name] = toolBundlePath;
            }

            var javaTrustStorePath = Path.Combine(directory, JavaTrustStoreFileName);
            File.WriteAllBytes(javaTrustStorePath, BuildJavaTrustStore(bundle));

            var variables = GetVariables(proxyUrl, rootCertificatePath, bundlePath, toolCaBundlePaths, javaTrustStorePath, Environment.GetEnvironmentVariable);
            if (OperatingSystem.IsWindows())
            {
                WriteCurlConfig(directory, bundlePath, commandPath, logger);
                variables[CurlHomeVariable] = directory;
            }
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
        IReadOnlyDictionary<string, string> toolCaBundlePaths,
        string javaTrustStorePath,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(toolCaBundlePaths);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in ProxyVariables)
        {
            variables[name] = proxyUrl;
        }

        var noProxy = MergeNoProxy(NoProxyVariables.Select(getEnvironmentVariable));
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
        foreach (var name in ToolCaBundleVariables)
        {
            variables[name] = toolCaBundlePaths.GetValueOrDefault(name, caBundlePath);
        }
        variables[JavaToolOptionsVariable] = GetJavaToolOptions(
            proxyUrl,
            noProxy,
            javaTrustStorePath,
            getEnvironmentVariable(JavaToolOptionsVariable));

        return variables;
    }

    /// <summary>
    /// Appends the proxy and trust store system properties to the existing <c>JAVA_TOOL_OPTIONS</c>.
    /// The JVM applies options in order, so the appended options take precedence.
    /// </summary>
    internal static string GetJavaToolOptions(string proxyUrl, string noProxy, string trustStorePath, string? existingOptions)
    {
        var proxyUri = new Uri(proxyUrl);
        var port = proxyUri.Port.ToString(CultureInfo.InvariantCulture);
        string[] options =
        [
            $"-Dhttp.proxyHost={proxyUri.Host}",
            $"-Dhttp.proxyPort={port}",
            $"-Dhttps.proxyHost={proxyUri.Host}",
            $"-Dhttps.proxyPort={port}",
            // Java uses http.nonProxyHosts for both HTTP and HTTPS.
            $"-Dhttp.nonProxyHosts={ToJavaNonProxyHosts(noProxy)}",
            $"-Djavax.net.ssl.trustStore={trustStorePath}",
            "-Djavax.net.ssl.trustStoreType=PKCS12",
            $"-Djavax.net.ssl.trustStorePassword={JavaTrustStorePassword}"
        ];

        var appended = string.Join(' ', options.Select(QuoteJavaOption));
        return string.IsNullOrWhiteSpace(existingOptions) ? appended : $"{existingOptions.TrimEnd()} {appended}";
    }

    // Converts NO_PROXY entries to Java's http.nonProxyHosts syntax. A NO_PROXY domain, with or
    // without a leading dot, matches the domain and its subdomains, while Java matches patterns
    // exactly, so domains get both patterns. Java doesn't support CIDR ranges, so they're skipped.
    // Java matches hosts without ports, so a port is removed and the entry bypasses the proxy for
    // the host on all ports.
    internal static string ToJavaNonProxyHosts(string noProxy)
    {
        ArgumentNullException.ThrowIfNull(noProxy);

        var hosts = noProxy
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(entry => !entry.Contains('/', StringComparison.Ordinal))
            .Select(RemovePort)
            .Where(entry => entry.Length > 0)
            .SelectMany(entry => entry switch
            {
                _ when IPAddress.TryParse(entry, out var address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? [$"[{entry.Trim('[', ']')}]"] : [entry],
                _ when entry.Contains('*', StringComparison.Ordinal) => [entry],
                _ => (string[])[entry.TrimStart('.'), $"*.{entry.TrimStart('.')}"]
            })
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join('|', hosts);
    }

    // Removes the port from host:port and [IPv6]:port. Unbracketed IPv6 addresses have no port.
    internal static string RemovePort(string entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.Length > 0 && entry[0] == '[')
        {
            var end = entry.IndexOf(']', StringComparison.Ordinal);
            return end > 0 ? entry[..(end + 1)] : entry;
        }

        var colon = entry.IndexOf(':', StringComparison.Ordinal);
        return colon >= 0 && colon == entry.LastIndexOf(':', StringComparison.Ordinal) && entry[(colon + 1)..].All(char.IsAsciiDigit)
            ? entry[..colon]
            : entry;
    }

    // The JVM splits JAVA_TOOL_OPTIONS at whitespace, removes single and double quotes, and
    // keeps quoted text together, including adjacent quoted segments. Double quotes in the
    // option are written as '"' between double-quoted segments.
    internal static string QuoteJavaOption(string option) =>
        option.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'')
            ? string.Join("'\"'", option.Split('"').Select(part => $"\"{part}\""))
            : option;

    /// <summary>
    /// Builds a PKCS12 trust store with the certificates in the PEM bundle. Certificates that can't be read are skipped.
    /// </summary>
    internal static byte[] BuildJavaTrustStore(string bundlePem)
    {
        ArgumentNullException.ThrowIfNull(bundlePem);

        var trustedKeyUsage = new AsnWriter(AsnEncodingRules.DER);
        trustedKeyUsage.WriteObjectIdentifier(AnyExtendedKeyUsageOid);
        var trustedKeyUsageValue = trustedKeyUsage.Encode();

        var contents = new Pkcs12SafeContents();
        var thumbprints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remaining = bundlePem.AsSpan();
        while (PemEncoding.TryFind(remaining, out var fields))
        {
            var label = remaining[fields.Label];
            var base64 = remaining[fields.Base64Data];
            remaining = remaining[fields.Location.End..];
            if (!label.SequenceEqual("CERTIFICATE"))
            {
                continue;
            }

            X509Certificate2 certificate;
            try
            {
                certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(base64.ToString()));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                continue;
            }

            using (certificate)
            {
                var thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
                if (!thumbprints.Add(thumbprint))
                {
                    continue;
                }

                var friendlyName = new AsnWriter(AsnEncodingRules.DER);
                friendlyName.WriteCharacterString(UniversalTagNumber.BMPString, thumbprint.ToLowerInvariant());

                var bag = contents.AddCertificate(certificate);
                _ = bag.Attributes.Add(new AsnEncodedData(FriendlyNameOid, friendlyName.Encode()));
                _ = bag.Attributes.Add(new AsnEncodedData(JavaTrustedKeyUsageOid, trustedKeyUsageValue));
            }
        }

        var builder = new Pkcs12Builder();
        builder.AddSafeContentsUnencrypted(contents);
        builder.SealWithMac(JavaTrustStorePassword, HashAlgorithmName.SHA256, 10000);
        return builder.Encode();
    }

    // Clients read either NO_PROXY or no_proxy, so the entries of both are kept.
    internal static string MergeNoProxy(IEnumerable<string?> existingValues)
    {
        ArgumentNullException.ThrowIfNull(existingValues);

        var entries = existingValues
            .SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Concat(LoopbackHosts)
            .Distinct(StringComparer.OrdinalIgnoreCase);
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

    // Writes the curl config files that CURL_HOME points to. They start with the user's
    // curl config file, because curl reads only the first one it finds.
    private static void WriteCurlConfig(string directory, string caBundlePath, string? commandPath, ILogger logger)
    {
        var curlPath = GetCurlPath(commandPath, () => Commands.RunCommand.FindWindowsCommand(
            "curl",
            Environment.CurrentDirectory,
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATHEXT"),
            File.Exists));
        var userCurlrcPath = FindWindowsCurlrc(Environment.GetEnvironmentVariable, File.Exists, Path.GetDirectoryName(curlPath));

        byte[] userCurlrc = [];
        if (userCurlrcPath is not null)
        {
            try
            {
                userCurlrc = File.ReadAllBytes(userCurlrcPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Couldn't read the curl config file {Path}, so curl gets only the Dev Proxy settings. {Error}", userCurlrcPath, ex.Message);
            }
        }

        var curlrc = BuildCurlrc(userCurlrc, caBundlePath);
        foreach (var name in CurlrcFileNames)
        {
            File.WriteAllBytes(Path.Combine(directory, name), curlrc);
        }
    }

    // curl falls back to the config file next to its executable: the command when it's curl,
    // otherwise the curl on PATH, which commands such as shells and scripts most likely run.
    internal static string? GetCurlPath(string? commandPath, Func<string?> findCurlOnPath) =>
        commandPath is not null && Path.GetFileNameWithoutExtension(commandPath).Equals("curl", StringComparison.OrdinalIgnoreCase)
            ? commandPath
            : findCurlOnPath();

    /// <summary>
    /// Finds the config file that curl on Windows reads by default, in curl's order: <c>.curlrc</c>, then
    /// <c>_curlrc</c>, in <c>CURL_HOME</c>, <c>curlrc</c> in <c>XDG_CONFIG_HOME</c>, then <c>HOME</c>,
    /// <c>USERPROFILE</c>, <c>APPDATA</c> and <c>USERPROFILE\Application Data</c>, then <c>curlrc</c> in
    /// <c>.config</c> in <c>CURL_HOME</c> and <c>HOME</c> when <c>XDG_CONFIG_HOME</c> isn't set, and
    /// finally the folder of the curl executable.
    /// </summary>
    /// <returns>The path of the config file, or <see langword="null"/> when there's none.</returns>
    internal static string? FindWindowsCurlrc(Func<string, string?> getEnvironmentVariable, Func<string, bool> fileExists, string? curlDirectory)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(fileExists);

        (string Variable, string? Suffix, bool WithoutDot)[] locations =
        [
            ("CURL_HOME", null, false),
            ("XDG_CONFIG_HOME", null, true),
            ("HOME", null, false),
            ("USERPROFILE", null, false),
            ("APPDATA", null, false),
            ("USERPROFILE", "\\Application Data", false),
            ("CURL_HOME", "/.config", true),
            ("HOME", "/.config", true)
        ];

        // Like curl, stops looking for _curlrc and in .config folders after the first location without a dot.
        var checkUnderscore = true;
        foreach (var (variable, suffix, withoutDot) in locations)
        {
            var home = getEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(home))
            {
                continue;
            }
            home += suffix;

            string[] names;
            if (withoutDot)
            {
                if (!checkUnderscore)
                {
                    continue;
                }
                names = ["curlrc"];
                checkUnderscore = false;
            }
            else
            {
                names = checkUnderscore ? CurlrcFileNames : [CurlrcFileNames[0]];
            }

            var path = names.Select(name => $"{home}\\{name}").FirstOrDefault(fileExists);
            if (path is not null)
            {
                return path;
            }
        }

        return string.IsNullOrEmpty(curlDirectory)
            ? null
            : CurlrcFileNames.Select(name => $"{curlDirectory}\\{name}").FirstOrDefault(fileExists);
    }

    /// <summary>
    /// Appends the Dev Proxy settings to the user's curl config. curl applies options in order,
    /// so the appended options take precedence.
    /// </summary>
    internal static byte[] BuildCurlrc(ReadOnlySpan<byte> userCurlrc, string caBundlePath)
    {
        ArgumentNullException.ThrowIfNull(caBundlePath);

        // In a quoted value, curl reads a backslash as an escape character.
        var escapedPath = caBundlePath.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        var settings = Encoding.UTF8.GetBytes($"cacert = \"{escapedPath}\"\nssl-revoke-best-effort\n");

        using var stream = new MemoryStream();
        stream.Write(userCurlrc);
        if (!userCurlrc.IsEmpty && userCurlrc[^1] != (byte)'\n')
        {
            stream.WriteByte((byte)'\n');
        }
        stream.Write(settings);
        return stream.ToArray();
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
