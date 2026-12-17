// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy;
using DevProxy.State;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevProxy.Logging;

/// <summary>
/// State of summary mode (<c>--summary</c>), in which the console shows only
/// a startup line, deduplicated warnings and errors, and the run summary with
/// one line per finding, while the full log goes to a file.
/// </summary>
/// <remarks>
/// Shared across hot reloads, so that the log file and deduplication cover
/// the whole time Dev Proxy runs.
/// </remarks>
sealed class SummaryOutput : IDisposable
{
    public static SummaryOutput Shared { get; } = new();

    internal SummaryOutput()
    {
    }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<(string Category, LogLevel Level, string Message), byte> _consoleMessages = new();
    private StreamWriter? _logWriter;
    private string? _logFilePath;
    private string? _logFileError;
    private Action<string> _writeStdout = static _ => { };
    private long _suppressedMessages;

    public bool Enabled { get; private set; }

    public OutputFormat Output { get; private set; }

    /// <summary>
    /// Full path of the file with the full log.
    /// </summary>
    public string? LogFilePath => Enabled ? _logFilePath : null;

    /// <summary>
    /// Why the log file couldn't be opened, or <see langword="null"/> when it
    /// was opened or summary mode is off.
    /// </summary>
    public string? LogFileError => Enabled ? _logFileError : null;

    /// <summary>
    /// Number of warnings and errors that weren't shown on the console,
    /// because the same message was already shown.
    /// </summary>
    public long SuppressedMessages => Interlocked.Read(ref _suppressedMessages);

    /// <summary>
    /// Turns on summary mode and opens the log file. The file is opened once
    /// per process, so that it keeps the log from before a hot reload.
    /// </summary>
    /// <param name="logFilePath">Path of the log file, or <see langword="null"/> to generate one in the Dev Proxy logs folder.</param>
    /// <param name="output">Output format of the console and the log file.</param>
    /// <param name="stdout">Writer for the startup line.</param>
    public void Enable(string? logFilePath, OutputFormat output, TextWriter stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);

        lock (_lock)
        {
            if (_logWriter is null)
            {
                // Command-line validation runs after logging is configured, so
                // failures are reported later instead of thrown here.
                try
                {
                    string path;
                    if (string.IsNullOrEmpty(logFilePath))
                    {
                        StateManager.CleanupOldLogs();
                        path = StateManager.GenerateLogFilePath();
                        PrivateFiles.EnsureDirectory(StateManager.GetConfigFolder());
                        PrivateFiles.EnsureDirectory(StateManager.GetLogsFolder());
                    }
                    else
                    {
                        path = Path.GetFullPath(logFilePath);
                        var directory = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(directory))
                        {
                            _ = Directory.CreateDirectory(directory);
                        }
                    }

                    _logWriter = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
                    _logFilePath = path;
                    _logFileError = null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    _logFileError = $"Couldn't open the log file {logFilePath}: {ex.Message}";
                }
            }

            Output = output;
            _writeStdout = stdout.WriteLine;
            Enabled = true;
        }
    }

    public void Disable() => Enabled = false;

    public void WriteToLogFile(string text)
    {
        lock (_lock)
        {
            _logWriter?.Write(text);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> the first time a message is shown on
    /// the console, and <see langword="false"/> when the same category logged
    /// a message with the same template at the same level before. Messages
    /// often include the URL of a request, so comparing templates shows each
    /// kind of problem once instead of once per URL. When the template is
    /// only a placeholder, like <c>{Error}</c>, the formatted message is
    /// compared instead.
    /// </summary>
    /// <param name="template">Message template, or <see langword="null"/> when the message has none.</param>
    /// <param name="message">Formatted message.</param>
    public bool TryShowOnConsole(string category, LogLevel level, string? template, string message)
    {
        var key = template is null || IsPlaceholderOnly(template) ? message : template;
        if (_consoleMessages.TryAdd((category, level, key), 0))
        {
            return true;
        }

        _ = Interlocked.Increment(ref _suppressedMessages);
        return false;
    }

    private static bool IsPlaceholderOnly(string template)
    {
        var trimmed = template.Trim();
        return trimmed.Length > 2 &&
            trimmed[0] == '{' &&
            trimmed[^1] == '}' &&
            trimmed.IndexOfAny(['{', '}'], 1) == trimmed.Length - 1;
    }

    /// <summary>
    /// Prints the startup line. It's written directly rather than logged, so
    /// that the configured log level can't hide it.
    /// </summary>
    public void WriteStartup(SummaryStartupInfo info)
    {
        var line = FormatStartup(info, DateTimeOffset.UtcNow);
        lock (_lock)
        {
            _writeStdout(line);
        }
    }

    /// <summary>
    /// Formats the startup line printed on the console.
    /// </summary>
    public string FormatStartup(SummaryStartupInfo info, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(info);

        if (Output == OutputFormat.Json)
        {
            return JsonSerializer.Serialize(new
            {
                type = "startup",
                data = info,
                timestamp = timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
            }, JsonOptions);
        }

        return info.ToString();
    }

    /// <summary>
    /// Formats the lines printed before the run summary: one line per
    /// distinct fault or violation, and how many repeated warnings and errors
    /// weren't shown. Returns an empty string when there's nothing to print.
    /// </summary>
    public string FormatSummaryPreamble(RunSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);

        var sb = new StringBuilder();
        if (Output != OutputFormat.Json)
        {
            foreach (var finding in summary.Findings)
            {
                _ = sb.AppendLine(FormatFinding(finding));
            }
        }

        var suppressed = SuppressedMessages;
        if (suppressed > 0)
        {
            var message = string.Create(CultureInfo.InvariantCulture,
                $"{suppressed} repeated warning(s) and error(s) not shown. See the full log in {LogFilePath}");
            _ = sb.AppendLine(Output == OutputFormat.Json
                ? JsonSerializer.Serialize(new
                {
                    type = "log",
                    level = "info",
                    message,
                    timestamp = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                }, JsonOptions)
                : message);
        }

        return sb.ToString();
    }

    internal static string FormatFinding(RunFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);

        var line = string.Create(CultureInfo.InvariantCulture,
            $"{finding.Type} {finding.Plugin}: {finding.Finding} ({finding.Count}x)");
        return finding.ExampleUrl is null ? line : $"{line}, e.g. {finding.ExampleUrl}";
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _logWriter?.Dispose();
            _logWriter = null;
        }
    }
}

/// <summary>
/// Data of the startup line printed in summary mode.
/// </summary>
sealed record SummaryStartupInfo(int Pid, string ProxyUrl, string ApiUrl, string? ConfigFile, string LogFile)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"Dev Proxy started (PID {Pid}). Proxy: {ProxyUrl}, API: {ApiUrl}, config: {ConfigFile ?? "none"}, full log: {LogFile}");
}
