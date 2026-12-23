// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy;
using DevProxy.Abstractions.Data;
using DevProxy.Abstractions.LanguageModel;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Commands;
using DevProxy.Proxy;
using DevProxy.Proxy.Kestrel;
using DevProxy.Proxy.Kestrel.Internal;
using Microsoft.Extensions.Logging;

#pragma warning disable IDE0130
namespace Microsoft.Extensions.DependencyInjection;
#pragma warning restore IDE0130

static class IServiceCollectionExtensions
{
    public static IServiceCollection ConfigureDevProxyServices(
        this IServiceCollection services,
        ConfigurationManager configuration,
        DevProxyConfigOptions options,
        string[] allowedOrigins)
    {
        _ = services.AddControllers();
        _ = services.AddCors(options =>
        {
            options.AddDefaultPolicy(builder =>
            {
                _ = builder
                    .WithOrigins(allowedOrigins)
                    .WithMethods("GET", "POST")
                    .WithHeaders("Authorization", "Content-Type", "Accept");
            });
        });
        _ = services
            .AddApplicationServices(configuration, options)
            .AddProxyEngine()
            .Configure<RouteOptions>(options => options.LowercaseUrls = true);

        return services;
    }

    // The Kestrel engine is the sole proxy engine. It receives the shared
    // CertificateAuthority (registered via AddKestrelCertificateAuthority) plus the
    // host's platform trust + system-proxy implementations.
    static IServiceCollection AddProxyEngine(this IServiceCollection services)
    {
        _ = services.AddSingleton<IRootCertificateTrust, RootCertificateTrust>();
        _ = services.AddSingleton<SystemProxyManager>();
        // Route through the process-wide session (when registered) so the system proxy
        // stays registered across hot-reload restarts.
        _ = services.AddSingleton<ISystemProxyManager>(sp =>
        {
            var manager = sp.GetRequiredService<SystemProxyManager>();
            return sp.GetService<SystemProxySession>()?.Track(manager) ?? manager;
        });
        _ = services.AddKestrelCertificateAuthority();
        _ = services.AddHostedService(sp => new KestrelProxyEngine(
            sp.GetRequiredService<CertificateAuthority>(),
            sp.GetRequiredService<IEnumerable<IHttpPlugin>>(),
            sp.GetRequiredService<ISet<UrlToWatch>>(),
            sp.GetRequiredService<IProxyConfiguration>(),
            sp.GetRequiredService<IProxyState>().GlobalData,
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<IRootCertificateTrust>(),
            sp.GetRequiredService<ISystemProxyManager>(),
            sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetService<IRunRecorder>()));

        return services;
    }

    // Startup requests (schema validation, update check) run before the listener binds, so
    // keep them off a system proxy registration retained from the previous run.
    internal static IServiceCollection AddRetainedSystemProxyBypass(this IServiceCollection services) =>
        services.ConfigureHttpClientDefaults(builder =>
            builder.ConfigurePrimaryHttpMessageHandler((handler, sp) =>
            {
                if (CreateRetainedSystemProxyBypass(sp) is not { } bypass)
                {
                    return;
                }

                switch (handler)
                {
                    case SocketsHttpHandler { UseProxy: true, Proxy: null } socketsHandler:
                        socketsHandler.Proxy = bypass;
                        break;
                    case HttpClientHandler { UseProxy: true, Proxy: null } httpClientHandler:
                        httpClientHandler.Proxy = bypass;
                        break;
                    default:
                        break;
                }
            }));

    // The language-model client builds its own handler (outside IHttpClientFactory),
    // so it needs the bypass applied explicitly.
    internal static HttpClient CreateLanguageModelHttpClient(IServiceProvider serviceProvider) =>
        LanguageModelClientFactory.CreateHttpClient(CreateRetainedSystemProxyBypass(serviceProvider));

    static RetainedSystemProxyBypass? CreateRetainedSystemProxyBypass(IServiceProvider serviceProvider) =>
        serviceProvider.GetService<SystemProxySession>() is { } session
            ? new RetainedSystemProxyBypass(HttpClient.DefaultProxy, session)
            : null;

    static IServiceCollection AddApplicationServices(
        this IServiceCollection services,
        ConfigurationManager configuration,
        DevProxyConfigOptions options)
    {
        _ = services
            .AddSingleton(options)
            .AddSingleton((IConfigurationRoot)configuration)
            .AddSingleton<IProxyConfiguration>(sp =>
            {
                var proxyConfiguration = ActivatorUtilities.CreateInstance<ProxyConfiguration>(sp);
                // plugins validate their configuration against schemas when they're created
                SchemaNetworkPolicy.TrustedDomains = proxyConfiguration.TrustedSchemaDomains;
                SchemaNetworkPolicy.Proxy = CreateRetainedSystemProxyBypass(sp);
                return proxyConfiguration;
            })
            .AddSingleton<IProxyStateController, ProxyStateController>()
            .AddSingleton<IProxyState, ProxyState>()
            .AddSingleton<IThrottlingRegistry>(sp => new ThrottlingRegistry(sp.GetRequiredService<IProxyState>().GlobalData))
            .AddSingleton<IReportStore>(sp => new ReportStore(sp.GetRequiredService<IProxyState>().GlobalData))
            .AddSingleton<ISystemConsole, SystemConsole>()
            .AddHostedService<ConfigFileWatcher>()
            // Share the hosted instance so the command can release its startup-output gate.
            .AddSingleton<InteractiveConsoleService>()
            .AddHostedService(sp => sp.GetRequiredService<InteractiveConsoleService>())
            .AddKeyedSingleton(LanguageModelClientFactory.HttpClientServiceKey, (sp, _) => CreateLanguageModelHttpClient(sp))
            .AddSingleton(sp => LanguageModelClientFactory.Create(sp, configuration))
            .AddSingleton<UpdateNotification>()
            .AddSingleton<DevProxyCommand>()
            .AddSingleton<MSGraphDb>()
            .AddHttpClient()
            // Handler rotation keeps the factory's expiry timers rooted, and through
            // them every hot-reload generation's service provider. Never expire
            // handlers and recycle pooled connections instead, so DNS changes are
            // still picked up.
            .ConfigureHttpClientDefaults(b => b
                .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2)
                }))
            // Must follow the primary handler factory above so it configures the
            // handler that factory creates.
            .AddRetainedSystemProxyBypass();

        _ = services.AddPlugins(configuration, options);

        return services;
    }
}