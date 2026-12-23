// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using System.CommandLine;
using Xunit;

namespace DevProxy.Abstractions.Tests.Plugins;

public class PluginApiTests
{
    [Fact]
    public async Task IPlugin_ExplicitImplementation_IsReachableThroughCapabilityInterfaces()
    {
        var plugin = new ExplicitPlugin();

        Assert.Equal(nameof(ExplicitPlugin), ((IProxyPlugin)plugin).Name);
        Assert.True(((IProxyPlugin)plugin).Enabled);
        await ((IProxyPlugin)plugin).InitializeAsync(null!, CancellationToken.None);
        await ((IHttpPlugin)plugin).MockRequestAsync(EventArgs.Empty, CancellationToken.None);
        ((IOptionsPlugin)plugin).OptionsLoaded(null!);
        Assert.Single(((IOptionsPlugin)plugin).GetOptions());
        Assert.Single(((ICommandsPlugin)plugin).GetCommands());

        Assert.Equal(["InitializeAsync", "MockRequestAsync", "OptionsLoaded"], plugin.Calls);
    }

    [Fact]
    public void IPluginAndIStdioPlugin_ExplicitImplementations_NameIsUnambiguous()
    {
        IProxyPlugin plugin = new ExplicitStdioPlugin();

        Assert.Equal(nameof(ExplicitStdioPlugin), plugin.Name);
        Assert.True(plugin.Enabled);
    }

    [Fact]
    public void ThrottlingRegistry_SharesThrottlersWithGlobalData()
    {
        var globalData = new Dictionary<string, object>();
        var registry = new ThrottlingRegistry(globalData);
        var registered = CreateThrottler("registered");
        var legacy = CreateThrottler("legacy");

        registry.Register(registered);
        var list = Assert.IsType<List<ThrottlerInfo>>(globalData[ThrottlingRegistry.GlobalDataKey]);
        list.Add(legacy);

        Assert.Equal([registered, legacy], registry.GetThrottlers());
        Assert.True(registry.Remove(registered));
        Assert.Equal([legacy], list);
    }

    [Fact]
    public void ThrottlingRegistry_GlobalDataOfOtherType_IsLeftUnchanged()
    {
        var globalData = new Dictionary<string, object> { [ThrottlingRegistry.GlobalDataKey] = "other" };
        var registry = new ThrottlingRegistry(globalData);

        registry.Register(CreateThrottler("key"));

        Assert.Empty(registry.GetThrottlers());
        Assert.Equal("other", globalData[ThrottlingRegistry.GlobalDataKey]);
    }

    [Fact]
    public void ReportStore_SharesReportsWithGlobalData()
    {
        var reports = new Dictionary<string, object> { ["Legacy"] = "legacy report" };
        var globalData = new Dictionary<string, object> { [ProxyUtils.ReportsKey] = reports };
        var store = new ReportStore(globalData);

        store.Store("New", "new report");

        Assert.Equal("new report", reports["New"]);
        Assert.Equal("legacy report", store.GetReports()["Legacy"]);
        Assert.True(store.Remove("Legacy"));
        Assert.Equal(["New"], reports.Keys);
    }

    [Fact]
    public void ReportStore_NoReports_CreatesReportsInGlobalData()
    {
        var globalData = new Dictionary<string, object>();

        new ReportStore(globalData).Store("Plugin", "report");

        var reports = Assert.IsType<Dictionary<string, object>>(globalData[ProxyUtils.ReportsKey]);
        Assert.Equal("report", reports["Plugin"]);
    }

    private static ThrottlerInfo CreateThrottler(string key) =>
        new(key, (_, _) => new(0, "Retry-After"), DateTime.Now.AddMinutes(1));

    // Implements IPlugin explicitly, like plugins compiled against earlier
    // versions, where the members were declared only on IPlugin
    private sealed class ExplicitPlugin : IPlugin
    {
        public List<string> Calls { get; } = [];

        string IPlugin.Name => nameof(ExplicitPlugin);
        bool IPlugin.Enabled => true;
        Option[] IPlugin.GetOptions() => [new Option<bool>("--explicit")];
        Command[] IPlugin.GetCommands() => [new Command("explicit")];
        Task IPlugin.InitializeAsync(InitArgs e, CancellationToken cancellationToken) => Record("InitializeAsync");
        void IPlugin.OptionsLoaded(OptionsLoadedArgs e) => Calls.Add("OptionsLoaded");
        Task IPlugin.BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Record("MockRequestAsync");

        private Task Record(string call)
        {
            Calls.Add(call);
            return Task.CompletedTask;
        }
    }

    private sealed class ExplicitStdioPlugin : IPlugin, IStdioPlugin
    {
        string IPlugin.Name => nameof(ExplicitStdioPlugin);
        bool IPlugin.Enabled => true;
        string IStdioPlugin.Name => "stdio";
        bool IStdioPlugin.Enabled => false;
        Option[] IPlugin.GetOptions() => [];
        Command[] IPlugin.GetCommands() => [];
        Task IPlugin.InitializeAsync(InitArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        void IPlugin.OptionsLoaded(OptionsLoadedArgs e) { }
        Task IPlugin.BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IPlugin.MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IStdioPlugin.BeforeStdinAsync(StdioRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IStdioPlugin.AfterStdoutAsync(StdioResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IStdioPlugin.AfterStderrAsync(StdioResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IStdioPlugin.AfterStdioRequestLogAsync(StdioRequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        Task IStdioPlugin.AfterStdioRecordingStopAsync(StdioRecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
