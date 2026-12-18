// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Logging;
using DevProxy.Proxy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Xunit;

namespace DevProxy.Tests;

public sealed class SummaryOutputTests : IDisposable
{
    private readonly string _logFile = Path.Combine(Path.GetTempPath(), $"devproxy-summary-test-{Guid.NewGuid():N}", "run.log");
    private readonly SummaryOutput _summaryOutput = new();

    public void Dispose()
    {
        _summaryOutput.Dispose();
        var directory = Path.GetDirectoryName(_logFile)!;
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Enable_ReportsLogFileErrorInsteadOfThrowing()
    {
        var directory = Path.GetDirectoryName(_logFile)!;
        _ = Directory.CreateDirectory(directory);

        _summaryOutput.Enable(directory, OutputFormat.Json, TextWriter.Null);

        Assert.NotNull(_summaryOutput.LogFileError);
        Assert.Null(_summaryOutput.LogFilePath);
    }

    [Fact]
    public void Disable_StopsAdvertisingLogFile()
    {
        _summaryOutput.Enable(_logFile, OutputFormat.Text, TextWriter.Null);
        Assert.Equal(Path.GetFullPath(_logFile), _summaryOutput.LogFilePath);

        _summaryOutput.Disable();

        Assert.Null(_summaryOutput.LogFilePath);
    }

    [Fact]
    public void ConsoleLogger_ShowsOnlyDistinctWarningsAndErrors()
    {
        _summaryOutput.Enable(_logFile, OutputFormat.Text, TextWriter.Null);
        using var stderr = new StringWriter();
        using var provider = new SummaryConsoleLoggerProvider(_summaryOutput, CreateTextFormatter(), stderr);
        var logger = provider.CreateLogger("DevProxy.Plugins.Behavior.GenericRandomErrorPlugin");

        logger.LogInformation("Dev Proxy API listening on {Address}...", "http://127.0.0.1:8897");
        logger.Log(LogLevel.Warning, 0, new RequestLog("429 TooManyRequests", MessageType.Chaos, null), null, static (l, _) => l.Message);
        logger.LogError("Error forwarding to origin {Url}", "https://a.contoso.com/1");
        logger.LogError("Error forwarding to origin {Url}", "https://a.contoso.com/2");
        logger.LogWarning("{Problem}", "Port 8000 is in use");
        logger.LogWarning("{Problem}", "Port 8000 is in use");
        logger.LogWarning("{Problem}", "Certificate expires soon");

        var errors = stderr.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal([
            "error: Error forwarding to origin https://a.contoso.com/1",
            "warning: Port 8000 is in use",
            "warning: Certificate expires soon"
        ], errors);
        Assert.Equal(2, _summaryOutput.SuppressedMessages);
    }

    [Fact]
    public void WriteStartup_PrintsStartupLine()
    {
        using var stdout = new StringWriter();
        _summaryOutput.Enable(_logFile, OutputFormat.Text, stdout);

        _summaryOutput.WriteStartup(new SummaryStartupInfo(42, "http://127.0.0.1:8000", "http://127.0.0.1:8897", "/work/devproxyrc.json", _logFile));

        Assert.Equal($"Dev Proxy started (PID 42). Proxy: http://127.0.0.1:8000, API: http://127.0.0.1:8897, config: /work/devproxyrc.json, full log: {_logFile}{Environment.NewLine}", stdout.ToString());
    }

    [Fact]
    public void FileLogger_WritesEveryMessageWithoutColors()
    {
        _summaryOutput.Enable(_logFile, OutputFormat.Text, TextWriter.Null);
        using var provider = new SummaryFileLoggerProvider(_summaryOutput, CreateTextFormatter());
        var logger = provider.CreateLogger("DevProxy.Plugins.Behavior.GenericRandomErrorPlugin");

        logger.LogInformation("Dev Proxy API listening on {Address}...", "http://127.0.0.1:8897");
        logger.LogError("Something failed");
        logger.LogError("Something failed");
        _summaryOutput.Dispose();

        var log = File.ReadAllText(_logFile);
        Assert.Contains("Dev Proxy API listening on http://127.0.0.1:8897...", log, StringComparison.Ordinal);
        Assert.Equal(2, log.Split("Something failed").Length - 1);
        Assert.DoesNotContain('\x1B', log);
    }

    [Fact]
    public void FormatSummaryPreamble_Text_ListsFindingsAndSuppressedMessages()
    {
        _summaryOutput.Enable(_logFile, OutputFormat.Text, TextWriter.Null);
        _ = _summaryOutput.TryShowOnConsole("c", LogLevel.Warning, null, "m");
        _ = _summaryOutput.TryShowOnConsole("c", LogLevel.Warning, null, "m");
        var recorder = new RunRecorder();
        recorder.RecordFault("GenericRandomErrorPlugin", "429 TooManyRequests", "https://api.contoso.com/items?id=1");
        recorder.RecordFault("GenericRandomErrorPlugin", "429 TooManyRequests", "https://api.contoso.com/items?id=2");
        recorder.RecordFault("LatencyPlugin", "delayed request", null);

        var lines = _summaryOutput.FormatSummaryPreamble(recorder.GetSummary()).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal([
            "fault GenericRandomErrorPlugin: 429 TooManyRequests (2x), e.g. https://api.contoso.com/items",
            "fault LatencyPlugin: delayed request (1x)",
            $"1 repeated warning(s) and error(s) not shown. See the full log in {Path.GetFullPath(_logFile)}"
        ], lines);
    }

    [Fact]
    public void FormatSummaryPreamble_Json_LeavesFindingsToSummaryRecord()
    {
        _summaryOutput.Enable(_logFile, OutputFormat.Json, TextWriter.Null);
        var recorder = new RunRecorder();
        recorder.RecordFault("GenericRandomErrorPlugin", "429 TooManyRequests", "https://api.contoso.com/items");

        Assert.Empty(_summaryOutput.FormatSummaryPreamble(recorder.GetSummary()));
    }

    [Fact]
    public void FormatStartup_Json_UsesStartupRecord()
    {
        _summaryOutput.Enable(_logFile, OutputFormat.Json, TextWriter.Null);

        var line = _summaryOutput.FormatStartup(
            new SummaryStartupInfo(42, "http://127.0.0.1:8000", "http://127.0.0.1:8897", null, _logFile),
            DateTimeOffset.UnixEpoch);

        using var json = JsonDocument.Parse(line);
        Assert.Equal("startup", json.RootElement.GetProperty("type").GetString());
        var data = json.RootElement.GetProperty("data");
        Assert.Equal(42, data.GetProperty("pid").GetInt32());
        Assert.Equal(_logFile, data.GetProperty("logFile").GetString());
        Assert.False(data.TryGetProperty("configFile", out _));
    }

    [Fact]
    public void AddSummaryOutput_ReplacesDefaultConsoleLogger()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging(builder =>
        {
            _ = builder.AddConsole();
            builder.AddSummaryOutput(_summaryOutput, _logFile, OutputFormat.Text, showSkipMessages: true, Console.Out);
        });

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(ILoggerProvider) && d.ImplementationType == typeof(ConsoleLoggerProvider));
        Assert.Contains(services, d => d.ImplementationInstance is SummaryConsoleLoggerProvider);
    }

    private static ProxyConsoleFormatter CreateTextFormatter() =>
        new(Options.Create(new ProxyConsoleFormatterOptions { ShowTimestamps = false, PlainOutput = true }));
}
