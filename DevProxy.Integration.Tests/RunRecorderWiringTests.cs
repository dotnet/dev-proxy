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
        var runRecorder = new RunRecorder();

        var statusCode = await SendRequestThroughHostAsync(origin, runRecorder, "MockResponsePlugin", "mocksPlugin", """
            { "mocksFile": "mocks.json" }
            """);

        Assert.Equal(HttpStatusCode.OK, statusCode);
        Assert.Equal(1, runRecorder.GetSummary().WatchedRequests);
    }

    [Fact]
    public async Task Host_PluginLogsFaultWithLogLevelError_RecordsFaultFromRequestLog()
    {
        await using var origin = await FakeOrigin.StartAsync(recordRequests: false);
        var runRecorder = new RunRecorder();

        var statusCode = await SendRequestThroughHostAsync(origin, runRecorder, "GenericRandomErrorPlugin", "genericRandomErrorPlugin", $$"""
            {
              "rate": 100,
              "errors": [
                {
                  "request": { "url": "http://{{origin.Host}}/*" },
                  "responses": [ { "statusCode": 503 } ]
                }
              ]
            }
            """);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, statusCode);
        var summary = runRecorder.GetSummary();
        Assert.Equal(1, summary.Faults);
        var finding = Assert.Single(summary.Findings);
        Assert.Equal(("fault", "GenericRandomErrorPlugin", "503 ServiceUnavailable"), (finding.Type, finding.Plugin, finding.Finding));
    }

    // Plugin logs are hidden at the error log level, but still count in the run summary
    private static async Task<HttpStatusCode> SendRequestThroughHostAsync(FakeOrigin origin, RunRecorder runRecorder, string pluginName, string configSection, string pluginConfig)
    {
        var configDir = Directory.CreateTempSubdirectory("devproxy-recorder-");
        var configPath = Path.Combine(configDir.FullName, "devproxyrc.json");
        // macOS can deliver the fixture's initial config write after the watcher starts.
        // These tests need one host run, not hot reload.
        await File.WriteAllTextAsync(configPath, $$"""
            {
              "plugins": [
                {
                  "name": "{{pluginName}}",
                  "enabled": true,
                  "pluginPath": "{{MemoryRetentionTests.JsonEncodedPluginPath()}}",
                  "configSection": "{{configSection}}"
                }
              ],
              "urlsToWatch": [
                "http://{{origin.Host}}/*"
              ],
              "{{configSection}}": {{pluginConfig}},
              "port": 0,
              "apiPort": 0,
              "asSystemProxy": false,
              "installCert": false,
              "noWatch": true,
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
            return response.StatusCode;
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

/// <summary>
/// Checks that the engine groups the faults derived from plugins' request logs
/// by request, through the response phase.
/// </summary>
public sealed class RunRecorderRequestScopeTests
{
    [Fact]
    public async Task Engine_PluginLogsAndRecordsFaultInResponseHook_CountsExplicitFaultOnce()
    {
        await using var origin = await FakeOrigin.StartAsync(recordRequests: false);
        var runRecorder = new RunRecorder();
        var plugin = new LogAndRecordFaultPlugin(
            new RunRecorderTestLogger<LogAndRecordFaultPlugin>(runRecorder),
            KestrelProxyHarness.BuildUrlsToWatch(origin.Host),
            runRecorder);
        HttpStatusCode statusCode;
        await using (var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin], runRecorder: runRecorder))
        {
            using var client = proxy.CreateHttpClient();
            using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
            statusCode = response.StatusCode;
        }

        // Stopping the proxy waits until it finished the exchange
        Assert.Equal(HttpStatusCode.OK, statusCode);
        var finding = Assert.Single(runRecorder.GetSummary().Findings);
        Assert.Equal(("delayed response", 1L), (finding.Finding, finding.Count));
    }

    [Fact]
    public async Task Engine_WebSocketHandshake_RecordsLoggedFaultWhileSocketIsOpen()
    {
        const string host = "ws.example.test";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var runRecorder = new RunRecorder();
        var urlsToWatch = KestrelProxyHarness.BuildUrlsToWatch(host);
        var faultPlugin = new LogFaultPlugin(new RunRecorderTestLogger<LogFaultPlugin>(runRecorder), urlsToWatch);
        var mockPlugin = new DevProxy.Plugins.Mocking.WebSocketMockResponsePlugin(
            TestDefaults.HttpClient,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DevProxy.Plugins.Mocking.WebSocketMockResponsePlugin>.Instance,
            urlsToWatch,
            new TestProxyConfiguration(),
            PluginConfig.FromJson($$"""
                { "mocks": [ { "url": "wss://{{host}}/socket", "onConnect": [ { "body": "welcome" } ] } ] }
                """));
        await using var proxy = await KestrelProxyHarness.StartAsync(host, [faultPlugin, mockPlugin], runRecorder: runRecorder);
        using var ws = new System.Net.WebSockets.ClientWebSocket();
        ws.Options.Proxy = new WebProxy($"http://127.0.0.1:{proxy.Port.ToString(CultureInfo.InvariantCulture)}");
        // The engine's MITM leaf isn't trusted in tests
#pragma warning disable CA5359
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359

        await ws.ConnectAsync(new Uri($"wss://{host}/socket"), cts.Token);
        while (runRecorder.GetSummary().Faults == 0)
        {
            await Task.Delay(20, cts.Token);
        }

        Assert.Equal(System.Net.WebSockets.WebSocketState.Open, ws.State);
        Assert.Equal("handshake fault", Assert.Single(runRecorder.GetSummary().Findings).Finding);
    }

    private sealed class LogFaultPlugin(
        Microsoft.Extensions.Logging.ILogger<LogFaultPlugin> logger,
        ISet<DevProxy.Abstractions.Proxy.UrlToWatch> urlsToWatch)
        : DevProxy.Abstractions.Plugins.BasePlugin(logger, urlsToWatch)
    {
        public override string Name => nameof(LogFaultPlugin);

        public override Task BeforeRequestAsync(DevProxy.Abstractions.Proxy.ProxyRequestArgs e, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(e);

            Logger.LogRequest("Injecting fault", DevProxy.Abstractions.Proxy.MessageType.Chaos, new DevProxy.Abstractions.Proxy.LoggingContext(e.ProxySession), DevProxy.Abstractions.Proxy.RequestLogEvent.CreateFault("handshake fault"));
            return Task.CompletedTask;
        }
    }

    // A plugin written before request logs carried structured data
    private sealed class LogAndRecordFaultPlugin(
        Microsoft.Extensions.Logging.ILogger<LogAndRecordFaultPlugin> logger,
        ISet<DevProxy.Abstractions.Proxy.UrlToWatch> urlsToWatch,
        DevProxy.Abstractions.Proxy.IRunRecorder runRecorder)
        : DevProxy.Abstractions.Plugins.BasePlugin(logger, urlsToWatch)
    {
        public override string Name => nameof(LogAndRecordFaultPlugin);

        public override Task BeforeResponseAsync(DevProxy.Abstractions.Proxy.ProxyResponseArgs e, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(e);

            Logger.LogRequest("Delaying response for 10ms", DevProxy.Abstractions.Proxy.MessageType.Chaos, new DevProxy.Abstractions.Proxy.LoggingContext(e.ProxySession));
            runRecorder.RecordFault(Name, "delayed response", e.ProxySession.Request.OriginalUrl);
            return Task.CompletedTask;
        }
    }
}
