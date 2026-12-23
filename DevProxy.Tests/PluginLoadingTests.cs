// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Commands;
using DevProxy.Plugins;
using DevProxy.Proxy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.CommandLine;
using System.Text.Json;
using Xunit;

namespace DevProxy.Tests
{
    public class PluginLoadingTests
    {
        [Fact]
        public void GetPluginLoadContext_UnchangedFiles_ReusesContext()
        {
            using var plugin = new TempPlugin();

            var first = PluginServiceExtensions.GetPluginLoadContext(plugin.PluginPath);
            _ = first.LoadFromAssemblyName(new(DependencyName));
            var second = PluginServiceExtensions.GetPluginLoadContext(plugin.PluginPath);

            Assert.Same(first, second);
        }

        [Fact]
        public void GetPluginLoadContext_ChangedPlugin_CreatesNewContext()
        {
            using var plugin = new TempPlugin();

            var first = PluginServiceExtensions.GetPluginLoadContext(plugin.PluginPath);
            TempPlugin.Touch(plugin.PluginPath);
            var second = PluginServiceExtensions.GetPluginLoadContext(plugin.PluginPath);

            Assert.NotSame(first, second);
        }

        [Fact]
        public void GetPluginLoadContext_ChangedLoadedDependency_CreatesNewContext()
        {
            using var plugin = new TempPlugin();

            var first = PluginServiceExtensions.GetPluginLoadContext(plugin.PluginPath);
            var dependency = first.LoadFromAssemblyName(new(DependencyName));
            // loaded from the plugin's folder (the temp path may be a symlink)
            Assert.EndsWith(Path.Combine(Path.GetFileName(Path.GetDirectoryName(plugin.DependencyPath)!), $"{DependencyName}.dll"), dependency.Location, StringComparison.Ordinal);
            TempPlugin.Touch(plugin.DependencyPath);
            var second = PluginServiceExtensions.GetPluginLoadContext(plugin.PluginPath);

            Assert.NotSame(first, second);
        }

        [Fact]
        public void FindPluginType_ReplacedAssemblyFile_FallsBackToLoadedAssembly()
        {
            // Windows locks loaded assemblies, so the file can't be replaced
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            using var plugin = new TempPlugin();
            var context = PluginServiceExtensions.GetPluginLoadContext(plugin.PluginPath);
            var assembly = context.LoadFromAssemblyName(new(Path.GetFileNameWithoutExtension(plugin.PluginPath)));
            // a different assembly on disk has a different MVID and none of the plugin types;
            // delete first so the loaded (memory-mapped) file isn't overwritten in place,
            // which would corrupt the loaded image on Linux
            File.Delete(plugin.PluginPath);
            File.Copy(plugin.DependencyPath, plugin.PluginPath);

            var type = PluginServiceExtensions.FindPluginType(assembly, nameof(LookupPlugin));

            Assert.NotNull(type);
            Assert.Equal(typeof(LookupPlugin).FullName, type.FullName);
        }

        [Fact]
        public void FindPluginType_SkipsSameNamedNonPluginTypes()
        {
            var type = PluginServiceExtensions.FindPluginType(typeof(PluginLoadingTests).Assembly, nameof(LookupPlugin));

            Assert.Equal(typeof(LookupPlugin), type);
        }

        [Fact]
        public void FindPluginType_FindsNestedPluginType()
        {
            var type = PluginServiceExtensions.FindPluginType(typeof(PluginLoadingTests).Assembly, nameof(Outer.NestedLookupPlugin));

            Assert.Equal(typeof(Outer.NestedLookupPlugin), type);
        }

        [Fact]
        public void FindPluginType_FindsPluginWithOnlyHttpCapability()
        {
            var type = PluginServiceExtensions.FindPluginType(typeof(PluginLoadingTests).Assembly, nameof(HttpOnlyPlugin));

            Assert.Equal(typeof(HttpOnlyPlugin), type);
        }

        [Fact]
        public void CreatePlugin_ConstructorWithoutUrlsToWatch_CreatesPlugin()
        {
            using var serviceProvider = new ServiceCollection().BuildServiceProvider();

            var plugin = PluginServiceExtensions.CreatePlugin(serviceProvider, typeof(HttpOnlyPlugin), includedConfigFile: null, new HashSet<UrlToWatch>(), EmptySection);

            _ = Assert.IsType<HttpOnlyPlugin>(plugin);
        }

