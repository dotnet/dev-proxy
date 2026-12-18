// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Commands;
using DevProxy.Proxy;
using Microsoft.Extensions.Logging.Abstractions;
using System.CommandLine;
using Xunit;

namespace DevProxy.Tests;

public class RunCommandTests
{
    [Fact]
    public void SplitArgs_SplitsAtFirstSeparator()
    {
        var (devProxyArgs, childArgs) = RunCommand.SplitArgs(["-c", "rc.json", "--", "node", "app.js", "--", "--port", "1"]);

        Assert.Equal(["-c", "rc.json"], devProxyArgs);
        Assert.Equal(["node", "app.js", "--", "--port", "1"], childArgs);
    }

    [Fact]
    public void SplitArgs_WithoutSeparator_HasNoCommand()
    {
        var (devProxyArgs, childArgs) = RunCommand.SplitArgs(["-c", "rc.json", "node"]);

        Assert.Equal(["-c", "rc.json", "node"], devProxyArgs);
        Assert.Empty(childArgs);
    }

    [Fact]
    public void CreateStartInfo_PassesArgumentsUnchangedAndSetsEnvironment()
    {
        var startInfo = RunCommand.CreateStartInfo(
            ["node", "app.js", "a b", "--port", "\"q\""],
            new Dictionary<string, string> { ["HTTPS_PROXY"] = "http://127.0.0.1:1234" });

        Assert.Equal("node", startInfo.FileName);
        Assert.Equal(["app.js", "a b", "--port", "\"q\""], startInfo.ArgumentList);
        Assert.False(startInfo.UseShellExecute);
        Assert.False(startInfo.RedirectStandardOutput);
        Assert.Equal("http://127.0.0.1:1234", startInfo.Environment["HTTPS_PROXY"]);
    }

