// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.CommandLine;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DevProxy.Abstractions.Plugins;

public abstract class BasePlugin(
    ILogger logger,
    ISet<UrlToWatch> urlsToWatch) : IPlugin, IDisposable, IStdioPlugin
{
    public bool Enabled { get; protected set; } = true;
    protected ILogger Logger { get; } = logger;
    protected ISet<UrlToWatch> UrlsToWatch { get; } = urlsToWatch;

    public abstract string Name { get; }

    public virtual Option[] GetOptions() => [];
    public virtual Command[] GetCommands() => [];

    public virtual Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual void OptionsLoaded(OptionsLoadedArgs e)
    {
    }

    // HTTP plugin methods
    public virtual Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual Task BeforeResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual Task AfterRequestLogAsync(RequestLogArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual Task MockRequestAsync(EventArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    // Stdio plugin methods
    public virtual Task BeforeStdinAsync(StdioRequestArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual Task AfterStdoutAsync(StdioResponseArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual Task AfterStderrAsync(StdioResponseArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual Task AfterStdioRequestLogAsync(StdioRequestLogArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public virtual Task AfterStdioRecordingStopAsync(StdioRecordingArgs e, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
    
    protected virtual void Dispose(bool disposing)
    {
        // Override in derived classes to dispose managed resources
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}

public abstract class BasePlugin<TConfiguration>(
    HttpClient httpClient,
    ILogger logger,
    ISet<UrlToWatch> urlsToWatch,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection pluginConfigurationSection) :
    BasePlugin(logger, urlsToWatch), IPlugin<TConfiguration> where TConfiguration : new()
{
#pragma warning disable CA2213 // HttpClient is injected from DI and should not be disposed by this class
    private readonly HttpClient _httpClient = httpClient;
#pragma warning restore CA2213

    protected IProxyConfiguration ProxyConfiguration { get; } = proxyConfiguration;

    [AllowNull]
    public TConfiguration Configuration
    {
        get
        {
            if (field is null)
            {
                if (!ConfigurationSection.Exists())
                {
                    field = new();
                }
                else
                {
                    field = ConfigurationSection.Get<TConfiguration>();
                }
            }

            return field!;
        }
    }
    public IConfigurationSection ConfigurationSection { get; } = pluginConfigurationSection;

    public virtual void Register(IServiceCollection services, TConfiguration configuration)
    {
    }

    public override async Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
    {
        await base.InitializeAsync(e, cancellationToken);

        var (IsValid, ValidationErrors) = await ValidatePluginConfigAsync(cancellationToken);
        if (!IsValid)
        {
            if (Logger.IsEnabled(LogLevel.Error))
            {
                var docsLink = DocsLinks.ForPlugin(GetType());
                if (docsLink is null)
                {
                    Logger.LogError("Plugin configuration validation failed with the following errors: {Errors}", string.Join(", ", ValidationErrors));
                }
                else
                {
                    Logger.LogError("Plugin configuration validation failed with the following errors: {Errors}. Docs: {DocsUrl}", string.Join(", ", ValidationErrors).TrimEnd('.'), docsLink);
                }
            }
        }
    }

    /// <summary>
    /// <para>Evaluates the <paramref name="key"/> array property.
    ///   If the property exists, the <paramref name="configuredList"/> value is used;
    ///   otherwise, the default <paramref name="defaultList"/> is applied.</para>
    /// <para>If the property is <i>null</i>, it is interpreted as an empty array (<i>[]</i>).</para>
    /// <para>Note: This is necessary because .NET configuration binding cannot differentiate between an empty array,
    ///   a null value, or a missing property in appsettings.json.
    ///   See at <see cref="https://github.com/dotnet/runtime/issues/58930"/>
    /// </para>
    /// </summary>
    /// <param name="key">The array property name</param>
    /// <param name="configuredList">The configured list of string values</param>
    /// <param name="defaultList">The default list of string values</param>
    /// <returns>Returns the result list of string values</returns>
    protected virtual IEnumerable<string>? GetConfigurationValue(string key, IEnumerable<string>? configuredList,
        IEnumerable<string>? defaultList = default)
    {
        ArgumentNullException.ThrowIfNull(key, nameof(key));

        var keyExists = ConfigurationSection.GetChildren().Any(f => string.Equals(key, f.Key, StringComparison.Ordinal));
        configuredList = configuredList?.Where(static p => !string.IsNullOrEmpty(p));
        return keyExists ? configuredList ?? [] : defaultList;
    }

    private async Task<(bool IsValid, IEnumerable<string> ValidationErrors)> ValidatePluginConfigAsync(CancellationToken cancellationToken)
    {
        if (!ProxyConfiguration.ValidateSchemas)
        {
            Logger.LogDebug("Schema validation is disabled");
            return (true, []);
        }

        try
        {
            var schemaUrl = ConfigurationSection.GetValue<string>("$schema");
            // inline config doesn't need $schema, because the plugin reference identifies the plugin
            if (string.IsNullOrWhiteSpace(schemaUrl) && IsInlinePluginConfiguration(ConfigurationSection.Path))
            {
                schemaUrl = ProxyUtils.GetBuiltInPluginSchemaUrl(GetType());
            }
            if (string.IsNullOrWhiteSpace(schemaUrl))
            {
                Logger.LogDebug("No schema URL found in configuration file");
                return (true, []);
            }
            schemaUrl = ProxyUtils.ResolveSchemaUrl(schemaUrl, ProxyConfiguration.ConfigFile);

            var configSectionName = ConfigurationSection.Path;
            var cacheKey = SchemaValidationCache.CreateKey(ProxyConfiguration.ConfigFile, schemaUrl, configSectionName);
            // read before the contents so that a change while validating isn't missed
            var fileVersion = SchemaValidationCache.GetFileVersion(ProxyConfiguration.ConfigFile);
            if (SchemaValidationCache.HasPassed(cacheKey, fileVersion))
            {
                ProxyUtils.ValidateSchemaVersion(schemaUrl, Logger);
                Logger.LogDebug("Configuration section {SectionName} hasn't changed since it passed schema validation. Skipping schema validation", configSectionName);
                return (true, []);
            }

            var configFile = await File.ReadAllTextAsync(ProxyConfiguration.ConfigFile, cancellationToken);
            if (ProxyYaml.IsYamlFile(ProxyConfiguration.ConfigFile))
            {
                configFile = ProxyYaml.ConvertConfigYamlToJson(configFile);
            }

            using var document = JsonDocument.Parse(configFile, ProxyUtils.JsonDocumentOptions);
            var root = document.RootElement;

            if (!root.TryGetConfigurationSection(configSectionName, out var configSection))
            {
                Logger.LogError("Configuration section {SectionName} not found in configuration file", configSectionName);
                return (false, [string.Format(CultureInfo.InvariantCulture, "Configuration section {0} not found in configuration file", configSectionName)]);
            }

            ProxyUtils.ValidateSchemaVersion(schemaUrl, Logger);
            var result = await ProxyUtils.ValidateConfigurationAgainstSchemaAsync(configSection.GetRawText(), schemaUrl, _httpClient, Logger, cancellationToken);
            // a pass without a schema isn't cached, so that the section is validated once the schema is available
            SchemaValidationCache.SetResult(cacheKey, fileVersion, result.Status == SchemaValidationStatus.Valid, result.PassLifetime);
            if (result.Status == SchemaValidationStatus.SchemaUnavailable)
            {
                if (Logger.IsEnabled(LogLevel.Warning))
                {
                    Logger.LogWarning("Skipping plugin configuration validation because the schema {SchemaUrl} could not be retrieved: {Error}", SchemaNetworkPolicy.RemoveUserInfo(schemaUrl), string.Join(", ", result.Errors));
                }
                return (true, []);
            }
            if (result.Status == SchemaValidationStatus.SchemaNotTrusted)
            {
                if (Logger.IsEnabled(LogLevel.Warning))
                {
                    Logger.LogWarning("Skipping plugin configuration validation: {Reason}", string.Join(", ", result.Errors));
                }
                return (true, []);
            }

            return (result.Status == SchemaValidationStatus.Valid, result.Errors);
        }
        catch (Exception ex)
        {
            return (false, [ex.Message]);
        }
    }

    // plugins:<index>:config
    private static bool IsInlinePluginConfiguration(string path)
    {
        var segments = path.Split(ConfigurationPath.KeyDelimiter);
        return segments.Length == 3 &&
            string.Equals(segments[0], "plugins", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(segments[1], NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
            string.Equals(segments[2], "config", StringComparison.OrdinalIgnoreCase);
    }
}