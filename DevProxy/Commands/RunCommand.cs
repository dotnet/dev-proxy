// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy;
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
            NODE_USE_ENV_PROXY, SSL_CERT_FILE, REQUESTS_CA_BUNDLE, CURL_CA_BUNDLE.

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

    internal static ProcessStartInfo CreateStartInfo(string[] childArgs, IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(childArgs);
        ArgumentNullException.ThrowIfNull(environment);

        // stdin, stdout and stderr are inherited so the command behaves like it runs on its own.
        var startInfo = new ProcessStartInfo
        {
            FileName = childArgs[0],
            UseShellExecute = false
        };
        foreach (var arg in childArgs.AsSpan(1))
        {
            startInfo.ArgumentList.Add(arg);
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
            using var environment = RunChildEnvironment.Create(proxyUrl, app.Services.GetRequiredService<X509Certificate2>(), _logger);
            var startInfo = CreateStartInfo(ChildArgs, environment.Variables);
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
                return await WaitForChildAsync(process, stoppingToken);
            }
        }
        finally
        {
            app.Lifetime.StopApplication();
        }
    }

    private async Task<int> WaitForChildAsync(Process process, CancellationToken stoppingToken)
    {
        var exited = process.WaitForExitAsync(CancellationToken.None);
        var stopping = Task.Delay(Timeout.Infinite, stoppingToken);
        if (await Task.WhenAny(exited, stopping) != exited)
        {
            _logger.LogWarning("Dev Proxy is stopping. Stopping '{Command}' (PID {Pid}) and its child processes", ChildArgs[0], process.Id);
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                _logger.LogWarning("Couldn't stop '{Command}' (PID {Pid}): {Error}", ChildArgs[0], process.Id, ex.Message);
            }
        }

        await exited;
        return process.ExitCode;
    }
}