    [Theory]
    [InlineData("npm", "a;b", new[] { "b/npm", "b/npm.cmd" }, "b/npm.cmd")]
    [InlineData("npm", "a;b", new[] { "cwd/npm.cmd", "a/npm.exe" }, "cwd/npm.cmd")]
    [InlineData("npm", "\"a\";;b", new[] { "a/npm.CMD" }, "a/npm.CMD")]
    [InlineData("tool.cmd", "a", new[] { "a/tool.cmd" }, "a/tool.cmd")]
    [InlineData("python3.11", "a", new[] { "a/python3.11.exe" }, "a/python3.11.exe")]
    [InlineData("tools/run", "a", new[] { "a/tools/run.bat", "cwd/tools/run.bat" }, "cwd/tools/run.bat")]
    [InlineData("missing", "a", new[] { "a/missing" }, null)]
    public void FindWindowsCommand_ResolvesLikeAShell(string command, string path, string[] files, string? expected)
    {
        static string Full(string relative) => Path.Join("root", relative.Replace('/', Path.DirectorySeparatorChar));
        // Windows file names are case-insensitive.
        var existing = files.Select(Full).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pathDirectories = string.Join(';', path.Split(';').Select(d => d.Length == 0 ? d : d.StartsWith('"') ? $"\"{Full(d.Trim('"'))}\"" : Full(d)));

        var resolved = RunCommand.FindWindowsCommand(command.Replace('/', Path.DirectorySeparatorChar), Full("cwd"), pathDirectories, ".COM;.EXE;.BAT;.CMD", existing.Contains);

        Assert.Equal(expected is null ? null : Full(expected), resolved, ignoreCase: true);
    }

    [Theory]
    [InlineData(new[] { "test" }, null)]
    [InlineData(new[] { "a b", "x=y", "" }, null)]
    [InlineData(new[] { "a&b" }, "a&b")]
    [InlineData(new[] { "ok", "100%" }, "100%")]
    [InlineData(new[] { "say \"hi\"" }, "say \"hi\"")]
    [InlineData(new[] { "a|b" }, "a|b")]
    [InlineData(new[] { "line\nbreak" }, "line\nbreak")]
    public void FindCmdUnsafeArgument_FindsCmdMetacharacters(string[] args, string? expected)
    {
        Assert.Equal(expected, RunCommand.FindCmdUnsafeArgument(@"C:\tools\npm.cmd", args));
    }

    [Fact]
    public void FindCmdUnsafeArgument_ChecksBatchFilePath()
    {
        Assert.Equal(@"C:\100%\npm.cmd", RunCommand.FindCmdUnsafeArgument(@"C:\100%\npm.cmd", ["test"]));
    }

    [Fact]
    public void CreateCmdArguments_QuotesBatchFileAndArgumentsThatNeedIt()
    {
        var arguments = RunCommand.CreateCmdArguments(@"C:\my tools\npm.cmd", ["test", "a b", "", "--x=y", @"d\ e\", @"f\"]);

        Assert.Equal(@"/d /s /c """"C:\my tools\npm.cmd"" test ""a b"" """" ""--x=y"" ""d\ e\\"" f\""", arguments);
    }

    // Runs a real batch file through cmd.exe, so it runs only on Windows.
    [Fact]
    public async Task CreateStartInfo_RunsBatchFileWithArgumentsOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Directory.CreateTempSubdirectory("devproxy run ");
        try
        {
            var outputPath = Path.Join(folder.FullName, "out.txt");
            await File.WriteAllTextAsync(Path.Join(folder.FullName, "tool.cmd"), """
                @echo off
                > "%~dp0out.txt" echo [%1] [%2] [%3] [%HTTPS_PROXY%]
                exit /b 7
                """.ReplaceLineEndings("\r\n"));
            var resolved = RunCommand.FindWindowsCommand("tool", folder.FullName, null, null, File.Exists);
            Assert.Equal(Path.Join(folder.FullName, "tool.cmd"), resolved, ignoreCase: true);

            var startInfo = RunCommand.CreateStartInfo(
                ["tool", "test", "a b", "x=y"],
                new Dictionary<string, string> { ["HTTPS_PROXY"] = "http://127.0.0.1:1234" },
                resolved);
            using var process = System.Diagnostics.Process.Start(startInfo)!;
            await process.WaitForExitAsync();

            Assert.Equal(7, process.ExitCode);
            Assert.Equal("[test] [\"a b\"] [\"x=y\"] [http://127.0.0.1:1234]", (await File.ReadAllTextAsync(outputPath)).Trim());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WaitForChildAsync_WhenStopping_StopsCommandAndItsChildProcesses()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var startInfo = new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", "sleep 60 & echo $!; wait"])
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var grandchildPid = int.Parse((await process.StandardOutput.ReadLineAsync())!, System.Globalization.CultureInfo.InvariantCulture);
        using var stopping = new CancellationTokenSource();

        var wait = RunCommand.WaitForChildAsync(process, "sh", NullLogger.Instance, stopping.Token);
        Assert.False(wait.IsCompleted);
        await stopping.CancelAsync();
        _ = await wait.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(process.HasExited);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (IsRunning(grandchildPid) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }
        Assert.False(IsRunning(grandchildPid));

        static bool IsRunning(int pid)
        {
            using var ps = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ps", ["-o", "stat=", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture)])
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            })!;
            var state = ps.StandardOutput.ReadToEnd().Trim();
            ps.WaitForExit();
            // A killed process that hasn't been reaped yet shows as a zombie.
            return state.Length > 0 && !state.StartsWith('Z');
        }
    }

    [Fact]
    public void RunCommand_AcceptsSummaryOptions()
    {
        var rootOptions = DevProxyCommand.CreateRootOptions(new ProxyConfiguration(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), isUnattended: false));
        var command = new RunCommand(NullLogger<RunCommand>.Instance, DevProxyCommand.SelectRunCommandOptions(rootOptions)) { ChildArgs = ["node"] };
        var root = new RootCommand { command };

        var result = root.Parse(["run", DevProxyCommand.SummaryOptionName, DevProxyCommand.LogFileOptionName, "run.log"]);

        Assert.Empty(result.Errors);
        Assert.True(result.GetValue<bool?>(DevProxyCommand.SummaryOptionName));
        Assert.Equal("run.log", result.GetValue<string?>(DevProxyCommand.LogFileOptionName));
    }

    [Theory]
    [InlineData(new string[] { }, new[] { "node" }, null)]
    [InlineData(new[] { "node" }, new string[] { }, "Put the command after '--'")]
    [InlineData(new string[] { }, new string[] { }, "Specify the command to run")]
    public void Validator_RequiresCommandAfterSeparator(string[] devProxyArgs, string[] childArgs, string? expectedError)
    {
        var command = new RunCommand(NullLogger<RunCommand>.Instance, []) { ChildArgs = childArgs };
        var root = new RootCommand { command };

        var result = root.Parse(["run", .. devProxyArgs]);

        if (expectedError is null)
        {
            Assert.Empty(result.Errors);
        }
        else
        {
            Assert.Contains(result.Errors, e => e.Message.Contains(expectedError, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(true, new string[] { }, FailOn.Violations | FailOn.NoTraffic)]
    [InlineData(true, new[] { "--fail-on", "violations" }, FailOn.Violations)]
    [InlineData(true, new[] { "--fail-on", "not-verified" }, FailOn.NotVerified)]
    [InlineData(false, new string[] { }, FailOn.None)]
    [InlineData(false, new[] { "--fail-on", "no-traffic" }, FailOn.NoTraffic)]
    public void ResolveFailOn_RunDefaultsUnlessFailOnIsSpecified(bool isRun, string[] args, FailOn expected)
    {
        var root = new RootCommand { new Option<string[]>(DevProxyCommand.FailOnOptionName) };

        var failOn = DevProxyCommand.ResolveFailOn(root.Parse(args), isRun);

        Assert.Equal(expected, failOn);
    }

    [Theory]
    [InlineData(true, "run", "--", "node")]
    [InlineData(true, "run")]
    [InlineData(false)]
    [InlineData(false, "-c", "rc.json", "run")]
    [InlineData(false, "stdio", "run")]
    public void IsRunSubcommand_DetectsSubcommandOnlyAsFirstArgument(bool expected, params string[] args) =>
        Assert.Equal(expected, DevProxyCommand.IsRunSubcommand(args));

    [Fact]
    public void GetDevProxyArgs_DropsTheCommandOfRun()
    {
        Assert.Equal(
            ["devproxy", "run", "--no-color", "-c", "rc.json"],
            DevProxyCommand.GetDevProxyArgs(["devproxy", "run", "--no-color", "-c", "rc.json", "--", "docker", "run", "-d", "--no-color", DevProxyCommand.InternalDaemonOptionName]));
    }

    [Fact]
    public void GetDevProxyArgs_KeepsOtherCommandLinesUnchanged()
    {
        string[] args = ["devproxy", "--detach", "--", "run"];

        Assert.Same(args, DevProxyCommand.GetDevProxyArgs(args));
    }

    [Fact]
    public void ApplyRunCommandSettings_StartsOwnedInstanceWithoutMachineWideChanges()
    {
        var config = new FakeProxyConfiguration
        {
            AsSystemProxy = true,
            InstallCert = true,
            NoFirstRun = false,
            NoWatch = false,
            Port = 8000,
            ApiPort = 8897
        };

        DevProxyCommand.ApplyRunCommandSettings(config);

        Assert.False(config.AsSystemProxy);
        Assert.False(config.InstallCert);
        Assert.True(config.NoFirstRun);
        Assert.True(config.NoWatch);
        Assert.Equal(0, config.Port);
        Assert.Equal(0, config.ApiPort);
    }
}
