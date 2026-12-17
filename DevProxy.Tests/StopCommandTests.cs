// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Commands;
using DevProxy.Logging;
using DevProxy.Proxy;
using DevProxy.State;
using Microsoft.Extensions.Logging.Abstractions;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using Xunit;

namespace DevProxy.Tests;

public class StopCommandTests
{
    // A PID that can't belong to a running process, so stop takes the
    // "no instance" path without touching any real Dev Proxy instance.
    private const int UnusedPid = int.MaxValue;

    [Fact]
    public async Task Stop_JsonOutput_NoInstanceWithPid_EmitsStructuredResult()
    {
        var logger = new RecordingLogger<StopCommand>();

        var exitCode = await CreateRootCommand(new StopCommand(logger, NullLogger<SystemProxyManager>.Instance))
            .Parse(["stop", "--pid", UnusedPid.ToString(CultureInfo.InvariantCulture), "--output", "json"])
            .InvokeAsync();

        Assert.Equal(1, exitCode);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogEvents.StructuredOutput, entry.EventId);
        using var json = JsonDocument.Parse(entry.Message);
        Assert.Equal(UnusedPid, json.RootElement.GetProperty("pid").GetInt32());
        Assert.Equal("notRunning", json.RootElement.GetProperty("status").GetString());
        Assert.Equal($"No running Dev Proxy instance with PID {UnusedPid}.", json.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public void FindKeptSystemProxyRecord_MatchesOnlyTheStoppedProcess()
    {
        var processStartTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        var stopped = new ProxyInstanceState { Pid = 100, AsSystemProxy = true, ProcessStartTime = processStartTime, StartedAt = processStartTime };
        // A config reload restarts the host in the same process, so only StartedAt changes.
        var keptAfterReload = new ProxyInstanceState { Pid = 100, AsSystemProxy = true, ProcessStartTime = processStartTime, StartedAt = processStartTime.AddMinutes(5) };
        var otherInstance = new ProxyInstanceState { Pid = 200, AsSystemProxy = true, ProcessStartTime = processStartTime, StartedAt = processStartTime };
        var reusedPid = new ProxyInstanceState { Pid = 100, AsSystemProxy = true, ProcessStartTime = processStartTime.AddMinutes(5), StartedAt = processStartTime };

        Assert.Same(keptAfterReload, StopCommand.FindKeptSystemProxyRecord([otherInstance, keptAfterReload], stopped));
        Assert.Null(StopCommand.FindKeptSystemProxyRecord([otherInstance, reusedPid], stopped));
        Assert.Null(StopCommand.FindKeptSystemProxyRecord([], stopped));
    }

    internal static RootCommand CreateRootCommand(Command command) =>
    [
        new Option<OutputFormat?>(DevProxyCommand.OutputOptionName) { Recursive = true },
        command
    ];
}

[Collection("management-environment")]
public class StopCommandPidReuseTests
{
    [Fact]
    public async Task StopByPid_DeadLegacyRecordSharesPidWithLiveInstance_StopsLiveInstance()
    {
        var legacyPath = StateManager.GetStateFilePath();
        if (File.Exists(legacyPath) || File.Exists(SystemProxySnapshotStore.DefaultPath))
        {
            // Don't touch a real legacy record or system proxy snapshot.
            return;
        }
        var pid = Environment.ProcessId;
        var statePath = StateManager.GetInstanceStateFilePath(pid);
        Assert.False(File.Exists(statePath));
        try
        {
            // A dead system-proxy instance's legacy record, and a live instance (this test
            // process, with an API that doesn't answer) that later got the same PID.
            await StateManager.SaveStateAsync(new() { Pid = pid, ProcessStartTime = DateTimeOffset.UnixEpoch, AsSystemProxy = true });
            File.Move(statePath, legacyPath);
            await StateManager.SaveStateAsync(new()
            {
                Pid = pid,
                ProcessStartTime = StateManager.GetCurrentProcessStartTime(),
                AsSystemProxy = true,
                ApiUrl = "http://127.0.0.1:1",
            });
            var logger = new RecordingLogger<StopCommand>();

            var exitCode = await StopCommandTests.CreateRootCommand(new StopCommand(logger, NullLogger<SystemProxyManager>.Instance))
                .Parse(["stop", "--pid", pid.ToString(CultureInfo.InvariantCulture), "--output", "json"])
                .InvokeAsync();

            var statuses = logger.Entries
                .Where(e => e.EventId == LogEvents.StructuredOutput)
                .Select(e => JsonElement.Parse(e.Message).GetProperty("status").GetString())
                .ToList();
            Assert.Equal(1, exitCode);
            Assert.Equal(["staleRecordRemoved", "failed"], statuses);
            Assert.False(File.Exists(legacyPath));
            Assert.True(File.Exists(statePath));
        }
        finally
        {
            File.Delete(statePath);
            File.Delete(legacyPath);
        }
    }
}

[Collection("management-environment")]
public class StopCommandRunSummaryTests
{
    [Fact]
    public async Task Stop_StoredSummaryHasViolationMissingFromApiSnapshot_ReportsStoredSummaryAndExitCode()
    {
        // A child process stands in for the instance, so that it can exit when stopped
        using var instance = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") { RedirectStandardOutput = true }
            : new ProcessStartInfo("sleep", "60"))!;
        var pid = instance.Id;
        var statePath = StateManager.GetInstanceStateFilePath(pid);
        var tokenPath = ApiSecurity.GetTokenFilePath(pid);
        var summaryPath = StateManager.GetRunSummaryFilePath(pid);
        if (File.Exists(statePath) || File.Exists(tokenPath) || File.Exists(summaryPath))
        {
            // Don't touch a real instance's files.
            instance.Kill();
            return;
        }
        using var api = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            var processStartTime = new DateTimeOffset(instance.StartTime.ToUniversalTime(), TimeSpan.Zero);
            api.Start();
            await StateManager.SaveStateAsync(new()
            {
                Pid = pid,
                ProcessStartTime = processStartTime,
                ApiUrl = $"http://127.0.0.1:{((IPEndPoint)api.LocalEndpoint).Port}",
            });
            _ = Directory.CreateDirectory(Path.GetDirectoryName(tokenPath)!);
            await File.WriteAllTextAsync(tokenPath, "test-token");
            // The summary the instance stored after an in-flight request recorded a violation
            var stored = new RunSummary { Verdict = "violations", WatchedRequests = 2, Checks = 1, Violations = 1, ExitCode = 3 };
            await File.WriteAllTextAsync(summaryPath, JsonSerializer.Serialize(
                new { ProcessStartTime = processStartTime, Summary = stored }, ProxyUtils.JsonSerializerOptions));
            // The snapshot the API returned before shutdown doesn't have the violation yet
            var snapshot = JsonSerializer.Serialize(
                new RunSummary { Verdict = "passed", WatchedRequests = 1, Checks = 1 }, ProxyUtils.JsonSerializerOptions);
            var apiTask = AnswerStopRequestAsync(api, instance, snapshot);
            var logger = new RecordingLogger<StopCommand>();

