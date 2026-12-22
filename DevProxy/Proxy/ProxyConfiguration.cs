// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Commands;
using System.Text.Json.Serialization;

namespace DevProxy.Proxy;

sealed class ProxyConfiguration : IProxyConfiguration, IProcessTreeProxyConfiguration, IReportsProxyConfiguration
{
    internal const int DefaultApiPort = 8897;
    internal const int DefaultPort = 8000;
    internal const string DefaultIPAddress = "127.0.0.1";

    private readonly IConfigurationRoot _configurationRoot;

    public int ApiPort { get; set; } = DefaultApiPort;
    public string ApiIpAddress { get; set; } = DefaultIPAddress;
    public bool AsSystemProxy { get; set; } = true;
    private bool configFileResolved;
    private string configFile = string.Empty;
    public string ConfigFile
    {
        get
        {
            if (configFileResolved)
            {
                return configFile;
            }
            configFile = GetConfigFilePath(_configurationRoot);
            configFileResolved = true;
            return configFile;
        }
    }
    public Dictionary<string, string> Env { get; set; } = [];
    public IEnumerable<MockRequestHeader>? FilterByHeaders { get; set; }
    public string? IPAddress { get; set; } = DefaultIPAddress;
    public bool InstallCert { get; set; } = true;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public OutputFormat Output { get; set; } = OutputFormat.Text;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public LogLevel LogLevel { get; set; } = LogLevel.Information;
    public bool NoFirstRun { get; set; }
    public bool NoWatch { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ReleaseType NewVersionNotification { get; set; } = ReleaseType.Stable;
    public int Port { get; set; } = DefaultPort;
    public bool Record { get; set; }
    public string? ReportsFolder { get; set; }
    public bool ShowSkipMessages { get; set; } = true;
    public bool ShowTimestamps { get; set; } = true;
    public long? TimeoutSeconds { get; set; }
    // the domains from which Dev Proxy downloads schemas, in addition to its own schemas
    public List<string> TrustedSchemaDomains { get; set; } = [];
    internal List<string> UrlsToWatch { get; set; } = [];
    public bool ValidateSchemas { get; set; } = true;
    public IEnumerable<int> WatchPids { get; set; } = [];
    public IEnumerable<string> WatchProcessNames { get; set; } = [];
    public bool WatchProcessTree { get; set; }

    // True when the value wasn't set in the config file and was turned off
    // because Dev Proxy is running unattended (in CI or without a terminal).
    internal bool AsSystemProxyDefaultedForUnattended { get; private set; }
    internal bool InstallCertDefaultedForUnattended { get; private set; }

    internal static bool IsCi => Environment.GetEnvironmentVariable("CI") is not null;

    // Whether the user started Dev Proxy without a terminal (by a script or an
    // agent with stdin redirected) or in CI. The detached daemon's stdin is
    // always redirected, so it relies on what the launcher saw instead.
    internal static bool IsUnattended => GetIsUnattended(
        IsCi, DevProxyCommand.IsInternalDaemon, DevProxyCommand.IsInternalUnattended, Console.IsInputRedirected);

    internal static bool GetIsUnattended(bool isCi, bool isInternalDaemon, bool launcherWasUnattended, bool isInputRedirected) =>
        isCi || (isInternalDaemon ? launcherWasUnattended : isInputRedirected);

    public ProxyConfiguration(IConfigurationRoot configurationRoot) : this(configurationRoot, IsUnattended)
    {
    }

    internal ProxyConfiguration(IConfigurationRoot configurationRoot, bool isUnattended)
    {
        _configurationRoot = configurationRoot;
        _configurationRoot.Bind(this);
        ReportsFolder = ResolveReportsFolder(ReportsFolder, _configurationRoot);
        if (isUnattended)
        {
            ApplyUnattendedDefaults(_configurationRoot);
        }
    }

    // When unattended, don't change machine-wide state (system proxy, trusted
    // root certificates) unless the config file explicitly asks for it.
    private void ApplyUnattendedDefaults(IConfiguration configuration)
    {
        if (configuration[nameof(AsSystemProxy)] is null)
        {
            AsSystemProxy = false;
            AsSystemProxyDefaultedForUnattended = true;
        }
        if (configuration[nameof(InstallCert)] is null)
        {
            InstallCert = false;
            InstallCertDefaultedForUnattended = true;
        }
    }

    // reportsFolder from the config file is relative to the config file
    internal static string? ResolveReportsFolder(string? reportsFolder, IConfigurationRoot configurationRoot)
    {
        if (string.IsNullOrWhiteSpace(reportsFolder))
        {
            return null;
        }

        string? configFilePath = null;
        try
        {
            configFilePath = GetConfigFilePath(configurationRoot);
        }
        catch (InvalidOperationException)
        {
        }

        return configFilePath is null
            ? Path.GetFullPath(ProxyUtils.ReplacePathTokens(reportsFolder))
            : ProxyUtils.GetFullPath(reportsFolder, configFilePath);
    }

    internal static string GetConfigFilePath(IConfigurationRoot configurationRoot)
    {
        if (configurationRoot.Providers.FirstOrDefault(p => p is FileConfigurationProvider) is not FileConfigurationProvider provider)
        {
            throw new InvalidOperationException("Unable to resolve config file path.");
        }

        var fileInfo = provider.Source.FileProvider!.GetFileInfo(provider.Source.Path!);
        return fileInfo.PhysicalPath!;
    }
}