        [Fact]
        public void CreatePlugin_ConstructorWithUrlsToWatchAndConfigSection_PassesThem()
        {
            using var serviceProvider = new ServiceCollection().BuildServiceProvider();
            var urlsToWatch = new HashSet<UrlToWatch>();
            var configSection = new ConfigurationBuilder().Build().GetSection("section");

            var plugin = Assert.IsType<ConfigurableHttpPlugin>(
                PluginServiceExtensions.CreatePlugin(serviceProvider, typeof(ConfigurableHttpPlugin), includedConfigFile: null, urlsToWatch, configSection));

            Assert.Same(urlsToWatch, plugin.UrlsToWatch);
            Assert.Same(configSection, plugin.ConfigSection);
        }

        [Fact]
        public void CreatePlugin_CapabilityPluginWithConfigSection_PassesIt()
        {
            using var serviceProvider = new ServiceCollection().BuildServiceProvider();
            var configSection = new ConfigurationBuilder().Build().GetSection("section");

            var plugin = Assert.IsType<SectionOnlyHttpPlugin>(
                PluginServiceExtensions.CreatePlugin(serviceProvider, typeof(SectionOnlyHttpPlugin), includedConfigFile: null, new HashSet<UrlToWatch>(), configSection));

            Assert.Same(configSection, plugin.ConfigSection);
        }

        [Fact]
        public void AddPlugins_CapabilityPluginWithConfigSection_ResolvesIt()
        {
            var services = AddPlugins($$"""
                { "plugins": [ { "name": "{{nameof(SectionOnlyHttpPlugin)}}", "pluginPath": {{TestPluginPath}}, "configSection": "sectionOnly" } ],
                  "urlsToWatch": ["https://api.example.com/*"],
                  "sectionOnly": { "value": "configured" } }
                """);
            using var provider = services.BuildServiceProvider();

            // loaded in the plugin's load context, so it's a different type than SectionOnlyHttpPlugin
            var plugin = Assert.Single(provider.GetServices<IProxyPlugin>());
            var configSection = (IConfigurationSection)plugin.GetType().GetProperty(nameof(SectionOnlyHttpPlugin.ConfigSection))!.GetValue(plugin)!;

            Assert.Equal(nameof(SectionOnlyHttpPlugin), plugin.Name);
            Assert.Equal("configured", configSection["value"]);
        }

        [Fact]
        public void CreatePlugin_CapabilityPluginWithIConfiguration_ResolvesRootConfiguration()
        {
            var root = new ConfigurationBuilder().Build();
            using var serviceProvider = new ServiceCollection().AddSingleton<IConfiguration>(root).BuildServiceProvider();

            var plugin = Assert.IsType<RootConfigurationHttpPlugin>(
                PluginServiceExtensions.CreatePlugin(serviceProvider, typeof(RootConfigurationHttpPlugin), includedConfigFile: null, new HashSet<UrlToWatch>(), EmptySection));

            Assert.Same(root, plugin.Configuration);
        }

        [Fact]
        public void CreatePlugin_LegacyPluginWithOverloads_UsesUrlsToWatchOverload()
        {
            using var serviceProvider = new ServiceCollection().BuildServiceProvider();

            var plugin = Assert.IsType<OverloadedLegacyPlugin>(
                PluginServiceExtensions.CreatePlugin(serviceProvider, typeof(OverloadedLegacyPlugin), includedConfigFile: null, new HashSet<UrlToWatch>(), EmptySection));

            Assert.True(plugin.HasUrlsToWatch);
        }

        [Fact]
        public void CreatePlugin_CapabilityPluginWithRootAndSection_BindsEach()
        {
            var root = new ConfigurationBuilder().Build();
            using var serviceProvider = new ServiceCollection().AddSingleton<IConfiguration>(root).BuildServiceProvider();

            var plugin = Assert.IsType<RootAndSectionHttpPlugin>(
                PluginServiceExtensions.CreatePlugin(serviceProvider, typeof(RootAndSectionHttpPlugin), includedConfigFile: null, new HashSet<UrlToWatch>(), EmptySection));

            Assert.Same(root, plugin.Root);
            Assert.Same(EmptySection, plugin.Section);
        }

        [Fact]
        public void CreatePlugin_CapabilityPluginWithUnresolvableOverload_UsesResolvableConstructor()
        {
            using var serviceProvider = new ServiceCollection().BuildServiceProvider();

            var plugin = Assert.IsType<FallbackHttpPlugin>(
                PluginServiceExtensions.CreatePlugin(serviceProvider, typeof(FallbackHttpPlugin), includedConfigFile: null, new HashSet<UrlToWatch>(), EmptySection));

            Assert.Null(plugin.Section);
        }