            var exitCode = await StopCommandTests.CreateRootCommand(new StopCommand(logger, NullLogger<SystemProxyManager>.Instance))
                .Parse(["stop", "--pid", pid.ToString(CultureInfo.InvariantCulture), "--output", "json"])
                .InvokeAsync();
            await apiTask;

            Assert.Equal(3, exitCode);
            var entry = Assert.Single(logger.Entries, e => e.EventId == LogEvents.StructuredOutput);
            using var json = JsonDocument.Parse(entry.Message);
            Assert.Equal("stopped", json.RootElement.GetProperty("status").GetString());
            var summary = json.RootElement.GetProperty("summary");
            Assert.Equal("violations", summary.GetProperty("verdict").GetString());
            Assert.Equal(1, summary.GetProperty("violations").GetInt64());
        }
        finally
        {
            if (!instance.HasExited)
            {
                instance.Kill();
            }
            File.Delete(statePath);
            File.Delete(tokenPath);
            File.Delete(summaryPath);
        }
    }

    // Answers the stop request with the given summary once the instance exited
    private static async Task AnswerStopRequestAsync(TcpListener api, Process instance, string summary)
    {
        using var client = await api.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var request = new StringBuilder();
        var buffer = new byte[1024];
        while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0)
            {
                return;
            }
            _ = request.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
        Assert.StartsWith("POST /proxy/stopProxy ", request.ToString(), StringComparison.Ordinal);
        instance.Kill();
        await instance.WaitForExitAsync();
        var body = Encoding.UTF8.GetBytes(summary);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 202 Accepted\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
    }
}
