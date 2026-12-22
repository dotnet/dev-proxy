// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Commands;

namespace DevProxy.Proxy;

sealed class ConfigFileWatcher(
    DevProxyConfigOptions options,
    IProxyConfiguration proxyConfiguration,
    IConfigurationRoot configuration,
    IHostApplicationLifetime hostApplicationLifetime,
    ILogger<ConfigFileWatcher> logger) : IHostedService, IDisposable
{
    private readonly DevProxyConfigOptions _options = options;
    private readonly IProxyConfiguration _proxyConfiguration = proxyConfiguration;
    private readonly IConfigurationRoot _configuration = configuration;
    private readonly IHostApplicationLifetime _hostApplicationLifetime = hostApplicationLifetime;
    private readonly ILogger<ConfigFileWatcher> _logger = logger;
    private readonly Lock _reloadLock = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private DateTime _lastReloadTime = DateTime.MinValue;
    private static readonly TimeSpan _debounceInterval = TimeSpan.FromMilliseconds(500);
    // Matches how FileSystemWatcher compares file names on each platform
    private static readonly StringComparison _fileNameComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Indicates whether the application is restarting due to a configuration change.
    /// </summary>
    public static bool IsRestarting { get; private set; }

    /// <summary>
    /// Resets the restart flag. Called before each proxy run.
    /// </summary>
    public static void Reset() => IsRestarting = false;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_proxyConfiguration.NoWatch)
        {
            _logger.LogDebug("Configuration file watching is disabled");
            return Task.CompletedTask;
        }

        var configFilePath = _proxyConfiguration.ConfigFile;
        if (string.IsNullOrEmpty(configFilePath) || !File.Exists(configFilePath))
        {
            _logger.LogWarning("Configuration file not found, hot reload disabled");
            return Task.CompletedTask;
        }

        WatchFile(configFilePath);

        // Changes to included config files also require a restart, except in
        // discovery mode, which ignores them
        if (!_options.Discover && ConfigComposition.HasIncludes(_configuration))
        {
            try
            {
                foreach (var includedFile in ConfigComposition.GetIncludePaths(_configuration, configFilePath))
                {
                    WatchFile(includedFile);
                }
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning("Unable to watch included configuration files: {Error}", ex.Message);
            }
        }

        return Task.CompletedTask;
    }

    private void OnConfigFileRenamed(object sender, RenamedEventArgs e)
    {
        // Renaming the config file away (e.g. to a backup) doesn't change the config
        if (sender is not FileSystemWatcher watcher ||
            !string.Equals(Path.GetFileName(e.FullPath), watcher.Filter, _fileNameComparison))
        {
            return;
        }

        OnConfigFileChanged(sender, e);
    }

    private void OnConfigFileChanged(object sender, FileSystemEventArgs e)
    {
        // Debounce multiple rapid file system events, which can arrive on different
        // threads, e.g. Created and Changed for a single save
        lock (_reloadLock)
        {
            var now = DateTime.UtcNow;
            if (now - _lastReloadTime < _debounceInterval)
            {
                return;
            }
            _lastReloadTime = now;
        }

        try
        {
            _logger.LogInformation("Configuration file changed. Restarting proxy...");
            IsRestarting = true;
            _hostApplicationLifetime.StopApplication();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while handling configuration file change. Restart has not been initiated.");
            IsRestarting = false;
        }
    }

    private void WatchFile(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        var fileName = Path.GetFileName(filePath);

        if (string.IsNullOrEmpty(directory))
        {
            _logger.LogWarning("Could not determine the directory of configuration file {ConfigFile}, hot reload disabled for it", filePath);
            return;
        }

        var watcher = new FileSystemWatcher(directory, fileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };

        watcher.Changed += OnConfigFileChanged;
        // Editors that save atomically write a temp file and then rename it over
        // the config file, which raises Created or Renamed instead of Changed
        watcher.Created += OnConfigFileChanged;
        watcher.Renamed += OnConfigFileRenamed;
        watcher.EnableRaisingEvents = true;
        _watchers.Add(watcher);

        _logger.LogDebug("Watching configuration file for changes: {ConfigFile}", filePath);
    }

    private void DisposeWatcher()
    {
        foreach (var watcher in _watchers)
        {
            watcher.Dispose();
        }
        _watchers.Clear();
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeWatcher();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        DisposeWatcher();
    }
}
