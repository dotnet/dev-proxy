// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Commands;
using DevProxy.Proxy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DevProxy.Tests;

public sealed class ConfigFileWatcherTests : IDisposable
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(1.5);

    private readonly string _directory;
    private readonly string _configPath;
    private readonly RecordingLifetime _lifetime = new();
    private readonly ConfigFileWatcher _watcher;

    public ConfigFileWatcherTests()
    {
        _directory = Directory.CreateTempSubdirectory("devproxy-watcher-").FullName;
        _configPath = Path.Combine(_directory, "devproxyrc.json");
        File.WriteAllText(_configPath, """{ "include": ["mocks.json"] }""");
        File.WriteAllText(Path.Combine(_directory, "mocks.json"), "{}");
        _watcher = new(
            new DevProxyConfigOptions(),
            new FakeProxyConfiguration { ConfigFile = _configPath },
            new ConfigurationBuilder().AddJsonFile(_configPath).Build(),
            _lifetime,
            new RecordingLogger<ConfigFileWatcher>());
    }

    [Theory]
    [InlineData("devproxyrc.json")]
    [InlineData("mocks.json")]
    public async Task StartAsync_TempFileRenamedOverConfig_RestartsOnce(string fileName)
    {
        await _watcher.StartAsync(CancellationToken.None);
        var tempPath = Path.Combine(_directory, fileName + ".tmp");
        await File.WriteAllTextAsync(tempPath, """{ "port": 8001 }""");

        File.Move(tempPath, Path.Combine(_directory, fileName), overwrite: true);

        await _lifetime.Stopped.Task.WaitAsync(EventTimeout);
        await Task.Delay(QuietPeriod);
        Assert.Equal(1, _lifetime.StopCount);
        Assert.True(ConfigFileWatcher.IsRestarting);
    }

    public void Dispose()
    {
        _watcher.Dispose();
        ConfigFileWatcher.Reset();
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class RecordingLifetime : IHostApplicationLifetime
    {
        private int _stopCount;

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCount => Volatile.Read(ref _stopCount);
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
            _ = Interlocked.Increment(ref _stopCount);
            _ = Stopped.TrySetResult();
        }
    }
}
