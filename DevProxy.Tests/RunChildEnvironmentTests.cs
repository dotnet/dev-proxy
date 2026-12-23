// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Proxy;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace DevProxy.Tests;

public class RunChildEnvironmentTests
{
    private const string RootPem = "-----BEGIN CERTIFICATE-----\nROOT\n-----END CERTIFICATE-----\n";

    [Theory]
    [InlineData(null, null, "localhost,127.0.0.1,::1")]
    [InlineData("", "", "localhost,127.0.0.1,::1")]
    [InlineData("example.com, .corp", null, "example.com,.corp,localhost,127.0.0.1,::1")]
    [InlineData("LOCALHOST,127.0.0.1", null, "LOCALHOST,127.0.0.1,::1")]
    [InlineData("upper.internal,shared", "lower.internal,SHARED", "upper.internal,shared,lower.internal,localhost,127.0.0.1,::1")]
    public void MergeNoProxy_KeepsEntriesOfBothVariablesAndAddsLoopbackHosts(string? upper, string? lower, string expected) =>
        Assert.Equal(expected, RunChildEnvironment.MergeNoProxy([upper, lower]));

    [Fact]
    public void GetVariables_OverridesProxiesAndMergesNoProxy()
    {
        var existing = new Dictionary<string, string>
        {
            ["HTTPS_PROXY"] = "http://corp:3128",
            ["NO_PROXY"] = "upper.corp",
            ["no_proxy"] = "internal.corp",
            ["JAVA_TOOL_OPTIONS"] = "-Xmx512m"
        };
        var toolCaBundles = new Dictionary<string, string> { ["GIT_SSL_CAINFO"] = "/tmp/git_ssl_cainfo.pem" };

        var variables = RunChildEnvironment.GetVariables("http://127.0.0.1:1234", "/tmp/ca.pem", "/tmp/bundle.pem", toolCaBundles, "/tmp/truststore.p12", existing.GetValueOrDefault);

        foreach (var name in RunChildEnvironment.ProxyVariables)
        {
            Assert.Equal("http://127.0.0.1:1234", variables[name]);
        }
        Assert.Equal("upper.corp,internal.corp,localhost,127.0.0.1,::1", variables["NO_PROXY"]);
        Assert.Equal("upper.corp,internal.corp,localhost,127.0.0.1,::1", variables["no_proxy"]);
        Assert.Equal("/tmp/ca.pem", variables["NODE_EXTRA_CA_CERTS"]);
        Assert.Equal("1", variables["NODE_USE_ENV_PROXY"]);
        foreach (var name in RunChildEnvironment.CaBundleVariables)
        {
            Assert.Equal("/tmp/bundle.pem", variables[name]);
        }
        Assert.Equal("/tmp/git_ssl_cainfo.pem", variables["GIT_SSL_CAINFO"]);
        Assert.Equal("/tmp/bundle.pem", variables["AWS_CA_BUNDLE"]);
        Assert.StartsWith("-Xmx512m -Dhttp.proxyHost=127.0.0.1 ", variables["JAVA_TOOL_OPTIONS"], StringComparison.Ordinal);
        Assert.Contains("-Dhttp.nonProxyHosts=upper.corp|*.upper.corp|internal.corp|*.internal.corp|localhost|*.localhost|127.0.0.1|[::1]", variables["JAVA_TOOL_OPTIONS"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void GetJavaToolOptions_WithoutExistingOptions_SetsProxyAndTrustStore(string? existing)
    {
        var options = RunChildEnvironment.GetJavaToolOptions("http://127.0.0.1:1234", "127.0.0.1", "/tmp/truststore.p12", existing);

        Assert.Equal(
            "-Dhttp.proxyHost=127.0.0.1 -Dhttp.proxyPort=1234 -Dhttps.proxyHost=127.0.0.1 -Dhttps.proxyPort=1234 " +
            "-Dhttp.nonProxyHosts=127.0.0.1 -Djavax.net.ssl.trustStore=/tmp/truststore.p12 " +
            "-Djavax.net.ssl.trustStoreType=PKCS12 -Djavax.net.ssl.trustStorePassword=changeit",
            options);
    }

    [Fact]
    public void GetJavaToolOptions_QuotesOptionsWithWhitespace()
    {
        var options = RunChildEnvironment.GetJavaToolOptions("http://127.0.0.1:1234", "localhost", @"C:\Users\Jane Doe\truststore.p12", null);

        Assert.Contains(@"""-Djavax.net.ssl.trustStore=C:\Users\Jane Doe\truststore.p12""", options, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-Dpath=/tmp/plain", "-Dpath=/tmp/plain")]
    [InlineData("-Dpath=/tmp/O'Brien", "\"-Dpath=/tmp/O'Brien\"")]
    [InlineData("-Dpath=/tmp/a\"b", "\"-Dpath=/tmp/a\"'\"'\"b\"")]
    public void QuoteJavaOption_QuotesWhitespaceAndQuotes(string option, string expected) =>
        Assert.Equal(expected, RunChildEnvironment.QuoteJavaOption(option));

    [Theory]
    [InlineData("localhost,127.0.0.1,::1", "localhost|*.localhost|127.0.0.1|[::1]")]
    [InlineData("example.com,.corp,corp", "example.com|*.example.com|corp|*.corp")]
    [InlineData("*.example.com,10.0.0.0/8,*", "*.example.com|*")]
    [InlineData("[::1],fe80::1", "[::1]|[fe80::1]")]
    [InlineData("example.com:8080,10.0.0.1:443,[::1]:8000,example.com", "example.com|*.example.com|10.0.0.1|[::1]")]
    public void ToJavaNonProxyHosts_ConvertsNoProxyEntries(string noProxy, string expected) =>
        Assert.Equal(expected, RunChildEnvironment.ToJavaNonProxyHosts(noProxy));

    [Fact]
    public void BuildJavaTrustStore_AddsReadableCertificatesAsJavaTrustedCertificates()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Dev Proxy Test Root", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        var pem = certificate.ExportCertificatePem() + "\n";
        var bundle = pem + "-----BEGIN CERTIFICATE-----\nbm90IGEgY2VydGlmaWNhdGU=\n-----END CERTIFICATE-----\n" + pem;

        var trustStore = RunChildEnvironment.BuildJavaTrustStore(bundle);

        var info = Pkcs12Info.Decode(trustStore, out _, skipCopy: true);
        Assert.True(info.VerifyMac(RunChildEnvironment.JavaTrustStorePassword));
        var bag = Assert.IsType<Pkcs12CertBag>(Assert.Single(info.AuthenticatedSafe.SelectMany(c => c.GetBags())));
        Assert.Equal(certificate.RawData, bag.GetCertificate().RawData);
        Assert.Contains(bag.Attributes.Cast<CryptographicAttributeObject>(), a => a.Oid.Value == "2.16.840.1.113894.746875.1.1");
    }

    [Fact]
    public void BuildCaBundle_WithoutExistingBundle_UsesSystemRoots()
    {
        var bundle = RunChildEnvironment.BuildCaBundle(RootPem, null, () => "SYSTEM");

        Assert.Equal("SYSTEM\n" + RootPem, bundle);
    }

    [Fact]
    public void BuildCaBundle_WithMissingExistingBundle_UsesSystemRoots()
    {
        var bundle = RunChildEnvironment.BuildCaBundle(RootPem, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), () => "SYSTEM\n");

        Assert.Equal("SYSTEM\n" + RootPem, bundle);
    }

    [Fact]
    public void BuildCaBundle_WithExistingBundle_StartsFromIt()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "CORPORATE");

            var bundle = RunChildEnvironment.BuildCaBundle(RootPem, path, () => throw new InvalidOperationException("System roots shouldn't be read"));

            Assert.Equal("CORPORATE\n" + RootPem, bundle);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void BuildCaBundle_WithoutTrustedRoots_HasOnlyDevProxyRoot() =>
        Assert.Equal(RootPem, RunChildEnvironment.BuildCaBundle(RootPem, null, () => string.Empty));

    [Theory]
    // CURL_HOME comes first, and .curlrc before _curlrc
    [InlineData(new[] { @"C:\curl\.curlrc", @"C:\curl\_curlrc", @"C:\home\.curlrc" }, @"C:\curl\.curlrc")]
    [InlineData(new[] { @"C:\curl\_curlrc", @"C:\home\.curlrc" }, @"C:\curl\_curlrc")]
    // XDG_CONFIG_HOME uses curlrc without a dot, and turns off _curlrc for later locations
    [InlineData(new[] { @"C:\xdg\curlrc", @"C:\home\.curlrc" }, @"C:\xdg\curlrc")]
    [InlineData(new[] { @"C:\home\_curlrc", @"C:\profile\.curlrc" }, @"C:\profile\.curlrc")]
    [InlineData(new[] { @"C:\appdata\.curlrc", @"C:\profile\Application Data\.curlrc" }, @"C:\appdata\.curlrc")]
    [InlineData(new[] { @"C:\profile\Application Data\.curlrc" }, @"C:\profile\Application Data\.curlrc")]
    // .config folders are skipped when XDG_CONFIG_HOME is set
    [InlineData(new[] { @"C:\curl/.config\curlrc", @"C:\bin\.curlrc" }, @"C:\bin\.curlrc")]
    [InlineData(new[] { @"C:\bin\_curlrc" }, @"C:\bin\_curlrc")]
    [InlineData(new string[0], null)]
    public void FindWindowsCurlrc_FollowsCurlLookupOrder(string[] existingFiles, string? expected)
    {
        var environment = new Dictionary<string, string>
        {
            ["CURL_HOME"] = @"C:\curl",
            ["XDG_CONFIG_HOME"] = @"C:\xdg",
            ["HOME"] = @"C:\home",
            ["USERPROFILE"] = @"C:\profile",
            ["APPDATA"] = @"C:\appdata"
        };

        var found = RunChildEnvironment.FindWindowsCurlrc(environment.GetValueOrDefault, existingFiles.Contains, @"C:\bin");

        Assert.Equal(expected, found);
    }

    [Fact]
    public void FindWindowsCurlrc_WithoutXdgConfigHome_ChecksConfigFolders()
    {
        var environment = new Dictionary<string, string> { ["HOME"] = @"C:\home" };
        string[] files = [@"C:\home\_curlrc", @"C:\home/.config\curlrc"];

        Assert.Equal(@"C:\home\_curlrc", RunChildEnvironment.FindWindowsCurlrc(environment.GetValueOrDefault, files.Contains, null));
        Assert.Equal(@"C:\home/.config\curlrc", RunChildEnvironment.FindWindowsCurlrc(environment.GetValueOrDefault, files[1..].Contains, null));
    }

    [Theory]
    [InlineData("C:/tools/CURL.EXE", "C:/tools/CURL.EXE")]
    [InlineData("C:/Program Files/Git/usr/bin/bash.exe", @"C:\Windows\System32\curl.exe")]
    [InlineData(null, @"C:\Windows\System32\curl.exe")]
    public void GetCurlPath_PrefersTheCommandWhenItsCurl(string? commandPath, string expected) =>
        Assert.Equal(expected, RunChildEnvironment.GetCurlPath(commandPath, () => @"C:\Windows\System32\curl.exe"));

    [Fact]
    public void FindWindowsCurlrc_SkipsEmptyVariables()
    {
        var environment = new Dictionary<string, string> { ["CURL_HOME"] = "", ["HOME"] = @"C:\home" };

        Assert.Equal(@"C:\home\.curlrc", RunChildEnvironment.FindWindowsCurlrc(environment.GetValueOrDefault, path => path == @"C:\home\.curlrc", null));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("user-agent = \"me\"", "user-agent = \"me\"\n")]
    [InlineData("cacert = other.pem\r\n", "cacert = other.pem\r\n")]
    public void BuildCurlrc_AppendsDevProxySettingsAfterUserConfig(string userCurlrc, string expectedPrefix)
    {
        var curlrc = RunChildEnvironment.BuildCurlrc(System.Text.Encoding.UTF8.GetBytes(userCurlrc), @"C:\Temp\dev ""proxy""\ca-bundle.pem");

        Assert.Equal(
            expectedPrefix + "cacert = \"C:\\\\Temp\\\\dev \\\"proxy\\\"\\\\ca-bundle.pem\"\nssl-revoke-best-effort\n",
            System.Text.Encoding.UTF8.GetString(curlrc));
    }
}
