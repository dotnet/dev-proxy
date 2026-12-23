// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace DevProxy.Integration.Tests;

/// <summary>
/// End-to-end process-level smoke test. Unlike the in-process plugin suites (which boot the
/// engine/plugins directly), this spawns the REAL <c>DevProxy</c> host executable with a
/// config file and asserts that:
/// <list type="bullet">
///   <item>config-driven plugin loading works (the host reads <c>devproxyrc.json</c>, loads
///   <c>MockResponsePlugin</c> from disk via <c>pluginPath</c>, and binds its config section);</item>
///   <item>the Kestrel engine starts, registers as an explicit HTTP proxy, and a real request
///   routed through it is short-circuited by the mock — proving the whole wire is intact after
///   the Titanium → Kestrel cut-over.</item>
/// </list>
/// Uses a plain-HTTP watched URL so no TLS interception / CA trust is needed; the mock
/// short-circuits before any forward, so the (non-existent) origin is never contacted.
/// </summary>
[Collection("process-smoke")]
public sealed class ProcessSmokeTests
{
    private static readonly TimeSpan s_startupTimeout = TimeSpan.FromSeconds(90);
    private const string SyntheticApiToken = "synthetic-api-token-0123456789abcdefghijklmnop";

    private const string ConfigFolderNotIsolatedOnWindows =
        "On Windows the Dev Proxy config folder can't be redirected, so startup could reconcile the developer's system proxy registrations.";

    private const string DetachInheritsRedirectedHandlesOnWindows =
        "On Windows the --detach daemon inherits the caller's redirected output handles, so output never reaches EOF.";

    [RequiresCurlFact]
    public async Task Run_ForwardsChildRequestsThroughInheritedHttpProxy()
    {
        var workDir = Directory.CreateTempSubdirectory("devproxy-run-upstream-");
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<(int ExitCode, string Output, string Error)>? result = null;
        try
        {
            var (host, environment, _) = GetIsolatedCommandHost(workDir.FullName);
            var upstreamEndpoint = (IPEndPoint)upstream.LocalEndpoint;
            var upstreamUrl = $"http://{upstreamEndpoint}";
            environment["HTTP_PROXY"] = environment["http_proxy"] = upstreamUrl;
            environment["HTTPS_PROXY"] = environment["https_proxy"] = upstreamUrl;
            environment["NO_PROXY"] = environment["no_proxy"] = "";
            await WriteCommandConfigAsync(workDir.FullName);

            result = RunCommandAsync(host, workDir.FullName,
                ["run", "--fail-on", "violations", "-c", Path.Combine(workDir.FullName, "devproxyrc.json"),
                 "--", RequiresCurlFactAttribute.Executable, "-q", "--max-time", "10",
                 "--fail", "--silent", "--show-error", "--write-out", "\n%{remote_port}", "http://127.0.0.2:1/test"], environment);

            while (true)
            {
                var accept = upstream.AcceptTcpClientAsync(deadline.Token).AsTask();
                if (await Task.WhenAny(accept, result) == result)
                {
                    var early = await result;
                    Assert.Fail($"Child exited before its request reached the upstream proxy ({early.ExitCode}): {early.Error}");
                }
                using var connection = await accept;
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream);
                var line = await reader.ReadLineAsync(deadline.Token);
                while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 })
                {
                }

