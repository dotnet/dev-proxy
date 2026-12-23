// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy;
using System.Buffers;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;

namespace DevProxy.Commands;

/// <summary>
/// <c>devproxy run [options] -- &lt;command&gt;</c>: starts an owned Dev Proxy instance
/// without changing machine-wide settings, runs the command with its traffic routed through
/// the proxy, and stops the proxy when the command exits.
/// </summary>
sealed class RunCommand : Command
{
    internal const string CommandName = "run";
    internal const string CommandSeparator = "--";
    // Shells use 127 when a command can't be found or started.
    internal const int CommandNotStartedExitCode = 127;
    internal const FailOn DefaultFailOn = FailOn.Violations | FailOn.NoTraffic;
    internal const string Usage = "devproxy run [options] -- <command> [args...]";
    internal const int InvalidUsageExitCode = 2;
    private const string DefaultPathExt = ".COM;.EXE;.BAT;.CMD";
    // cmd.exe expands or interprets these even in quoted arguments, or they end quoting.
    private static readonly SearchValues<char> CmdMetacharacters = SearchValues.Create("^&|<>%!\"\r\n");
    private static readonly SearchValues<char> CmdArgumentDelimiters = SearchValues.Create(" \t,;=");

    private readonly ILogger _logger;

    public Argument<string[]> CommandArgument { get; } = new("command")
    {
        Description = $"The command to run and its arguments. Put them after '{CommandSeparator}' so Dev Proxy passes them to the command unchanged",
        Arity = ArgumentArity.ZeroOrMore,
        HelpName = "command"
    };

    /// <summary>
    /// The command and its arguments: everything after the first <c>--</c>.
    /// Set by <see cref="SplitArgs"/> before the command line is parsed.
    /// </summary>
    internal string[] ChildArgs { get; set; } = [];

    public RunCommand(ILogger<RunCommand> logger, IEnumerable<Option> options) :
        base(CommandName, $"""
            Run a command with its traffic routed through Dev Proxy and get a verdict.
            Starts Dev Proxy on free ports without registering it as the system proxy or
            installing its certificate, runs the command with proxy and certificate environment
            variables, and stops Dev Proxy when the command exits.
            Dev Proxy logs and the run summary go to stderr. stdout belongs to the command.

            Sets for the command: HTTP_PROXY, HTTPS_PROXY, http_proxy, https_proxy,
            NO_PROXY and no_proxy (adds localhost, 127.0.0.1, ::1), NODE_EXTRA_CA_CERTS,
            NODE_USE_ENV_PROXY, SSL_CERT_FILE, REQUESTS_CA_BUNDLE, CURL_CA_BUNDLE,
            GIT_SSL_CAINFO and AWS_CA_BUNDLE (start from an existing CA file), and
            JAVA_TOOL_OPTIONS (appends proxy and trust store options to an existing value).
            On Windows, also sets CURL_HOME to a folder with a curl config file that keeps
            your curl settings and trusts the CA bundle, because curl ignores CURL_CA_BUNDLE there.

            On Windows, the command is resolved through PATH and PATHEXT, and batch files
            (.cmd, .bat), such as npm.cmd, run through cmd.exe. Arguments to a batch file
            can't contain ^ & | < > % ! or ". To use them, run cmd /d /c explicitly.

            Exit codes:
              <command's exit code>  When the command exits with a non-zero exit code
              0    Success
              1    Dev Proxy couldn't start
              2    Invalid input or usage
              3    Run verdict violations, with --fail-on violations (default)
              4    Run verdict no-traffic, with --fail-on no-traffic (default)
              5    Run verdict not-verified, with --fail-on not-verified
              {CommandNotStartedExitCode}  The command couldn't be started
            """)
    {
        _logger = logger;

        Add(CommandArgument);
        this.AddOptions(options.OrderByName());
        Validators.Add(result =>
        {
            if (result.GetValue(CommandArgument) is { Length: > 0 })
            {
                result.AddError($"Put the command after '{CommandSeparator}'. Use: {Usage}");
            }
            else if (ChildArgs.Length == 0)
            {
                result.AddError($"Specify the command to run. Use: {Usage}");
            }
        });

        HelpExamples.Add(this, [
            ("devproxy run -- npm test", "Run tests through Dev Proxy"),
            ("devproxy run -c devproxyrc.json -- node app.js", "With custom config"),
            ("devproxy run --fail-on violations -- curl https://api.example.com", "Don't fail when there's no traffic"),
        ]);
    }

