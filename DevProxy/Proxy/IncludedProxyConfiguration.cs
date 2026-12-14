// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Proxy;

namespace DevProxy.Proxy;

/// <summary>
/// Proxy configuration for plugins defined in a config file included by the
/// root config file. It's the same as the root proxy configuration except that
/// <see cref="ConfigFile"/> points to the included config file so that plugins
/// resolve relative paths and validate their settings against the file that
/// defines them.
/// </summary>
sealed class IncludedProxyConfiguration(IProxyConfiguration proxyConfiguration, string configFile) :
    IProxyConfiguration, IProcessTreeProxyConfiguration, IReportsProxyConfiguration
{
    private readonly IProxyConfiguration _proxyConfiguration = proxyConfiguration;

    public string ConfigFile { get; } = configFile;

    public int ApiPort { get => _proxyConfiguration.ApiPort; set => _proxyConfiguration.ApiPort = value; }
    public string ApiIpAddress { get => _proxyConfiguration.ApiIpAddress; set => _proxyConfiguration.ApiIpAddress = value; }
    public bool AsSystemProxy { get => _proxyConfiguration.AsSystemProxy; set => _proxyConfiguration.AsSystemProxy = value; }
    public Dictionary<string, string> Env { get => _proxyConfiguration.Env; set => _proxyConfiguration.Env = value; }
    public IEnumerable<MockRequestHeader>? FilterByHeaders => _proxyConfiguration.FilterByHeaders;
    public bool InstallCert { get => _proxyConfiguration.InstallCert; set => _proxyConfiguration.InstallCert = value; }
    public string? IPAddress { get => _proxyConfiguration.IPAddress; set => _proxyConfiguration.IPAddress = value; }
    public OutputFormat Output { get => _proxyConfiguration.Output; set => _proxyConfiguration.Output = value; }
    public LogLevel LogLevel => _proxyConfiguration.LogLevel;
    public ReleaseType NewVersionNotification => _proxyConfiguration.NewVersionNotification;
    public bool NoFirstRun { get => _proxyConfiguration.NoFirstRun; set => _proxyConfiguration.NoFirstRun = value; }
    public bool NoWatch { get => _proxyConfiguration.NoWatch; set => _proxyConfiguration.NoWatch = value; }
    public int Port { get => _proxyConfiguration.Port; set => _proxyConfiguration.Port = value; }
    public bool Record { get => _proxyConfiguration.Record; set => _proxyConfiguration.Record = value; }
    public bool ShowTimestamps => _proxyConfiguration.ShowTimestamps;
    public long? TimeoutSeconds { get => _proxyConfiguration.TimeoutSeconds; set => _proxyConfiguration.TimeoutSeconds = value; }
    public bool ValidateSchemas => _proxyConfiguration.ValidateSchemas;
    public IEnumerable<int> WatchPids { get => _proxyConfiguration.WatchPids; set => _proxyConfiguration.WatchPids = value; }
    public IEnumerable<string> WatchProcessNames { get => _proxyConfiguration.WatchProcessNames; set => _proxyConfiguration.WatchProcessNames = value; }

    public bool WatchProcessTree
    {
        get => _proxyConfiguration is IProcessTreeProxyConfiguration processTree && processTree.WatchProcessTree;
        set
        {
            if (_proxyConfiguration is IProcessTreeProxyConfiguration processTree)
            {
                processTree.WatchProcessTree = value;
            }
        }
    }

    public string? ReportsFolder
    {
        get => (_proxyConfiguration as IReportsProxyConfiguration)?.ReportsFolder;
        set
        {
            if (_proxyConfiguration is IReportsProxyConfiguration reports)
            {
                reports.ReportsFolder = value;
            }
        }
    }
}
