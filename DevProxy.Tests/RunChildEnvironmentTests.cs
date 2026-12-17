// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Proxy;
using Xunit;

namespace DevProxy.Tests;

public class RunChildEnvironmentTests
{
    private const string RootPem = "-----BEGIN CERTIFICATE-----\nROOT\n-----END CERTIFICATE-----\n";

    [Theory]
    [InlineData(null, "localhost,127.0.0.1,::1")]
    [InlineData("", "localhost,127.0.0.1,::1")]
    [InlineData("example.com, .corp", "example.com,.corp,localhost,127.0.0.1,::1")]
    [InlineData("LOCALHOST,127.0.0.1", "LOCALHOST,127.0.0.1,::1")]
    public void MergeNoProxy_AddsMissingLoopbackHosts(string? existing, string expected) =>
        Assert.Equal(expected, RunChildEnvironment.MergeNoProxy(existing));

    [Fact]
    public void GetVariables_OverridesProxiesAndMergesNoProxy()
    {
        var existing = new Dictionary<string, string>
        {
            ["HTTPS_PROXY"] = "http://corp:3128",
            ["no_proxy"] = "internal.corp"
        };

        var variables = RunChildEnvironment.GetVariables("http://127.0.0.1:1234", "/tmp/ca.pem", "/tmp/bundle.pem", existing.GetValueOrDefault);

        foreach (var name in RunChildEnvironment.ProxyVariables)
        {
            Assert.Equal("http://127.0.0.1:1234", variables[name]);
        }
        Assert.Equal("internal.corp,localhost,127.0.0.1,::1", variables["NO_PROXY"]);
        Assert.Equal("internal.corp,localhost,127.0.0.1,::1", variables["no_proxy"]);
        Assert.Equal("/tmp/ca.pem", variables["NODE_EXTRA_CA_CERTS"]);
        Assert.Equal("1", variables["NODE_USE_ENV_PROXY"]);
        foreach (var name in RunChildEnvironment.CaBundleVariables)
        {
            Assert.Equal("/tmp/bundle.pem", variables[name]);
        }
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
}