        [Fact]
        public void CreatePlugin_CapabilityPluginWithKeyedService_ResolvesKeyedInstance()
        {
            var unkeyed = new KeyedDependency();
            var keyed = new KeyedDependency();
            using var serviceProvider = new ServiceCollection()
                .AddSingleton(unkeyed)
                .AddKeyedSingleton(KeyedHttpPlugin.ServiceKey, keyed)
                .BuildServiceProvider();

            var plugin = Assert.IsType<KeyedHttpPlugin>(
                PluginServiceExtensions.CreatePlugin(serviceProvider, typeof(KeyedHttpPlugin), includedConfigFile: null, new HashSet<UrlToWatch>(), EmptySection));

            Assert.Same(keyed, plugin.Dependency);
        }

        [Fact]
        public void CreatePlugin_CapabilityPluginWithKeyedOnlyService_UsesKeyedConstructor()
        {
            var keyed = new KeyedDependency();
            using var serviceProvider = new ServiceCollection()
                .AddKeyedSingleton(KeyedHttpPlugin.ServiceKey, keyed)
                .BuildServiceProvider();

            var plugin = Assert.IsType<KeyedHttpPlugin>(
                PluginServiceExtensions.CreatePlugin(serviceProvider, typeof(KeyedHttpPlugin), includedConfigFile: null, new HashSet<UrlToWatch>(), EmptySection));

            Assert.Same(keyed, plugin.Dependency);
        }

        [Fact]
        public void IsConfigurablePlugin_CapabilityPluginWithConfigSection_ReturnsTrue()
        {
            Assert.True(PluginServiceExtensions.IsConfigurablePlugin(typeof(SectionOnlyHttpPlugin), out _));
            Assert.False(PluginServiceExtensions.IsConfigurablePlugin(typeof(HttpOnlyPlugin), out _));
        }

        private static readonly IConfigurationSection EmptySection = new ConfigurationBuilder().Build().GetSection("section");

        [Fact]
        public async Task ForHost_BasePluginWithExplicitIPluginMembers_CallsExplicitMembers()
        {
            using var plugin = new ExplicitOverBasePlugin();
            var host = PluginCapabilities.ForHost(plugin);

            await host.InitializeAsync(null!, CancellationToken.None);
            await ((IHttpPlugin)host).BeforeRequestAsync(null!, CancellationToken.None);
            ((IOptionsPlugin)host).OptionsLoaded(null!);

            Assert.Equal(["explicit-init", "explicit-request", "explicit-options"], plugin.Calls);
            Assert.Equal(typeof(ExplicitOverBasePlugin), PluginCapabilities.GetPluginType(host));
        }

        [Fact]
        public void HandlesStdio_BasePluginWithoutStdioOverrides_ReturnsFalse()
        {
            using var plugin = new HttpBasePlugin();

            Assert.False(PluginCapabilities.HandlesStdio(plugin));
        }

        [Fact]
        public void HandlesStdio_BasePluginWithStdioOverride_ReturnsTrue()
        {
            using var plugin = new StdioBasePlugin();

            Assert.True(PluginCapabilities.HandlesStdio(plugin));
        }

        [Fact]
        public void FindPluginType_UnknownName_ReturnsNull()
        {
            Assert.Null(PluginServiceExtensions.FindPluginType(typeof(PluginLoadingTests).Assembly, "DoesNotExistPlugin"));
        }

        [Fact]
        public void AddPlugins_NoEnabledPluginsAndNoUrls_RegistersNoPlugins()
        {
            var services = AddPlugins("""{ "plugins": [], "urlsToWatch": [] }""");

            Assert.Equal(0, GetService<EnabledPluginDeclarations>(services).Count);
            Assert.Empty(GetService<ISet<UrlToWatch>>(services));
            Assert.DoesNotContain(services, d => d.ServiceType == typeof(IProxyPlugin));
        }

        [Fact]
        public void AddPlugins_EnabledPluginWithoutUrls_CountsDeclarationButDoesNotRegisterPlugin()
        {
            var services = AddPlugins($$"""
                { "plugins": [ { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}} } ] }
                """);

            Assert.Equal(1, GetService<EnabledPluginDeclarations>(services).Count);
            Assert.Empty(GetService<ISet<UrlToWatch>>(services));
            Assert.DoesNotContain(services, d => d.ServiceType == typeof(IProxyPlugin));
        }

