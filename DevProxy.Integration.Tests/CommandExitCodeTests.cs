// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace DevProxy.Integration.Tests;

/// <summary>
/// Spawns the real DevProxy host to verify that CLI commands return a non-zero
/// exit code when they fail, so scripts and agents can rely on it.
/// </summary>
[Collection("process-smoke")]
public sealed class CommandExitCodeTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(90);

    [Theory]
    [InlineData("text")]
    [InlineData("json")]
    public async Task Startup_ConflictingIncludes_WarnsOnceAboutMissingVariableBeforeConflict(string format)
    {
        using var workDir = new TempDir();
        var variable = $"DEVPROXY_TEST_LEVEL_{Guid.NewGuid():N}";
        var first = Path.Combine(workDir.Path, "a.json");
        var second = Path.Combine(workDir.Path, "b.json");
        var root = Path.Combine(workDir.Path, "root.json");
        await File.WriteAllTextAsync(root, """{ "include": ["a.json", "b.json"] }""");
        await File.WriteAllTextAsync(first, """{ "logLevel": "debug" }""");
        await File.WriteAllTextAsync(second, JsonSerializer.Serialize(new { logLevel = $"${{{variable}}}" }));

        var env = new Dictionary<string, string>
        {
            ["DEV_PROXY_CERT_PATH"] = Path.Combine(workDir.Path, "rootCert.pfx")
        };
        var (exitCode, stdout, stderr) = await RunHostWithStreamsAsync(workDir.Path, env,
            // An absolute path keeps reported paths stable when the temp dir is a symlink (e.g. /var -> /private/var on macOS)
            "-c", root, "--output", format, "--as-system-proxy", "false", "--install-cert", "false", "--port", "0", "--api-port", "0");

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain(variable, stdout, StringComparison.Ordinal);
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var warning = Assert.Single(lines, line => line.Contains(variable, StringComparison.Ordinal));
        var conflict = Assert.Single(lines, line => line.Contains("Setting 'logLevel' has different values", StringComparison.Ordinal));
        Assert.True(Array.IndexOf(lines, warning) < Array.IndexOf(lines, conflict));
        Assert.Contains(first, conflict, StringComparison.Ordinal);
        Assert.Contains(second, conflict, StringComparison.Ordinal);

        if (format == "json")
        {
            var entry = JsonElement.Parse(warning);
            Assert.Equal("log", entry.GetProperty("type").GetString());
            Assert.Equal("warning", entry.GetProperty("level").GetString());
            warning = entry.GetProperty("message").GetString();
        }
        Assert.StartsWith($"Environment variable {variable} referenced in {second} isn't set", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfigNew_Succeeds_ReturnsZero()
    {
        using var workDir = new TempDir();

        var (exitCode, output) = await RunHostAsync(workDir.Path, "config", "new", "myconfig.json");

        Assert.True(exitCode == 0, output);
        Assert.True(File.Exists(Path.Combine(workDir.Path, "myconfig.json")), output);
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("--help")]
    [InlineData("jwt --help")]
    public async Task NonProxyCommands_DoNotCreateRootCertificate(string args)
    {
        using var workDir = new TempDir();
        var rootCertPath = Path.Combine(workDir.Path, "rootCert.pfx");
        var env = new Dictionary<string, string>
        {
            ["DEV_PROXY_CERT_PATH"] = rootCertPath,
        };

        var (exitCode, output) = await RunHostAsync(workDir.Path, env, args.Split(' '));

        Assert.True(exitCode == 0, output);
        Assert.False(File.Exists(rootCertPath), output);
    }

    [Theory]
    [InlineData("warning")]
    [InlineData("none")]
    public async Task ConfigNew_JsonOutputAboveInformation_EmitsResultRecord(string logLevel)
    {
        using var workDir = new TempDir();

        var (exitCode, output, stdout) = await RunHostWithStdoutAsync(workDir.Path, "config", "new", "myconfig.json", "--output", "json", "--log-level", logLevel);

        Assert.True(exitCode == 0, output);
        var results = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonElement.Parse(line))
            .Where(entry => entry.GetProperty("type").GetString() == "result")
            .ToArray();
        var result = Assert.Single(results);
        Assert.EndsWith("myconfig.json", result.GetProperty("data").GetProperty("path").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfigNew_Fails_ReturnsNonZero()
    {
        using var workDir = new TempDir();

        var (exitCode, output) = await RunHostAsync(workDir.Path, "config", "new", Path.Combine("missing-folder", "myconfig.json"));

        Assert.True(exitCode != 0, output);
    }

    [Fact]
    public async Task ConfigGet_DownloadFails_ReturnsNonZero()
    {
        using var workDir = new TempDir();
        var configId = $"devproxy-exitcode-test-{Guid.NewGuid():N}";
        // Route the GitHub request through an unreachable proxy so the download fails without network access.
        var env = new Dictionary<string, string>
        {
            ["HTTPS_PROXY"] = "http://127.0.0.1:1",
            ["HTTP_PROXY"] = "http://127.0.0.1:1",
            ["NO_PROXY"] = "",
        };

        try
        {
            var (exitCode, output) = await RunHostAsync(workDir.Path, env, "config", "get", configId);

            Assert.True(exitCode != 0, output);
        }
        finally
        {
            var configsFolder = Path.Combine(DevProxy.Abstractions.Utils.ProxyUtils.DataFolder, "configs");
            if (Directory.Exists(configsFolder))
            {
                foreach (var dir in Directory.GetDirectories(configsFolder, $"{configId}*"))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
        }
    }

    [Fact]
    public async Task MocksFromHttpResponses_Succeeds_ReturnsZero()
    {
        using var workDir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "devproxyrc.json"), ConfigFile);
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "response.http"), "HTTP/1.1 200 OK\nContent-Type: text/plain\n\nhello");

        var (exitCode, output) = await RunHostAsync(workDir.Path, "mocks", "from-http-responses", "*.http", "--mocks-file", "mocks.json");

        Assert.True(exitCode == 0, output);
        Assert.True(File.Exists(Path.Combine(workDir.Path, "mocks.json")), output);
    }

    [Fact]
    public async Task MocksFromHttpResponses_NoMatchingFiles_ReturnsNonZero()
    {
        using var workDir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "devproxyrc.json"), ConfigFile);

        var (exitCode, output) = await RunHostAsync(workDir.Path, "mocks", "from-http-responses", "*.http", "--mocks-file", "mocks.json");

        Assert.True(exitCode != 0, output);
    }

    [Fact]
    public async Task MocksFromHttpResponses_InvalidFile_ReturnsNonZero()
    {
        using var workDir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "devproxyrc.json"), ConfigFile);
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "response.http"), "not an http response");

        var (exitCode, output) = await RunHostAsync(workDir.Path, "mocks", "from-http-responses", "*.http", "--mocks-file", "mocks.json");

        Assert.True(exitCode != 0, output);
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\nInvalidHeader\n\nhello", "hello")]
    [InlineData("HTTP/1.1 200 OK\nContent-Type: application/json\n\n{invalid}", "{invalid}")]
    public async Task MocksFromHttpResponses_LoggedParseError_ReturnsNonZeroAndPreservesMocks(string response, string body)
    {
        using var workDir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "devproxyrc.json"), ConfigFile);
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "invalid.http"), response);
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "valid.http"), "HTTP/1.1 201 Created\n\nvalid");

        var (exitCode, output) = await RunHostAsync(workDir.Path, "mocks", "from-http-responses", "*.http", "--mocks-file", "mocks.json");

        Assert.True(exitCode != 0, output);
        using var mocks = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(workDir.Path, "mocks.json")));
        var responses = mocks.RootElement.GetProperty("mocks").EnumerateArray()
            .Select(mock => mock.GetProperty("response")).ToArray();
        Assert.Equal(2, responses.Length);
        Assert.Contains(responses, response => response.GetProperty("statusCode").GetInt32() == 200 &&
            response.GetProperty("body").GetString() == body);
        Assert.Contains(responses, response => response.GetProperty("statusCode").GetInt32() == 201 &&
            response.GetProperty("body").GetString() == "valid");
    }

    [Theory]
    [InlineData("--output", "json", "--port", "abc")]
    [InlineData("--port", "abc", "--output", "json")]
    [InlineData("--output", "json", "--unknown-option")]
    [InlineData("--output", "json", "--log-level", "None", "--port", "abc")]
    [InlineData("jwt", "create", "--valid-for", "abc", "--output", "json")]
    [InlineData("plugin", "list", "--output", "json", "--unknown-option")]
    public async Task ParseError_JsonOutput_WritesJsonErrorsAndReturnsTwo(params string[] args)
    {
        using var workDir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "devproxyrc.json"), ConfigFile);

        var (exitCode, stdout, stderr) = await RunHostWithStreamsAsync(workDir.Path, new Dictionary<string, string>(), args);
        var output = $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}";

        Assert.True(exitCode == 2, output);
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(lines.Length > 0, output);
        foreach (var line in lines)
        {
            using var entry = JsonDocument.Parse(line);
            Assert.Equal("log", entry.RootElement.GetProperty("type").GetString());
            Assert.Equal("error", entry.RootElement.GetProperty("level").GetString());
            Assert.False(string.IsNullOrEmpty(entry.RootElement.GetProperty("message").GetString()), output);
            Assert.True(entry.RootElement.TryGetProperty("timestamp", out _), output);
        }
    }

    [Fact]
    public async Task ParseError_TextOutput_WritesPlainTextAndReturnsTwo()
    {
        using var workDir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(workDir.Path, "devproxyrc.json"), ConfigFile);

        var (exitCode, stdout, stderr) = await RunHostWithStreamsAsync(workDir.Path, new Dictionary<string, string>(), "--port", "abc");
        var output = $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}";

        Assert.True(exitCode == 2, output);
        Assert.Contains("'abc' is not a valid port.", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("{", stderr, StringComparison.Ordinal);
    }

    private static Task<(int ExitCode, string Output)> RunHostAsync(string workDir, params string[] args) =>
        RunHostAsync(workDir, new Dictionary<string, string>(), args);

    private static async Task<(int ExitCode, string Output)> RunHostAsync(string workDir, Dictionary<string, string> env, params string[] args)
    {
        var (exitCode, stdout, stderr) = await RunHostWithStreamsAsync(workDir, env, args);
        return (exitCode, $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}");
    }

    private static async Task<(int ExitCode, string Output, string Stdout)> RunHostWithStdoutAsync(string workDir, params string[] args)
    {
        var (exitCode, stdout, stderr) = await RunHostWithStreamsAsync(workDir, new Dictionary<string, string>(), args);
        return (exitCode, $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}", stdout);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunHostWithStreamsAsync(string workDir, Dictionary<string, string> env, params string[] args)
    {
        var hostDll = LocateHostDll();
        Assert.True(File.Exists(hostDll), $"DevProxy host not built at {hostDll}. Run `dotnet build DevProxy` first.");

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(hostDll);
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        foreach (var (key, value) in env)
        {
            psi.Environment[key] = value;
        }

        using var process = new Process { StartInfo = psi };
        Assert.True(process.Start(), "Failed to start DevProxy host process.");
        process.StandardInput.Close();

        using var cts = new CancellationTokenSource(s_timeout);
        var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = process.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"DevProxy host did not exit within {s_timeout.TotalSeconds}s.");
        }

        return (process.ExitCode, await stdout, await stderr);
    }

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

        return Path.Combine(AppContext.BaseDirectory, "devproxy.dll");
    }

    private sealed class TempDir : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("devproxy-exitcode-");

        public string Path => _dir.FullName;

        public void Dispose()
        {
            try
            {
                _dir.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private const string ConfigFile = """
        {
          "plugins": [
            {
              "name": "MockResponsePlugin",
              "enabled": true,
              "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll"
            }
          ],
          "urlsToWatch": [
            "https://api.contoso.local/*"
          ]
        }
        """;
}
