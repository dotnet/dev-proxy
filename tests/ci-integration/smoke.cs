#:property PublishAot=false
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

// macOS and Windows use native trust, not SSL_CERT_FILE.
using var root = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
    ? X509CertificateLoader.LoadCertificateFromFile(
        Environment.GetEnvironmentVariable("NODE_EXTRA_CA_CERTS")
        ?? throw new InvalidOperationException("Run this client through Dev Proxy"))
    : null;
using var handler = new SocketsHttpHandler();
if (root is not null)
{
    var policy = new X509ChainPolicy
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        RevocationMode = X509RevocationMode.NoCheck
    };
    policy.CustomTrustStore.Add(root);
    handler.SslOptions.CertificateChainPolicy = policy;
}

using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
using var response = await client.GetAsync("https://api.devproxy-ci.invalid/dotnet");
response.EnsureSuccessStatusCode();
using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
if (body.RootElement.GetProperty("client").GetString() != "dotnet-ci-mock")
{
    throw new InvalidOperationException(".NET did not receive its Dev Proxy mock");
}