        [Fact]
        public void AddPlugins_EnabledPluginWithOnlyPluginUrls_RegistersPlugin()
        {
            var services = AddPlugins($$"""
                { "plugins": [ { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "urlsToWatch": ["https://api.example.com/*"] } ] }
                """);

            Assert.Equal(1, GetService<EnabledPluginDeclarations>(services).Count);
            Assert.NotEmpty(GetService<ISet<UrlToWatch>>(services));
            Assert.Contains(services, d => d.ServiceType == typeof(IProxyPlugin));
        }

        [Fact]
        public void AddPlugins_InlineConfig_PassesConfigToPlugin()
        {
            var services = AddPlugins($$"""
                {
                  "plugins": [ { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "minMs": 10 } } ],
                  "urlsToWatch": ["https://api.example.com/*"]
                }
                """);

            using var provider = services
                .AddSingleton<IProxyConfiguration>(new FakeProxyConfiguration())
                .AddSingleton<HttpClient>()
                .BuildServiceProvider();
            var plugin = Assert.Single(provider.GetServices<IPlugin>());
            var section = Assert.IsAssignableFrom<IConfigurationSection>(plugin.GetType().GetProperty("ConfigurationSection")!.GetValue(plugin));
            Assert.Equal("plugins:0:config", section.Path);
            Assert.Equal("10", section["minMs"]);
        }

        [Theory]
        [InlineData(10, true)]
        [InlineData(20, false)]
        public void AddPlugins_InlineConfig_KeepsReloadStateOnlyWhenConfigIsUnchanged(int nextMinMs, bool isRetained)
        {
            static (ProxyReloadState State, PluginReloadIdentity Identity) Load(int minMs, ProxyReloadState? previous)
            {
                var services = AddPlugins($$"""
                    {
                      "plugins": [ { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "minMs": {{minMs}} } } ],
                      "urlsToWatch": ["https://api.example.com/*"]
                    }
                    """);
                using var provider = services
                    .AddSingleton<IProxyConfiguration>(new FakeProxyConfiguration())
                    .AddSingleton<HttpClient>()
                    .BuildServiceProvider();
                var state = provider.GetRequiredService<ProxyReloadState>();
                if (previous is not null)
                {
                    state.ResumeFrom(previous, new ProxyState(), new RunRecorder());
                }
                Assert.True(PluginReloadIdentity.Instances.TryGetValue(Assert.Single(provider.GetServices<IPlugin>()), out var identity));
                return (state, identity);
            }

            var (previousState, previousIdentity) = Load(10, null);
            var (_, nextIdentity) = Load(nextMinMs, previousState);

            Assert.Equal(isRetained, ReferenceEquals(previousIdentity, nextIdentity));
        }

        [Fact]
        public void AddPlugins_PluginKeyDiffersFromPosition_PassesConfigOfThatKey()
        {
            // like the YAML provider, which drops an empty item, leaving a gap in the keys
            var services = AddPlugins("""
                { "urlsToWatch": ["https://api.example.com/*"] }
                """, new()
            {
                ["plugins:1:name"] = "LatencyPlugin",
                ["plugins:1:pluginPath"] = JsonSerializer.Deserialize<string>(RealPluginPath),
                ["plugins:1:config:minMs"] = "10",
            });

            using var provider = services
                .AddSingleton<IProxyConfiguration>(new FakeProxyConfiguration())
                .AddSingleton<HttpClient>()
                .BuildServiceProvider();
            var plugin = Assert.Single(provider.GetServices<IPlugin>());
            var section = Assert.IsAssignableFrom<IConfigurationSection>(plugin.GetType().GetProperty("ConfigurationSection")!.GetValue(plugin));
            Assert.Equal("plugins:1:config", section.Path);
            Assert.Equal("10", section["minMs"]);
        }

        [Fact]
        public void AddPlugins_InvalidPluginDefinition_SkipsIt()
        {
            var services = AddPlugins($$"""
                {
                  "plugins": [
                    { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "enabled": "maybe" },
                    { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "minMs": 10 } }
                  ],
                  "urlsToWatch": ["https://api.example.com/*"]
                }
                """);

            using var provider = services
                .AddSingleton<IProxyConfiguration>(new FakeProxyConfiguration())
                .AddSingleton<HttpClient>()
                .BuildServiceProvider();
            var plugin = Assert.Single(provider.GetServices<IPlugin>());
            var section = Assert.IsAssignableFrom<IConfigurationSection>(plugin.GetType().GetProperty("ConfigurationSection")!.GetValue(plugin));
            Assert.Equal("plugins:1:config", section.Path);
        }