    /// <summary>
    /// Splits the arguments of <c>devproxy run</c> at the first <c>--</c> into Dev Proxy
    /// arguments and the command to run, so the command's arguments are never parsed
    /// as Dev Proxy options.
    /// </summary>
    internal static (string[] DevProxyArgs, string[] ChildArgs) SplitArgs(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var separator = Array.IndexOf(args, CommandSeparator);
        return separator < 0
            ? (args, [])
            : (args[..separator], args[(separator + 1)..]);
    }

    /// <summary>
    /// Resolves a command on Windows like a shell does, so that commands such as
    /// <c>npm</c> resolve to <c>npm.cmd</c>. Searches the current directory and then
    /// <c>PATH</c>, trying each extension in <c>PATHEXT</c>. A command with a directory
    /// is resolved only against that directory.
    /// </summary>
    /// <returns>The path of the command, or <see langword="null"/> when it isn't found.</returns>
    internal static string? FindWindowsCommand(string command, string currentDirectory, string? path, string? pathExt, Func<string, bool> fileExists)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        ArgumentNullException.ThrowIfNull(currentDirectory);
        ArgumentNullException.ThrowIfNull(fileExists);

        var extensions = (string.IsNullOrWhiteSpace(pathExt) ? DefaultPathExt : pathExt)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hasKnownExtension = extensions.Contains(Path.GetExtension(command), StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> basePaths = command.AsSpan().IndexOfAny(['\\', '/', ':']) >= 0
            ? [Path.IsPathRooted(command) ? command : Path.Join(currentDirectory, command)]
            : new[] { currentDirectory }
                .Concat((path ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(directory => directory.Trim('"'))
                    .Where(directory => directory.Length > 0))
                .Select(directory => Path.Join(directory, command));

        return basePaths
            .SelectMany(basePath => hasKnownExtension ? [basePath] : extensions.Select(extension => basePath + extension))
            .FirstOrDefault(fileExists);
    }

    internal static bool IsBatchFile(string path) =>
        Path.GetExtension(path) is var extension &&
        (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns the first of the batch file and its arguments that cmd.exe would interpret
    /// rather than pass on unchanged, or <see langword="null"/> when they're all safe.
    /// </summary>
    internal static string? FindCmdUnsafeArgument(string batchFile, IEnumerable<string> args) =>
        new[] { batchFile }.Concat(args).FirstOrDefault(arg => arg.AsSpan().IndexOfAny(CmdMetacharacters) >= 0);

    /// <summary>
    /// Builds the cmd.exe arguments that run a batch file with the given arguments.
    /// The arguments must not contain cmd.exe metacharacters (see <see cref="FindCmdUnsafeArgument"/>).
    /// </summary>
    internal static string CreateCmdArguments(string batchFile, IEnumerable<string> args)
    {
        // /d skips AutoRun commands. /s with /c strips only the outer quotes, so the
        // rest of the command line stays as written.
        var commandLine = string.Join(' ', new[] { $"\"{batchFile}\"" }.Concat(args.Select(QuoteCmdArgument)));
        return $"/d /s /c \"{commandLine}\"";
    }

    private static string QuoteCmdArgument(string arg)
    {
        // cmd.exe splits batch file arguments at spaces, tabs, commas, semicolons and equal signs.
        if (arg.Length > 0 && arg.AsSpan().IndexOfAny(CmdArgumentDelimiters) < 0)
        {
            return arg;
        }
        // Programs that parse their command line with the C runtime rules, like node,
        // would read a trailing backslash as escaping the closing quote.
        var trailingBackslashes = arg.Length - arg.TrimEnd('\\').Length;
        return $"\"{arg}{new string('\\', trailingBackslashes)}\"";
    }

    /// <param name="resolvedCommand">
    /// The path of the command from <see cref="FindWindowsCommand"/>, or <see langword="null"/>
    /// to let the OS resolve it. Batch files run through cmd.exe.
    /// </param>
    internal static ProcessStartInfo CreateStartInfo(string[] childArgs, IReadOnlyDictionary<string, string> environment, string? resolvedCommand = null)
    {
        ArgumentNullException.ThrowIfNull(childArgs);
        ArgumentNullException.ThrowIfNull(environment);

        // stdin, stdout and stderr are inherited so the command behaves like it runs on its own.
        var startInfo = new ProcessStartInfo { UseShellExecute = false };
        if (resolvedCommand is not null && IsBatchFile(resolvedCommand))
        {
            startInfo.FileName = string.IsNullOrEmpty(Environment.SystemDirectory)
                ? "cmd.exe"
                : Path.Join(Environment.SystemDirectory, "cmd.exe");
            startInfo.Arguments = CreateCmdArguments(resolvedCommand, childArgs.Skip(1));
        }
        else
        {
            startInfo.FileName = resolvedCommand ?? childArgs[0];
            foreach (var arg in childArgs.AsSpan(1))
            {
                startInfo.ArgumentList.Add(arg);
            }
        }
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }
        return startInfo;
    }

    /// <summary>
    /// Runs the command once Dev Proxy is listening and stops Dev Proxy when the command exits.
    /// When Dev Proxy stops first, for example after Ctrl+C or <c>devproxy stop</c>, kills the
    /// command and its child processes.
    /// </summary>
    /// <returns>The command's exit code, or <see cref="CommandNotStartedExitCode"/> when it couldn't start.</returns>
    internal async Task<int> RunChildAsync(WebApplication app, IProxyConfiguration proxyConfiguration, CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(proxyConfiguration);

        try
        {
            var proxyUrl = SystemProxyAddress.ToHttpAuthority(proxyConfiguration.IPAddress, proxyConfiguration.Port);
            string? resolvedCommand = null;
            if (OperatingSystem.IsWindows())
            {
                resolvedCommand = FindWindowsCommand(
                    ChildArgs[0],
                    Environment.CurrentDirectory,
                    Environment.GetEnvironmentVariable("PATH"),
                    Environment.GetEnvironmentVariable("PATHEXT"),
                    File.Exists);
                if (resolvedCommand is not null && IsBatchFile(resolvedCommand) &&
                    FindCmdUnsafeArgument(resolvedCommand, ChildArgs.Skip(1)) is { } unsafeArgument)
                {
                    _logger.LogError(
                        "'{Command}' is a batch file that runs through cmd.exe, which would interpret the special characters in '{Argument}' (^ & | < > % ! \"). To run it with cmd.exe's rules, call cmd explicitly: devproxy run -- cmd /d /c {Command} ...",
                        resolvedCommand, unsafeArgument, ChildArgs[0]);
                    return InvalidUsageExitCode;
                }
            }
            using var environment = RunChildEnvironment.Create(proxyUrl, app.Services.GetRequiredService<X509Certificate2>(), _logger, resolvedCommand);
            var startInfo = CreateStartInfo(ChildArgs, environment.Variables, resolvedCommand);
            // Record from the command's first request rather than when the
            // console service gets to it.
            if (proxyConfiguration.Record)
            {
                app.Services.GetRequiredService<IProxyStateController>().StartRecording();
            }

            Process? process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                _logger.LogError("Couldn't start '{Command}': {Error}", ChildArgs[0], ex.Message);
                return CommandNotStartedExitCode;
            }
            if (process is null)
            {
                _logger.LogError("Couldn't start '{Command}'", ChildArgs[0]);
                return CommandNotStartedExitCode;
            }

            using (process)
            {
                _logger.LogInformation("Running '{Command}' (PID {Pid}) through Dev Proxy at {ProxyUrl}", ChildArgs[0], process.Id, proxyUrl);
                return await WaitForChildAsync(process, ChildArgs[0], _logger, stoppingToken);
            }
        }
        finally
        {
            app.Lifetime.StopApplication();
        }
    }

    internal static async Task<int> WaitForChildAsync(Process process, string command, ILogger logger, CancellationToken stoppingToken)
    {
        var exited = process.WaitForExitAsync(CancellationToken.None);
        var stopping = Task.Delay(Timeout.Infinite, stoppingToken);
        if (await Task.WhenAny(exited, stopping) != exited)
        {
            logger.LogWarning("Dev Proxy is stopping. Stopping '{Command}' (PID {Pid}) and its child processes", command, process.Id);
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                logger.LogWarning("Couldn't stop '{Command}' (PID {Pid}): {Error}", command, process.Id, ex.Message);
            }
        }

        await exited;
        return process.ExitCode;
    }
}
