// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text.Json;
using DevProxy.Commands;
using DevProxy.Proxy;
using DevProxy.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;

using Xunit;

namespace DevProxy.Tests;

public class SystemProxyManagerTests
{
    [Fact]
    public void Disable_AfterSuccessfulRestore_DoesNotRestoreAgain()
    {
        var folder = Directory.CreateTempSubdirectory("devproxy-cleanup-");
        try
        {
            var path = Path.Combine(folder.FullName, "snapshot.json");
            var manager = new SystemProxyManager(NullLogger<SystemProxyManager>.Instance, path);
            manager.SaveSnapshot(snapshot => snapshot.Windows = new() { ProxyEnable = 1, ProxyServer = "corp:8080" });
            var restoreCalls = 0;
            bool Restore()
            {
                restoreCalls++;
                SystemProxySnapshotStore.Delete(path);
                return true;
            }

            _ = manager.Disable(Restore);
            _ = manager.Disable(Restore);

            Assert.Equal(1, restoreCalls);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Disable_AfterResetOrTakeover_LeavesSettingsAlone(bool takeover)
    {
        var folder = Directory.CreateTempSubdirectory("devproxy-cleanup-");
        try
        {
            var path = Path.Combine(folder.FullName, "snapshot.json");
            var manager = new SystemProxyManager(NullLogger<SystemProxyManager>.Instance, path);
            manager.SaveSnapshot(_ => { });
            if (takeover)
            {
                SystemProxySnapshotStore.Save(path, new() { Pid = int.MaxValue });
            }
            else
            {
                SystemProxySnapshotStore.Delete(path);
            }
            var restoreCalls = 0;

            Assert.True(manager.Disable(() => ++restoreCalls > 0));
            Assert.True(manager.Disable(() => ++restoreCalls > 0));

            Assert.Equal(0, restoreCalls);

            // After a hot reload, the next host's manager doesn't register again when the
            // endpoint is unchanged, but must still leave the settings alone.
            var nextRunManager = new SystemProxyManager(NullLogger<SystemProxyManager>.Instance, path);
            Assert.True(nextRunManager.Disable(() => ++restoreCalls > 0));
            Assert.Equal(0, restoreCalls);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SaveSnapshot_Takeover_UpdatesIdentityAndPreservesPreviousSettings()
    {
        var folder = Directory.CreateTempSubdirectory("devproxy-takeover-");
        try
        {
            var path = Path.Combine(folder.FullName, "snapshot.json");
            SystemProxySnapshotStore.Save(path, new()
            {
                Pid = int.MaxValue,
                ProcessStartTime = DateTimeOffset.UnixEpoch,
                Windows = new() { ProxyEnable = 1, ProxyServer = "corp:8080" },
                MacOS = [new() { Service = "Wi-Fi", Web = new() { Enabled = true, Server = "corp", Port = 8080 } }],
            });
            var manager = new SystemProxyManager(NullLogger<SystemProxyManager>.Instance, path);

            // The current settings already point at the previous owner, except for a service
            // added after the snapshot was captured.
            manager.SaveSnapshot(current =>
            {
                current.Windows = new() { ProxyEnable = 1, ProxyServer = "127.0.0.1:8000" };
                current.MacOS =
                [
                    new() { Service = "Wi-Fi", Web = new() { Enabled = true, Server = "127.0.0.1", Port = 8000 } },
                    new() { Service = "Ethernet", Web = new() { Enabled = true, Server = "lan-proxy", Port = 3128 } },
                ];
            });

            var snapshot = SystemProxySnapshotStore.Load(path);
            Assert.NotNull(snapshot);
            Assert.Equal(Environment.ProcessId, snapshot.Pid);
            Assert.NotNull(snapshot.ProcessStartTime);
            Assert.True(snapshot.IsOwnerAlive());
            Assert.Equal("corp:8080", snapshot.Windows?.ProxyServer);
            Assert.Equal(["Wi-Fi", "Ethernet"], snapshot.MacOS!.Select(s => s.Service));
            Assert.Equal("corp", snapshot.MacOS![0].Web?.Server);
            Assert.Equal("lan-proxy", snapshot.MacOS![1].Web?.Server);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void CreateToggleScriptStartInfo_PreservesPathAndArgumentsContainingSpaces()
    {
        var startInfo = SystemProxyManager.CreateToggleScriptStartInfo(
            "/Applications/Dev Proxy/toggle-proxy.sh",
            ["on", "proxy host", "8897"]);

        Assert.Equal("/bin/bash", startInfo.FileName);
        Assert.Empty(startInfo.Arguments);
        Assert.Equal(
            ["/Applications/Dev Proxy/toggle-proxy.sh", "on", "proxy host", "8897"],
            startInfo.ArgumentList);
    }

    [Fact]
    public void SystemProxySession_RestartWithSameEndpoint_KeepsSystemProxyRegistered()
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => restarting);

        session.BeginRun();
        var run = session.Track(manager);
        run.Enable("0.0.0.0", 8000);
        restarting = true;
        run.Disable();

        restarting = false;
        session.BeginRun();
        run = session.Track(manager);
        run.Enable("127.0.0.1", 8000);
        session.ReleaseUnclaimed();

        Assert.Equal(1, manager.EnableCount);
        Assert.Equal(0, manager.DisableCount);

        run.Disable();

        Assert.Equal(1, manager.DisableCount);
        Assert.Null(session.AppliedEndpoint);
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(8001)]
    public void SystemProxySession_RestartAfterTakeover_LeavesOtherOwnerAlone(int port)
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => restarting);

        session.BeginRun();
        var run = session.Track(manager);
        run.Enable("127.0.0.1", 8000);
        restarting = true;
        run.Disable();
        manager.Ownership = SystemProxyOwnership.TakenOver;

        restarting = false;
        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", port);

        Assert.Equal(1, manager.EnableCount);
        Assert.True(session.YieldedToOtherOwner);
        Assert.False(session.HasRegistration);
        Assert.Null(session.AppliedEndpoint);
    }

    [Fact]
    public void SystemProxySession_RestartAfterReset_RegistersAgain()
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => restarting);

        session.BeginRun();
        var run = session.Track(manager);
        run.Enable("127.0.0.1", 8000);
        restarting = true;
        run.Disable();
        manager.Ownership = SystemProxyOwnership.Released;

        restarting = false;
        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8000);