                if (line == "GET http://127.0.0.2:1/test HTTP/1.1")
                {
                    await stream.WriteAsync(
                        "HTTP/1.1 200 OK\r\nContent-Length: 14\r\nConnection: close\r\n\r\nchained to app"u8.ToArray(),
                        deadline.Token);
                    break;
                }
                await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                    deadline.Token);
            }

            var completed = await result;
            Assert.True(completed.ExitCode == 0, completed.Error);
            var output = completed.Output.Trim().Split('\n', StringSplitOptions.TrimEntries);
            Assert.Equal(2, output.Length);
            Assert.Equal("chained to app", output[0]);
            Assert.True(int.TryParse(output[1], out var childProxyPort));
            Assert.NotEqual(upstreamEndpoint.Port, childProxyPort);
        }
        finally
        {
            upstream.Stop();
            try
            {
                if (result is not null)
                {
                    _ = await result;
                }
            }
            finally
            {
                workDir.Delete(recursive: true);
            }
        }
    }

    [SkipOnWindowsTheory(DetachInheritsRedirectedHandlesOnWindows)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_EnvironmentOverrides_PreserveTildeConfigPathAndApplyBeforeAnnouncement(bool useCommandLine)
    {
        var host = Path.Combine(Path.GetDirectoryName(LocateHostDll())!,
            OperatingSystem.IsWindows() ? "devproxy.exe" : "devproxy");
        Assert.True(File.Exists(host), "Build DevProxy before running process smoke tests.");

        var workDir = Directory.CreateTempSubdirectory("devproxy-startup-env-");
        var managementDir = workDir.CreateSubdirectory("management");
        var overrideHome = workDir.CreateSubdirectory("override-home");
        using var inheritedProxy = new TcpListener(IPAddress.Loopback, 0);
        using var effectiveProxy = new TcpListener(IPAddress.Loopback, 0);
        inheritedProxy.Start();
        effectiveProxy.Start();
        var inheritedProxyUrl = $"http://127.0.0.1:{((IPEndPoint)inheritedProxy.LocalEndpoint).Port}";
        var effectiveProxyUrl = $"http://127.0.0.1:{((IPEndPoint)effectiveProxy.LocalEndpoint).Port}";
        var inheritedEnvironment = new Dictionary<string, string>
        {
            ["HTTP_PROXY"] = inheritedProxyUrl,
            ["HTTPS_PROXY"] = inheritedProxyUrl,
            ["ALL_PROXY"] = inheritedProxyUrl,
            ["NO_PROXY"] = "",
            ["http_proxy"] = inheritedProxyUrl,
            ["https_proxy"] = inheritedProxyUrl,
            ["all_proxy"] = inheritedProxyUrl,
            ["no_proxy"] = "",
        };
        var overrides = new Dictionary<string, string>
        {
            ["HOME"] = overrideHome.FullName,
            ["http_proxy"] = effectiveProxyUrl,
            ["https_proxy"] = effectiveProxyUrl,
            ["all_proxy"] = effectiveProxyUrl,
            ["no_proxy"] = "",
        };
        int? pid = null;
        string? logFile = null;
        using var proxyTimeout = new CancellationTokenSource(s_startupTimeout);
        var requests = new ConcurrentQueue<string>();
        var inheritedRequests = new ConcurrentQueue<string>();
        var proxyRequests = RejectProxyRequestsAsync(effectiveProxy, requests, proxyTimeout.Token);
        var inheritedProxyRequests = RejectProxyRequestsAsync(inheritedProxy, inheritedRequests, proxyTimeout.Token);
        try
        {
            var config = JsonNode.Parse(ConfigFile)!.AsObject();
            config.Remove("$schema");
            config["installCert"] = false;
            config["noFirstRun"] = true;
            config["validateSchemas"] = false;
            config["mocksPlugin"]!["mocksFile"] = Path.Combine(workDir.FullName, "mocks.json");
            var mocks = JsonNode.Parse(MocksFile)!.AsObject();
            mocks.Remove("$schema");
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "mocks.json"), mocks.ToJsonString());
            await File.WriteAllTextAsync(Path.Combine(managementDir.FullName, "devproxyrc.json"), config.ToJsonString());
            if (!useCommandLine)
            {
                config["env"] = JsonSerializer.SerializeToNode(overrides);
            }
            var configPath = Path.Combine(workDir.FullName, "devproxyrc.json");
            await File.WriteAllTextAsync(configPath, config.ToJsonString());
            var tildePath = "~/" + Path.GetRelativePath(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), configPath);
            var args = new List<string>
            {
                "--detach", "--as-system-proxy", "false", "--port", "0", "--api-port", "0",
                "--install-cert", "false", "--no-first-run", "--output", "json", "-c", tildePath,
            };
            if (useCommandLine)
            {
                args.Add("--env");
                args.AddRange(overrides.Select(variable => $"{variable.Key}={variable.Value}"));
            }

            var startup = await RunCommandAsync(host, workDir.FullName, args, inheritedEnvironment);
            Assert.Equal(0, startup.ExitCode);
            var started = GetResultData(startup.Output);
            pid = started.GetProperty("pid").GetInt32();
            logFile = started.GetProperty("logFile").GetString();

            Assert.Contains("CONNECT aka.ms:443 HTTP/1.1", requests);
            Assert.Empty(inheritedRequests);

            var status = await RunCommandAsync(host, managementDir.FullName,
                ["status", "--pid", pid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), "--output", "json"]);
            Assert.Equal(0, status.ExitCode);
            var statusData = GetResultData(status.Output);
            Assert.Equal(configPath, statusData.GetProperty("configFile").GetString());
            Assert.Equal("available", statusData.GetProperty("apiStatus").GetString());

            if (!useCommandLine)
            {
                Assert.NotNull(logFile);
                Assert.DoesNotContain("HTTP proxy settings are cached", await File.ReadAllTextAsync(logFile), StringComparison.Ordinal);
                config["env"]!.AsObject().Remove("https_proxy");
                config["env"]!["no_proxy"] = "api.contoso.local";
                await Task.Delay(600);
                await File.WriteAllTextAsync(configPath, config.ToJsonString());

                using var reloadTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                string logs;
                do
                {
                    await Task.Delay(100, reloadTimeout.Token);
                    logs = await File.ReadAllTextAsync(logFile, reloadTimeout.Token);
                } while (!logs.Contains("HTTP proxy settings are cached", StringComparison.Ordinal));

                var warning = logs.Split('\n').Single(line => line.Contains("HTTP proxy settings are cached", StringComparison.Ordinal));
                Assert.Contains(OperatingSystem.IsWindows() ? "HTTPS_PROXY" : "https_proxy", warning, StringComparison.Ordinal);
                Assert.Contains(OperatingSystem.IsWindows() ? "NO_PROXY" : "no_proxy", warning, StringComparison.Ordinal);
                Assert.Contains("Stop Dev Proxy and start it again", warning, StringComparison.Ordinal);
                Assert.DoesNotContain(inheritedProxyUrl, warning, StringComparison.Ordinal);
                Assert.DoesNotContain(effectiveProxyUrl, warning, StringComparison.Ordinal);

                while (true)
                {
                    await Task.Delay(100, reloadTimeout.Token);
                    var reloadedStatus = await RunCommandAsync(host, managementDir.FullName,
                        ["status", "--pid", pid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), "--output", "json"]);
                    if (reloadedStatus.ExitCode == 0)
                    {
                        var data = GetResultData(reloadedStatus.Output);
                        if (data.GetProperty("apiStatus").GetString() == "available" &&
                            data.GetProperty("startedAt").GetString() != statusData.GetProperty("startedAt").GetString())
                        {
                            break;
                        }
                    }
                }
            }
        }
        finally
        {
            try
            {
                if (pid.HasValue)
                {
                    var stopped = await RunCommandAsync(host, managementDir.FullName,
                        ["stop", "--pid", pid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                    Assert.Equal(0, stopped.ExitCode);
                }
            }
            finally
            {
                await proxyTimeout.CancelAsync();
                try
                {
                    await Task.WhenAll(proxyRequests, inheritedProxyRequests);
                }
                catch (OperationCanceledException) when (proxyTimeout.IsCancellationRequested)
                {
                }
                if (logFile is not null)
                {
                    File.Delete(logFile);
                }
                DeleteWorkDir(workDir);
            }
        }
    }

    private static async Task RejectProxyRequestsAsync(
        TcpListener listener, ConcurrentQueue<string> requests, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var connection = await listener.AcceptTcpClientAsync(cancellationToken);
            using var reader = new StreamReader(connection.GetStream(), leaveOpen: true);
            var request = await reader.ReadLineAsync(cancellationToken);
            if (request is not null)
            {
                requests.Enqueue(request);
            }
            await connection.GetStream().WriteAsync(
                "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                cancellationToken);
        }
    }

    // A recording started through the API isn't in the config, so only the reload handoff keeps it going.
    [SkipOnWindowsTheory(DetachInheritsRedirectedHandlesOnWindows)]
    [InlineData("information")]
    public async Task ConfigReload_KeepsRecordingStartedThroughApi(string reloadedLogLevel)
    {
        var workDir = Directory.CreateTempSubdirectory("devproxy-reload-recording-");
        var managementDir = workDir.CreateSubdirectory("management");
        var (host, environment, _) = GetIsolatedCommandHost(workDir.FullName);
        Assert.True(File.Exists(host), "Build DevProxy before running process smoke tests.");
        environment["DEV_PROXY_API_TOKEN"] = SyntheticApiToken;
        int? pid = null;
        string? logFile = null;
        try
        {
            var config = JsonNode.Parse(ConfigFile)!.AsObject();
            config.Remove("$schema");
            config["installCert"] = false;
            config["noFirstRun"] = true;
            config["validateSchemas"] = false;
            config["mocksPlugin"]!["mocksFile"] = Path.Combine(workDir.FullName, "mocks.json");
            var mocks = JsonNode.Parse(MocksFile)!.AsObject();
            mocks.Remove("$schema");
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "mocks.json"), mocks.ToJsonString());
            await File.WriteAllTextAsync(Path.Combine(managementDir.FullName, "devproxyrc.json"), config.ToJsonString());
            var configPath = Path.Combine(workDir.FullName, "devproxyrc.json");
            await File.WriteAllTextAsync(configPath, config.ToJsonString());

            var startup = await RunCommandAsync(host, workDir.FullName,
            [
                "--detach", "--as-system-proxy", "false", "--port", "0", "--api-port", "0",
                "--install-cert", "false", "--no-first-run", "--output", "json", "-c", configPath,
            ], environment);
            Assert.Equal(0, startup.ExitCode);
            var started = GetResultData(startup.Output);
            pid = started.GetProperty("pid").GetInt32();
            logFile = started.GetProperty("logFile").GetString();
            var pidArg = pid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

            var status = GetResultData((await RunCommandAsync(host, managementDir.FullName, ["status", "--pid", pidArg, "--output", "json"], environment)).Output);
            using (var client = new HttpClient { BaseAddress = new(status.GetProperty("apiUrl").GetString()!) })
            {
                client.DefaultRequestHeaders.Authorization = new("Bearer", SyntheticApiToken);
                using var content = new StringContent("""{ "recording": true }""", System.Text.Encoding.UTF8, "application/json");
                using var response = await client.PostAsync("/proxy", content);
                Assert.True(response.IsSuccessStatusCode, $"Starting recording failed with {response.StatusCode}.");
            }

            config["logLevel"] = reloadedLogLevel;
            await Task.Delay(600);
            await File.WriteAllTextAsync(configPath, config.ToJsonString());

            using var reloadTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                await Task.Delay(100, reloadTimeout.Token);
                var reloadedStatus = await RunCommandAsync(host, managementDir.FullName, ["status", "--pid", pidArg, "--output", "json"], environment);
                if (reloadedStatus.ExitCode != 0)
                {
                    continue;
                }
                var data = GetResultData(reloadedStatus.Output);
                if (data.GetProperty("apiStatus").GetString() == "available" &&
                    data.GetProperty("startedAt").GetString() != status.GetProperty("startedAt").GetString())
                {
                    Assert.True(data.GetProperty("recording").GetBoolean());
                    break;
                }
            }
        }
        finally
        {
            try
            {
                if (pid.HasValue)
                {
                    var stopped = await RunCommandAsync(host, managementDir.FullName,
                        ["stop", "--pid", pid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)], environment);
                    Assert.Equal(0, stopped.ExitCode);
                }
            }
            finally
            {
                if (logFile is not null)
                {
                    File.Delete(logFile);
                }
                DeleteWorkDir(workDir);
            }
        }
    }

    [SkipOnWindowsTheory(DetachInheritsRedirectedHandlesOnWindows)]
    [InlineData("text")]
    [InlineData("json")]
    public async Task Detach_NeverPrintsApiToken_ExplicitRetrievalRemainsAvailable(string output)
    {
        var host = Path.Combine(Path.GetDirectoryName(LocateHostDll())!,
            OperatingSystem.IsWindows() ? "devproxy.exe" : "devproxy");
        Assert.True(File.Exists(host), "Build DevProxy before running process smoke tests.");

        var workDir = Directory.CreateTempSubdirectory("devproxy-status-");
        var managementDir = workDir.CreateSubdirectory("management");
        var environment = new Dictionary<string, string> { ["DEV_PROXY_API_TOKEN"] = SyntheticApiToken };
        int? pid = null;
        string? logFile = null;
        try
        {
            var config = JsonNode.Parse(ConfigFile)!.AsObject();
            config["installCert"] = false;
            config["noFirstRun"] = true;
            config["validateSchemas"] = false;
            config["mocksPlugin"]!["mocksFile"] = Path.Combine(workDir.FullName, "mocks.json");
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "mocks.json"), MocksFile);
            await File.WriteAllTextAsync(Path.Combine(managementDir.FullName, "devproxyrc.json"), config.ToJsonString());
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "devproxyrc.json"), config.ToJsonString());

            var startup = await RunCommandAsync(host, workDir.FullName,
            [
                "--detach", "--as-system-proxy", "false", "--port", "0", "--api-port", "0",
                "--install-cert", "false", "--no-first-run", "--output", output,
            ], environment);
            Assert.Equal(0, startup.ExitCode);
            if (output == "json")
            {
                var started = GetResultData(startup.Output);
                pid = started.GetProperty("pid").GetInt32();
                logFile = started.GetProperty("logFile").GetString();
                Assert.False(started.TryGetProperty("token", out _));
            }
            else
            {
                var lines = startup.Output.Split('\n').Select(line => line.Trim()).ToArray();
                pid = int.Parse(lines.Single(line => line.StartsWith("PID:", StringComparison.Ordinal))["PID:".Length..].Trim(),
                    System.Globalization.CultureInfo.InvariantCulture);
                logFile = lines.Single(line => line.StartsWith("Log file:", StringComparison.Ordinal))["Log file:".Length..].Trim();
            }
            Assert.Contains($"devproxy api token --pid {pid}", startup.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticApiToken, startup.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticApiToken, startup.Error, StringComparison.Ordinal);

            var pidArg = pid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var tokenResult = await RunCommandAsync(host, managementDir.FullName, ["api", "token", "--pid", pidArg]);
            Assert.Equal(0, tokenResult.ExitCode);
            Assert.Contains(SyntheticApiToken, tokenResult.Output, StringComparison.Ordinal);

            var status = await RunCommandAsync(host, managementDir.FullName, ["status", "--pid", pidArg, "--output", output]);
            Assert.Equal(0, status.ExitCode);
            Assert.DoesNotContain(SyntheticApiToken, status.Output, StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticApiToken, status.Error, StringComparison.Ordinal);
            if (output == "json")
            {
                var data = GetResultData(status.Output);
                Assert.Equal("available", data.GetProperty("apiStatus").GetString());
                Assert.False(data.TryGetProperty("token", out _));
            }
            else
            {
                Assert.Contains("Dev Proxy is running.", status.Output, StringComparison.Ordinal);
            }

            Assert.NotNull(logFile);
            var log = await File.ReadAllTextAsync(logFile);
            Assert.Contains($"devproxy api token --pid {pid}", log, StringComparison.Ordinal);
            Assert.DoesNotContain(SyntheticApiToken, log, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                if (pid.HasValue)
                {
                    var stopped = await RunCommandAsync(host, managementDir.FullName,
                        ["stop", "--pid", pid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                    Assert.Equal(0, stopped.ExitCode);
                }
            }
            finally
            {
                if (logFile is not null)
                {
                    File.Delete(logFile);
                }
                DeleteWorkDir(workDir);
            }
        }
    }

    [Theory]
    [InlineData("text")]
    [InlineData("json")]
    public async Task Foreground_NeverPrintsApiToken(string output)
    {
        var hostDll = LocateHostDll();
        Assert.True(File.Exists(hostDll), $"DevProxy host not built at {hostDll}. Run `dotnet build DevProxy` first.");

        var workDir = Directory.CreateTempSubdirectory("devproxy-token-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "mocks.json"), MocksFile);
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "devproxyrc.json"), ConfigFile);

            using var process = StartHost(hostDll, workDir.FullName,
                new Dictionary<string, string> { ["DEV_PROXY_API_TOKEN"] = SyntheticApiToken }, ["--output", output]);
            try
            {
                var stdout = new System.Text.StringBuilder();
                using var cts = new CancellationTokenSource(s_startupTimeout);
                // The token hint (text) or the API instructions (JSON) follow the API startup
                // messages, which previously included the token.
                var marker = $"devproxy api token --pid {process.Id}";
                while (!stdout.ToString().Contains(marker, StringComparison.Ordinal))
                {
                    var line = await ReadLineAsync(process.StandardOutput, cts.Token);
                    Assert.True(line is not null, $"Dev Proxy didn't print the token hint.\nSTDOUT:\n{stdout}");
                    _ = stdout.AppendLine(line);
                }

                StopHost(process);
                _ = stdout.Append(await process.StandardOutput.ReadToEndAsync(CancellationToken.None));
                var stderr = await process.StandardError.ReadToEndAsync(CancellationToken.None);
                Assert.DoesNotContain(SyntheticApiToken, stdout.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(SyntheticApiToken, stderr, StringComparison.Ordinal);
            }
            finally
            {
                StopHost(process);
            }
        }
        finally
        {
            DeleteWorkDir(workDir);
        }
    }

    [SkipOnWindowsTheory(ConfigFolderNotIsolatedOnWindows)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JsonOutput_RecordingIndicator_IsLoggedAsJsonLines(bool summary)
    {
        Assert.True(File.Exists(LocateHostDll()), $"DevProxy host not built at {LocateHostDll()}. Run `dotnet build DevProxy` first.");

        var workDir = Directory.CreateTempSubdirectory("devproxy-recording-");
        try
        {
            // Keeps certificates and the instance state under workDir.
            var (host, environment, _) = GetIsolatedCommandHost(workDir.FullName);
            environment["DEV_PROXY_API_TOKEN"] = SyntheticApiToken;
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "mocks.json"), MocksFile);
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "devproxyrc.json"), ConfigFile);
            var logFile = Path.Combine(workDir.FullName, "devproxy.log");
            string[] args = summary
                ? ["--output", "json", "--summary", "--log-file", logFile]
                : ["--output", "json"];

            using var process = StartHost(Path.ChangeExtension(host, ".dll"), workDir.FullName, environment, args);
            // Loopback API calls mustn't go through an inherited HTTP_PROXY.
            using var handler = new HttpClientHandler { UseProxy = false };
            using var client = new HttpClient(handler);
            client.DefaultRequestHeaders.Authorization = new("Bearer", SyntheticApiToken);
            try
            {
                var stdout = new System.Text.StringBuilder();
                using var cts = new CancellationTokenSource(s_startupTimeout);

                // The result record (or the startup record in summary mode) carries the API URL.
                string? apiUrl = null;
                while (apiUrl is null)
                {
                    var line = await ReadLineAsync(process.StandardOutput, cts.Token);
                    Assert.True(line is not null, $"Dev Proxy didn't print the API URL.\nSTDOUT:\n{stdout}");
                    _ = stdout.AppendLine(line);
                    using var record = JsonDocument.Parse(line);
                    if (record.RootElement.TryGetProperty("data", out var data) &&
                        data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("apiUrl", out var url))
                    {
                        apiUrl = url.GetString();
                    }
                }

                foreach (var recording in new[] { "true", "false" })
                {
                    using var content = new StringContent($"{{\"recording\":{recording}}}", System.Text.Encoding.UTF8, "application/json");
                    using var response = await client.PostAsync(new Uri($"{apiUrl}/proxy"), content, cts.Token);
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                }

                if (summary)
                {
                    while (!(File.Exists(logFile) && ReadShared(logFile).Contains("Recording stopped", StringComparison.Ordinal)))
                    {
                        Assert.False(cts.IsCancellationRequested, $"The full log didn't record the indicator.\nLOG:\n{(File.Exists(logFile) ? ReadShared(logFile) : "")}");
                        await Task.Delay(200, CancellationToken.None);
                    }
                }
                else
                {
                    while (!stdout.ToString().Contains("Recording stopped", StringComparison.Ordinal))
                    {
                        var line = await ReadLineAsync(process.StandardOutput, cts.Token);
                        Assert.True(line is not null, $"Dev Proxy didn't log the recording indicator.\nSTDOUT:\n{stdout}");
                        _ = stdout.AppendLine(line);
                    }
                }

                // Stop gracefully, so that Dev Proxy removes its instance state.
                using (var stopResponse = await client.PostAsync(new Uri($"{apiUrl}/proxy/stopProxy"), null, cts.Token))
                {
                    Assert.Equal(HttpStatusCode.Accepted, stopResponse.StatusCode);
                }
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var stdoutTask = process.StandardOutput.ReadToEndAsync(exitCts.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(exitCts.Token);
                await process.WaitForExitAsync(exitCts.Token);
                _ = stdout.Append(await stdoutTask);
                var stderr = await stderrTask;
                var console = stdout + stderr;

                foreach (var line in console.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var exception = Record.Exception(() => JsonDocument.Parse(line).Dispose());
                    Assert.True(exception is null, $"Console output isn't JSONL: {line}\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
                }

                var indicatorOutput = summary ? ReadShared(logFile) : console;
                var messages = indicatorOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line =>
                    {
                        using var record = JsonDocument.Parse(line);
                        var root = record.RootElement;
                        return root.GetProperty("type").GetString() == "log" ? root.GetProperty("message").GetString() : null;
                    })
                    .ToArray();
                Assert.Contains("Recording started", messages);
                Assert.Contains("Recording stopped", messages);
                if (summary)
                {
                    Assert.DoesNotContain("Recording started", console, StringComparison.Ordinal);
                    Assert.DoesNotContain("Recording stopped", console, StringComparison.Ordinal);
                }
            }
            finally
            {
                StopHost(process);
            }
        }
        finally
        {
            DeleteWorkDir(workDir);
        }
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Theory]
    [InlineData("text")]
    [InlineData("json")]
    public async Task Detach_WithCapturedOutput_ParentOutputReachesEofWhileDaemonKeepsRunning(string output)
    {
        var host = Path.Combine(Path.GetDirectoryName(LocateHostDll())!,
            OperatingSystem.IsWindows() ? "devproxy.exe" : "devproxy");
        Assert.True(File.Exists(host), "Build DevProxy before running process smoke tests.");

        var workDir = Directory.CreateTempSubdirectory("devproxy-detach-capture-");
        int? pid = null;
        string? logFile = null;
        try
        {
            var config = JsonNode.Parse(ConfigFile)!.AsObject();
            config["installCert"] = false;
            config["noFirstRun"] = true;
            config["validateSchemas"] = false;
            config["mocksPlugin"]!["mocksFile"] = Path.Combine(workDir.FullName, "mocks.json");
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "mocks.json"), MocksFile);
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "devproxyrc.json"), config.ToJsonString());

            // Mirrors callers such as `devproxy --detach | Out-String`, `$(devproxy --detach)`,
            // or subprocess/execSync with pipes: they read our stdout/stderr until EOF, which only
            // arrives once every process holding the pipe's write end has closed it.
            var startInfo = new ProcessStartInfo(host)
            {
                WorkingDirectory = workDir.FullName,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.Environment.Remove("CI");
            foreach (var arg in new[]
            {
                "--detach", "--as-system-proxy", "false", "--port", "0", "--api-port", "0",
                "--install-cert", "false", "--no-first-run", "--output", output,
            })
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = new Process { StartInfo = startInfo };
            Assert.True(process.Start());
            process.StandardInput.Close();
            // Collect stdout line by line so the PID is available for cleanup even if EOF never comes.
            var stdoutLines = new ConcurrentQueue<string>();
            var stdout = Task.Run(async () =>
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    stdoutLines.Enqueue(line);
                }
            });
            var stderr = process.StandardError.ReadToEndAsync();
            Task? completed = null;
            var eof = Task.WhenAll(stdout, stderr);
            try
            {
                using var exitTimeout = new CancellationTokenSource(s_startupTimeout);
                await process.WaitForExitAsync(exitTimeout.Token);

                // The parent has exited; if the daemon inherited our pipes, EOF never comes.
                using var eofTimeout = new CancellationTokenSource();
                completed = await Task.WhenAny(eof, Task.Delay(TimeSpan.FromSeconds(15), eofTimeout.Token));
                await eofTimeout.CancelAsync();
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }

            Assert.Equal(0, process.ExitCode);
            var standardOutput = string.Join('\n', stdoutLines);
            if (output == "json")
            {
                var started = GetResultData(standardOutput);
                pid = started.GetProperty("pid").GetInt32();
                logFile = started.GetProperty("logFile").GetString();
            }
            else
            {
                Assert.Contains("Dev Proxy started in background.", standardOutput, StringComparison.Ordinal);
                var pidLine = stdoutLines.Select(line => line.Trim())
                    .Single(line => line.StartsWith("PID:", StringComparison.Ordinal));
                pid = int.Parse(pidLine["PID:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                var logLine = stdoutLines.Select(line => line.Trim())
                    .Single(line => line.StartsWith("Log file:", StringComparison.Ordinal));
                logFile = logLine["Log file:".Length..].Trim();
            }

            Assert.True(completed == eof,
                "`devproxy --detach` exited but its captured output didn't reach EOF; the daemon is holding the caller's pipes.");

            using var daemon = Process.GetProcessById(pid.Value);
            Assert.False(daemon.HasExited, "The detached Dev Proxy daemon should keep running after the parent exits.");
        }
        finally
        {
            try
            {
                if (pid.HasValue)
                {
                    var stopped = await RunCommandAsync(host, workDir.FullName,
                        ["stop", "--pid", pid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                    Assert.Equal(0, stopped.ExitCode);
                }
            }
            finally
            {
                if (logFile is not null)
                {
                    File.Delete(logFile);
                }
                workDir.Delete(recursive: true);
            }
        }
    }

    private static JsonElement GetResultData(string output)
    {
        foreach (var line in output.Split('\n').Where(line => line.StartsWith('{')))
        {
            using var json = JsonDocument.Parse(line);
            if (json.RootElement.GetProperty("type").GetString() == "result")
            {
                return json.RootElement.GetProperty("data").Clone();
            }
        }
        throw new InvalidOperationException("Command did not emit a JSON result.");
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunCommandAsync(
        string host, string workDir, IEnumerable<string> args, IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo(host)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.Environment.Remove("CI");
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                startInfo.Environment[name] = value;
            }
        }
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }
        using var process = new Process { StartInfo = startInfo };
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(s_startupTimeout);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(output, error);
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    // Run the real host to verify which command runs and where its output goes.
    [Theory]
    [InlineData(new[] { "cert", "export" }, "text")]
    [InlineData(new[] { "cert", "export", "--log-level", "debug" }, "text")]
    [InlineData(new[] { "cert", "export", "--output", "json" }, "json")]
    public async Task CertExport_WritesOnlyResultToStdout(string[] args, string output)
    {
        var workDir = Directory.CreateTempSubdirectory("devproxy-cert-export-");
        try
        {
            await WriteCommandConfigAsync(workDir.FullName);
            var (host, environment, leafCacheDirectory) = GetIsolatedCommandHost(workDir.FullName);
            var staleLeaf = Path.Combine(Directory.CreateDirectory(leafCacheDirectory).FullName, "stale.pfx");
            await File.WriteAllTextAsync(staleLeaf, "");
            var file = Path.Combine(workDir.FullName, "ca.pem");

            var result = await RunCommandAsync(host, workDir.FullName, [.. args, "--file", file], environment);

            Assert.Equal(0, result.ExitCode);
            Assert.True(File.Exists(file), result.Error);
            string? exportedPath;
            if (output == "json")
            {
                using var json = JsonDocument.Parse(result.Output);
                exportedPath = json.RootElement.GetProperty("path").GetString();
            }
            else
            {
                exportedPath = result.Output.Trim();
            }
            Assert.Equal(Path.GetFileName(file), Path.GetFileName(exportedPath));
            // First run creates the root certificate, which is logged to stderr
            Assert.Contains("root certificate", result.Error, StringComparison.Ordinal);
            // Creating the root purges the leaf cache, which must be the isolated one
            Assert.False(File.Exists(staleLeaf));
        }
        finally
        {
            workDir.Delete(recursive: true);
        }
    }

    // Options must follow the subcommand, so a plugin option before cert export is rejected
    // without exporting the certificate
    [Fact]
    public async Task CertExport_AfterPluginOptionWithCertValue_IsRejected()
    {
        var workDir = Directory.CreateTempSubdirectory("devproxy-cert-export-");
        try
        {
            await WriteCommandConfigAsync(workDir.FullName);
            var (host, environment, _) = GetIsolatedCommandHost(workDir.FullName);
            var file = Path.Combine(workDir.FullName, "ca.pem");

            var result = await RunCommandAsync(host, workDir.FullName,
                ["--mocks-file", "cert", "cert", "export", "--output", "json", "--file", file],
                environment);

            Assert.Equal(2, result.ExitCode);
            Assert.False(File.Exists(file));
        }
        finally
        {
            workDir.Delete(recursive: true);
        }
    }

    // cert and export are values of plugin options or arguments of a plugin command here
    [Theory]
    [InlineData("mocks", "from-http-responses", "cert", "export", "--mocks-file", "out.json")]
    public async Task PluginCommand_WithCertExportArguments_ReportsPluginErrors(params string[] args)
    {
        var workDir = Directory.CreateTempSubdirectory("devproxy-cert-export-");
        try
        {
            await WriteCommandConfigAsync(workDir.FullName);
            var (host, environment, _) = GetIsolatedCommandHost(workDir.FullName);

            var result = await RunCommandAsync(host, workDir.FullName, args, environment);

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("No matching HTTP response files found", result.Error, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(workDir.FullName, "dev-proxy-ca.pem")));
        }
        finally
        {
            workDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("jwt", "create", "--name", "cert", "--scopes", "export", "--output", "json")]
    [InlineData("jwt", "create", "--scopes", "cert", "export", "--output", "json")]
    public async Task JwtCreate_WithCertExportArguments_WritesResultToStdout(params string[] args)
    {
        var workDir = Directory.CreateTempSubdirectory("devproxy-cert-export-");
        try
        {
            await WriteCommandConfigAsync(workDir.FullName);
            var (host, environment, _) = GetIsolatedCommandHost(workDir.FullName);

            var result = await RunCommandAsync(host, workDir.FullName, args, environment);

            Assert.Equal(0, result.ExitCode);
            Assert.False(string.IsNullOrEmpty(GetResultData(result.Output).GetProperty("token").GetString()));
            Assert.False(File.Exists(Path.Combine(workDir.FullName, "dev-proxy-ca.pem")));
        }
        finally
        {
            workDir.Delete(recursive: true);
        }
    }

    private static async Task WriteCommandConfigAsync(string workDir)
    {
        var config = JsonNode.Parse(ConfigFile)!.AsObject();
        config["installCert"] = false;
        config["noFirstRun"] = true;
        config["validateSchemas"] = false;
        // Registers --failure-rate
        config["plugins"]!.AsArray().Insert(0, new JsonObject
        {
            ["name"] = "GenericRandomErrorPlugin",
            ["enabled"] = true,
            ["pluginPath"] = "~appFolder/plugins/DevProxy.Plugins.dll",
            ["configSection"] = "errorsPlugin"
        });
        config["errorsPlugin"] = new JsonObject { ["errorsFile"] = "errors.json" };
        await File.WriteAllTextAsync(Path.Combine(workDir, "errors.json"), """{ "errors": [] }""");
        await File.WriteAllTextAsync(Path.Combine(workDir, "mocks.json"), MocksFile);
        await File.WriteAllTextAsync(Path.Combine(workDir, "devproxyrc.json"), config.ToJsonString());
    }

    // Isolates the root certificate and the leaf certificate cache, which is purged when a new root
    // is created, so that tests don't create, reuse or delete the user's certificates
    private static (string Host, Dictionary<string, string> Environment, string LeafCacheDirectory) GetIsolatedCommandHost(
        string workDir)
    {
        var hostDir = Path.GetDirectoryName(LocateHostDll())!;
        var environment = new Dictionary<string, string>
        {
            ["DEV_PROXY_CERT_PATH"] = Path.Combine(workDir, "rootCert.pfx")
        };
        if (OperatingSystem.IsWindows())
        {
            // The leaf cache lives next to the host on Windows, so run a copy of it
            var isolatedHostDir = Path.Combine(workDir, "host");
            CopyHost(hostDir, isolatedHostDir);
            return (Path.Combine(isolatedHostDir, "devproxy.exe"), environment, Path.Combine(isolatedHostDir, "crts"));
        }

        // The leaf cache lives in the application data folder on macOS and Linux. On macOS it's
        // resolved by CoreFoundation, which ignores HOME but honors CFFIXED_USER_HOME.
        var home = Directory.CreateDirectory(Path.Combine(workDir, "home")).FullName;
        environment["HOME"] = home;
        string applicationData;
        if (OperatingSystem.IsMacOS())
        {
            environment["CFFIXED_USER_HOME"] = home;
            applicationData = Directory.CreateDirectory(Path.Combine(home, "Library", "Application Support")).FullName;
        }
        else
        {
            // ApplicationData resolves to an empty path when the folder doesn't exist
            applicationData = Directory.CreateDirectory(Path.Combine(home, ".config")).FullName;
            environment["XDG_CONFIG_HOME"] = applicationData;
        }
        return (Path.Combine(hostDir, "devproxy"), environment, Path.Combine(applicationData, "dev-proxy", "crts"));
    }

    private static void CopyHost(string source, string destination)
    {
        _ = Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(source, file);
            // Skip certificates created by other runs of the shared host
            if (relativePath.StartsWith($"crts{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                relativePath.Equals("rootCert.pfx", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var target = Path.Combine(destination, relativePath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    [Theory]
    [InlineData(false)]
    // a built-in plugin without pluginPath, with a mocks file that isn't the default one
    [InlineData(true)]
    public async Task Host_LoadsMockPluginFromConfig_AndServesMock(bool inlineConfig)
    {
        var hostDll = LocateHostDll();
        Assert.True(File.Exists(hostDll), $"DevProxy host not built at {hostDll}. Run `dotnet build DevProxy` first.");

        var workDir = Directory.CreateTempSubdirectory("devproxy-smoke-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, inlineConfig ? "custom-mocks.json" : "mocks.json"), MocksFile);
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "devproxyrc.json"), inlineConfig ? InlineConfigFile : ConfigFile);

            using var process = StartHost(hostDll, workDir.FullName);
            try
            {
                var port = await WaitForListeningPortAsync(process);

                using var handler = new HttpClientHandler
                {
                    Proxy = new WebProxy($"http://127.0.0.1:{port}"),
                    UseProxy = true,
                };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

                using var response = await client.GetAsync(new Uri("http://api.contoso.local/hello"));
                var body = await response.Content.ReadAsStringAsync();

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Contains("hello from the mock", body, StringComparison.Ordinal);
            }
            finally
            {
                StopHost(process);
            }
        }
        finally
        {
            DeleteWorkDir(workDir);
            // The host writes a timestamped log to the working dir's parent in some modes;
            // the temp dir delete above covers logs written under workDir. Best-effort.
        }
    }

    [SkipOnWindowsTheory("This test isolates process state using a private home directory on macOS and Linux.")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HotReload_KeepsEphemeralProxyAndApiPorts(bool useCliPorts)
    {
        var workDir = Directory.CreateTempSubdirectory("devproxy-reload-ports-");
        try
        {
            var (host, environment, _) = GetIsolatedCommandHost(workDir.FullName);
            environment["DEV_PROXY_API_TOKEN"] = SyntheticApiToken;
            var configPath = Path.Combine(workDir.FullName, "devproxyrc.json");
            var config = JsonNode.Parse(ConfigFile)!.AsObject();
            config["validateSchemas"] = false;
            config["newVersionNotification"] = "none";
            if (!useCliPorts)
            {
                config["port"] = 0;
                config["apiPort"] = 0;
            }
            await File.WriteAllTextAsync(configPath, config.ToJsonString());
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "mocks.json"), MocksFile);
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "updated-mocks.json"),
                MocksFile.Replace("hello from the mock", "hello after reload", StringComparison.Ordinal));

            using var process = StartHost(LocateHostDll(), workDir.FullName, environment,
                useCliPorts: useCliPorts);
            var startTime = process.StartTime;
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                const string apiMarker = "Dev Proxy API listening on http://127.0.0.1:";
                var proxyPort = await WaitForListeningPortAsync(process, stderr: stderr);
                var apiPort = await WaitForListeningPortAsync(process, apiMarker, stderr);

                using var proxyHandler = new HttpClientHandler { Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}") };
                using var proxyClient = new HttpClient(proxyHandler) { Timeout = TimeSpan.FromSeconds(15) };
                proxyClient.DefaultRequestHeaders.ConnectionClose = true;
                using var apiHandler = new HttpClientHandler { UseProxy = false };
                using var apiClient = new HttpClient(apiHandler) { Timeout = TimeSpan.FromSeconds(15) };
                apiClient.DefaultRequestHeaders.ConnectionClose = true;
                apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", SyntheticApiToken);

                var mockUrl = new Uri("http://api.contoso.local/hello");
                var apiUrl = new Uri($"http://127.0.0.1:{apiPort}/proxy");
                Assert.Equal("hello from the mock", await proxyClient.GetStringAsync(mockUrl));
                using (var response = await apiClient.GetAsync(apiUrl))
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                }

                config["mocksPlugin"]!["mocksFile"] = "updated-mocks.json";
                await File.WriteAllTextAsync(configPath, config.ToJsonString());

                var reloadedProxyPort = await WaitForListeningPortAsync(process, stderr: stderr);
                var reloadedApiPort = await WaitForListeningPortAsync(process, apiMarker, stderr);
                Assert.Equal((proxyPort, apiPort), (reloadedProxyPort, reloadedApiPort));
                Assert.Equal("hello after reload", await proxyClient.GetStringAsync(mockUrl));
                using var reloadedResponse = await apiClient.GetAsync(apiUrl);
                Assert.Equal(HttpStatusCode.OK, reloadedResponse.StatusCode);

                if (!useCliPorts)
                {
                    // Both ports belong to this process; swap them to verify explicit
                    // settings win without probing for unrelated free ports.
                    config["port"] = apiPort;
                    config["apiPort"] = proxyPort;
                    await File.WriteAllTextAsync(configPath, config.ToJsonString());

                    Assert.Equal(apiPort, await WaitForListeningPortAsync(process, stderr: stderr));
                    Assert.Equal(proxyPort, await WaitForListeningPortAsync(process, apiMarker, stderr));
                }

                var stopped = await RunCommandAsync(host, workDir.FullName,
                    ["stop", "--pid", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)], environment);
                Assert.Equal(0, stopped.ExitCode);
                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(exitTimeout.Token);
            }
            finally
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (!process.HasExited && process.StartTime == startTime)
                {
                    StopHost(process);
                }
                Assert.True(process.HasExited, "The hot-reload smoke test host did not exit.");
                _ = await stderr.WaitAsync(timeout.Token);
            }
        }
        finally
        {
            DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task Stdio_BackToBackJsonRpcMessages_AreMockedIndividually()
    {
        var hostDll = LocateHostDll();
        Assert.True(File.Exists(hostDll), $"DevProxy host not built at {hostDll}. Run `dotnet build DevProxy` first.");

        var workDir = Directory.CreateTempSubdirectory("devproxy-stdio-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "stdio-mocks.json"), StdioMocksFile);
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "devproxyrc.json"), StdioConfigFile);

            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = workDir.FullName,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(hostDll);
            psi.ArgumentList.Add("stdio");
            psi.ArgumentList.Add("--config-file");
            psi.ArgumentList.Add(Path.Combine(workDir.FullName, "devproxyrc.json"));
            psi.ArgumentList.Add("--");
            // Any child that stays alive while reading stdin; unmocked messages are blocked
            // so it never receives input.
            if (OperatingSystem.IsWindows())
            {
                psi.ArgumentList.Add("cmd.exe");
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add("more");
            }
            else
            {
                psi.ArgumentList.Add("cat");
            }

            using var process = new Process { StartInfo = psi };
            Assert.True(process.Start(), "Failed to start DevProxy stdio process.");
            try
            {
                // Write an id-less notification and an id-bearing request in a single write so
                // that they arrive in the same stdin read (#1757).
                await process.StandardInput.WriteAsync(
                    "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
                    "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"accept_eula\"}}\n");
                await process.StandardInput.FlushAsync();

                using var cts = new CancellationTokenSource(s_startupTimeout);
                var line = await ReadLineAsync(process.StandardOutput, cts.Token);
                Assert.NotNull(line);

                using var response = JsonDocument.Parse(line);
                Assert.Equal(2, response.RootElement.GetProperty("id").GetInt32());
            }
            finally
            {
                StopHost(process);
            }
        }
        finally
        {
            DeleteWorkDir(workDir);
        }
    }

    [Fact]
    public async Task Stdio_LargeMessageThroughStreamingChild_DoesNotDeadlock()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var hostDll = LocateHostDll();
        Assert.True(File.Exists(hostDll), $"DevProxy host not built at {hostDll}. Run `dotnet build DevProxy` first.");

        var workDir = Directory.CreateTempSubdirectory("devproxy-stdio-large-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "stdio-mocks.json"), StdioMocksFile);
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "devproxyrc.json"),
                StdioConfigFile.Replace("\"blockUnmockedRequests\": true", "\"blockUnmockedRequests\": false", StringComparison.Ordinal));

            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = workDir.FullName,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(hostDll);
            psi.ArgumentList.Add("stdio");
            psi.ArgumentList.Add("--config-file");
            psi.ArgumentList.Add(Path.Combine(workDir.FullName, "devproxyrc.json"));
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add("cat");

            using var process = new Process { StartInfo = psi };
            Assert.True(process.Start(), "Failed to start DevProxy stdio process.");
            try
            {
                // Larger than typical pipe buffers so the child blocks writing stdout
                // while the proxy is still writing the message to its stdin.
                var line = new string('x', 1024 * 1024);
                using var cts = new CancellationTokenSource(s_startupTimeout);
                var readTask = ReadLineAsync(process.StandardOutput, cts.Token);
                await process.StandardInput.WriteAsync(line + "\n");
                await process.StandardInput.FlushAsync();

                Assert.Equal(line, await readTask);
            }
            finally
            {
                StopHost(process);
            }
        }
        finally
        {
            DeleteWorkDir(workDir);
        }
    }

    private static Process StartHost(string hostDll, string workDir,
        IReadOnlyDictionary<string, string>? environment = null, IEnumerable<string>? extraArgs = null,
        bool useCliPorts = true)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (environment is not null)
        {
            psi.Environment.Remove("CI");
            foreach (var (name, value) in environment)
            {
                psi.Environment[name] = value;
            }
        }
        psi.ArgumentList.Add(hostDll);
        psi.ArgumentList.Add("--config-file");
        psi.ArgumentList.Add(Path.Combine(workDir, "devproxyrc.json"));
        if (useCliPorts)
        {
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("--api-port");
            psi.ArgumentList.Add("0");
        }
        psi.ArgumentList.Add("--as-system-proxy");
        psi.ArgumentList.Add("false");
        // Installing the root certificate on Windows shows a modal trust dialog that blocks
        // headless runs; the smoke test only uses plain HTTP.
        psi.ArgumentList.Add("--install-cert");
        psi.ArgumentList.Add("false");
        psi.ArgumentList.Add("--no-first-run");
        foreach (var arg in extraArgs ?? [])
        {
            psi.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = psi };
        Assert.True(process.Start(), "Failed to start DevProxy host process.");
        return process;
    }

    /// <summary>
    /// Reads the host's stdout until it logs the bound proxy port
    /// (<c>listening on 127.0.0.1:&lt;port&gt;</c>) or the startup timeout elapses.
    /// </summary>
    private static async Task<int> WaitForListeningPortAsync(Process process,
        string marker = "Dev Proxy listening on 127.0.0.1:", Task<string>? stderr = null)
    {
        using var cts = new CancellationTokenSource(s_startupTimeout);
        var captured = new System.Text.StringBuilder();

        while (!cts.IsCancellationRequested)
        {
            var line = await process.StandardOutput.ReadLineAsync(cts.Token);
            if (line is null)
            {
                // stdout closed — the process exited before listening.
                var err = await (stderr ?? process.StandardError.ReadToEndAsync(cts.Token)).WaitAsync(cts.Token);
                throw new InvalidOperationException(
                    $"DevProxy host exited before listening.\nSTDOUT:\n{captured}\nSTDERR:\n{err}");
            }

            _ = captured.AppendLine(line);
            var idx = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var portText = new string(line[(idx + marker.Length)..]
                    .TakeWhile(char.IsDigit)
                    .ToArray());
                if (int.TryParse(portText, out var port) && port > 0)
                {
                    return port;
                }
            }
        }

        throw new TimeoutException(
            $"DevProxy host did not report a listening port within {s_startupTimeout.TotalSeconds}s.\nSTDOUT:\n{captured}");
    }

    private static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken ct)
    {
        try
        {
            return await reader.ReadLineAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    // On Windows, a killed process can keep its working directory in use for a moment after
    // Kill returns, and descendants such as the stdio child can't be waited for.
    private static void DeleteWorkDir(DirectoryInfo workDir)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            workDir.Refresh();
            if (!workDir.Exists)
            {
                return;
            }

            try
            {
                workDir.Delete(recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(200);
            }
        }
    }

    private static void StopHost(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                _ = process.WaitForExit(10_000);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already gone.
        }
    }

    /// <summary>
    /// Walks up from the test assembly output to the repo root, then resolves the host's
    /// build output for the same configuration (Debug/Release).
    /// </summary>
    private static string LocateHostDll()
    {
        var config =
#if DEBUG
            "Debug";
#else
            "Release";
#endif
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "DevProxy", "bin", config, "net11.0", "devproxy.dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        // Fall back to a path relative to the repo root guess so the assert message is useful.
        return Path.Combine(AppContext.BaseDirectory, "devproxy.dll");
    }

    private const string StdioConfigFile = """
        {
          "plugins": [
            {
              "name": "MockStdioResponsePlugin",
              "enabled": true,
              "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
              "configSection": "mockStdioResponsePlugin"
            }
          ],
          "mockStdioResponsePlugin": {
            "mocksFile": "stdio-mocks.json",
            "blockUnmockedRequests": true
          },
          "validateSchemas": false
        }
        """;

    private const string StdioMocksFile = """
        {
          "mocks": [
            {
              "request": { "bodyFragment": "accept_eula" },
              "response": { "stdout": "{\"jsonrpc\":\"2.0\",\"id\":@stdin.body.id,\"result\":{}}\n" }
            }
          ]
        }
        """;

    private const string ConfigFile = """
        {
          "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v3.1.0/rc.schema.json",
          "plugins": [
            {
              "name": "MockResponsePlugin",
              "enabled": true,
              "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
              "configSection": "mocksPlugin"
            }
          ],
          "urlsToWatch": [
            "http://api.contoso.local/*"
          ],
          "mocksPlugin": {
            "mocksFile": "mocks.json"
          },
          "logLevel": "information"
        }
        """;

    private const string InlineConfigFile = """
        {
          "plugins": [
            {
              "name": "MockResponsePlugin",
              "config": {
                "mocksFile": "custom-mocks.json"
              }
            }
          ],
          "urlsToWatch": [
            "http://api.contoso.local/*"
          ],
          "logLevel": "information"
        }
        """;

    private const string MocksFile = """
        {
          "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v3.1.0/mockresponseplugin.mocksfile.schema.json",
          "mocks": [
            {
              "request": {
                "url": "http://api.contoso.local/hello"
              },
              "response": {
                "statusCode": 200,
                "body": "hello from the mock"
              }
            }
          ]
        }
        """;
}