        [Fact]
        public void AddPlugins_YamlInlineConfigWithNaNElsewhere_RegistersPlugin()
        {
            var services = AddPlugins($$"""
                plugins:
                  - name: LatencyPlugin
                    pluginPath: {{RealPluginPath}}
                    config:
                      minMs: 10
                urlsToWatch:
                  - https://api.example.com/*
                ratio: NaN
                """, fileName: "devproxyrc.yaml");

            Assert.Contains(services, d => d.ServiceType == typeof(IProxyPlugin));
        }

        [Fact]
        public void AddPlugins_YamlEmptyConfigAndConfigSection_DoesNotRegisterPlugin()
        {
            var services = AddPlugins($$"""
                plugins:
                  - name: LatencyPlugin
                    pluginPath: {{RealPluginPath}}
                    config: {}
                    configSection: latency
                urlsToWatch:
                  - https://api.example.com/*
                latency:
                  minMs: 20
                """, fileName: "devproxyrc.yaml");

            Assert.DoesNotContain(services, d => d.ServiceType == typeof(IProxyPlugin));
        }

        [Theory]
        [InlineData("\"\"")]
        [InlineData("null")]
        public void AddPlugins_ConfigAndEmptyConfigSection_DoesNotRegisterPlugin(string configSection)
        {
            var services = AddPlugins($$"""
                {
                  "plugins": [ { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "minMs": 10 }, "configSection": {{configSection}} } ],
                  "urlsToWatch": ["https://api.example.com/*"]
                }
                """);

            Assert.DoesNotContain(services, d => d.ServiceType == typeof(IProxyPlugin));
        }

        [Theory]
        [InlineData("\"fast\"")]
        [InlineData("5")]
        [InlineData("true")]
        [InlineData("null")]
        [InlineData("[]")]
        [InlineData("[1]")]
        public void AddPlugins_NonObjectConfig_DoesNotRegisterPlugin(string config)
        {
            var services = AddPlugins($$"""
                {
                  "plugins": [ { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": {{config}} } ],
                  "urlsToWatch": ["https://api.example.com/*"]
                }
                """);

            Assert.DoesNotContain(services, d => d.ServiceType == typeof(IProxyPlugin));
        }

