// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using DevProxy.Proxy;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DevProxy.State;

/// <summary>
/// Manages per-instance state files for detached Dev Proxy instances.
/// Each instance stores its state in a separate file keyed by PID
/// (e.g. state-1234.json) to avoid cross-instance interference.
/// </summary>
internal static class StateManager
{
    private const string LegacyStateFileName = "state.json";
    private const string StateFilePrefix = "state-";
    private const string StateFileExtension = ".json";
    private const string LogsFolderName = "logs";
    private const string ProxyConfigurationFolderName = "dev-proxy";

    private static readonly string _configFolder = ResolveConfigFolder();

    // Some platforms (e.g. Linux) derive the process start time from the boot
    // time, which can yield slightly different values between reads.
    private static readonly TimeSpan _startTimeTolerance = TimeSpan.FromSeconds(1);
    // How long a stopped instance's run summary stays readable for stop callers
    internal static readonly TimeSpan RunSummaryRetention = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// Gets the path to the Dev Proxy configuration folder, retained from the inherited environment.
    /// On macOS: ~/Library/Application Support/dev-proxy/
    /// On Linux: ~/.config/dev-proxy/ (or $XDG_CONFIG_HOME/dev-proxy/)
    /// On Windows: %LocalAppData%\dev-proxy\
    /// </summary>
    public static string GetConfigFolder() => _configFolder;

    private static string ResolveConfigFolder()
    {
        string basePath;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Use LocalApplicationData on Windows for consistency with CertificateDiskCache
            basePath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }
        else
        {
            // Use ApplicationData on macOS/Linux (~/.config)
            basePath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }

