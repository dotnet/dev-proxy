// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using System.Net;
using Xunit;

namespace DevProxy.Abstractions.Tests.Utils;

public sealed class SchemaNetworkPolicyTests
{
    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("10.1.2.3")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("192.0.2.1")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::127.0.0.1")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:0a00:0001::1")]
    [InlineData("fc00::1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2001::1")]
    public void BlocksInternalAddresses(string address) =>
        Assert.True(SchemaNetworkPolicy.IsInternalAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("140.82.112.3")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b::808:808")]
    [InlineData("2606:50c0:8000::154")]
    public void AllowsPublicAddresses(string address) =>
        Assert.False(SchemaNetworkPolicy.IsInternalAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("http://example.com/schema.json", "isn't an HTTPS URL")]
    [InlineData("file:///etc/passwd", "isn't an HTTPS URL")]
    [InlineData("https://user:secret@example.com/schema.json", "contains credentials")]
    public void BlocksUrlsBeforeRequesting(string url, string reason)
    {
        var blockedReason = SchemaNetworkPolicy.GetBlockedReason(new(url));

        Assert.NotNull(blockedReason);
        Assert.Contains(reason, blockedReason, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", blockedReason, StringComparison.Ordinal);
    }

    [Fact]
    public void AllowsHttpsUrls() =>
        Assert.Null(SchemaNetworkPolicy.GetBlockedReason(new("https://example.com/schema.json")));

    [Theory]
    [InlineData("https://127.0.0.1/schema.json")]
    [InlineData("https://localhost/schema.json")]
    [InlineData("https://[::1]/schema.json")]
    public async Task BlocksConnectionsToInternalAddresses(string url)
    {
        using var client = SchemaNetworkPolicy.CreateHttpClient([]);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync(new Uri(url), CancellationToken.None));

        Assert.IsType<SchemaBlockedException>(ex as SchemaBlockedException ?? ex.InnerException);
    }

    [Fact]
    public async Task ConnectsToAllowedInternalHosts()
    {
        using var client = SchemaNetworkPolicy.CreateHttpClient(["localhost"]);

        // nothing listens on the port, so the connection is refused rather than blocked
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri("https://localhost:1/schema.json"), CancellationToken.None));

        Assert.IsNotType<SchemaBlockedException>(ex.InnerException);
    }

    [Fact]
    public async Task BlocksRedirectsToHttp()
    {
        using var client = new HttpClient(CreateRedirectingHandler(new("http://example.com/schema.json")));

        _ = await Assert.ThrowsAsync<SchemaBlockedException>(() => client.GetAsync(new Uri("https://example.com/start.json"), CancellationToken.None));
    }

    [Fact]
    public async Task LimitsRedirects()
    {
        using var client = new HttpClient(CreateRedirectingHandler(new("https://example.com/again.json")));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri("https://example.com/start.json"), CancellationToken.None));

        Assert.Contains("redirected more than", ex.Message, StringComparison.Ordinal);
    }

    private static HttpMessageHandler CreateRedirectingHandler(Uri location) =>
        SchemaNetworkPolicy.CreateRedirectHandler(new RedirectingHandler(location));

    private sealed class RedirectingHandler(Uri location) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = location;
            return Task.FromResult(response);
        }
    }
}
