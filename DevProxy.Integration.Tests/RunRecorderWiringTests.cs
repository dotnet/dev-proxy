// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Net;
using DevProxy.Commands;
using DevProxy.Proxy;
using DevProxy.Proxy.Kestrel;
using DevProxy.Proxy.Kestrel.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DevProxy.Integration.Tests;

/// <summary>
/// Checks that the host gives the proxy engine the run recorder it reports the run
/// verdict from, so that proxied traffic isn't reported as no traffic.
/// </summary>
public sealed class RunRecorderWiringTests
{
    [Fact]
    public async Task Host_ProxiedWatchedRequest_IsRecordedByTheHostRunRecorder()
    {
        await using var origin = await FakeOrigin.StartAsync(recordRequests: false);
        var configDir = Directory.CreateTempSubdirectory("devproxy-recorder-");
        var configPath = Path.Combine(configDir.FullName, "devproxyrc.json");
        await File.WriteAllTextAsync(configPath, $$"""
            {
              "plugins": [
                {
                  "name": "MockResponsePlugin",
                  "enabled": true,
                  "pluginPath": "{{MemoryRetentionTests.JsonEncodedPluginPath()}}",
                  "configSection": "mocksPlugin"
                }
              ],
              "urlsToWatch": [
                "http://{{origin.Host}}/*"
              ],
              "mocksPlugin": {
                "mocksFile": "mocks.json"
              },
              "port": 0,
              "apiPort": 0,
              "asSystemProxy": false,
              "installCert": false,
              "logLevel": "error",
              "newVersionNotification": "none"
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(configDir.FullName, "mocks.json"), """{ "mocks": [] }""");
        string[] args = [DevProxyCommand.ConfigFileOptionName, configPath];
        var options = new DevProxyConfigOptions();
        options.ParseOptions(args);
        var rootCertPath = Path.Combine(configDir.FullName, "rootCert.pfx");
        var leafCertDirectory = Path.Combine(configDir.FullName, "certificates");
        var runRecorder = new RunRecorder();

        ConfigFileWatcher.Reset();
        using var environment = new ProcessEnvironment();
        var app = ProxyHost.BuildApplication(
            options,
            environment,
            new HttpProxyEnvironment(),
            new SystemProxySession(),
            services => services
                .RemoveAll<CertificateAuthority>()
                .AddSingleton(sp => new CertificateAuthority(
                    rootCertPath,
                    leafCertDirectory,
                    sp.GetRequiredService<ILoggerFactory>().CreateLogger<CertificateAuthority>())),
            runRecorder);
        try
        {
            await app.StartAsync();
            var engine = Assert.Single(app.Services.GetServices<IHostedService>().OfType<KestrelProxyEngine>());
            Assert.True(await engine.Started);

            var proxyPort = app.Services.GetRequiredService<DevProxy.Abstractions.Proxy.IProxyConfiguration>().Port;
            using var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{proxyPort.ToString(CultureInfo.InvariantCulture)}"),
                UseProxy = true,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, runRecorder.GetSummary().WatchedRequests);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            ConfigFileWatcher.Reset();
            try
            {
                configDir.Delete(recursive: true);
            }
            catch (IOException)
            {
                // A late file watcher can still hold the folder; it's a temp folder.
            }
        }
    }
}