        [Theory]
        [InlineData("{}", "The pluginPath of plugin LatencyPlugin must be a string")]
        [InlineData("[]", "The pluginPath of plugin LatencyPlugin must be a string")]
        [InlineData("null", "The pluginPath of plugin LatencyPlugin must be a string")]
        [InlineData("123", "The pluginPath of plugin LatencyPlugin must be a string")]
        [InlineData("true", "The pluginPath of plugin LatencyPlugin must be a string")]
        [InlineData("""{ "path": "plugins.dll" }""", "Skipping invalid plugin definition plugins:0")]
        public void AddPlugins_PluginPathThatIsNotAString_DoesNotRegisterPlugin(string pluginPath, string expectedError)
        {
            var logger = new RecordingLogger();
            var services = AddPlugins($$"""
                {
                  "plugins": [ { "name": "LatencyPlugin", "pluginPath": {{pluginPath}} } ],
                  "urlsToWatch": ["https://api.example.com/*"]
                }
                """, logger: logger);

            Assert.DoesNotContain(services, d => d.ServiceType == typeof(IProxyPlugin));
            Assert.Contains(logger.Messages, m => m.LogLevel == LogLevel.Error && m.Message.StartsWith(expectedError, StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("schemas/rc.schema.json", false)]
        [InlineData("./schemas/v4.2.0/rc.schema.json", true)]
        public void ResolveLocalSchemaUrl_RelativePathOfExistingFile_ResolvesToFileUrl(string schemaPath, bool versioned)
        {
            var directory = Directory.CreateTempSubdirectory("devproxy-schema-url-tests").FullName;
            try
            {
                var schemaFile = Path.Combine(directory, schemaPath);
                _ = Directory.CreateDirectory(Path.GetDirectoryName(schemaFile)!);
                File.WriteAllText(schemaFile, "{}");

                var resolved = PluginServiceExtensions.ResolveLocalSchemaUrl(schemaPath, Path.Combine(directory, "devproxyrc.json"));

                Assert.Equal(new Uri(Path.GetFullPath(schemaFile)).AbsoluteUri, resolved);
                Assert.Equal(versioned, ProxyUtils.IsVersionedSchemaUrl(resolved));
                Assert.DoesNotContain("not a valid URL", ProxyUtils.GetSchemaVersionMismatchWarning(resolved, "4.2.0") ?? string.Empty, StringComparison.Ordinal);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Theory]
        [InlineData("not a url")]
        [InlineData("schemas/missing.schema.json")]
        [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json")]
        public void ResolveLocalSchemaUrl_NotAnExistingLocalFile_ReturnsValueUnchanged(string schemaUrl)
        {
            var directory = Directory.CreateTempSubdirectory("devproxy-schema-url-tests").FullName;
            try
            {
                Assert.Equal(schemaUrl, PluginServiceExtensions.ResolveLocalSchemaUrl(schemaUrl, Path.Combine(directory, "devproxyrc.json")));
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Fact]
        public void AddPlugins_EmptyConfig_RegistersPlugin()
        {
            var services = AddPlugins($$"""
                {
                  "plugins": [ { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": {} } ],
                  "urlsToWatch": ["https://api.example.com/*"]
                }
                """);

            Assert.Contains(services, d => d.ServiceType == typeof(IProxyPlugin));
        }

        [Fact]
        public void AddPlugins_ConfigAndConfigSection_DoesNotRegisterPlugin()
        {
            var services = AddPlugins($$"""
                {
                  "plugins": [ { "name": "LatencyPlugin", "pluginPath": {{RealPluginPath}}, "config": { "minMs": 10 }, "configSection": "latency" } ],
                  "urlsToWatch": ["https://api.example.com/*"],
                  "latency": { "minMs": 20 }
                }
                """);

            Assert.DoesNotContain(services, d => d.ServiceType == typeof(IProxyPlugin));
        }

        [Fact]
        public async Task PluginInitializer_InitializesEachPluginOnce()
        {
            var plugins = new[] { new InitCountingPlugin(), new InitCountingPlugin() };
            using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
            var initializer = new PluginInitializer(plugins, provider, provider.GetRequiredService<ILoggerFactory>());

            await initializer.InitializeAsync(CancellationToken.None);
            await initializer.InitializeAsync(CancellationToken.None);

            Assert.All(plugins, p => Assert.Equal(1, p.InitializeCount));
            Assert.All(plugins, p => Assert.Same(provider, p.InitArgs?.ServiceProvider));
        }

        [Fact]
        public async Task PluginInitializer_InitializesCapabilityAndExplicitIPluginPlugins()
        {
            var capabilityPlugin = new InitCountingHttpPlugin();
            var explicitPlugin = new ExplicitOverBasePlugin();
            using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
            var initializer = new PluginInitializer([capabilityPlugin, explicitPlugin], provider, provider.GetRequiredService<ILoggerFactory>());

            await initializer.InitializeAsync(CancellationToken.None);

            Assert.Equal(1, capabilityPlugin.InitializeCount);
            Assert.Equal(["explicit-init"], explicitPlugin.Calls);
        }

        [Fact]
        public async Task AddPlugins_SameReportingPluginTwice_KeepsReportOfEachInstance()
        {
            var services = AddPlugins($$"""
                {
                  "plugins": [
                    { "name": "UrlDiscoveryPlugin", "pluginPath": {{RealPluginPath}} },
                    { "name": "UrlDiscoveryPlugin", "pluginPath": {{RealPluginPath}} }
                  ],
                  "urlsToWatch": ["https://api.example.com/*"]
                }
                """);
            using var provider = services.BuildServiceProvider();
            var reports = new Dictionary<string, object>();
            var args = new RecordingArgs([new RequestLog("GET https://api.example.com/", MessageType.InterceptedRequest, "GET", "https://api.example.com/")])
            {
                GlobalData = { [ProxyUtils.ReportsKey] = reports }
            };

            foreach (var plugin in provider.GetServices<IPlugin>())
            {
                await plugin.AfterRecordingStopAsync(args, CancellationToken.None);
            }

            Assert.Equal(["UrlDiscoveryPlugin-1", "UrlDiscoveryPlugin-2"], reports.Keys.Order());
        }

        [Fact]
        public void GetReportKeys_PluginUsedOnce_UsesPluginName()
        {
            var keys = PluginServiceExtensions.GetReportKeys([
                new() { Name = "OpenApiValidationPlugin", ConfigSection = "petstore" },
                new() { Name = "OpenApiValidationPlugin", ConfigSection = "orders", Enabled = false },
                new() { Name = "JsonReporter" }
            ]);

            Assert.All(keys, Assert.Null);
        }

        [Fact]
        public void GetReportKeys_PluginUsedTwiceWithDistinctConfigSections_UsesConfigSections()
        {
            var keys = PluginServiceExtensions.GetReportKeys([
                new() { Name = "OpenApiValidationPlugin", ConfigSection = "petstore" },
                new() { Name = "JsonReporter" },
                new() { Name = "OpenApiValidationPlugin", ConfigSection = "orders" }
            ]);

            Assert.Equal<IEnumerable<string?>>(["OpenApiValidationPlugin-petstore", null, "OpenApiValidationPlugin-orders"], keys);
        }

        [Theory]
        [InlineData("petstore", null)]
        [InlineData("petstore", "petstore")]
        [InlineData("petstore", "PetStore")]
        [InlineData("petstore", "pet_store")]
        [InlineData("petstore", "pet/store")]
        public void GetReportKeys_PluginUsedTwiceWithoutDistinctFileSafeConfigSections_NumbersInstances(string? firstSection, string? secondSection)
        {
            var keys = PluginServiceExtensions.GetReportKeys([
                new() { Name = "OpenApiValidationPlugin", ConfigSection = firstSection },
                new() { Name = "OpenApiValidationPlugin", ConfigSection = secondSection }
            ]);

            Assert.Equal<IEnumerable<string?>>(["OpenApiValidationPlugin-1", "OpenApiValidationPlugin-2"], keys);
        }

        // Copied without its deps.json so that, like in Dev Proxy, shared
        // assemblies resolve from the default context.
        private static readonly string RealPluginPath = JsonSerializer.Serialize(CopyPluginAssembly(typeof(DevProxy.Plugins.Behavior.LatencyPlugin).Assembly.Location));
        private static readonly string TestPluginPath = JsonSerializer.Serialize(CopyPluginAssembly(typeof(PluginLoadingTests).Assembly.Location));

        private static string CopyPluginAssembly(string pluginAssembly)
        {
            var pluginsDir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "plugin-loading-test-plugins")).FullName;
            var pluginPath = Path.Combine(pluginsDir, Path.GetFileName(pluginAssembly));
            File.Copy(pluginAssembly, pluginPath, overwrite: true);
            return pluginPath;
        }

        private static ServiceCollection AddPlugins(string config, Dictionary<string, string?>? settings = null, string fileName = "devproxyrc.json", RecordingLogger? logger = null)
        {
            var directory = Directory.CreateTempSubdirectory("devproxy-plugin-tests").FullName;
            try
            {
                var configFile = Path.Combine(directory, fileName);
                File.WriteAllText(configFile, config);
                var configuration = new ConfigurationBuilder().AddConfigFile(configFile).AddInMemoryCollection(settings ?? []).Build();
                var services = new ServiceCollection();
                _ = services.AddLogging(builder =>
                {
                    if (logger is not null)
                    {
                        _ = builder.AddProvider(new RecordingLoggerProvider(logger));
                    }
                });
                _ = services.AddPlugins(configuration, new DevProxyConfigOptions());
                return services;
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private static T GetService<T>(ServiceCollection services) where T : notnull
        {
            using var provider = services.BuildServiceProvider();
            return provider.GetRequiredService<T>();
        }

        private const string DependencyName = "xunit.assert";

        private sealed class RecordingLoggerProvider(RecordingLogger logger) : ILoggerProvider
        {
            public ILogger CreateLogger(string categoryName) => logger;

            public void Dispose()
            {
            }
        }

        private sealed class TempPlugin : IDisposable
        {
            private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

            public string PluginPath { get; }
            public string DependencyPath { get; }

            public TempPlugin()
            {
                _ = Directory.CreateDirectory(_directory);
                var source = typeof(PluginLoadingTests).Assembly.Location;
                var sourceDirectory = Path.GetDirectoryName(source)!;
                PluginPath = Path.Combine(_directory, Path.GetFileName(source));
                DependencyPath = Path.Combine(_directory, $"{DependencyName}.dll");
                File.Copy(source, PluginPath);
                File.Copy(Path.ChangeExtension(source, ".deps.json"), Path.ChangeExtension(PluginPath, ".deps.json"));
                File.Copy(Path.Combine(sourceDirectory, $"{DependencyName}.dll"), DependencyPath);
            }

            public static void Touch(string path) =>
                File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));

            public void Dispose()
            {
                try
                {
                    Directory.Delete(_directory, recursive: true);
                }
                catch (IOException)
                {
                    // loaded assemblies may still be locked on Windows
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    public abstract class LookupPluginBase : IPlugin
    {
        public string Name => GetType().Name;
        public bool Enabled => true;
        public Option[] GetOptions() => [];
        public Command[] GetCommands() => [];
        public Task InitializeAsync(InitArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public void OptionsLoaded(OptionsLoadedArgs e) { }
        public Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class LookupPlugin : LookupPluginBase;

    public sealed class HttpOnlyPlugin : IHttpPlugin
    {
        public string Name => nameof(HttpOnlyPlugin);
        public bool Enabled => true;
        public Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class ConfigurableHttpPlugin(IConfigurationSection configSection, ISet<UrlToWatch> urlsToWatch) : IHttpPlugin
    {
        public IConfigurationSection ConfigSection { get; } = configSection;
        public ISet<UrlToWatch> UrlsToWatch { get; } = urlsToWatch;
        public string Name => nameof(ConfigurableHttpPlugin);
        public bool Enabled => true;
        public Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class SectionOnlyHttpPlugin(IConfigurationSection configSection) : IHttpPlugin
    {
        public IConfigurationSection ConfigSection { get; } = configSection;
        public string Name => nameof(SectionOnlyHttpPlugin);
        public bool Enabled => true;
        public Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Inherits public methods from BasePlugin and implements IPlugin members
    // explicitly, which Dev Proxy called before the capability interfaces
    public sealed class ExplicitOverBasePlugin() : BasePlugin(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new HashSet<UrlToWatch>()), IPlugin
    {
        public List<string> Calls { get; } = [];
        public override string Name => nameof(ExplicitOverBasePlugin);

        Task IPlugin.BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
        {
            Calls.Add("explicit-request");
            return Task.CompletedTask;
        }

        void IPlugin.OptionsLoaded(OptionsLoadedArgs e) => Calls.Add("explicit-options");

        Task IPlugin.InitializeAsync(InitArgs e, CancellationToken cancellationToken)
        {
            Calls.Add("explicit-init");
            return Task.CompletedTask;
        }
    }

    public sealed class InitCountingPlugin : BasePlugin
    {
        public InitCountingPlugin() : base(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new HashSet<UrlToWatch>()) { }

        public override string Name => nameof(InitCountingPlugin);
        public int InitializeCount { get; private set; }
        public InitArgs? InitArgs { get; private set; }

        public override Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
        {
            InitializeCount++;
            InitArgs = e;
            return Task.CompletedTask;
        }
    }

    public sealed class RootConfigurationHttpPlugin(IConfiguration configuration) : IHttpPlugin
    {
        public IConfiguration Configuration { get; } = configuration;
        public string Name => nameof(RootConfigurationHttpPlugin);
        public bool Enabled => true;
        public Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class RootAndSectionHttpPlugin(IConfiguration root, IConfigurationSection section) : HttpPluginBase
    {
        public IConfiguration Root { get; } = root;
        public IConfigurationSection Section { get; } = section;
    }

    public sealed class FallbackHttpPlugin : HttpPluginBase
    {
        public IConfigurationSection? Section { get; }

        public FallbackHttpPlugin()
        {
        }

        public FallbackHttpPlugin(IConfigurationSection section, string name)
        {
            Section = section;
            ArgumentNullException.ThrowIfNull(name);
        }
    }

    public sealed class InitCountingHttpPlugin : HttpPluginBase, IProxyPlugin
    {
        public int InitializeCount { get; private set; }

        public Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
        {
            InitializeCount++;
            return Task.CompletedTask;
        }
    }

    public sealed class KeyedDependency;

    public sealed class KeyedHttpPlugin : HttpPluginBase
    {
        public const string ServiceKey = "keyed";

        public KeyedDependency? Dependency { get; }

        public KeyedHttpPlugin()
        {
        }

        public KeyedHttpPlugin([FromKeyedServices(ServiceKey)] KeyedDependency dependency)
        {
            Dependency = dependency;
        }
    }

    public abstract class HttpPluginBase : IHttpPlugin
    {
        public string Name => GetType().Name;
        public bool Enabled => true;
        public Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class OverloadedLegacyPlugin : LookupPluginBase
    {
        public bool HasUrlsToWatch { get; }

        public OverloadedLegacyPlugin(ISet<UrlToWatch> urlsToWatch) => HasUrlsToWatch = urlsToWatch is not null;

        public OverloadedLegacyPlugin(IConfigurationSection configSection) => ArgumentNullException.ThrowIfNull(configSection);
    }

    public sealed class HttpBasePlugin() : BasePlugin(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new HashSet<UrlToWatch>())
    {
        public override string Name => nameof(HttpBasePlugin);
        public override Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class StdioBasePlugin() : BasePlugin(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new HashSet<UrlToWatch>())
    {
        public override string Name => nameof(StdioBasePlugin);
        public override Task AfterStdoutAsync(StdioResponseArgs e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public static class Outer
    {
        public sealed class NestedLookupPlugin : LookupPluginBase;
    }
}

// Same name as a plugin type, but not a plugin, so lookup must skip it.
namespace DevProxy.Tests.Aaa
{
    public sealed class LookupPlugin;
}