        Assert.Equal(2, manager.EnableCount);
        Assert.False(session.YieldedToOtherOwner);
        Assert.True(session.HasRegistration);
    }

    [Fact]
    public void SystemProxySession_RestartWithNewPort_AppliesNewEndpointWithoutDisabling()
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => restarting);

        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8000);
        restarting = true;
        session.Track(manager).Disable();

        restarting = false;
        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8001);

        Assert.Equal(2, manager.EnableCount);
        Assert.Equal(0, manager.DisableCount);
        Assert.Equal("127.0.0.1:8001", session.AppliedEndpoint);
    }

    [Fact]
    public void SystemProxySession_RestartWithoutSystemProxy_ReleasesPreviousRegistration()
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => restarting);

        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8000);
        restarting = true;
        session.Track(manager).Disable();

        restarting = false;
        session.BeginRun();
        _ = session.Track(manager);
        session.ReleaseUnclaimed();

        Assert.Equal(1, manager.DisableCount);
        Assert.Null(session.AppliedEndpoint);
    }

    [Fact]
    public void SystemProxySession_FailedRestart_ReleaseDisablesSystemProxy()
    {
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => true);

        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8000);
        session.Track(manager).Disable();
        Assert.Equal(0, manager.DisableCount);

        var cleanup = new CountingSystemProxyManager();
        session.Release(cleanup);
        session.Release(cleanup);

        Assert.Equal(1, cleanup.DisableCount);
        Assert.Null(session.AppliedEndpoint);
    }

    [Fact]
    public void SystemProxySession_FailedReleaseUnclaimed_KeepsRegistrationForFinalCleanup()
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => restarting);

        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8000);
        restarting = true;
        session.Track(manager).Disable();
        restarting = false;

        manager.DisableSucceeds = false;
        session.BeginRun();
        _ = session.Track(manager);
        session.ReleaseUnclaimed();

        Assert.Equal(1, manager.DisableCount);
        Assert.True(session.HasRegistration);

        var failedCleanup = new CountingSystemProxyManager { DisableSucceeds = false };
        Assert.False(session.Release(failedCleanup));
        Assert.True(session.HasRegistration);

        var cleanup = new CountingSystemProxyManager();
        Assert.True(session.Release(cleanup));
        Assert.Equal(1, cleanup.DisableCount);
        Assert.False(session.HasRegistration);
    }

    [Fact]
    public void SystemProxySession_FailedDisableOnStop_KeepsRegistrationForFinalCleanup()
    {
        var manager = new CountingSystemProxyManager { DisableSucceeds = false };
        var session = new SystemProxySession(() => false);

        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8000);
        session.Track(manager).Disable();

        Assert.True(session.HasRegistration);

        var cleanup = new CountingSystemProxyManager();
        Assert.True(session.Release(cleanup));
        Assert.Equal(1, cleanup.DisableCount);
    }

    [Fact]
    public void SystemProxySession_FailedEnable_RetriesOnRestartAndStillCleansUp()
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager { EnableSucceeds = false };
        var session = new SystemProxySession(() => restarting);

        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8000);
        restarting = true;
        session.Track(manager).Disable();

        restarting = false;
        manager.EnableSucceeds = true;
        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8000);

        Assert.Equal(2, manager.EnableCount);
        Assert.Equal(0, manager.DisableCount);
        Assert.Equal("127.0.0.1:8000", session.AppliedEndpoint);

        manager.EnableSucceeds = false;
        restarting = true;
        session.Track(manager).Disable();
        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8001);
        Assert.Null(session.AppliedEndpoint);

        var cleanup = new CountingSystemProxyManager();
        session.Release(cleanup);

        Assert.Equal(1, cleanup.DisableCount);
    }

    [Fact]
    public void RetainedSystemProxyBypass_BeforeRestartedRunBinds_SkipsOnlyRetainedEndpoint()
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => restarting);
        var destination = new Uri("https://example.com/schema.json");
        var devProxy = new WebProxy("http://127.0.0.1:8000");
        var upstream = new WebProxy("http://corp-proxy:3128");

        session.BeginRun();
        var run = session.Track(manager);
        run.Enable("0.0.0.0", 8000);
        Assert.Equal(devProxy.Address, new RetainedSystemProxyBypass(devProxy, session).GetProxy(destination));

        restarting = true;
        run.Disable();
        restarting = false;
        session.BeginRun();

        var bypass = new RetainedSystemProxyBypass(devProxy, session);
        Assert.Null(bypass.GetProxy(destination));
        Assert.True(bypass.IsBypassed(destination));
        Assert.Equal(upstream.Address, new RetainedSystemProxyBypass(upstream, session).GetProxy(destination));

        session.Track(manager).Enable("127.0.0.1", 8000);

        Assert.Equal(devProxy.Address, bypass.GetProxy(destination));
        Assert.False(bypass.IsBypassed(destination));
    }

    [Fact]
    public void RetainedSystemProxyBypass_AfterListenerStopsForRestart_SkipsRetainedEndpoint()
    {
        var restarting = false;
        var session = new SystemProxySession(() => restarting);
        var destination = new Uri("https://graph.microsoft.com/v1.0/me");
        var devProxy = new WebProxy("http://127.0.0.1:8000");

        session.BeginRun();
        var run = session.Track(new CountingSystemProxyManager());
        run.Enable("127.0.0.1", 8000);
        restarting = true;
        run.Disable();

        Assert.Null(new RetainedSystemProxyBypass(devProxy, session).GetProxy(destination));
    }

    [Fact]
    public void RetainedSystemProxyBypass_AfterFailedPortChange_SkipsPreviousAndAttemptedEndpoints()
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => restarting);
        var destination = new Uri("https://example.com/schema.json");
        var previous = new RetainedSystemProxyBypass(new WebProxy("http://127.0.0.1:8000"), session);
        var attempted = new RetainedSystemProxyBypass(new WebProxy("http://127.0.0.1:8001"), session);

        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8000);
        restarting = true;
        session.Track(manager).Disable();
        restarting = false;

        manager.EnableSucceeds = false;
        session.BeginRun();
        session.Track(manager).Enable("127.0.0.1", 8001);
        restarting = true;
        session.Track(manager).Disable();
        restarting = false;

        session.BeginRun();
        Assert.Null(previous.GetProxy(destination));
        Assert.Null(attempted.GetProxy(destination));

        manager.EnableSucceeds = true;
        session.Track(manager).Enable("127.0.0.1", 8002);
        restarting = true;
        session.Track(manager).Disable();
        restarting = false;

        session.BeginRun();
        Assert.NotNull(previous.GetProxy(destination));
        Assert.NotNull(attempted.GetProxy(destination));
    }

    [Fact]
    public void RetainedSystemProxyBypass_ExpandedIPv6Endpoint_MatchesCompressedProxyAddress()
    {
        var restarting = false;
        var manager = new CountingSystemProxyManager();
        var session = new SystemProxySession(() => restarting);

        session.BeginRun();
        var run = session.Track(manager);
        run.Enable("0:0:0:0:0:0:0:1", 8000);
        restarting = true;
        run.Disable();
        restarting = false;
        session.BeginRun();

        var bypass = new RetainedSystemProxyBypass(new WebProxy("http://[::1]:8000"), session);
        Assert.Null(bypass.GetProxy(new Uri("https://example.com/schema.json")));
    }

    [Fact]
    public void AddRetainedSystemProxyBypass_RoutesDefaultHttpClientThroughBypass()
    {
        var services = new ServiceCollection();
        _ = services.AddSingleton(new SystemProxySession(() => false));
        _ = services.AddHttpClient().AddRetainedSystemProxyBypass();
        using var provider = services.BuildServiceProvider();

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler();
        while (handler is DelegatingHandler delegatingHandler)
        {
            handler = delegatingHandler.InnerHandler!;
        }

        var proxy = handler switch
        {
            SocketsHttpHandler socketsHandler => socketsHandler.Proxy,
            HttpClientHandler httpClientHandler => httpClientHandler.Proxy,
            _ => null
        };
        _ = Assert.IsType<RetainedSystemProxyBypass>(proxy);
    }

    [Fact]
    public void CreateLanguageModelHttpClient_RoutesThroughBypass()
    {
        var services = new ServiceCollection();
        _ = services.AddSingleton(new SystemProxySession(() => false));
        using var provider = services.BuildServiceProvider();

        using var client = IServiceCollectionExtensions.CreateLanguageModelHttpClient(provider);

        var field = typeof(HttpMessageInvoker).GetField("_handler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var handler = Assert.IsType<SocketsHttpHandler>(field.GetValue(client));
        _ = Assert.IsType<RetainedSystemProxyBypass>(handler.Proxy);
        Assert.False(handler.AllowAutoRedirect);
    }

    private sealed class CountingSystemProxyManager : IConfirmingSystemProxyManager
    {
        public bool EnableSucceeds { get; set; } = true;
        public int EnableCount { get; private set; }
        public int DisableCount { get; private set; }

        public void Enable(string? ipAddress, int port) => _ = TryEnable(ipAddress, port);

        public bool TryEnable(string? ipAddress, int port)
        {
            EnableCount++;
            return EnableSucceeds;
        }

        public bool DisableSucceeds { get; set; } = true;
        public SystemProxyOwnership Ownership { get; set; } = SystemProxyOwnership.Owned;

        public void Disable() => _ = TryDisable();

        public bool TryDisable()
        {
            DisableCount++;
            return DisableSucceeds;
        }
    }
}

