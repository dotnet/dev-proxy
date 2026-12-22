// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Commands;
using DevProxy.Plugins;
using DevProxy.Proxy;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

#pragma warning disable IDE0130
namespace Microsoft.Extensions.DependencyInjection;
#pragma warning restore IDE0130

static class PluginServiceExtensions
{
    // Load contexts can't be unloaded, so reuse them across hot reloads for as
    // long as the plugin and the files it loaded don't change. key = plugin location
    private static readonly Dictionary<string, PluginLoadContext> _pluginLoadContexts = [];
    private static readonly Lock _pluginLoadContextsLock = new();

    private const string BuiltInPluginsPath = "~appFolder/plugins/DevProxy.Plugins.dll";

    public static IServiceCollection AddPlugins(
        this IServiceCollection services,
        IConfiguration configuration,
        DevProxyConfigOptions options)
    {
        // Dispose the temporary provider so it doesn't keep its logger
        // providers (and with them the previous generation) alive on reload.
        using var serviceProvider = services.BuildServiceProvider();
        var logger = serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Plugins");
        using var scope = logger.BeginScope(nameof(AddPlugins));

        var pluginReferences = configuration.GetSection("plugins").Get<List<PluginReference>>();
        var globallyWatchedUrls = (options.UrlsToWatch ?? configuration.GetSection("urlsToWatch").Get<List<string>>() ?? []).Select(ConvertToRegex).ToList();

        var schemaUrl = configuration.GetValue<string>("$schema");
        if (string.IsNullOrWhiteSpace(schemaUrl))
        {
            logger.LogDebug("No schema URL found in configuration file, skipping schema version validation");
        }
        else
        {
            ProxyUtils.ValidateSchemaVersion(schemaUrl, logger);
        }

        if (options.Discover)
        {
            logger.LogWarning("Dev Proxy is running in URL discovery mode. Configured plugins and URLs to watch will be ignored.");
            if (pluginReferences is null)
            {
                pluginReferences = [];
            }
            else
            {
                pluginReferences.Clear();
            }

            pluginReferences.Add(new()
            {
                Name = "UrlDiscoveryPlugin",
                PluginPath = BuiltInPluginsPath
            });
            pluginReferences.Add(new()
            {
                Name = "PlainTextReporter",
                PluginPath = BuiltInPluginsPath
            });

            globallyWatchedUrls.Clear();
            globallyWatchedUrls.Add(ConvertToRegex("https://*/*"));
        }

        pluginReferences ??= [];
        _ = services.AddSingleton(new EnabledPluginDeclarations(pluginReferences.Count(p => p.Enabled)));

        var defaultUrlsToWatch = globallyWatchedUrls.ToHashSet();
        var configFileDirectory = string.Empty;

        if (configuration is IConfigurationRoot configurationRoot)
        {
            configFileDirectory = Path.GetDirectoryName(ProxyConfiguration.GetConfigFilePath(configurationRoot));
            if (string.IsNullOrEmpty(configFileDirectory))
            {
                throw new InvalidOperationException("Unable to resolve config file directory.");
            }
        }
        else
        {
            throw new InvalidOperationException("Unable to resolve config file directory.");
        }

        var enabledPlugins = new List<PluginOrderLint.PluginInfo>();
        for (var pluginIndex = 0; pluginIndex < pluginReferences.Count; pluginIndex++)
        {
            var pluginRef = pluginReferences[pluginIndex];
            if (!pluginRef.Enabled)
            {
                continue;
            }

            // Load Handler Assembly if enabled
            var pluginLocation = Path.GetFullPath(Path.Combine(configFileDirectory, ProxyUtils.ReplacePathTokens(pluginRef.PluginPath.Replace('\\', Path.DirectorySeparatorChar))));

            logger.LogDebug("Loading plugin {PluginName} from: {PluginLocation}", pluginRef.Name, pluginLocation);
            Assembly assembly;
            try
            {
                var pluginLoadContext = GetPluginLoadContext(pluginLocation);

                assembly = pluginLoadContext.LoadFromAssemblyName(new(Path.GetFileNameWithoutExtension(pluginLocation)));
            }
            catch (Exception ex) when (IsBuiltInPluginsPath(pluginLocation))
            {
                if (string.IsNullOrWhiteSpace(pluginRef.Name))
                {
                    logger.LogError(ex, "Failed to load plugin {PluginName} from {PluginLocation}: {ErrorMessage}", pluginRef.Name, pluginLocation, ex.Message);
                }
                else
                {
                    logger.LogError(ex, "Failed to load plugin {PluginName} from {PluginLocation}: {ErrorMessage}. Docs: {DocsUrl}", pluginRef.Name, pluginLocation, ex.Message.TrimEnd().TrimEnd('.'), DocsLinks.Get(pluginRef.Name));
                }
                throw;
            }

            var pluginUrlsList = pluginRef.UrlsToWatch?.Select(ConvertToRegex);
            HashSet<UrlToWatch>? pluginUrls = null;

            if (pluginUrlsList is not null)
            {
                pluginUrls = pluginUrlsList.ToHashSet();
                globallyWatchedUrls.AddRange(pluginUrlsList);
            }

            try
            {
                RegisterPlugin(
                    pluginRef,
                    (pluginUrls != null && pluginUrls.Count > 0) ? pluginUrls : defaultUrlsToWatch,
                    assembly,
                    configuration,
                    services,
                    logger,
                    options.IsStdioMode);
                var pluginConfiguration = pluginRef.ConfigSection is null ? null : configuration.GetSection(pluginRef.ConfigSection);
                enabledPlugins.Add(new(pluginIndex, pluginRef.Name, FindPluginType(assembly, pluginRef.Name), pluginConfiguration));
            }
            catch (Exception ex)
            {
                var docsLink = !string.IsNullOrWhiteSpace(pluginRef.Name) && DocsLinks.IsBuiltInPluginAssembly(assembly) ? DocsLinks.Get(pluginRef.Name) : null;
                if (docsLink is null)
                {
                    logger.LogError(ex, "Failed to load plugin {PluginName}: {ErrorMessage}", pluginRef.Name, ex.Message);
                }
                else
                {
                    logger.LogError(ex, "Failed to load plugin {PluginName}: {ErrorMessage}. Docs: {DocsUrl}", pluginRef.Name, ex.Message.TrimEnd('.'), docsLink);
                }
            }
        }

        if (!options.Discover && DevProxyCommand.IsProxyCommand)
        {
            PluginOrderLint.LogWarnings(logger, enabledPlugins);
        }

        _ = services.AddSingleton<ISet<UrlToWatch>>(globallyWatchedUrls.ToHashSet());

        // Expose each capability as a list of the plugins that have it, in
        // configuration order
        _ = services.AddSingleton<IEnumerable<IPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().OfType<IPlugin>().ToList());
        _ = services.AddSingleton<IEnumerable<IHttpPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().OfType<IHttpPlugin>().ToList());
        _ = services.AddSingleton<IEnumerable<IOptionsPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().OfType<IOptionsPlugin>().ToList());
        _ = services.AddSingleton<IEnumerable<ICommandsPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().OfType<ICommandsPlugin>().ToList());
        _ = services.AddSingleton<IEnumerable<IStdioPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().OfType<IStdioPlugin>().Where(PluginCapabilities.HandlesStdio).ToList());

        return services;
    }

    private static bool IsBuiltInPluginsPath(string pluginLocation)
    {
        var builtInPluginsLocation = Path.GetFullPath(ProxyUtils.ReplacePathTokens(BuiltInPluginsPath.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return string.Equals(pluginLocation, builtInPluginsLocation, comparison);
    }

    private static void RegisterPlugin(
        PluginReference pluginRef,
        HashSet<UrlToWatch> urlsToWatch,
        Assembly assembly,
        IConfiguration configuration,
        IServiceCollection services,
        ILogger logger,
        bool isStdioMode)
    {
        var pluginType = FindPluginType(assembly, pluginRef.Name);
        if (pluginType is null)
        {
            logger.LogError("Plugin {PluginName} not found in assembly {Assembly}.", pluginRef.Name, assembly);
            return;
        }

        // In stdio mode, plugins don't need URLs to watch because they
        // communicate through STDIO (JSON-RPC) rather than HTTP
        if (urlsToWatch.Count == 0 && !isStdioMode)
        {
            var docsLink = DocsLinks.ForPlugin(pluginType);
            if (docsLink is null)
            {
                logger.LogError("Plugin {PluginName} must have at least one URL to watch. Please add a URL to watch in the configuration file or use the --urls-to-watch option.", pluginRef.Name);
            }
            else
            {
                logger.LogError("Plugin {PluginName} must have at least one URL to watch. Please add a URL to watch in the configuration file or use the --urls-to-watch option. Docs: {DocsUrl}", pluginRef.Name, docsLink);
            }
            return;
        }

        var isConfigurable = IsConfigurablePlugin(pluginType, out var configType);

        if (!isConfigurable || configType is null)
        {
            _ = services.AddSingleton(typeof(IProxyPlugin), sp =>
            {
                var plugin = CreatePlugin(sp, pluginType, urlsToWatch, configSection: null);
                InitializePlugin(plugin, sp);
                return plugin;
            });
            logger.LogDebug("Registered plugin {PluginName}.", pluginRef.Name);
            return;
        }

        // if no section specified, use guid to create an empty section
        var configSection = configuration.GetSection(pluginRef.ConfigSection ?? Guid.NewGuid().ToString());

        _ = services.AddSingleton(typeof(IProxyPlugin), sp =>
        {
            var plugin = CreatePlugin(sp, pluginType, urlsToWatch, configSection);
            InitializePlugin(plugin, sp);
            return plugin;
        });
        logger.LogDebug("Registered plugin {PluginName}.", pluginRef.Name);
    }

    internal static IProxyPlugin CreatePlugin(
        IServiceProvider serviceProvider,
        Type pluginType,
        ISet<UrlToWatch> urlsToWatch,
        IConfigurationSection? configSection)
    {
        // Pass only the arguments that the plugin's constructors accept, so
        // that plugins that don't use them can leave them out
        var parameterTypes = pluginType.GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .ToArray();
        var arguments = new List<object>();
        if (configSection is not null && parameterTypes.Any(t => t.IsInstanceOfType(configSection)))
        {
            arguments.Add(configSection);
        }
        if (parameterTypes.Any(t => t.IsInstanceOfType(urlsToWatch)))
        {
            arguments.Add(urlsToWatch);
        }

        return (IProxyPlugin)ActivatorUtilities.CreateInstance(serviceProvider, pluginType, [.. arguments]);
    }

    private static void InitializePlugin(IProxyPlugin plugin, IServiceProvider serviceProvider)
    {
        try
        {
            // we don't have a cancellation token right now, because this
            // stage is synchronous, but if the implementation changes
            // in the future then we won't need to change the interface
#pragma warning disable VSTHRD002
            plugin.InitializeAsync(new() { ServiceProvider = serviceProvider, IsProxyCommand = DevProxyCommand.IsProxyCommand }, CancellationToken.None).Wait();
#pragma warning restore VSTHRD002
        }
        catch (Exception ex)
        {
            var docsLink = DocsLinks.ForPlugin(plugin.GetType());
            if (docsLink is not null)
            {
                var message = (ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message).TrimEnd('.');
                // Resolve the logger from the live provider; the one used during
                // registration belongs to a provider that's already disposed.
                var logger = serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Plugins");
                logger.LogError("Failed to initialize plugin {PluginName}: {ErrorMessage}. Docs: {DocsUrl}", plugin.Name, message, docsLink);
            }
            throw;
        }
    }

    internal static PluginLoadContext GetPluginLoadContext(string pluginLocation)
    {
        lock (_pluginLoadContextsLock)
        {
            if (_pluginLoadContexts.TryGetValue(pluginLocation, out var cached) && cached.IsUpToDate())
            {
                return cached;
            }

            var context = new PluginLoadContext(pluginLocation);
            _pluginLoadContexts[pluginLocation] = context;
            return context;
        }
    }

    /// <summary>
    /// Finds the plugin type by reading the assembly's metadata, so that only
    /// the matching type (and its dependencies) is loaded rather than every
    /// type in the assembly.
    /// </summary>
    internal static Type? FindPluginType(Assembly assembly, string typeName)
    {
        foreach (var fullName in GetTypeFullNames(assembly, typeName))
        {
            var type = assembly.GetType(fullName, throwOnError: false);
            if (type is not null && typeof(IProxyPlugin).IsAssignableFrom(type))
            {
                return type;
            }
        }

        return null;
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000:Avoid accessing Assembly file path when publishing as a single file",
        Justification = "Plugin assemblies are loaded from disk; empty Location is handled by falling back to loaded types.")]
    private static List<string> GetTypeFullNames(Assembly assembly, string typeName)
    {
        if (string.IsNullOrEmpty(assembly.Location) || !File.Exists(assembly.Location))
        {
            return GetLoadedTypeFullNames(assembly, typeName);
        }

        using var stream = File.OpenRead(assembly.Location);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();

        // The file may have been replaced after the assembly was loaded
        if (reader.GetGuid(reader.GetModuleDefinition().Mvid) != assembly.ManifestModule.ModuleVersionId)
        {
            return GetLoadedTypeFullNames(assembly, typeName);
        }

        var fullNames = new List<string>();
        foreach (var handle in reader.TypeDefinitions)
        {
            var typeDefinition = reader.GetTypeDefinition(handle);
            if (reader.StringComparer.Equals(typeDefinition.Name, typeName))
            {
                fullNames.Add(GetTypeFullName(reader, typeDefinition));
            }
        }

        return fullNames;
    }

    private static List<string> GetLoadedTypeFullNames(Assembly assembly, string typeName) =>
        [.. assembly.GetTypes().Where(t => t.Name == typeName).Select(t => t.FullName!)];

    private static string GetTypeFullName(MetadataReader reader, TypeDefinition typeDefinition)
    {
        var name = reader.GetString(typeDefinition.Name);
        var declaringType = typeDefinition.GetDeclaringType();
        if (!declaringType.IsNil)
        {
            return $"{GetTypeFullName(reader, reader.GetTypeDefinition(declaringType))}+{name}";
        }

        var ns = reader.GetString(typeDefinition.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    /// <summary>
    /// Determines if the plugin type is configurable and extracts its config type.
    /// </summary>
    internal static bool IsConfigurablePlugin(Type pluginType, out Type? configType)
    {
        configType = null;

        foreach (var interfaceType in pluginType.GetInterfaces())
        {
            if (interfaceType.IsGenericType &&
                interfaceType.GetGenericTypeDefinition() == typeof(IPlugin<>))
            {
                configType = interfaceType.GetGenericArguments()[0];
                return true;
            }
        }

        var baseType = pluginType;
        while (baseType is not null && baseType != typeof(object))
        {
            if (baseType.IsGenericType &&
                baseType.GetGenericTypeDefinition() == typeof(BasePlugin<>))
            {
                configType = baseType.GetGenericArguments()[0];
                return true;
            }

            baseType = baseType.BaseType;
        }

        return false;
    }

    private static UrlToWatch ConvertToRegex(string stringMatcher)
    {
        var exclude = false;
        if (stringMatcher.StartsWith('!', StringComparison.Ordinal))
        {
            exclude = true;
            stringMatcher = stringMatcher[1..];
        }

        return new UrlToWatch(
            new Regex($"^{Regex.Escape(ProxyUtils.NormalizeWebSocketScheme(stringMatcher)).Replace("\\*", ".*", StringComparison.OrdinalIgnoreCase)}$", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            exclude
        );
    }
}