        return Path.Combine(basePath, ProxyConfigurationFolderName);
    }

    /// <summary>
    /// Gets the per-instance state file path for the given PID.
    /// </summary>
    public static string GetInstanceStateFilePath(int pid)
    {
        return Path.Combine(GetConfigFolder(), $"{StateFilePrefix}{pid}{StateFileExtension}");
    }

    /// <summary>
    /// Gets the path of the file where a detached instance stores its final
    /// run summary when it exits, so that <c>devproxy stop</c> can report it.
    /// </summary>
    public static string GetRunSummaryFilePath(int pid)
    {
        return Path.Combine(GetConfigFolder(), $"run-summary-{pid}{StateFileExtension}");
    }

    /// <summary>
    /// Stores the final run summary of the current process.
    /// </summary>
    public static Task StoreRunSummaryAsync(RunSummary summary, CancellationToken cancellationToken = default)
    {
        PrivateFiles.EnsureDirectory(GetConfigFolder());
        var stored = new StoredRunSummary(GetCurrentProcessStartTime(), summary);
        return PrivateFiles.WriteAllTextAsync(
            GetRunSummaryFilePath(Environment.ProcessId),
            JsonSerializer.Serialize(stored, ProxyUtils.JsonSerializerOptions),
            cancellationToken);
    }

    /// <summary>
    /// Reads the final run summary that the instance described by
    /// <paramref name="state"/> stored when it exited. Returns <c>null</c> when
    /// there's none or when it belongs to another process that had the same PID.
    /// The file is kept so that concurrent stop callers report the same result;
    /// <see cref="LoadAllStatesAsync"/> sweeps it once it's stale.
    /// </summary>
    public static async Task<RunSummary?> ReadRunSummaryAsync(ProxyInstanceState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        var path = GetRunSummaryFilePath(state.Pid);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            var json = await File.ReadAllTextAsync(path, cancellationToken);
            var stored = JsonSerializer.Deserialize<StoredRunSummary>(json, ProxyUtils.JsonSerializerOptions);
            return stored is not null && IsSameStartTime(stored.ProcessStartTime, state.ProcessStartTime) ? stored.Summary : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // Run summaries of instances that exited more than RunSummaryRetention ago
    internal static void DeleteStaleRunSummaries(string configFolder)
    {
        foreach (var summaryFile in Directory.GetFiles(configFolder, $"run-summary-*{StateFileExtension}"))
        {
            if (int.TryParse(Path.GetFileNameWithoutExtension(summaryFile).AsSpan("run-summary-".Length), out var pid) &&
                !IsProcessRunning(pid) &&
                DateTime.UtcNow - File.GetLastWriteTimeUtc(summaryFile) > RunSummaryRetention)
            {
                DeleteFile(summaryFile);
            }
        }
    }

    // Start times sampled at different moments can differ slightly, for example on Linux
    private static bool IsSameStartTime(DateTimeOffset? stored, DateTimeOffset? recorded) =>
        stored is { } s && recorded is { } r
            ? (s - r).Duration() <= _startTimeTolerance
            : stored is null && recorded is null;

    private sealed record StoredRunSummary(DateTimeOffset? ProcessStartTime, RunSummary Summary);

    /// <summary>
    /// Deletes the final run summary stored for the given PID, if any.
    /// </summary>
    public static void DeleteRunSummary(int pid) => DeleteFile(GetRunSummaryFilePath(pid));

    /// <summary>
    /// Gets the path to the legacy single state file (for backward compatibility).
    /// </summary>
    public static string GetStateFilePath()
    {
        return Path.Combine(GetConfigFolder(), LegacyStateFileName);
    }

    /// <summary>
    /// Gets the path to the logs folder.
    /// </summary>
    public static string GetLogsFolder()
    {
        return Path.Combine(GetConfigFolder(), LogsFolderName);
    }

    /// <summary>
    /// Generates a log file path for a new detached instance.
    /// </summary>
    public static string GenerateLogFilePath()
    {
        var logsFolder = GetLogsFolder();
        var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd-HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
        var pid = Environment.ProcessId;
        return Path.Combine(logsFolder, $"devproxy-{pid}-{timestamp}.log");
    }

    /// <summary>
    /// Saves the state of a running detached instance to a per-PID state file.
    /// </summary>
    public static Task SaveStateAsync(ProxyInstanceState state, CancellationToken cancellationToken = default)
    {
        var stateFilePath = GetInstanceStateFilePath(state.Pid);

        var json = JsonSerializer.Serialize(state, _jsonOptions);
        return PrivateFiles.WriteAllTextAsync(stateFilePath, json, cancellationToken);
    }

    /// <summary>
    /// Loads the primary running instance's state.
    /// Prefers the system-proxy instance, then falls back to the most recently
    /// started instance. Returns null if no live instance is found.
    /// </summary>
    public static async Task<ProxyInstanceState?> LoadStateAsync(CancellationToken cancellationToken = default)
    {
        var states = await LoadAllStatesAsync(cancellationToken);
        return SelectPrimaryState(states);
    }

    /// <summary>
    /// Selects the primary instance from the given states.
    /// Prefers the system-proxy instance, then the most recently started instance.
    /// </summary>
    public static ProxyInstanceState? SelectPrimaryState(IEnumerable<ProxyInstanceState> states)
    {
        return states
            .OrderByDescending(s => s.AsSystemProxy ? 1 : 0)
            .ThenByDescending(s => s.StartedAt)
            .FirstOrDefault();
    }

    /// <summary>
    /// Loads the state of a specific instance by PID.
    /// Returns null if no state file exists or the process is no longer running.
    /// </summary>
    public static Task<ProxyInstanceState?> LoadStateByPidAsync(int pid, CancellationToken cancellationToken = default)
    {
        return LoadStateFromFileAsync(GetInstanceStateFilePath(pid), cancellationToken);
    }

    /// <summary>
    /// Loads all live detached instance states, cleaning up stale state files except
    /// system-proxy recovery records, which reconciliation removes after recovery.
    /// Also checks the legacy state.json for backward compatibility.
    /// </summary>
    public static async Task<List<ProxyInstanceState>> LoadAllStatesAsync(CancellationToken cancellationToken = default)
    {
        var configFolder = GetConfigFolder();
        if (!Directory.Exists(configFolder))
        {
            return [];
        }

        var states = new List<ProxyInstanceState>();
        var seenPids = new HashSet<int>();

        var credentialsFolder = Path.Combine(configFolder, "credentials");
        if (Directory.Exists(credentialsFolder))
        {
            foreach (var credentialFile in Directory.GetFiles(credentialsFolder, "api-*.token"))
            {
                if (int.TryParse(Path.GetFileNameWithoutExtension(credentialFile).AsSpan(4), out var pid) &&
                    !IsProcessRunning(pid))
                {
                    DeleteFile(credentialFile);
                }
            }
        }

        DeleteStaleRunSummaries(configFolder);

        // Check per-instance state files
        var stateFiles = Directory.GetFiles(configFolder, $"{StateFilePrefix}*{StateFileExtension}");
        foreach (var filePath in stateFiles)
        {
            var state = await LoadStateFromFileAsync(filePath, cancellationToken);
            if (state is not null && seenPids.Add(state.Pid))
            {
                states.Add(state);
            }
        }

        // Also check legacy state file for backward compatibility
        var legacyPath = GetStateFilePath();
        if (File.Exists(legacyPath))
        {
            var legacyState = await LoadStateFromFileAsync(legacyPath, cancellationToken);
            if (legacyState is not null && seenPids.Add(legacyState.Pid))
            {
                states.Add(legacyState);
            }
        }

        return states;
    }

    /// <summary>
    /// Finds a running detached instance that owns the system proxy.
    /// Returns null if no system-proxy instance is running.
    /// </summary>
    public static async Task<ProxyInstanceState?> FindSystemProxyInstanceAsync(CancellationToken cancellationToken = default)
    {
        var states = await LoadRunningStatesAsync(cancellationToken);
        return states.Find(s => s.AsSystemProxy && IsInstanceAlive(s));
    }

    /// <summary>
    /// Loads states of running instances without deleting any state or credential
    /// files, so it's safe for diagnostics that run before orphaned system-proxy
    /// registrations have been reconciled.
    /// </summary>
    public static async Task<List<ProxyInstanceState>> LoadRunningStatesAsync(CancellationToken cancellationToken = default)
    {
        var configFolder = GetConfigFolder();
        if (!Directory.Exists(configFolder))
        {
            return [];
        }

        var states = new List<ProxyInstanceState>();
        var seenPids = new HashSet<int>();

        var stateFiles = Directory.GetFiles(configFolder, $"{StateFilePrefix}*{StateFileExtension}");
        var legacyPath = GetStateFilePath();
        var paths = File.Exists(legacyPath) ? [.. stateFiles, legacyPath] : stateFiles;

        foreach (var filePath in paths)
        {
            var state = await ReadStateFromFileAsync(filePath, cancellationToken);
            if (state is not null &&
                IsProcessRunning(state.Pid) &&
                seenPids.Add(state.Pid))
            {
                states.Add(state);
            }
        }

        return states;
    }

    /// <summary>
    /// Finds state records left behind by instances that registered as the
    /// system proxy but whose process is no longer alive (e.g. crashed or killed
    /// before running cleanup). These represent orphaned system-proxy
    /// registrations that outlived the process and should be reconciled by
    /// restoring the OS proxy.
    /// The state files are left in place so the caller can remove them (via
    /// <see cref="DeleteStateAsync(ProxyInstanceState, CancellationToken)"/>) only after the
    /// system proxy has been restored.
    /// </summary>
    public static async Task<List<ProxyInstanceState>> GetOrphanedSystemProxyStatesAsync(CancellationToken cancellationToken = default)
    {
        var configFolder = GetConfigFolder();
        if (!Directory.Exists(configFolder))
        {
            return [];
        }

        var orphaned = new List<ProxyInstanceState>();
        // Dedupe by identity, not PID: the per-PID and legacy records can describe different
        // processes with the same PID, and each must be retired after the proxy is restored.
        var seen = new HashSet<(int, DateTimeOffset?)>();

        var stateFiles = Directory.GetFiles(configFolder, $"{StateFilePrefix}*{StateFileExtension}");
        var legacyPath = GetStateFilePath();
        var paths = File.Exists(legacyPath) ? [.. stateFiles, legacyPath] : stateFiles;

        foreach (var filePath in paths)
        {
            var state = await ReadStateFromFileAsync(filePath, cancellationToken);
            if (state is not null &&
                state.AsSystemProxy &&
                !IsInstanceAlive(state) &&
                seen.Add((state.Pid, state.ProcessStartTime)))
            {
                orphaned.Add(state);
            }
        }

        return orphaned;
    }

    /// <summary>
    /// Loads every state record that claims the system proxy, whether its process is alive
    /// or not, without pruning any files. Unlike the other loaders, a record that exists but
    /// can't be read (e.g. it's locked) throws instead of being skipped: retiring the
    /// registrations after restoring the system proxy must not miss one, or it could later
    /// change the restored settings again.
    /// </summary>
    public static async Task<List<ProxyInstanceState>> LoadSystemProxyRegistrationsAsync(CancellationToken cancellationToken = default)
    {
        var configFolder = GetConfigFolder();
        if (!Directory.Exists(configFolder))
        {
            return [];
        }

        var registrations = new List<ProxyInstanceState>();
        var seen = new HashSet<(int, DateTimeOffset?)>();

        var stateFiles = Directory.GetFiles(configFolder, $"{StateFilePrefix}*{StateFileExtension}");
        var legacyPath = GetStateFilePath();
        var paths = File.Exists(legacyPath) ? [.. stateFiles, legacyPath] : stateFiles;

        foreach (var filePath in paths)
        {
            var state = await ReadStateFromFileAsync(filePath, cancellationToken, propagateReadFailures: true);
            if (state is { AsSystemProxy: true } &&
                seen.Add((state.Pid, state.ProcessStartTime)))
            {
                registrations.Add(state);
            }
        }

        return registrations;
    }

    /// <summary>
    /// Deletes the state file for a specific PID.
    /// Also cleans up the legacy state file if it belongs to this PID.
    /// </summary>
    public static async Task DeleteStateAsync(int pid, CancellationToken cancellationToken = default)
    {
        DeleteFile(GetInstanceStateFilePath(pid));
        if (pid == Environment.ProcessId)
        {
            DeleteFile(ApiSecurity.GetTokenFilePath(pid));
        }
        else
        {
            DeleteTokenIfProcessGone(pid);
        }

        // Also clean up legacy state file if it belongs to this PID
        var legacyPath = GetStateFilePath();
        try
        {
            if (File.Exists(legacyPath))
            {
                var json = await File.ReadAllTextAsync(legacyPath, cancellationToken);
                var state = JsonSerializer.Deserialize<ProxyInstanceState>(json);
                if (state?.Pid == pid)
                {
                    DeleteFile(legacyPath);
                }
            }
        }
        catch (JsonException)
        {
            // Ignore corrupt legacy file
        }
        catch (IOException)
        {
            // Ignore I/O errors
        }
    }

    /// <summary>
    /// Deletes the state record of the given instance. The on-disk record is
    /// re-read and only removed if it still describes the same instance, so a
    /// newer instance that reused the PID and published its own state keeps it.
    /// </summary>
    public static async Task DeleteStateAsync(ProxyInstanceState state, CancellationToken cancellationToken = default)
    {
        await DeleteStateFileIfMatchesAsync(GetInstanceStateFilePath(state.Pid), state, cancellationToken);
        await DeleteStateFileIfMatchesAsync(GetStateFilePath(), state, cancellationToken);
        DeleteTokenIfProcessGone(state.Pid);
    }

    /// <summary>
    /// Removes the state record of a dead instance whose system-proxy registration was
    /// reconciled. Like <see cref="DeleteStateAsync(ProxyInstanceState, CancellationToken)"/>,
    /// only removes records that still describe the same instance, but propagates failures:
    /// a surviving record would make the next start restore the system proxy again.
    /// </summary>
    public static async Task RetireOrphanedStateAsync(ProxyInstanceState state, CancellationToken cancellationToken = default)
    {
        await DeleteStateFileIfMatchesAsync(GetInstanceStateFilePath(state.Pid), state, cancellationToken, throwOnFailure: true);
        await DeleteStateFileIfMatchesAsync(GetStateFilePath(), state, cancellationToken, throwOnFailure: true);
        DeleteTokenIfProcessGone(state.Pid);
    }

    /// <summary>
    /// Records that the given instance no longer owns the system proxy, so stopping it or
    /// recovering after it crashes doesn't change the OS proxy settings. The on-disk record
    /// is re-read and only updated if it still describes the same instance, so a newer
    /// instance that reused the PID keeps its own record. Throws if a record exists but
    /// can't be read, so the caller doesn't assume the flag was cleared.
    /// </summary>
    public static async Task ClearSystemProxyFlagAsync(ProxyInstanceState expected, CancellationToken cancellationToken = default)
    {
        foreach (var filePath in new[] { GetInstanceStateFilePath(expected.Pid), GetStateFilePath() })
        {
            var current = await ReadStateFromFileAsync(filePath, cancellationToken, propagateReadFailures: true);
            if (current is { AsSystemProxy: true } &&
                current.Pid == expected.Pid &&
                current.ProcessStartTime == expected.ProcessStartTime)
            {
                current.AsSystemProxy = false;
                var json = JsonSerializer.Serialize(current, _jsonOptions);
                await PrivateFiles.WriteAllTextAsync(filePath, json, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Deletes the state file for the current process.
    /// </summary>
    public static Task DeleteStateAsync(CancellationToken cancellationToken = default)
    {
        return DeleteStateAsync(Environment.ProcessId, cancellationToken);
    }

    /// <summary>
    /// Checks if a detached instance is already running.
    /// </summary>
    public static async Task<bool> IsInstanceRunningAsync(CancellationToken cancellationToken = default)
    {
        var state = await LoadStateAsync(cancellationToken);
        return state is not null;
    }

    /// <summary>
    /// Gets the start time (UTC) of the current process, or null if it can't be determined.
    /// </summary>
    public static DateTimeOffset? GetCurrentProcessStartTime()
    {
        using var process = Process.GetCurrentProcess();
        return GetProcessStartTime(process);
    }

    /// <summary>
    /// Checks whether the instance described by <paramref name="state"/> is still running.
    /// Besides the PID, compares the recorded process start time (when available)
    /// so that a PID recycled by the OS for an unrelated process isn't mistaken
    /// for the original instance.
    /// </summary>
    internal static bool IsInstanceAlive(ProxyInstanceState state)
    {
        try
        {
            using var process = Process.GetProcessById(state.Pid);
            return !process.HasExited && IsSameProcess(process, state);
        }
        catch (ArgumentException)
        {
            // Process doesn't exist
            return false;
        }
        catch (InvalidOperationException)
        {
            // Process has exited
            return false;
        }
    }

    /// <summary>
    /// Checks whether <paramref name="process"/> is the process recorded in
    /// <paramref name="state"/>, by comparing start times. Returns true when the
    /// state has no recorded start time (written by an older version) or the
    /// process start time can't be read, preserving PID-only behavior.
    /// </summary>
    internal static bool IsSameProcess(Process process, ProxyInstanceState state) =>
        VerifyProcessIdentity(process, state) != ProcessIdentity.Mismatch;

    /// <summary>
    /// Compares <paramref name="process"/> against the identity recorded in
    /// <paramref name="state"/>.
    /// </summary>
    internal static ProcessIdentity VerifyProcessIdentity(Process process, ProxyInstanceState state)
    {
        if (state.ProcessStartTime is not { } recorded)
        {
            return ProcessIdentity.NotRecorded;
        }

        var actual = GetProcessStartTime(process);
        if (actual is null)
        {
            return ProcessIdentity.Unverifiable;
        }

        return (actual.Value - recorded).Duration() <= _startTimeTolerance
            ? ProcessIdentity.Match
            : ProcessIdentity.Mismatch;
    }

    private static DateTimeOffset? GetProcessStartTime(Process process)
    {
        try
        {
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Checks if a process with the given PID is running.
    /// </summary>
    internal static bool IsProcessRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            // Process doesn't exist
            return false;
        }
        catch (InvalidOperationException)
        {
            // Process has exited
            return false;
        }
    }

    /// <summary>
    /// Loads a state from a specific file path.
    /// Returns null if the file doesn't exist, can't be parsed,
    /// or refers to a process that's no longer running.
    /// Cleans up the file if the process is stale.
    /// </summary>
    private static async Task<ProxyInstanceState?> LoadStateFromFileAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        var state = await ReadStateFromFileAsync(filePath, cancellationToken);
        if (state is null)
        {
            return null;
        }

        // Verify the process is still running and wasn't replaced by
        // an unrelated process that reused the PID
        if (!IsInstanceAlive(state))
        {
            // Only successful system-proxy reconciliation may remove its recovery
            // record. Diagnostics and failed recovery must leave it available to retry.
            if (state.AsSystemProxy)
            {
                return null;
            }

            // Clean up stale state file
            await DeleteStateFileIfMatchesAsync(filePath, state, cancellationToken);
            DeleteTokenIfProcessGone(state.Pid);
            return null;
        }

        return state;
    }

    /// <summary>
    /// Reads and deserializes a state file without verifying process liveness or
    /// pruning stale files. Returns null if the file doesn't exist or can't be
    /// parsed. Use this when the caller needs to inspect records of processes that
    /// may no longer be alive (e.g. crash recovery). With <paramref name="propagateReadFailures"/>,
    /// a file that exists but can't be read throws instead of returning null; unparsable
    /// content still returns null, because it can't become readable later.
    /// </summary>
    private static async Task<ProxyInstanceState?> ReadStateFromFileAsync(
        string filePath,
        CancellationToken cancellationToken,
        bool propagateReadFailures = false)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(filePath, cancellationToken);
            return JsonSerializer.Deserialize<ProxyInstanceState>(json);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException ex) when (!propagateReadFailures || ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    // Re-reads the file right before deleting to avoid removing a record that
    // a newer instance reusing the PID has written since it was loaded.
    private static async Task DeleteStateFileIfMatchesAsync(
        string filePath,
        ProxyInstanceState expected,
        CancellationToken cancellationToken,
        bool throwOnFailure = false)
    {
        var current = await ReadStateFromFileAsync(filePath, cancellationToken, propagateReadFailures: throwOnFailure);
        if (current is not null &&
            current.Pid == expected.Pid &&
            current.ProcessStartTime == expected.ProcessStartTime)
        {
            if (throwOnFailure)
            {
                File.Delete(filePath);
            }
            else
            {
                DeleteFile(filePath);
            }
        }
    }

    // Tokens are keyed by PID only. If the PID was reused by a new Dev Proxy
    // instance, the token belongs to it, so keep it while the PID is alive.
    // Leftover tokens are swept by LoadAllStatesAsync once the PID exits.
    private static void DeleteTokenIfProcessGone(int pid)
    {
        if (!IsProcessRunning(pid))
        {
            DeleteFile(ApiSecurity.GetTokenFilePath(pid));
        }
    }

    private static void DeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Ignore - file might be locked or already deleted
        }
    }

    /// <summary>
    /// Cleans up old log files, keeping only the most recent ones.
    /// </summary>
    public static void CleanupOldLogs(int maxAgeDays = 7, int maxFiles = 10)
    {
        var logsFolder = GetLogsFolder();

        if (!Directory.Exists(logsFolder))
        {
            return;
        }

        try
        {
            var cutoffDate = DateTime.UtcNow.AddDays(-maxAgeDays);
            var logFiles = Directory.GetFiles(logsFolder, "devproxy-*.log")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.CreationTimeUtc)
                .ToList();

            // Keep the most recent maxFiles
            var filesToDelete = logFiles.Skip(maxFiles)
                .Union(logFiles.Where(f => f.CreationTimeUtc < cutoffDate))
                .Distinct()
                .ToList();

            foreach (var file in filesToDelete)
            {
                try
                {
                    file.Delete();
                }
                catch (IOException)
                {
                    // Ignore - file might be in use
                }
            }
        }
        catch (IOException)
        {
            // Ignore cleanup errors
        }
    }
}