public class MacOSNetworkSetupTests
{
    [Fact]
    public void ParseNetworkServices_SkipsHeaderBlankAndDisabledServices()
    {
        var output = "An asterisk (*) denotes that a network service is disabled.\nWi-Fi\n*Thunderbolt Bridge\nUSB 10/100/1000 LAN\n\n";

        var services = MacOSNetworkSetup.ParseNetworkServices(output);

        Assert.Equal(["Wi-Fi", "USB 10/100/1000 LAN"], services);
    }

    [Fact]
    public void ParseProxyEndpoint_ReadsEnabledServerAndPort()
    {
        var output = "Enabled: Yes\nServer: proxy.contoso.com\nPort: 3128\nAuthenticated Proxy Enabled: 0\n";

        var endpoint = MacOSNetworkSetup.ParseProxyEndpoint(output);

        Assert.True(endpoint.Enabled);
        Assert.Equal("proxy.contoso.com", endpoint.Server);
        Assert.Equal(3128, endpoint.Port);
        Assert.False(endpoint.Authenticated);
    }

    [Fact]
    public void GetAuthenticatedEndpoints_ReturnsOnlyAuthenticatedEndpointsWithServer()
    {
        var authenticated = MacOSNetworkSetup.ParseProxyEndpoint(
            "Enabled: Yes\nServer: proxy.contoso.com\nPort: 3128\nAuthenticated Proxy Enabled: 1\n");
        var services = new[]
        {
            new MacOSServiceProxySettings
            {
                Service = "Wi-Fi",
                Web = authenticated,
                SecureWeb = new() { Enabled = true, Server = "proxy.contoso.com", Port = 3128 },
            },
            new MacOSServiceProxySettings
            {
                Service = "Ethernet",
                SecureWeb = new() { Authenticated = true, Server = string.Empty, Port = 0 },
            },
        };

        var (service, _, endpoint) = Assert.Single(MacOSNetworkSetup.GetAuthenticatedEndpoints(services));

        Assert.Equal("Wi-Fi", service);
        Assert.Same(authenticated, endpoint);
    }

