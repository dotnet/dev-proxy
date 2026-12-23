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
using System.Text.Json;
using System.Text.RegularExpressions;

#pragma warning disable IDE0130
namespace Microsoft.Extensions.DependencyInjection;
#pragma warning restore IDE0130

static class PluginServiceExtensions
{
    // Load contexts can't be unloaded, so reuse them across hot reloads for as
    // long as the plugin and the files it loaded don't change. key = plugin location
    /// <summary>
    /// Resolves a relative <c>$schema</c> path to the local schema file it
    /// refers to, like <c>devproxy config validate</c>. Values that don't
    /// refer to an existing file are returned unchanged, so that the version
    /// check still reports them.
    /// </summary>
    internal static string ResolveLocalSchemaUrl(string schemaUrl, string configFile)
    {
        var resolved = ProxyUtils.ResolveSchemaUrl(schemaUrl, configFile);
        return resolved != schemaUrl &&
            Uri.TryCreate(resolved, UriKind.Absolute, out var uri) && uri.IsFile && File.Exists(uri.LocalPath)
            ? resolved
            : schemaUrl;
    }

    private static readonly Dictionary<string, PluginLoadContext> _pluginLoadContexts = [];
    private static readonly Lock _pluginLoadContextsLock = new();

    // Binds each reference from its own section, because the section's key,
    // which locates the plugin's inline config, can differ from its position
    // in the list, for example when the YAML provider drops an empty item.
    // Like binding the whole list, skips references that can't be bound.
    private static List<PluginReference> GetPluginReferences(IConfiguration configuration, ILogger logger)
    {
        var pluginReferences = new List<PluginReference>();
        foreach (var section in configuration.GetSection("plugins").GetChildren())
        {
            try
            {
                if (PluginReference.FromSection(section) is { } pluginReference)
                {
                    pluginReferences.Add(pluginReference);
                }
            }
            catch (InvalidOperationException ex)
            {
                logger.LogError("Skipping invalid plugin definition {PluginPath}: {ErrorMessage}", section.Path, ex.InnerException?.Message ?? ex.Message);
            }
        }
        return pluginReferences;
    }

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

        List<PluginReference> pluginReferences;
        var rootUrlsToWatch = (options.UrlsToWatch ?? configuration.GetSection("urlsToWatch").Get<List<string>>() ?? []).Select(ConvertToRegex).ToList();

        if (configuration is not IConfigurationRoot configurationRoot)
        {
            throw new InvalidOperationException("Unable to resolve config file directory.");
        }

        var rootConfigFile = ProxyConfiguration.GetConfigFilePath(configurationRoot);
        var configFileDirectory = Path.GetDirectoryName(rootConfigFile);
        if (string.IsNullOrEmpty(configFileDirectory))
        {
            throw new InvalidOperationException("Unable to resolve config file directory.");
        }

        var schemaUrl = configuration.GetValue<string>("$schema");
        if (string.IsNullOrWhiteSpace(schemaUrl))
        {
            logger.LogDebug("No schema URL found in configuration file, skipping schema version validation");
        }
        else
        {
            ProxyUtils.ValidateSchemaVersion(ResolveLocalSchemaUrl(schemaUrl, rootConfigFile), logger);
        }

        var pluginSources = new List<PluginSource>();

        if (options.Discover)
        {
            logger.LogWarning("Dev Proxy is running in URL discovery mode. Configured plugins and URLs to watch will be ignored.");
            pluginReferences =
            [
                new() { Name = "UrlDiscoveryPlugin" },
                new() { Name = "PlainTextReporter" }
            ];

            rootUrlsToWatch = [ConvertToRegex("https://*/*")];
        }
        else
        {
            pluginReferences = GetPluginReferences(configuration, logger);

            // Plugins from included config files run before the plugins from
            // the root config file, in the order in which they're included
            foreach (var include in ConfigComposition.LoadIncludes(configuration, rootConfigFile, options.Env))
            {
                var includedUrls = (include.Configuration.GetSection("urlsToWatch").Get<List<string>>() ?? []).Select(ConvertToRegex).ToList();
                pluginSources.Add(new(
                    GetPluginReferences(include.Configuration, logger),
                    include.Configuration,
                    include.FilePath,
                    [.. includedUrls],
                    includedUrls));
                logger.LogDebug("Loaded included config file {ConfigFile}", include.FilePath);
            }
        }