    [Fact]
    public void ParseProxyEndpoint_EmptyServer()
    {
        var endpoint = MacOSNetworkSetup.ParseProxyEndpoint("Enabled: No\nServer: \nPort: 0\n");

        Assert.False(endpoint.Enabled);
        Assert.Equal(string.Empty, endpoint.Server);
        Assert.Equal(0, endpoint.Port);
    }

    [Fact]
    public void GetRestoreCommands_RestoresServerAndTurnsDisabledEndpointsOff()
    {
        var settings = new MacOSServiceProxySettings
        {
            Service = "Wi-Fi",
            Web = new() { Enabled = true, Server = "proxy.contoso.com", Port = 3128 },
            SecureWeb = new() { Enabled = false, Server = "secure.contoso.com", Port = 3129 },
        };

        var commands = MacOSNetworkSetup.GetRestoreCommands(settings);

        Assert.Equal(3, commands.Count);
        Assert.Equal(["-setwebproxy", "Wi-Fi", "proxy.contoso.com", "3128"], commands[0]);
        Assert.Equal(["-setsecurewebproxy", "Wi-Fi", "secure.contoso.com", "3129"], commands[1]);
        Assert.Equal(["-setsecurewebproxystate", "Wi-Fi", "off"], commands[2]);
    }

    [Fact]
    public void GetRestoreCommands_NoPreviousServer_TurnsEndpointsOff()
    {
        var settings = new MacOSServiceProxySettings
        {
            Service = "Wi-Fi",
            Web = new() { Enabled = false, Server = string.Empty, Port = 0 },
            SecureWeb = null,
        };

        var commands = MacOSNetworkSetup.GetRestoreCommands(settings);

        Assert.Equal(2, commands.Count);
        Assert.Equal(["-setwebproxystate", "Wi-Fi", "off"], commands[0]);
        Assert.Equal(["-setsecurewebproxystate", "Wi-Fi", "off"], commands[1]);
    }
}

public class SystemProxySnapshotStoreTests
{
    [Fact]
    public void SaveLoadDelete_RoundTripsSnapshot()
    {
        var folder = Directory.CreateTempSubdirectory("devproxy-snapshot-");
        try
        {
            var path = Path.Combine(folder.FullName, "system-proxy-backup.json");
            var snapshot = new SystemProxySnapshot
            {
                Pid = 1234,
                ProcessStartTime = DateTimeOffset.UnixEpoch.AddSeconds(1),
                CreatedAt = DateTimeOffset.UnixEpoch,
                Windows = new() { ProxyEnable = 1, ProxyServer = "corp:8080" },
                MacOS = [new() { Service = "Wi-Fi", Web = new() { Enabled = true, Server = "corp", Port = 8080 } }],
            };

            SystemProxySnapshotStore.Save(path, snapshot);
            var loaded = SystemProxySnapshotStore.Load(path);

            Assert.NotNull(loaded);
            Assert.Equal(1234, loaded.Pid);
            Assert.Equal(snapshot.ProcessStartTime, loaded.ProcessStartTime);
            Assert.Equal(1, loaded.Windows?.ProxyEnable);
            Assert.Equal("corp:8080", loaded.Windows?.ProxyServer);
            var service = Assert.Single(loaded.MacOS!);
            Assert.Equal("Wi-Fi", service.Service);
            Assert.Equal(8080, service.Web?.Port);

            SystemProxySnapshotStore.Delete(path);
            Assert.Null(SystemProxySnapshotStore.Load(path));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    public class SystemProxySnapshotOwnershipTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void IsOwnerAlive_VerifiesStartTime(bool reusedPid)
        {
            var snapshot = new SystemProxySnapshot
            {
                Pid = Environment.ProcessId,
                ProcessStartTime = StateManager.GetCurrentProcessStartTime()!.Value.AddMinutes(reusedPid ? -30 : 0),
            };

            Assert.Equal(!reusedPid, snapshot.IsOwnerAlive());
        }
    }

    [Fact]
    public void Load_CorruptFile_ReturnsNull()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.Null(SystemProxySnapshotStore.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class SystemProxyResetDetectionTests
{
    [Fact]
    public void Restore_UnreadableSnapshot_FailsAndKeepsIt()
    {
        var folder = Directory.CreateTempSubdirectory("devproxy-snapshot-");
        try
        {
            var path = Path.Combine(folder.FullName, "system-proxy-backup.json");
            SystemProxySnapshotStore.Save(path, new() { Pid = int.MaxValue, Windows = new() { ProxyEnable = 1, ProxyServer = "corp:8080" } });

            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAny<IOException>(() => SystemProxySnapshotStore.LoadOrThrowIfUnreadable(path));
                // The snapshot is read before any system settings change, so this is safe to run.
                if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                {
                    Assert.Equal(SystemProxyRestoreResult.Failed,
                        new SystemProxyManager(NullLogger<SystemProxyManager>.Instance, path).Restore());
                }
            }

            Assert.NotNull(SystemProxySnapshotStore.Load(path));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
    [Theory]
    [InlineData("--bogus")]
    [InlineData("--output", "invalid")]
    [InlineData("--log-level", "invalid")]
    [InlineData("--output=json", "--bogus")]
    public async Task RunResetStandalone_InvalidArguments_ReturnsUsageError(params string[] args)
    {
        var exitCode = await DevProxy.Commands.SystemProxyCommand.RunResetStandaloneAsync(
            ["system-proxy", "reset", .. args]);

        Assert.Equal(2, exitCode);
    }

    // Must be rejected before reset changes any system proxy settings
    [Theory]
    [InlineData("--output", "json", "system-proxy", "reset", "--force")]
    [InlineData("--log-level", "debug", "system-proxy", "reset")]
    [InlineData("-c", "devproxyrc.json", "system-proxy", "reset")]
    public async Task RunResetStandalone_LeadingOptions_ReturnsUsageError(params string[] args)
    {
        var exitCode = await DevProxy.Commands.SystemProxyCommand.RunResetStandaloneAsync(args);

        Assert.Equal(2, exitCode);
    }

    [Theory]
    [InlineData("system-proxy", "reset")]
    [InlineData("system-proxy", "reset", "--force")]
    [InlineData("--output=json", "system-proxy", "reset")]
    [InlineData("system-proxy", "--no-color", "reset")]
    [InlineData("--log-level", "debug", "system-proxy", "reset", "--bogus")]
    public void IsResetInvocation_ReturnsTrue(params string[] args) =>
        Assert.True(DevProxy.Commands.SystemProxyCommand.IsResetInvocation(args));

    [Theory]
    [InlineData("-c", "missing/devproxyrc.json", "system-proxy", "reset")]
    [InlineData("--config-file", "missing/devproxyrc.json", "--output", "json", "system-proxy", "reset")]
    public void StandaloneResetParser_AcceptsConfigFileWithoutValidatingIt(params string[] args) =>
        Assert.Empty(DevProxy.Commands.SystemProxyCommand.CreateStandaloneResetParser().RootCommand.Parse(args).Errors);

    [Theory]
    [InlineData("system-proxy")]
    [InlineData("reset")]
    [InlineData("stop")]
    [InlineData("system-proxy", "reset", "--force", "--help")]
    [InlineData]
    public void IsResetInvocation_ReturnsFalse(params string[] args) =>
        Assert.False(DevProxy.Commands.SystemProxyCommand.IsResetInvocation(args));
}

[Collection("management-environment")]
public class SystemProxyTakeoverTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveSnapshot_Takeover_RetiresPreviousOwnerRecord(bool reusedPid)
    {
        var folder = Directory.CreateTempSubdirectory("devproxy-takeover-");
        var pid = Random.Shared.Next(int.MaxValue / 2, int.MaxValue);
        var statePath = StateManager.GetInstanceStateFilePath(pid);
        Assert.False(File.Exists(statePath));
        try
        {
            var snapshotPath = Path.Combine(folder.FullName, "snapshot.json");
            SystemProxySnapshotStore.Save(snapshotPath, new() { Pid = pid, ProcessStartTime = DateTimeOffset.UnixEpoch });
            // With a reused PID, the record belongs to a different process than the snapshot owner.
            await StateManager.SaveStateAsync(new()
            {
                Pid = pid,
                ProcessStartTime = reusedPid ? DateTimeOffset.UnixEpoch.AddDays(1) : DateTimeOffset.UnixEpoch,
                AsSystemProxy = true,
            });

            new SystemProxyManager(NullLogger<SystemProxyManager>.Instance, snapshotPath).SaveSnapshot(_ => { });

            var state = JsonSerializer.Deserialize<ProxyInstanceState>(await File.ReadAllTextAsync(statePath));
            Assert.Equal(reusedPid, state!.AsSystemProxy);
        }
        finally
        {
            File.Delete(statePath);
            folder.Delete(recursive: true);
        }
    }
}

[Collection("management-environment")]
public class SystemProxyOwnerLookupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindLiveSystemProxyOwner_PrefersSnapshotOverOlderDetachedOwner(bool withDeadSnapshotOwner)
    {
        var folder = Directory.CreateTempSubdirectory("devproxy-owner-");
        var statePath = StateManager.GetInstanceStateFilePath(Environment.ProcessId);
        Assert.False(File.Exists(statePath));
        try
        {
            // A live detached instance that registered as the system proxy before a newer one took over.
            await StateManager.SaveStateAsync(new()
            {
                Pid = Environment.ProcessId,
                ProcessStartTime = StateManager.GetCurrentProcessStartTime(),
                AsSystemProxy = true,
            });
            var snapshotPath = Path.Combine(folder.FullName, "snapshot.json");
            if (withDeadSnapshotOwner)
            {
                SystemProxySnapshotStore.Save(snapshotPath, new()
                {
                    Pid = int.MaxValue,
                    ProcessStartTime = DateTimeOffset.UnixEpoch,
                });
            }

            var owner = await SystemProxyManager.FindLiveSystemProxyOwnerAsync(snapshotPath);

            if (withDeadSnapshotOwner)
            {
                Assert.Null(owner);
            }
            else
            {
                Assert.NotNull(owner);
            }
        }
        finally
        {
            File.Delete(statePath);
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindLiveSystemProxyOwner_IgnoresGivenProcess(bool withSnapshot)
    {
        var folder = Directory.CreateTempSubdirectory("devproxy-owner-");
        var statePath = StateManager.GetInstanceStateFilePath(Environment.ProcessId);
        Assert.False(File.Exists(statePath));
        try
        {
            // This process owns the system proxy, like an instance restarting for a hot reload.
            var snapshotPath = Path.Combine(folder.FullName, "snapshot.json");
            if (withSnapshot)
            {
                SystemProxySnapshotStore.Save(snapshotPath, new()
                {
                    Pid = Environment.ProcessId,
                    ProcessStartTime = StateManager.GetCurrentProcessStartTime(),
                });
            }
            else
            {
                await StateManager.SaveStateAsync(new()
                {
                    Pid = Environment.ProcessId,
                    ProcessStartTime = StateManager.GetCurrentProcessStartTime(),
                    AsSystemProxy = true,
                });
            }

            Assert.Null(await SystemProxyManager.FindLiveSystemProxyOwnerAsync(snapshotPath, Environment.ProcessId));
            Assert.Equal(Environment.ProcessId, await SystemProxyManager.FindLiveSystemProxyOwnerAsync(snapshotPath, Environment.ProcessId + 1));
        }
        finally
        {
            File.Delete(statePath);
            folder.Delete(recursive: true);
        }
    }

    // The test process plays the live owner recorded in the snapshot. The snapshot is
    // authoritative, so the shared instance records aren't read.
    [Theory]
    [InlineData("other live owner", true)]
    [InlineData("hot reload of the owner", false)]
    [InlineData("not as system proxy", false)]
    [InlineData("platform without a system proxy", false)]
    [InlineData("crashed owner", false)]
    public async Task FindBlockingSystemProxyOwner_BlocksOnlyForAnotherLiveOwner(string scenario, bool blocks)
    {
        var folder = Directory.CreateTempSubdirectory("devproxy-owner-");
        try
        {
            var snapshotPath = Path.Combine(folder.FullName, "snapshot.json");
            var ownerPid = scenario == "crashed owner" ? int.MaxValue : Environment.ProcessId;
            SystemProxySnapshotStore.Save(snapshotPath, new()
            {
                Pid = ownerPid,
                ProcessStartTime = scenario == "crashed owner" ? DateTimeOffset.UnixEpoch : StateManager.GetCurrentProcessStartTime(),
            });

            var owner = await DevProxyCommand.FindBlockingSystemProxyOwnerAsync(
                asSystemProxy: scenario != "not as system proxy",
                platformRegistersSystemProxy: scenario != "platform without a system proxy",
                snapshotPath,
                currentPid: scenario == "hot reload of the owner" ? Environment.ProcessId : Environment.ProcessId + 1,
                CancellationToken.None);

            Assert.Equal(blocks ? ownerPid : (int?)null, owner);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}

[Collection("management-environment")]
public class OrphanedSystemProxyStateTests
{
    [Fact]
    public async Task GetOrphanedSystemProxyStates_SamePidDifferentProcesses_ReturnsBoth()
    {
        var legacyPath = StateManager.GetStateFilePath();
        if (File.Exists(legacyPath))
        {
            // Don't touch a real legacy record.
            return;
        }
        var pid = Random.Shared.Next(int.MaxValue / 2, int.MaxValue);
        var statePath = StateManager.GetInstanceStateFilePath(pid);
        Assert.False(File.Exists(statePath));
        try
        {
            // A legacy record and a per-PID record for different dead processes that shared a PID.
            await StateManager.SaveStateAsync(new() { Pid = pid, ProcessStartTime = DateTimeOffset.UnixEpoch, AsSystemProxy = true });
            File.Copy(statePath, legacyPath);
            await StateManager.SaveStateAsync(new() { Pid = pid, ProcessStartTime = DateTimeOffset.UnixEpoch.AddDays(1), AsSystemProxy = true });

            var orphans = await StateManager.GetOrphanedSystemProxyStatesAsync();

            Assert.Equal(2, orphans.Count(o => o.Pid == pid));
        }
        finally
        {
            File.Delete(statePath);
            File.Delete(legacyPath);
        }
    }

    [Fact]
    public async Task FindUnrestoredOrphanedSystemProxyPids_ReportsOrphanWithoutRetiringIt()
    {
        if (await SystemProxyManager.FindLiveSystemProxyOwnerAsync() is not null)
        {
            // A live owner means nothing needs restoring; don't touch a real setup.
            return;
        }
        var pid = Random.Shared.Next(int.MaxValue / 2, int.MaxValue);
        var statePath = StateManager.GetInstanceStateFilePath(pid);
        Assert.False(File.Exists(statePath));
        try
        {
            await StateManager.SaveStateAsync(new() { Pid = pid, ProcessStartTime = DateTimeOffset.UnixEpoch, AsSystemProxy = true });

            var orphanedPids = await SystemProxyManager.FindUnrestoredOrphanedSystemProxyPidsAsync();

            Assert.Contains(pid, orphanedPids);
            Assert.True(File.Exists(statePath));
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    [Fact]
    public async Task RetiringRegistrations_LockedRecord_Throws()
    {
        var pid = Random.Shared.Next(int.MaxValue / 2, int.MaxValue);
        var statePath = StateManager.GetInstanceStateFilePath(pid);
        Assert.False(File.Exists(statePath));
        var state = new ProxyInstanceState { Pid = pid, ProcessStartTime = DateTimeOffset.UnixEpoch, AsSystemProxy = true };
        try
        {
            await StateManager.SaveStateAsync(state);

            using (new FileStream(statePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                _ = await Assert.ThrowsAsync<IOException>(() => StateManager.LoadSystemProxyRegistrationsAsync());
                _ = await Assert.ThrowsAsync<IOException>(() => StateManager.ClearSystemProxyFlagAsync(state));
                _ = await Assert.ThrowsAsync<IOException>(() => StateManager.RetireOrphanedStateAsync(state));
            }

            Assert.Contains(await StateManager.LoadSystemProxyRegistrationsAsync(), s => s.Pid == pid);
        }
        finally
        {
            File.Delete(statePath);
        }
    }
}