        pluginSources.Add(new(pluginReferences, configuration, null, [.. rootUrlsToWatch], [.. rootUrlsToWatch]));

        _ = services.AddSingleton(new EnabledPluginDeclarations(pluginSources.Sum(s => s.PluginReferences.Count(p => p.Enabled))));
        var reloadState = new ProxyReloadState();
        _ = services.AddSingleton(reloadState);

        // Plugin order is checked across config files, in the order in which
        // the plugins run, and reported with each plugin's index in its own file
        // Report keys are assigned across config files, so that instances of
        // the same plugin from different files don't overwrite each other's reports
        var reportKeys = GetReportKeys([.. pluginSources.SelectMany(s => s.PluginReferences)]);
        var reportKeyOffset = 0;
        var enabledPlugins = new List<PluginOrderLint.PluginInfo>();
        foreach (var pluginSource in pluginSources)
        {
            var sourceDirectory = pluginSource.ConfigFile is null ? configFileDirectory : Path.GetDirectoryName(pluginSource.ConfigFile)!;
            JsonElement? rawConfig = null;
            var rawConfigLoaded = false;
            for (var pluginIndex = 0; pluginIndex < pluginSource.PluginReferences.Count; pluginIndex++)
            {
                var pluginRef = pluginSource.PluginReferences[pluginIndex];
                if (!pluginRef.Enabled)
                {
                    continue;
                }

                var sourceConfiguration = pluginSource.Configuration;
                // in discovery mode, plugin references don't come from the config file
                var pluginSectionPath = pluginRef.SectionPath;
                var hasInlineConfig = pluginSectionPath is not null && PluginReference.HasInlineConfig(sourceConfiguration, pluginSectionPath);
                // like the config schema, the keys conflict even when configSection is empty
                if (hasInlineConfig && PluginReference.SectionExists(sourceConfiguration, ConfigurationPath.Combine(pluginSectionPath!, "configSection")))
                {
                    logger.LogError("Plugin {PluginName} has both config and configSection. Remove one of them to load the plugin.", pluginRef.Name);
                    continue;
                }

                var configPath = hasInlineConfig ? PluginReference.GetInlineConfigPath(pluginSectionPath!) : pluginRef.ConfigSection;
                if (hasInlineConfig && !rawConfigLoaded)
                {
                    rawConfig = LoadRawConfig(pluginSource.ConfigFile ?? rootConfigFile, logger);
                    rawConfigLoaded = true;
                }
                // a value like "config": "fast" or "config": [] can't bind to
                // the plugin's configuration, which IConfiguration doesn't show
                // for null or empty values, so check the value in the file
                if (hasInlineConfig && (rawConfig is { } rawRoot && rawRoot.TryGetConfigurationSection(configPath!, out var rawInlineConfig)
                    ? rawInlineConfig.ValueKind != JsonValueKind.Object
                    : !string.IsNullOrEmpty(sourceConfiguration.GetSection(configPath!).Value)))
                {
                    logger.LogError("The config of plugin {PluginName} must be an object. Fix it to load the plugin.", pluginRef.Name);
                    continue;
                }
                if (!hasInlineConfig && !string.IsNullOrEmpty(configPath) &&
                    (DevProxyCommand.IsProxyCommand || options.IsStdioMode) &&
                    !PluginReference.SectionExists(sourceConfiguration, configPath))
                {
                    logger.LogWarning("Config section {ConfigSection} for plugin {PluginName} not found. The plugin will use its default configuration.", configPath, pluginRef.Name);
                }

                // a null, object or array pluginPath binds as missing, which would load
                // the built-in plugins instead, and a number or boolean binds as a path,
                // so check the value in the file, like config validate does
                if (pluginSectionPath is not null &&
                    PluginReference.SectionExists(sourceConfiguration, ConfigurationPath.Combine(pluginSectionPath, "pluginPath")))
                {
                    if (!rawConfigLoaded)
                    {
                        rawConfig = LoadRawConfig(pluginSource.ConfigFile ?? rootConfigFile, logger);
                        rawConfigLoaded = true;
                    }
                    if (rawConfig is { } rawPluginsRoot &&
                        rawPluginsRoot.TryGetConfigurationSection(ConfigurationPath.Combine(pluginSectionPath, "pluginPath"), out var rawPluginPath) &&
                        rawPluginPath.ValueKind != JsonValueKind.String)
                    {
                        logger.LogError("The pluginPath of plugin {PluginName} must be a string. Fix it to load the plugin.", pluginRef.Name);
                        continue;
                    }
                }

                // Load Handler Assembly if enabled
                var pluginPath = PluginReference.GetPluginPath(pluginRef.PluginPath);
                var pluginLocation = Path.GetFullPath(Path.Combine(sourceDirectory, ProxyUtils.ReplacePathTokens(pluginPath.Replace('\\', Path.DirectorySeparatorChar))));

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
                    pluginSource.WatchedUrls.AddRange(pluginUrlsList);
                }

                try
                {
                    RegisterPlugin(
                        pluginRef,
                        configPath,
                        (pluginUrls != null && pluginUrls.Count > 0) ? pluginUrls : pluginSource.DefaultUrlsToWatch,
                        assembly,
                        pluginSource.Configuration,
                        pluginSource.ConfigFile,
                        services,
                        logger,
                        options.IsStdioMode,
                        reportKeys[reportKeyOffset + pluginIndex],
                        reloadState);
                    var pluginConfiguration = string.IsNullOrEmpty(configPath) ? null : sourceConfiguration.GetSection(configPath);
                    enabledPlugins.Add(new(pluginRef.Index ?? pluginIndex, pluginRef.Name, FindPluginType(assembly, pluginRef.Name), pluginConfiguration, pluginSource.ConfigFile));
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

            reportKeyOffset += pluginSource.PluginReferences.Count;
        }

        if (!options.Discover && DevProxyCommand.IsProxyCommand)
        {
            PluginOrderLint.LogWarnings(logger, enabledPlugins);
        }

        _ = services.AddSingleton<ISet<UrlToWatch>>(GetGloballyWatchedUrls(pluginSources));
        _ = services.AddSingleton<PluginInitializer>();

        // Expose each capability as a list of the plugins that have it, in
        // configuration order
        _ = services.AddSingleton<IEnumerable<IPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().OfType<IPlugin>().ToList());
        _ = services.AddSingleton<IEnumerable<IHttpPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().Select(PluginCapabilities.ForHost).OfType<IHttpPlugin>().ToList());
        _ = services.AddSingleton<IEnumerable<IOptionsPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().Select(PluginCapabilities.ForHost).OfType<IOptionsPlugin>().ToList());
        _ = services.AddSingleton<IEnumerable<ICommandsPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().Select(PluginCapabilities.ForHost).OfType<ICommandsPlugin>().ToList());
        _ = services.AddSingleton<IEnumerable<IStdioPlugin>>(sp =>
            sp.GetServices<IProxyPlugin>().OfType<IStdioPlugin>().Where(PluginCapabilities.HandlesStdio).ToList());

        return services;
    }

    // The proxy intercepts traffic based on one stacked list of URLs, in which
    // the first matching entry wins: the root config's URLs first, followed by
    // the URLs of each included config file, in the order of the includes.
    // Exclusions apply to all config files, so users resolve conflicts between
    // included config files by adding URLs to the root config file.
    private static HashSet<UrlToWatch> GetGloballyWatchedUrls(List<PluginSource> pluginSources) =>
        [.. pluginSources
            .OrderBy(s => s.ConfigFile is null ? 0 : 1)
            .SelectMany(s => s.WatchedUrls)];

    private static bool IsBuiltInPluginsPath(string pluginLocation)
    {
        var builtInPluginsLocation = Path.GetFullPath(ProxyUtils.ReplacePathTokens(PluginReference.BuiltInPluginsPath.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return string.Equals(pluginLocation, builtInPluginsLocation, comparison);
    }

    private static void RegisterPlugin(
        PluginReference pluginRef,
        string? configPath,
        HashSet<UrlToWatch> urlsToWatch,
        Assembly assembly,
        IConfiguration configuration,
        string? includedConfigFile,
        IServiceCollection services,
        ILogger logger,
        bool isStdioMode,
        string? reportKey,
        ProxyReloadState reloadState)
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

        var registration = reloadState.AddPlugin(pluginType,
            includedConfigFile,
            string.IsNullOrEmpty(configPath) ? null : configuration.GetSection(configPath),
            urlsToWatch);

        // Passed to plugins whose constructor accepts it: the plugin's inline
        // config or its configSection. If there's none, use a guid to create
        // an empty section.
        var configSection = configuration.GetSection(string.IsNullOrEmpty(configPath) ? Guid.NewGuid().ToString() : configPath);

        _ = services.AddSingleton(typeof(IProxyPlugin), sp =>
        {
            var plugin = CreatePlugin(sp, pluginType, includedConfigFile, urlsToWatch, configSection);
            if (plugin is IPlugin legacyPlugin)
            {
                PluginReloadIdentity.Instances.Add(legacyPlugin, registration.Identity);
            }
            AssignReportKey(plugin, reportKey);
            return plugin;
        });
        logger.LogDebug("Registered plugin {PluginName}.", pluginRef.Name);
    }

    private static void AssignReportKey(IProxyPlugin plugin, string? reportKey)
    {
        if (reportKey is not null && plugin is IReportKeyAssignable reportingPlugin)
        {
            reportingPlugin.AssignReportKey(reportKey);
        }
    }

    /// <summary>
    /// Returns, for each plugin reference, the key under which the plugin stores
    /// its report, or null to use the plugin's name. When the same plugin is
    /// enabled more than once, each instance gets its own key so that their
    /// reports don't overwrite each other: the plugin name followed by the
    /// config section, or by the instance number if the instances don't all
    /// have distinct config sections that are valid in file names.
    /// </summary>
    internal static string?[] GetReportKeys(IReadOnlyList<PluginReference> pluginReferences)
    {
        var reportKeys = new string?[pluginReferences.Count];
        var duplicates = pluginReferences
            .Select((pluginRef, index) => (pluginRef, index))
            .Where(p => p.pluginRef.Enabled)
            .GroupBy(p => p.pluginRef.Name, StringComparer.Ordinal)
            .Where(g => g.Count() > 1);

        foreach (var instances in duplicates)
        {
            var useConfigSections = instances.All(p => IsValidReportKeySuffix(p.pluginRef.ConfigSection)) &&
                instances.Select(p => p.pluginRef.ConfigSection).Distinct(StringComparer.OrdinalIgnoreCase).Count() == instances.Count();

            var instanceNumber = 0;
            foreach (var (pluginRef, index) in instances)
            {
                reportKeys[index] = useConfigSections ?
                    $"{pluginRef.Name}-{pluginRef.ConfigSection}" :
                    $"{pluginRef.Name}-{++instanceNumber}";
            }
        }

        return reportKeys;
    }

    // report keys are used in report file names
    private static bool IsValidReportKeySuffix(string? configSection) =>
        !string.IsNullOrWhiteSpace(configSection) &&
        configSection.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');

    internal static IProxyPlugin CreatePlugin(
        IServiceProvider serviceProvider,
        Type pluginType,
        string? includedConfigFile,
        ISet<UrlToWatch> urlsToWatch,
        IConfigurationSection configSection)
    {
        // Plugins from an included config file resolve relative paths and validate
        // their settings against the included config file rather than the root one.
        IProxyConfiguration? includedProxyConfiguration(IEnumerable<ParameterInfo> parameters) =>
            includedConfigFile is not null && parameters.Any(p => p.ParameterType == typeof(IProxyConfiguration))
                ? new IncludedProxyConfiguration(serviceProvider.GetRequiredService<IProxyConfiguration>(), includedConfigFile)
                : null;

        if (typeof(IPlugin).IsAssignableFrom(pluginType))
        {
            // Pass the same arguments as before the capability interfaces,
            // so that existing plugins resolve the same constructor
            List<object> arguments = IsConfigurablePlugin(pluginType, out _) ? [configSection, urlsToWatch] : [urlsToWatch];
            if (includedProxyConfiguration(pluginType.GetConstructors().SelectMany(c => c.GetParameters())) is { } proxyConfiguration)
            {
                arguments.Add(proxyConfiguration);
            }
            return (IProxyPlugin)ActivatorUtilities.CreateInstance(serviceProvider, pluginType, [.. arguments]);
        }

        // Bind each constructor parameter by its exact type, so that, for
        // example, an IConfiguration parameter gets the root configuration
        // from DI rather than the plugin's section
        var isService = serviceProvider.GetService<IServiceProviderIsService>();
        static object? serviceKey(ParameterInfo p) => p.GetCustomAttribute<FromKeyedServicesAttribute>()?.Key;
        bool isResolvableService(ParameterInfo p) => serviceKey(p) is { } key
            ? isService is IServiceProviderIsKeyedService isKeyedService
                ? isKeyedService.IsKeyedService(p.ParameterType, key)
                : getService(p) is not null
            : isService?.IsService(p.ParameterType) ?? getService(p) is not null;
        object? getService(ParameterInfo p) => serviceKey(p) is { } key
            ? (serviceProvider as IKeyedServiceProvider)?.GetKeyedService(p.ParameterType, key)
            : serviceProvider.GetService(p.ParameterType);
        object getRequiredService(ParameterInfo p) => serviceKey(p) is { } key
            ? serviceProvider.GetRequiredKeyedService(p.ParameterType, key)
            : serviceProvider.GetRequiredService(p.ParameterType);
        bool canResolve(ParameterInfo p) =>
            p.ParameterType == typeof(IConfigurationSection) ||
            p.ParameterType == typeof(ISet<UrlToWatch>) ||
            p.HasDefaultValue ||
            isResolvableService(p);
        var constructors = pluginType.GetConstructors();
        var constructor = constructors.FirstOrDefault(c => c.IsDefined(typeof(ActivatorUtilitiesConstructorAttribute), inherit: false)) ??
            constructors
                .Where(c => c.GetParameters().All(canResolve))
                .MaxBy(c => c.GetParameters().Length) ??
            throw new InvalidOperationException($"No constructor of plugin type {pluginType} can be resolved.");

        var parameters = constructor.GetParameters();
        var includedConfiguration = includedProxyConfiguration(parameters);
        var values = parameters.Select(p =>
            p.ParameterType == typeof(IConfigurationSection) ? configSection :
            p.ParameterType == typeof(ISet<UrlToWatch>) ? urlsToWatch :
            p.ParameterType == typeof(IProxyConfiguration) && includedConfiguration is not null ? includedConfiguration :
            getService(p) ??
                (p.HasDefaultValue ? p.DefaultValue : getRequiredService(p)));

        return (IProxyPlugin)constructor.Invoke(BindingFlags.DoNotWrapExceptions, binder: null, [.. values], culture: null);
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

        // Capability plugins that aren't IPlugin<TConfiguration> get their
        // configuration section when their constructor accepts it
        return !typeof(IPlugin).IsAssignableFrom(pluginType) &&
            pluginType.GetConstructors().Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(IConfigurationSection)));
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

    private static JsonElement? LoadRawConfig(string? configFile, ILogger logger)
    {
        if (string.IsNullOrEmpty(configFile))
        {
            return null;
        }

        try
        {
            var contents = File.ReadAllText(configFile);
            if (ProxyYaml.IsYamlFile(configFile))
            {
                contents = ProxyYaml.ConvertConfigYamlToJson(contents);
            }
            using var document = JsonDocument.Parse(contents, ProxyUtils.JsonDocumentOptions);
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or YamlDotNet.Core.YamlException)
        {
            logger.LogDebug(ex, "Couldn't read config file {ConfigFile} to check inline plugin config", configFile);
            return null;
        }
    }

    private sealed record PluginSource(
        List<PluginReference> PluginReferences,
        IConfiguration Configuration,
        string? ConfigFile,
        HashSet<UrlToWatch> DefaultUrlsToWatch,
        List<UrlToWatch> WatchedUrls);
}
