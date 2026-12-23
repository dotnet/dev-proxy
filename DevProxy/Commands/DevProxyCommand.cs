using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Logging;
using DevProxy.Plugins;
using DevProxy.Proxy;
using DevProxy.Proxy.Kestrel;
using DevProxy.State;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Globalization;

namespace DevProxy.Commands;

sealed class DevProxyCommand : RootCommand
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IEnumerable<IProxyPlugin> _plugins;
    private readonly PluginInitializer _pluginInitializer;
    private readonly ILogger _logger;
    private readonly IProxyConfiguration _proxyConfiguration;
    private readonly ISet<UrlToWatch> _urlsToWatch;
    private readonly EnabledPluginDeclarations _enabledPluginDeclarations;
    private readonly UpdateNotification _updateNotification;
    private readonly DevProxyConfigOptions _configOptions;
    private readonly RunRecorder _runRecorder;
    private readonly HotReloadPorts _hotReloadPorts;
    private WebApplication? _app;

    internal static readonly TimeSpan NewVersionCheckTimeout = TimeSpan.FromSeconds(5);

    internal const string PortOptionName = "--port";
    internal const string ApiPortOptionName = "--api-port";
    internal const string ApiIpAddressOptionName = "--api-ip-address";
    internal const string IpAddressOptionName = "--ip-address";
    internal const string LogLevelOptionName = "--log-level";
    internal const string RecordOptionName = "--record";
    internal const string ReportDirOptionName = "--report-dir";
    internal const string WatchPidsOptionName = "--watch-pids";
    internal const string WatchProcessNamesOptionName = "--watch-process-names";
    internal const string WatchProcessTreeOptionName = "--watch-process-tree";
    internal const string ConfigFileOptionName = "--config-file";
    private const string ConfigFileHelpName = "config-file";
    private const string ConfigFileDescription = "Path to config file. If not specified, Dev Proxy searches for devproxyrc.jsonc or devproxyrc.json in the current directory, then in a .devproxy/ directory, then under the ~appFolder location. Supports ~appFolder and ~dataFolder tokens, and a leading ~/ for the home directory.";
    // Per instance: System.CommandLine records each command an option is added
    // to, so a static option would keep every hot-reload generation alive.
    private readonly Option<string?> _configFileOption = new(ConfigFileOptionName, "-c")
    {
        HelpName = ConfigFileHelpName,
        Description = ConfigFileDescription
    };
    internal const string NoFirstRunOptionName = "--no-first-run";
    internal const string NoWatchOptionName = "--no-watch";
    internal const string AsSystemProxyOptionName = "--as-system-proxy";
    internal const string InstallCertOptionName = "--install-cert";
    internal const string UrlsToWatchOptionName = "--urls-to-watch";
    internal const string TimeoutOptionName = "--timeout";
    internal const string DiscoverOptionName = "--discover";
    internal const string EnvOptionName = "--env";
    internal const string OutputOptionName = "--output";
    internal const string SummaryOptionName = "--summary";
    internal const string LogFileOptionName = "--log-file";
    internal const string DetachedOptionName = "--detach";
    internal const string InternalDaemonOptionName = "--_internal-daemon";
    internal const string InternalUnattendedOptionName = "--_internal-unattended";

    // Replaces --detach/-d with --_internal-daemon, prepended so that a trailing
    // option missing its value (like a bare --report-dir) doesn't consume it.
    // The daemon's stdin is always redirected, so the launcher tells it whether
    // the user started Dev Proxy without a terminal (by a script or an agent).
    internal static string[] BuildDaemonArgs(string[] args, bool isInputRedirected)
    {
        string[] internalArgs = isInputRedirected
            ? [InternalDaemonOptionName, InternalUnattendedOptionName]
            : [InternalDaemonOptionName];
        return [.. internalArgs, .. args.Where(a => a is not "--detach" and not "-d" and not InternalUnattendedOptionName)];
    }
    internal const string NoColorOptionName = "--no-color";
    internal const string FailOnOptionName = "--fail-on";

    private static readonly Dictionary<string, FailOn> _failOnValues = new(StringComparer.OrdinalIgnoreCase)
    {
        ["violations"] = FailOn.Violations,
        ["no-traffic"] = FailOn.NoTraffic,
        ["not-verified"] = FailOn.NotVerified
    };

    private static readonly string[] globalOptions = ["--version"];
    private static readonly string[] helpOptions = ["--help", "-h", "/h", "-?", "/?"];

    private static bool _hasGlobalOptionsResolved;
    private static bool _isStdioCommandResolved;
    private static bool _isJwtCommandResolved;
    private static bool _isCertExportCommandResolved;
    private static bool _isRootCommandResolved;
    private static bool _isRunCommandResolved;
    private static bool _isConfigValidateCommandResolved;
    private static bool _isSystemProxyResetCommandResolved;
    private static bool _isPluginCommandResolved;
    private static bool _isDetachedModeResolved;
    private static bool _isInternalDaemonResolved;
    private static bool _isInternalUnattendedResolved;
    private static bool _stdioLogFilePathResolved;
    private static bool _detachedLogFilePathResolved;
    private static volatile bool _isPluginCommandRunning;
    private readonly HashSet<Command> _pluginCommands = [];
    private RunCommand? _runCommand;

    public static bool HasGlobalOptions
    {
        get
        {
            if (_hasGlobalOptionsResolved)
            {
                return field;
            }

            // Arguments after -- belong to the command that devproxy run runs
            var args = Environment.GetCommandLineArgs().TakeWhile(arg => arg != RunCommand.CommandSeparator).ToArray();
            field = args.Any(arg => globalOptions.Contains(arg)) ||
                                args.Any(arg => helpOptions.Contains(arg));
            _hasGlobalOptionsResolved = true;
            return field;
        }
    }

    public static bool IsStdioCommand
    {
        get
        {
            if (_isStdioCommandResolved)
            {
                return field;
            }

            field = IsStdioSubcommand(Environment.GetCommandLineArgs()[1..]);
            _isStdioCommandResolved = true;
            return field;
        }
    }

    // Subcommands must be the first argument (see GetLeadingOptionsError), so an
    // argument equal to "stdio" elsewhere (e.g. `jwt create --name stdio`) isn't
    // the subcommand. args excludes the program name.
    internal static bool IsStdioSubcommand(string[] args) =>
        args.Length > 0 && string.Equals(args[0], "stdio", StringComparison.Ordinal);

    public static bool IsJwtCommand
    {
        get
        {
            if (_isJwtCommandResolved)
            {
                return field;
            }

            var args = Environment.GetCommandLineArgs();
            field = args.Length > 1 && string.Equals(args[1], "jwt", StringComparison.OrdinalIgnoreCase);
            _isJwtCommandResolved = true;
            return field;
        }
    }

    public static bool IsCertExportCommand
    {
        get
        {
            if (_isCertExportCommandResolved)
            {
                return field;
            }

            field = IsCertExportInvocation(Environment.GetCommandLineArgs()[1..]);
            _isCertExportCommandResolved = true;
            return field;
        }
    }

    // Logging is configured before plugins register their options and commands, so this only
    // recognizes invocations that parse as cert export using built-in options alone. Anything
    // else (e.g. a plugin option or command) is left to CertCommand, which reroutes logging
    // once the full command line is parsed.
    internal static bool IsCertExportInvocation(string[] args)
    {
        var exportCommand = new Command("export") { TreatUnmatchedTokensAsErrors = false };
        var rootCommand = new RootCommand
        {
            new Command("cert") { exportCommand },
            new Option<string?>(ConfigFileOptionName, "-c")
        };
        // The install-cert validator only adds parse errors, which don't affect command detection
        rootCommand.AddOptions(CreateRootOptions(new ProxyConfiguration(new ConfigurationBuilder().Build(), isUnattended: false)));

        var parseResult = rootCommand.Parse(args);
        if (parseResult.CommandResult.Command != exportCommand ||
            parseResult.CommandResult.Parent is not CommandResult certResult)
        {
            return false;
        }

        // Every token before export must be cert or a built-in option and its values.
        // Export options are validated by the real parse.
        var recognizedTokens = parseResult.RootCommandResult.Children
            .Concat(certResult.Children)
            .OfType<OptionResult>()
            .SelectMany(o => o.IdentifierToken is null ? o.Tokens : o.Tokens.Prepend(o.IdentifierToken))
            .Append(certResult.IdentifierToken)
            .ToHashSet();
        return parseResult.Tokens
            .TakeWhile(t => !ReferenceEquals(t, parseResult.CommandResult.IdentifierToken))
            .All(recognizedTokens.Contains);
    }

    public static bool IsConfigValidateCommand
    {
        get
        {
            if (_isConfigValidateCommandResolved)
            {
                return field;
            }

            var args = Environment.GetCommandLineArgs();
            field = IsValidateInvocation(args.Skip(1).ToArray());
            _isConfigValidateCommandResolved = true;
            return field;
        }
    }

    public static bool IsSystemProxyResetCommand
    {
        get
        {
            if (_isSystemProxyResetCommandResolved)
            {
                return field;
            }

            var args = Environment.GetCommandLineArgs();
            field = SystemProxyCommand.IsResetInvocation(args.Skip(1).ToArray()) &&
                !args.Any(arg => helpOptions.Contains(arg));
            _isSystemProxyResetCommandResolved = true;
            return field;
        }
    }

    /// <summary>
    /// Returns true when args invoke 'validate' or 'config validate'. Help is
    /// excluded so it's rendered by the full command tree.
    /// </summary>
    internal static bool IsValidateInvocation(string[] args)
    {
        if (args.Any(arg => helpOptions.Contains(arg)))
        {
            return false;
        }

        if (args.Length == 0)
        {
            return false;
        }
        if (string.Equals(args[0], "validate", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!string.Equals(args[0], "config", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Recursive options are allowed between 'config' and 'validate'
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, OutputOptionName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, LogLevelOptionName, StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }
            if (arg.StartsWith('-', StringComparison.Ordinal))
            {
                continue;
            }
            return string.Equals(arg, "validate", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public static bool IsPluginCommand
    {
        get
        {
            if (_isPluginCommandResolved)
            {
                return field;
            }

            var args = Environment.GetCommandLineArgs();
            field = args.Length > 1 && string.Equals(args[1], "plugin", StringComparison.OrdinalIgnoreCase);
            _isPluginCommandResolved = true;
            return field;
        }
    }

    /// <summary>
    /// True while a plugin-provided command is being invoked, so its messages
    /// aren't filtered out like plugin initialization messages are.
    /// </summary>
    internal static bool IsPluginCommandRunning
    {
        get => _isPluginCommandRunning;
        set => _isPluginCommandRunning = value;
    }

    public static bool IsDetachedMode
    {
        get
        {
            if (_isDetachedModeResolved)
            {
                return field;
            }

            var args = GetDevProxyArgs(Environment.GetCommandLineArgs());
            field = args.Contains("--detach") || args.Contains("-d");
            _isDetachedModeResolved = true;
            return field;
        }
    }

    /// <summary>
    /// Determines if the root command (proxy itself) is being invoked.
    /// Subcommands must be the first argument (enforced by GetLeadingOptionsError),
    /// so it's the root command when there are no arguments or the first one is an option.
    /// </summary>
    public static bool IsRootCommand
    {
        get
        {
            if (_isRootCommandResolved)
            {
                return field;
            }

            var args = Environment.GetCommandLineArgs();
            // Skip the first argument which is the program name
            // If there are no more arguments, it's the root command
            // If the first argument starts with '-', it's an option (root command)
            // Otherwise, it's a subcommand name
            field = args.Length <= 1 || args[1].StartsWith('-', StringComparison.Ordinal);
            _isRootCommandResolved = true;
            return field;
        }
    }

    /// <summary>
    /// Determines if <c>devproxy run</c> is being invoked. Like other subcommands, it must be the first argument.
    /// </summary>
    public static bool IsRunCommand
    {
        get
        {
            if (_isRunCommandResolved)
            {
                return field;
            }

            field = IsRunSubcommand(Environment.GetCommandLineArgs()[1..]);
            _isRunCommandResolved = true;
            return field;
        }
    }

    /// <summary>
    /// Returns the command line without the command that <c>devproxy run</c> runs, whose
    /// arguments, such as <c>-d</c> or <c>--no-color</c>, aren't Dev Proxy options.
    /// </summary>
    /// <param name="commandLineArgs">The command line, including the program name.</param>
    internal static string[] GetDevProxyArgs(string[] commandLineArgs) =>
        commandLineArgs.Length > 1 && IsRunSubcommand(commandLineArgs[1..])
            ? [commandLineArgs[0], .. RunCommand.SplitArgs(commandLineArgs[1..]).DevProxyArgs]
            : commandLineArgs;

    // args excludes the program name.
    internal static bool IsRunSubcommand(string[] args) =>
        args.Length > 0 && string.Equals(args[0], RunCommand.CommandName, StringComparison.Ordinal);

    /// <summary>
    /// Determines if the command starts the proxy: the root command or <c>devproxy run</c>.
    /// </summary>
    public static bool IsProxyCommand => IsRootCommand || IsRunCommand;

    public static bool IsInternalDaemon
    {
        get
        {
            if (_isInternalDaemonResolved)
            {
                return field;
            }

            var args = GetDevProxyArgs(Environment.GetCommandLineArgs());
            field = args.Contains(InternalDaemonOptionName);
            _isInternalDaemonResolved = true;
            return field;
        }
    }

    /// <summary>
    /// Set by the detached launcher when it was started without a terminal, so the
    /// daemon (whose stdin is always redirected) knows how the user started Dev Proxy.
    /// </summary>
    public static bool IsInternalUnattended
    {
        get
        {
            if (_isInternalUnattendedResolved)
            {
                return field;
            }

            var args = GetDevProxyArgs(Environment.GetCommandLineArgs());
            field = args.Contains(InternalUnattendedOptionName);
            _isInternalUnattendedResolved = true;
            return field;
        }
    }

    public static string StdioLogFilePath
    {
        get
        {
            if (_stdioLogFilePathResolved)
            {
                return field ?? string.Empty;
            }

            field = Path.Combine(
                Directory.GetCurrentDirectory(),
                $"devproxy-stdio-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.log");
            _stdioLogFilePathResolved = true;
            return field;
        }
    }

    public static string DetachedLogFilePath
    {
        get
        {
            if (_detachedLogFilePathResolved)
            {
                return field ?? string.Empty;
            }

            field = State.StateManager.GenerateLogFilePath();
            _detachedLogFilePathResolved = true;
            return field;
        }
    }

    public static bool NoColor => ShouldDisableColor(
        GetDevProxyArgs(Environment.GetCommandLineArgs()),
        Environment.GetEnvironmentVariable("NO_COLOR"),
        Environment.GetEnvironmentVariable("TERM"));

    internal static string ResolveReportDirOption(string value) =>
        Path.GetFullPath(ProxyUtils.ReplacePathTokens(value));

    internal static void ValidateReportDir(OptionResult input)
    {
        if (input.Tokens.Count == 0)
        {
            input.AddError("The report directory path is missing. Specify a folder.");
            return;
        }

        var value = input.Tokens[0].Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            input.AddError("The report directory path can't be empty.");
            return;
        }

        if (File.Exists(ResolveReportDirOption(value)))
        {
            input.AddError($"The report directory path '{value}' points to a file. Specify a folder.");
        }
    }

    // Per https://no-color.org, NO_COLOR disables color only when present and not empty.
    internal static bool ShouldDisableColor(string[] args, string? noColorEnv, string? termEnv) =>
        args.Contains(NoColorOptionName) ||
        !string.IsNullOrEmpty(noColorEnv) ||
        string.Equals(termEnv, "dumb", StringComparison.OrdinalIgnoreCase);

    public DevProxyCommand(
        IEnumerable<IProxyPlugin> plugins,
        PluginInitializer pluginInitializer,
        ISet<UrlToWatch> urlsToWatch,
        EnabledPluginDeclarations enabledPluginDeclarations,
        IProxyConfiguration proxyConfiguration,
        IServiceProvider serviceProvider,
        UpdateNotification updateNotification,
        DevProxyConfigOptions configOptions,
        ILogger<DevProxyCommand> logger,
        RunRecorder runRecorder,
        HotReloadPorts hotReloadPorts) : base($"Start Dev Proxy\n\nAPI:\n  Dev Proxy exposes an authenticated REST API for runtime management.\n  Use --api-port (default: {proxyConfiguration.ApiPort}) and --api-ip-address (default: 127.0.0.1).\n  The API bind address is independent of --ip-address.\n  Run 'devproxy status' for the API URL and token, or 'devproxy api show' for endpoints\n  ('devproxy api show --output json' includes request and response schemas).\n  Set the DEV_PROXY_API_TOKEN environment variable (at least 32 characters) to use a fixed API token instead of a generated one.")
    {
        _serviceProvider = serviceProvider;
        _plugins = [.. plugins.Select(PluginCapabilities.ForHost)];
        _pluginInitializer = pluginInitializer;
        _urlsToWatch = urlsToWatch;
        _enabledPluginDeclarations = enabledPluginDeclarations;
        _proxyConfiguration = proxyConfiguration;
        _updateNotification = updateNotification;
        _configOptions = configOptions;
        _logger = logger;
        _runRecorder = runRecorder;
        _hotReloadPorts = hotReloadPorts;

        ConfigureCommand();
    }

    public async Task<int> InvokeAsync(string[] args, WebApplication app)
    {
        _app = app;
        // Use special parsing for stdio command to disable response file expansion (@file)
        // This allows npm package names like @devproxy/mcp to be passed through literally
        // devproxy run passes everything after -- to the command it runs unchanged
        if (IsRunCommand && _runCommand is not null)
        {
            (args, _runCommand.ChildArgs) = RunCommand.SplitArgs(args);
        }
        var parseResult = IsStdioCommand
            ? StdioCommand.ParseStdioArgs(this, args)
            : Parse(args);

        if (GetLeadingOptionsError(parseResult, args) is { } leadingOptionsError)
        {
            WriteErrors([leadingOptionsError], IsJsonOutputRequested(parseResult));
            return 2;
        }

        if (parseResult.Action is ParseErrorAction parseErrorAction)
        {
            if (IsJsonOutputRequested(parseResult))
            {
                WriteJsonParseErrors(parseResult);
                return 2;
            }

            parseErrorAction.ShowHelp = false;
        }

        IsPluginCommandRunning = IsPluginProvidedCommand(parseResult);
        if (RunsPlugins(parseResult, IsPluginCommandRunning))
        {
            await _pluginInitializer.InitializeAsync(app.Lifetime.ApplicationStopping);
        }
        var exitCode = await parseResult.InvokeAsync(null, app.Lifetime.ApplicationStopping);

        // Return exit code 2 for input validation and parse errors to distinguish
        // them from runtime errors (exit code 1), following conventions from
        // curl, git, and others
        if (exitCode != 0 && parseResult.Errors.Count > 0)
        {
            return 2;
        }

        return exitCode;
    }

    // Subcommands that use the configuration, including plugin commands that
    // only exist when the configuration that loads their plugin is selected,
    // must accept the config file option. Options must follow the subcommand
    // (see GetLeadingOptionsError) and the root config file option isn't recursive, so
    // add a recursive copy. resolvedConfigFile is the config file path resolved
    // before --env changed the environment, which is the file that was loaded.
    internal static void AddConfigFileOption(Command command, string? resolvedConfigFile)
    {
        static bool DeclaresConfigFile(Command c) =>
            c.Options.Any(o => o.Name == ConfigFileOptionName || o.Aliases.Contains("-c")) ||
            c.Subcommands.Any(DeclaresConfigFile);

        if (DeclaresConfigFile(command))
        {
            return;
        }

        var option = new Option<string?>(ConfigFileOptionName, "-c")
        {
            HelpName = ConfigFileHelpName,
            Description = ConfigFileDescription,
            Recursive = true
        };
        option.Validators.Add(CreateConfigFileValidator(resolvedConfigFile));
        command.Add(option);
    }

    private static Action<OptionResult> CreateConfigFileValidator(string? resolvedConfigFile) => input =>
    {
        var filePath = resolvedConfigFile ?? ProxyUtils.ReplacePathTokens(input.Tokens[0].Value);
        if (string.IsNullOrEmpty(filePath))
        {
            return;
        }

        filePath = Path.GetFullPath(filePath);
        if (!File.Exists(filePath))
        {
            input.AddError($"Configuration file '{filePath}' does not exist. Check the file path and try again.");
        }
    };

    internal static Option<bool?> CreateInstallCertOption(Option<bool?> asSystemProxyOption, IProxyConfiguration proxyConfiguration)
    {
        var installCertOption = new Option<bool?>(InstallCertOptionName)
        {
            Description = "Install and trust the root certificate (default: true, false when CI is set). On Linux, trust it manually",
            HelpName = "true|false"
        };
        installCertOption.Validators.Add(input =>
        {
            try
            {
                var asSystemProxy = input.GetValue(asSystemProxyOption) ?? proxyConfiguration.AsSystemProxy;
                var installCert = input.GetValue(installCertOption) ?? proxyConfiguration.InstallCert;
                if (asSystemProxy && !installCert)
                {
                    input.AddError($"Requires option '{AsSystemProxyOptionName}' to be 'false'");
                }
            }
            catch (InvalidOperationException ex)
            {
                input.AddError(ex.Message);
            }
        });
        return installCertOption;
    }

    // Reads the raw token rather than the parsed value, because the parsed
    // value isn't available when the parse result has errors
    internal static bool IsJsonOutputRequested(ParseResult parseResult) =>
        parseResult.GetResult(OutputOptionName) is OptionResult { Tokens: [var token, ..] } &&
        string.Equals(token.Value, nameof(OutputFormat.Json), StringComparison.OrdinalIgnoreCase);

    // Subcommands must be the first argument. This lets the root command be
    // detected from the first argument (see IsRootCommand) before plugins,
    // which can contribute their own subcommands, are loaded.
    private bool IsPluginProvidedCommand(ParseResult parseResult)
    {
        for (SymbolResult? result = parseResult.CommandResult; result is CommandResult commandResult; result = result.Parent)
        {
            if (_pluginCommands.Contains(commandResult.Command))
            {
                return true;
            }
        }

        return false;
    }

    // Plugins are constructed for every command, because they contribute options and
    // commands, but initialized only when the command runs them: starting the proxy,
    // devproxy run, devproxy stdio and the commands that plugins contribute.
    // Help, version and parse errors don't run the command.
    internal static bool RunsPlugins(ParseResult parseResult, bool isPluginCommand)
    {
        var command = parseResult.CommandResult.Command;
        if (parseResult.Action is null || parseResult.Action != command.Action)
        {
            return false;
        }

        return isPluginCommand || command is RootCommand or RunCommand or StdioCommand;
    }

    internal static string? GetLeadingOptionsError(ParseResult parseResult, string[] args)
    {
        if (args.Length == 0 ||
            !args[0].StartsWith('-', StringComparison.Ordinal) ||
            parseResult.CommandResult.Command is RootCommand)
        {
            return null;
        }

        var commandPath = new List<string>();
        for (SymbolResult? result = parseResult.CommandResult;
            result is CommandResult { Command: not RootCommand } commandResult;
            result = result.Parent)
        {
            commandPath.Insert(0, commandResult.Command.Name);
        }

        return $"Options must follow the subcommand. Use: devproxy {string.Join(' ', commandPath)} [options]";
    }

    internal static void WriteJsonParseErrors(ParseResult parseResult) =>
        WriteErrors(parseResult.Errors.Select(e => e.Message), json: true);

    internal static void WriteErrors(IEnumerable<string> errors, bool json)
    {
        // Usage errors must still be visible when normal logging is disabled,
        // for example by the jwt command or --log-level None.
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            _ = builder
                .SetMinimumLevel(LogLevel.Error)
                .AddConsole(options =>
                {
                    options.FormatterName = json ? JsonConsoleFormatter.FormatterName : ProxyConsoleFormatter.DefaultCategoryName;
                    options.LogToStandardErrorThreshold = LogLevel.Error;
                });
            _ = json
                ? builder.AddConsoleFormatter<JsonConsoleFormatter, ProxyConsoleFormatterOptions>()
                : builder.AddConsoleFormatter<ProxyConsoleFormatter, ProxyConsoleFormatterOptions>(options => options.PlainOutput = true);
        });
        var logger = loggerFactory.CreateLogger<DevProxyCommand>();

        foreach (var error in errors)
        {
            logger.LogError("{ParseError}", error);
        }
    }

    internal static void ValidatePort(OptionResult input)
    {
        var value = input.Tokens.Count > 0 ? input.Tokens[0].Value : null;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port > System.Net.IPEndPoint.MaxPort)
        {
            input.AddError($"'{value}' is not a valid port. Specify a number between 0 and {System.Net.IPEndPoint.MaxPort}.");
        }
    }

    internal static bool IsValidPort(int port) => port is >= 0 and <= System.Net.IPEndPoint.MaxPort;

    // CLI port options are validated by ValidatePort, so an out-of-range
    // value here comes from the configuration file.
    internal static string? GetInvalidConfigPortMessage(int port, int apiPort)
    {
        var (setting, value) = !IsValidPort(port) ? ("port", port)
            : !IsValidPort(apiPort) ? ("apiPort", apiPort)
            : (null, 0);
        return setting is null
            ? null
            : $"'{value}' is not a valid value for '{setting}' in the configuration file. Specify a number between 0 and {System.Net.IPEndPoint.MaxPort}.";
    }

    // Without enabled plugins, Dev Proxy starts even without URLs to watch, so
    // users can start from an empty config and add plugins through hot reload.
    internal static string? GetPluginStartupError(int enabledPluginDeclarations, int registeredPlugins, int urlsToWatch)
    {
        if (enabledPluginDeclarations == 0)
        {
            return null;
        }
        if (urlsToWatch == 0)
        {
            return "You haven't configured any URLs to watch. Please add URLs to your configuration file or use the --urls-to-watch option. Dev Proxy will exit.";
        }
        if (registeredPlugins == 0)
        {
            return "None of the enabled plugins could be loaded. Fix the errors above or disable the plugins in your configuration file. Dev Proxy will exit.";
        }
        return null;
    }

    private Task<int> InvokeAsync(ParseResult parseResult, CancellationToken cancellationToken) =>
        StartProxyAsync(parseResult, async ct =>
        {
            await _app!.WaitForShutdownAsync(ct);
            return 0;
        }, cancellationToken);

    private Task<int> InvokeRunAsync(ParseResult parseResult, CancellationToken cancellationToken) =>
        StartProxyAsync(parseResult, async ct =>
        {
            var exitCode = await _runCommand!.RunChildAsync(_app!, _proxyConfiguration, ct);
            await _app!.WaitForShutdownAsync(ct);
            return exitCode;
        }, cancellationToken);

    /// <summary>
    /// Starts the proxy and then runs <paramref name="runUntilShutdown"/>, which returns
    /// the exit code once the proxy has stopped.
    /// </summary>
    private async Task<int> StartProxyAsync(ParseResult parseResult, Func<CancellationToken, Task<int>> runUntilShutdown, CancellationToken cancellationToken)
    {
        if (_app is null)
        {
            throw new InvalidOperationException("WebApplication instance is not set. Please provide it when invoking the command.");
        }

        // Recover from a system-proxy registration left behind by a previous instance
        // that crashed. This runs only once the command line resolved to starting the
        // proxy, so other commands, including plugin commands, don't change the OS proxy
        // settings. It must run before anything that loads instance state, which prunes
        // the stale records it depends on. Detached daemons run it too, because only the
        // daemon knows whether the command line resolved to starting the proxy. The
        // parent process that spawned them echoes the outcome from the daemon's log.
        // devproxy run doesn't change machine-wide settings, so it only reports them.
        if (parseResult.CommandResult.Command is RunCommand)
        {
            await WarnAboutOrphanedSystemProxiesAsync(cancellationToken);
        }
        else
        {
            await ReconcileOrphanedSystemProxiesAsync(cancellationToken);
        }
        // Environment overrides from config and --env are applied by now, so this
        // validates and pins the effective token before anything reads it.
        if (!ApiSecurity.TryInitializeToken(out var tokenError))
        {
            _logger.LogError("{TokenError}", tokenError);
            return 1;
        }
        var pluginStartupError = GetPluginStartupError(_enabledPluginDeclarations.Count, _plugins.Count(), _urlsToWatch.Count);
        if (pluginStartupError is not null)
        {
            _logger.LogError("{PluginStartupError}", pluginStartupError);
            return 1;
        }
        if (_enabledPluginDeclarations.Count == 0)
        {
            _logger.LogInformation("No plugins are enabled. Dev Proxy will pass requests through without changing them. Add plugins to your configuration file and Dev Proxy will reload to apply them.");
        }

        ConfigureFromOptions(parseResult);

        if (parseResult.GetValueOrDefault<string?>(LogFileOptionName) is not null &&
            !SummaryOutput.Shared.Enabled)
        {
            _logger.LogError("{LogFileError}", IsInternalDaemon
                ? $"{LogFileOptionName} can't be used with {DetachedOptionName}. Dev Proxy running in the background always writes its log to a file. To see it, use 'devproxy logs'."
                : $"{LogFileOptionName} works only in summary mode. Add {SummaryOptionName} or set summary to true in the configuration file.");
            return 2;
        }
        if (SummaryOutput.Shared.LogFileError is { } logFileError)
        {
            _logger.LogError("{LogFileError}", logFileError);
            return 1;
        }

        var invalidPort = GetInvalidConfigPortMessage(_proxyConfiguration.Port, _proxyConfiguration.ApiPort);
        if (invalidPort is not null)
        {
            _logger.LogError("{InvalidPort}", invalidPort);
            return 1;
        }

        var useEphemeralProxyPort = _proxyConfiguration.Port == 0;
        var useEphemeralApiPort = _proxyConfiguration.ApiPort == 0;
        if (useEphemeralProxyPort && _hotReloadPorts.ProxyPort is int previousProxyPort)
        {
            _proxyConfiguration.Port = previousProxyPort;
        }
        if (useEphemeralApiPort && _hotReloadPorts.ApiPort is int previousApiPort)
        {
            _proxyConfiguration.ApiPort = previousApiPort;
        }

        // Only one instance can be the system proxy. This also runs on every hot reload,
        // so a reload doesn't take the system proxy over from an instance that registered
        // while this one was restarting.
        if (await FindBlockingSystemProxyOwnerAsync(
                _proxyConfiguration.AsSystemProxy,
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
                SystemProxySnapshotStore.DefaultPath,
                Environment.ProcessId,
                cancellationToken) is int systemProxyOwnerPid)
        {
            _logger.LogError("{SystemProxyOwned}", SystemProxyManager.FormatAlreadyOwnedError(systemProxyOwnerPid));
            return 1;
        }

        var portConflict =
            await PortConflict.CheckAsync(PortKind.Proxy, _proxyConfiguration.IPAddress, _proxyConfiguration.Port, cancellationToken) ??
            await PortConflict.CheckAsync(PortKind.Api, _proxyConfiguration.ApiIpAddress, _proxyConfiguration.ApiPort, cancellationToken);
        if (portConflict is not null)
        {
            _logger.LogError("{PortConflict}", portConflict);
            return 1;
        }

        var optionsLoadedArgs = new OptionsLoadedArgs(parseResult);
        foreach (var plugin in _plugins.OfType<IOptionsPlugin>().Where(p => p.Enabled))
        {
            plugin.OptionsLoaded(optionsLoadedArgs);
        }

        // Check for a new version in the background so that startup doesn't wait
        // for the network. Linking to the command's token (the host's
        // ApplicationStopping) cancels the check on shutdown and hot reload.
        using var newVersionCheckCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        newVersionCheckCts.CancelAfter(NewVersionCheckTimeout);
        var newVersionCheck = CheckForNewVersionInBackgroundAsync(_updateNotification, _proxyConfiguration.NewVersionNotification, _logger, newVersionCheckCts.Token);

        try
        {
            await ApiSecurity.SaveTokenAsync(cancellationToken);
            await _app.StartAsync(cancellationToken);

            // The proxy binds in a background service, so wait for it before
            // publishing readiness. Otherwise a detached launcher could report a
            // successful start for a proxy that failed to bind. Don't pass the
            // cancellation token: a bind failure stops the host, which would cancel
            // the wait before the failure is reported. The engine always completes
            // Started once the host stops.
            var proxyEngines = _app.Services.GetServices<IHostedService>().OfType<KestrelProxyEngine>().ToArray();
            var proxyStarted = (await Task.WhenAll(proxyEngines.Select(e => e.Started))).All(started => started);
            if (!proxyStarted)
            {
                await _app.WaitForShutdownAsync(cancellationToken);
                if (proxyEngines.Any(e => e.PortInUse))
                {
                    _logger.LogError("{PortConflict}",
                        await PortConflict.GetMessageAsync(PortKind.Proxy, _proxyConfiguration.IPAddress, _proxyConfiguration.Port, CancellationToken.None));
                }
                return 1;
            }

            // After a hot reload that turned off asSystemProxy, release the system proxy
            // the previous run left registered.
            _app.Services.GetService<SystemProxySession>()?.ReleaseUnclaimed();

            var serverAddresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            var serverAddress = serverAddresses?.Addresses.FirstOrDefault();
            _hotReloadPorts.ProxyPort = useEphemeralProxyPort ? _proxyConfiguration.Port : null;
            _hotReloadPorts.ApiPort = useEphemeralApiPort &&
                Uri.TryCreate(serverAddress, UriKind.Absolute, out var boundApiUri) && boundApiUri.Port > 0
                ? boundApiUri.Port
                : null;
            var address = ApiSecurity.GetApiUrl(serverAddress ??
                new UriBuilder(Uri.UriSchemeHttp, _proxyConfiguration.ApiIpAddress, _proxyConfiguration.ApiPort).Uri.AbsoluteUri);
            _logger.LogInformation("Dev Proxy API listening on {Address}...", address);

            if (_proxyConfiguration.Output != OutputFormat.Json)
            {
                ApiSecurity.LogTokenHintOnce(_logger);
            }

            if (!System.Net.IPAddress.IsLoopback(System.Net.IPAddress.Parse(_proxyConfiguration.ApiIpAddress)))
            {
                _logger.LogWarning("The Dev Proxy API is bound to {ApiIpAddress} off-loopback. Bearer tokens are sent over HTTP; use only on trusted networks or through a secure tunnel.", _proxyConfiguration.ApiIpAddress);
            }

            _runRecorder.MarkStarted(_proxyConfiguration.Output);
            await WriteInstanceStateAsync(address);
            LogSummaryStartup(address);
            // Hotkeys write directly to the console, so release them after startup logging is complete.
            _app.Services.GetRequiredService<InteractiveConsoleService>().CompleteStartupMessages();

            return await runUntilShutdown(cancellationToken);
        }
        catch (TaskCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (PortConflict.IsAddressInUse(ex))
        {
            // The API port was taken between the pre-flight check and binding.
            _logger.LogError("{PortConflict}",
                await PortConflict.GetMessageAsync(PortKind.Api, _proxyConfiguration.ApiIpAddress, _proxyConfiguration.ApiPort, CancellationToken.None));
            return 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while running Dev Proxy");
            var inner = ex.InnerException;

            while (inner is not null)
            {
                _logger.LogError(inner, "============ Inner exception ============");
                inner = inner.InnerException;
            }
#if DEBUG
            throw; // so debug tools go straight to the source of the exception when attached
#else
            return 1;
#endif
        }
        finally
        {
            // Stop the check before the host is disposed so that it doesn't use
            // the disposed logger or HttpClient. The check never throws.
            await newVersionCheckCts.CancelAsync();
            await newVersionCheck;
        }
    }

    private static readonly string[] _runCommandOptionNames = [
        ConfigFileOptionName,
        EnvOptionName,
        FailOnOptionName,
        LogFileOptionName,
        RecordOptionName,
        ReportDirOptionName,
        SummaryOptionName,
        UrlsToWatchOptionName
    ];

    internal static IEnumerable<Option> SelectRunCommandOptions(IEnumerable<Option> options) =>
        options.Where(o => _runCommandOptionNames.Contains(o.Name));

    // devproxy run shares the root options that make sense for an owned instance and
    // the plugin options. Recursive root options, such as --log-level, apply already.
    private RunCommand CreateRunCommand(IEnumerable<Option> options)
    {
        _runCommand = new RunCommand(_serviceProvider.GetRequiredService<ILogger<RunCommand>>(), options);
        _runCommand.SetAction(InvokeRunAsync);
        return _runCommand;
    }

    private void ConfigureCommand()
    {
        _configFileOption.Validators.Add(CreateConfigFileValidator(_configOptions.ConfigFile));

        var options = CreateRootOptions(_proxyConfiguration);
        options.Add(_configFileOption);
        var pluginOptions = _plugins
            .OfType<IOptionsPlugin>()
            .SelectMany(p => p.GetOptions())
            // remove duplicates by comparing the option names
            .GroupBy(o => o.Name)
            .Select(g => g.First())
            .ToArray();
        options.AddRange(pluginOptions);
        this.AddOptions(options.OrderByName());

        var commands = new List<Command>
        {
            ActivatorUtilities.CreateInstance<ApiCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<MsGraphDbCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<ConfigCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<OutdatedCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<JwtCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<CertCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<StdioCommand>(_serviceProvider, _configFileOption),
            ActivatorUtilities.CreateInstance<StatusCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<StopCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<SystemProxyCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<LogsCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<ValidateCommand>(_serviceProvider),
            ActivatorUtilities.CreateInstance<PluginCommand>(_serviceProvider),
            CreateRunCommand([.. SelectRunCommandOptions(options), .. pluginOptions])
        };
        var pluginCommands = _plugins.OfType<ICommandsPlugin>().SelectMany(p => p.GetCommands().Select(c => (Plugin: p, Command: c)));
        foreach (var group in pluginCommands.GroupBy(pc => pc.Command.Name))
        {
            var (plugin, command) = group.First();
            HelpDocs.Set(command, DocsLinks.ForPlugin(PluginCapabilities.GetPluginType(plugin)));
            AddConfigFileOption(command, _configOptions.ConfigFile);
            commands.Add(command);
            _ = _pluginCommands.Add(command);
            if (group.Count() > 1)
            {
                _logger.LogWarning(
                    "Multiple plugins register the '{CommandName}' command. Only the first registration will be used",
                    command.Name);
            }
        }
        this.AddCommands(commands.OrderByName());

        HelpExamples.Add(this, [
            ("devproxy", "Start with default config"),
            ("devproxy -c myconfig.json", "Start with custom config"),
            ("devproxy -u \"https://api.example.com/*\"", "Watch specific URLs"),
            ("devproxy --port 9000 --record", "Custom port, record requests"),
        ]);
        HelpExamples.Install(this);

        DevProxyHelpAction.Install(this);

        SetAction(InvokeAsync);
    }

    // Root options except --config-file, whose validator depends on the parsed config options.
    // Shared with IsCertExportInvocation so it consumes option values exactly like the real parser.
    internal static List<Option> CreateRootOptions(IProxyConfiguration proxyConfiguration)
    {
        var ipAddressOption = new Option<string?>(IpAddressOptionName)
        {
            Description = "The IP address for the proxy to bind to",
            HelpName = "ip-address"
        };
        ipAddressOption.Validators.Add(input =>
        {
            if (!System.Net.IPAddress.TryParse(input.Tokens[0].Value, out _))
            {
                input.AddError($"'{input.Tokens[0].Value}' is not a valid IP address. Example: 127.0.0.1");
            }
        });

        var urlsToWatchOption = new Option<List<string>?>(UrlsToWatchOptionName, "-u")
        {
            AllowMultipleArgumentsPerToken = true,
            Arity = ArgumentArity.ZeroOrMore,
            Description = "The list of URLs to watch for requests",
            HelpName = "urls-to-watch",
        };

        var logLevelOption = new Option<LogLevel?>(LogLevelOptionName)
        {
            Description = $"Level of messages to log. Allowed values: {string.Join(", ", Enum.GetNames<LogLevel>())}",
            HelpName = "log-level",
            Recursive = true
        };
        logLevelOption.Validators.Add(input =>
        {
            if (!Enum.TryParse<LogLevel>(input.Tokens[0].Value, true, out _))
            {
                input.AddError($"'{input.Tokens[0].Value}' is not a valid log level. Allowed values: {string.Join(", ", Enum.GetNames<LogLevel>())}");
            }
        });

        var portOption = new Option<int?>(PortOptionName, "-p")
        {
            Description = "The port for the proxy to listen on",
            HelpName = "port"
        };
        portOption.Validators.Add(ValidatePort);

        var apiPortOption = new Option<int?>(ApiPortOptionName)
        {
            Description = "The port for the Dev Proxy API to listen on",
            HelpName = "api-port"
        };
        apiPortOption.Validators.Add(ValidatePort);
        var apiIpAddressOption = new Option<string?>(ApiIpAddressOptionName)
        {
            Description = "The API bind address (default: 127.0.0.1). Use ::1 for IPv6 loopback. Non-loopback binding requires a trusted network",
            HelpName = "api-ip-address"
        };
        apiIpAddressOption.Validators.Add(input =>
        {
            if (!System.Net.IPAddress.TryParse(input.Tokens[0].Value, out _))
            {
                input.AddError("The API address must be an IP address, for example 127.0.0.1 or ::1.");
            }
        });

        var recordOption = new Option<bool?>(RecordOptionName)
        {
            Description = "Use this option to record all request logs"
        };

        var reportDirOption = new Option<string?>(ReportDirOptionName)
        {
            Description = "Folder where reporters write report files. Overrides reportsFolder from the config file. Relative paths resolve against the current working directory. Default: the current working directory",
            HelpName = "path",
            Arity = ArgumentArity.ExactlyOne
        };
        reportDirOption.Validators.Add(ValidateReportDir);

        var watchPidsOption = new Option<IEnumerable<int>>(WatchPidsOptionName)
        {
            AllowMultipleArgumentsPerToken = true,
            Description = "The IDs of processes to watch for requests",
            HelpName = "pids"
        };

        var watchProcessNamesOption = new Option<IEnumerable<string>>(WatchProcessNamesOptionName)
        {
            AllowMultipleArgumentsPerToken = true,
            Description = "The names of processes to watch for requests",
            HelpName = "process-names",
        };

        var watchProcessTreeOption = new Option<bool?>(WatchProcessTreeOptionName)
        {
            Description = "Also watch descendants of processes selected by --watch-pids or --watch-process-names"
        };

        var noFirstRunOption = new Option<bool?>(NoFirstRunOptionName)
        {
            Description = "Skip the first run experience"
        };

        var noWatchOption = new Option<bool?>(NoWatchOptionName)
        {
            Description = "Disable automatic restart on configuration file changes"
        };

        var discoverOption = new Option<bool?>(DiscoverOptionName)
        {
            Description = "Run Dev Proxy in discovery mode"
        };

        var asSystemProxyOption = new Option<bool?>(AsSystemProxyOptionName)
        {
            Description = "Register Dev Proxy as the system proxy (default: true, false when CI is set). See https://go.devproxy.net?go=system-proxy",
            HelpName = "true|false"
        };

        var installCertOption = CreateInstallCertOption(asSystemProxyOption, proxyConfiguration);

        var timeoutOption = new Option<long?>(TimeoutOptionName, "-t")
        {
            Description = "Time in seconds after which Dev Proxy exits. Resets when Dev Proxy intercepts a request.",
            HelpName = "timeout"
        };
        timeoutOption.Validators.Add(input =>
        {
            try
            {
                if (!long.TryParse(input.Tokens[0].Value, out var timeoutInput) || timeoutInput < 1)
                {
                    input.AddError($"'{input.Tokens[0].Value}' is not a valid timeout value. Specify a positive integer (in seconds).");
                }
            }
            catch (InvalidOperationException ex)
            {
                input.AddError(ex.Message);
            }
        });

        var envOption = new Option<string[]>(EnvOptionName, "-e")
        {
            AllowMultipleArgumentsPerToken = true,
            Arity = ArgumentArity.ZeroOrMore,
            Description = "Environment variables to set for the Dev Proxy process, in name=value format. Also used to replace {name} placeholders in API spec files used by the MinimalPermissions plugins. Changes to HTTP_PROXY, HTTPS_PROXY, ALL_PROXY, or NO_PROXY (including lowercase variants) require a full stop/start; hot reload cannot refresh cached HTTP proxy settings",
            HelpName = "env",
        };
        envOption.Validators.Add(input =>
        {
            try
            {
                var envVars = input.GetValue(envOption);
                if (envVars is null || envVars.Length == 0)
                {
                    return;
                }

                foreach (var envVar in envVars)
                {
                    // Split on first '=' only
                    var parts = envVar.Split('=', 2);
                    if (parts.Length != 2 || parts[0].Length == 0)
                    {
                        input.AddError($"Invalid environment variable format: '{envVar}'. Expected format is 'name=value'.");
                        return;
                    }
                }
            }
            catch (InvalidOperationException ex)
            {
                input.AddError(ex.Message);
            }
        });

        var failOnOption = new Option<string[]>(FailOnOptionName)
        {
            AllowMultipleArgumentsPerToken = true,
            Arity = ArgumentArity.OneOrMore,
            Description = $"Exit with a non-zero exit code when the run ends with one of these verdicts. Allowed values: {string.Join(", ", _failOnValues.Keys)}. Separate multiple values with a space or comma",
            HelpName = "verdict"
        };
        failOnOption.Validators.Add(ValidateFailOn);

        var outputOption = new Option<OutputFormat?>(OutputOptionName)
        {
            Description = $"Output format. Allowed values: {string.Join(", ", Enum.GetNames<OutputFormat>())}",
            HelpName = "format",
            Recursive = true
        };
        outputOption.Validators.Add(input =>
        {
            if (input.Tokens.Count == 0)
            {
                return;
            }
            if (!Enum.TryParse<OutputFormat>(input.Tokens[0].Value, true, out _))
            {
                input.AddError($"'{input.Tokens[0].Value}' is not a valid output format. Allowed values: {string.Join(", ", Enum.GetNames<OutputFormat>())}");
            }
        });

        var summaryOption = new Option<bool?>(SummaryOptionName)
        {
            Description = "Show only a startup line, warnings and errors (each distinct message once), and a summary of the run with one line per fault and violation. Writes the full log to a file"
        };

        var logFileOption = new Option<string?>(LogFileOptionName)
        {
            Description = $"Path of the file to write the full log to in summary mode. Default: a new file in {State.StateManager.GetLogsFolder()}",
            HelpName = "path"
        };
        logFileOption.Validators.Add(input =>
        {
            if (input.Tokens.Count == 0 || string.IsNullOrWhiteSpace(input.Tokens[0].Value))
            {
                input.AddError("The log file path is missing. Specify a file.");
                return;
            }

            if (Directory.Exists(Path.GetFullPath(input.Tokens[0].Value)))
            {
                input.AddError($"The log file path '{input.Tokens[0].Value}' points to a folder. Specify a file.");
            }
        });

        var detachedOption = new Option<bool?>(DetachedOptionName, "-d")
        {
            Description = "Run Dev Proxy in the background"
        };

        var internalDaemonOption = new Option<bool?>(InternalDaemonOptionName)
        {
            Description = "Internal use only - do not use directly",
            Hidden = true
        };

        var internalUnattendedOption = new Option<bool?>(InternalUnattendedOptionName)
        {
            Description = "Internal use only - do not use directly",
            Hidden = true
        };

        var noColorOption = new Option<bool>(NoColorOptionName)
        {
            Description = "Disable colored output",
            Arity = ArgumentArity.Zero,
            Recursive = true
        };

        return new List<Option>
        {
            apiPortOption,
            apiIpAddressOption,
            asSystemProxyOption,
            detachedOption,
            discoverOption,
            envOption,
            failOnOption,
            installCertOption,
            internalDaemonOption,
            internalUnattendedOption,
            ipAddressOption,
            logFileOption,
            logLevelOption,
            noColorOption,
            noFirstRunOption,
            noWatchOption,
            outputOption,
            portOption,
            recordOption,
            reportDirOption,
            summaryOption,
            timeoutOption,
            urlsToWatchOption,
            watchPidsOption,
            watchProcessNamesOption,
            watchProcessTreeOption
        };
    }

    /// <summary>
    /// Finds the PID of another live process that owns the system proxy and so prevents
    /// this one from registering as the system proxy. Ignores <paramref name="currentPid"/>
    /// so a hot reload can register again. Returns null when nothing blocks startup:
    /// this instance doesn't register as the system proxy, the platform has no system
    /// proxy to register (Linux), or the owner is dead and left to orphan recovery.
    /// </summary>
    internal static Task<int?> FindBlockingSystemProxyOwnerAsync(
        bool asSystemProxy,
        bool platformRegistersSystemProxy,
        string snapshotPath,
        int currentPid,
        CancellationToken cancellationToken) =>
        asSystemProxy && platformRegistersSystemProxy
            ? SystemProxyManager.FindLiveSystemProxyOwnerAsync(snapshotPath, currentPid, cancellationToken)
            : Task.FromResult<int?>(null);

    // Shared by every startup recovery message so a detached parent can find them in the daemon's log.
    internal const string CrashedInstanceRecoveryMarker = "left by a crashed Dev Proxy instance";

    private async Task WarnAboutOrphanedSystemProxiesAsync(CancellationToken cancellationToken)
    {
        var orphanedPids = await SystemProxyManager.FindUnrestoredOrphanedSystemProxyPidsAsync(cancellationToken);
        if (orphanedPids.Count > 0)
        {
            _logger.LogWarning(
                "The system proxy may still point to a crashed Dev Proxy instance (PID: {Pids}). devproxy run doesn't change the system proxy settings. To restore them, run 'devproxy system-proxy reset'.",
                string.Join(", ", orphanedPids));
        }
    }

    private async Task ReconcileOrphanedSystemProxiesAsync(CancellationToken cancellationToken)
    {
        // Announce the recovery before its first message and mark every message it logs, so
        // the detached parent can echo them (e.g. proxy credentials that couldn't be
        // restored) along with the summary, even when the log level filters out the
        // Information-level announcement and summary.
        var recoveryLogger = new RecoveryLogger<SystemProxyManager>(
            _serviceProvider.GetRequiredService<ILogger<SystemProxyManager>>(),
            () => _logger.LogInformation("Restoring the system proxy " + CrashedInstanceRecoveryMarker + "..."));
        var reconciliation = await SystemProxyManager.ReconcileOrphanedSystemProxiesAsync(
            recoveryLogger, cancellationToken);
        if (reconciliation.Outcome is SystemProxyManager.OrphanRestoreOutcome.Failed)
        {
            _logger.LogError(
                "Couldn't restore the system proxy " + CrashedInstanceRecoveryMarker + " (PID: {Pids}). Run 'devproxy system-proxy reset' or see https://go.devproxy.net?go=proxy-reset.",
                string.Join(", ", reconciliation.OrphanedPids));
            return;
        }

        foreach (var pid in reconciliation.OrphanedPids)
        {
            if (reconciliation.Outcome is SystemProxyManager.OrphanRestoreOutcome.Restored)
            {
                _logger.LogInformation("Recovered system proxy " + CrashedInstanceRecoveryMarker + " (PID: {Pid}).", pid);
            }
            else
            {
                _logger.LogInformation(
                    "Removed stale system-proxy registration " + CrashedInstanceRecoveryMarker + " (PID: {Pid}) while keeping the current system proxy owner unchanged.",
                    pid);
            }
        }
    }

    internal sealed class RecoveryLogger<T>(ILogger<T> inner, Action announce) : ILogger<T>
    {
        private bool _announced;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!inner.IsEnabled(logLevel))
            {
                return;
            }
            if (!_announced)
            {
                _announced = true;
                announce();
            }
            inner.Log(logLevel, eventId, state, exception,
                (s, e) => $"{formatter(s, e)} (while restoring the system proxy {CrashedInstanceRecoveryMarker})");
        }
    }

    internal static void ApplyDiscoverOption(IProxyConfiguration proxyConfiguration, bool? isDiscover)
    {
        // Discovery mode requires recording, but --discover false must not enable it
        if (isDiscover == true)
        {
            proxyConfiguration.Record = true;
        }
    }

    internal static void ValidateFailOn(OptionResult input)
    {
        var values = SplitFailOnValues(input.Tokens.Select(t => t.Value)).ToArray();
        if (values.Length == 0)
        {
            input.AddError($"--fail-on requires at least one value. Allowed values: {string.Join(", ", _failOnValues.Keys)}");
            return;
        }
        foreach (var value in values)
        {
            if (!_failOnValues.ContainsKey(value))
            {
                input.AddError($"'{value}' is not a valid --fail-on value. Allowed values: {string.Join(", ", _failOnValues.Keys)}");
                return;
            }
        }
    }

    internal static FailOn ParseFailOn(IEnumerable<string>? values) =>
        SplitFailOnValues(values ?? [])
            .Aggregate(FailOn.None, (failOn, value) => failOn | _failOnValues.GetValueOrDefault(value));

    private static IEnumerable<string> SplitFailOnValues(IEnumerable<string> values) =>
        values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    // devproxy run fails on violations and no traffic by default. An explicit --fail-on replaces the default.
    internal static FailOn ResolveFailOn(ParseResult parseResult, bool isRun) =>
        isRun && parseResult.GetResult(FailOnOptionName) is null
            ? RunCommand.DefaultFailOn
            : ParseFailOn(parseResult.GetValueOrDefault<string[]>(FailOnOptionName));

    private void ConfigureFromOptions(ParseResult parseResult)
    {
        var isRun = parseResult.CommandResult.Command is RunCommand;
        _runRecorder.FailOn = ResolveFailOn(parseResult, isRun);
        var port = parseResult.GetValueOrDefault<int?>(PortOptionName);
        if (port is not null)
        {
            _proxyConfiguration.Port = port.Value;
        }
        var apiPort = parseResult.GetValueOrDefault<int?>(ApiPortOptionName);
        if (apiPort is not null)
        {
            _proxyConfiguration.ApiPort = apiPort.Value;
        }
        var ipAddress = parseResult.GetValueOrDefault<string?>(IpAddressOptionName);
        var apiIpAddress = parseResult.GetValueOrDefault<string?>(ApiIpAddressOptionName);
        if (apiIpAddress is not null)
        {
            _proxyConfiguration.ApiIpAddress = apiIpAddress;
        }
        if (ipAddress is not null)
        {
            _proxyConfiguration.IPAddress = ipAddress;
        }
        var record = parseResult.GetValueOrDefault<bool?>(RecordOptionName);
        if (record is not null)
        {
            _proxyConfiguration.Record = record.Value;
        }
        var reportDir = parseResult.GetValueOrDefault<string?>(ReportDirOptionName);
        if (!string.IsNullOrWhiteSpace(reportDir) &&
            _proxyConfiguration is IReportsProxyConfiguration reportsConfiguration)
        {
            reportsConfiguration.ReportsFolder = ResolveReportDirOption(reportDir);
        }
        var watchPids = parseResult.GetValueOrDefault<IEnumerable<int>>(WatchPidsOptionName);
        if (watchPids is not null && watchPids.Any())
        {
            _proxyConfiguration.WatchPids = watchPids;
        }
        var watchProcessNames = parseResult.GetValueOrDefault<IEnumerable<string>>(WatchProcessNamesOptionName);
        if (watchProcessNames is not null && watchProcessNames.Any())
        {
            _proxyConfiguration.WatchProcessNames = watchProcessNames;
        }
        var watchProcessTree = parseResult.GetValueOrDefault<bool?>(WatchProcessTreeOptionName);
        if (watchProcessTree is not null &&
            _proxyConfiguration is IProcessTreeProxyConfiguration processTreeConfiguration)
        {
            processTreeConfiguration.WatchProcessTree = watchProcessTree.Value;
        }
        var noFirstRun = parseResult.GetValueOrDefault<bool?>(NoFirstRunOptionName);
        if (noFirstRun is not null)
        {
            _proxyConfiguration.NoFirstRun = noFirstRun.Value;
        }
        var noWatch = parseResult.GetValueOrDefault<bool?>(NoWatchOptionName);
        if (noWatch is not null)
        {
            _proxyConfiguration.NoWatch = noWatch.Value;
        }
        var asSystemProxy = parseResult.GetValueOrDefault<bool?>(AsSystemProxyOptionName);
        if (asSystemProxy is not null)
        {
            _proxyConfiguration.AsSystemProxy = asSystemProxy.Value;
        }
        var installCert = parseResult.GetValueOrDefault<bool?>(InstallCertOptionName);
        if (installCert is not null)
        {
            _proxyConfiguration.InstallCert = installCert.Value;
        }
        if (isRun)
        {
            ApplyRunCommandSettings(_proxyConfiguration);
        }
        else
        {
            LogUnattendedDefaults(asSystemProxy, installCert);
        }
        var timeout = parseResult.GetValueOrDefault<long?>(TimeoutOptionName);
        if (timeout is not null)
        {
            _proxyConfiguration.TimeoutSeconds = timeout.Value;
        }
        ApplyDiscoverOption(_proxyConfiguration, parseResult.GetValueOrDefault<bool?>(DiscoverOptionName));
        var env = parseResult.GetValueOrDefault<string[]?>(EnvOptionName);
        if (env is not null)
        {
            _proxyConfiguration.Env = env.Select(static e =>
            {
                // Split on first '=' only
                var parts = e.Split('=', 2);
                return parts.Length != 2
                    ? throw new ArgumentException($"Invalid env format: {e}. Expected format is 'key=value'.")
                    : new KeyValuePair<string, string>(parts[0], parts[1]);
            }).ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        }
        var output = parseResult.GetValueOrDefault<OutputFormat?>(OutputOptionName);
        if (output is not null)
        {
            _proxyConfiguration.Output = output.Value;
        }
    }

    // devproxy run starts an owned instance that doesn't change machine-wide settings,
    // listens on free ports, and doesn't restart while the command runs.
    internal static void ApplyRunCommandSettings(IProxyConfiguration proxyConfiguration)
    {
        proxyConfiguration.AsSystemProxy = false;
        proxyConfiguration.InstallCert = false;
        proxyConfiguration.NoFirstRun = true;
        proxyConfiguration.NoWatch = true;
        proxyConfiguration.Port = 0;
        proxyConfiguration.ApiPort = 0;
    }

    private void LogUnattendedDefaults(bool? asSystemProxyOption, bool? installCertOption)
    {
        if (_proxyConfiguration is not ProxyConfiguration proxyConfiguration ||
            !ShouldLogUnattendedDefaults(proxyConfiguration, asSystemProxyOption, installCertOption))
        {
            return;
        }

        _logger.LogInformation(
            "{Reason} To avoid changing machine-wide settings, using asSystemProxy: {AsSystemProxy}, installCert: {InstallCert}. To change, use {AsSystemProxyOption} and {InstallCertOption} or set asSystemProxy and installCert in the config file. To trust the root certificate, run 'devproxy cert ensure'.",
            ProxyConfiguration.IsCi ? "CI environment detected." : "Running without a terminal.",
            proxyConfiguration.AsSystemProxy.ToString().ToLowerInvariant(),
            proxyConfiguration.InstallCert.ToString().ToLowerInvariant(),
            AsSystemProxyOptionName,
            InstallCertOptionName);
    }

    internal static bool ShouldLogUnattendedDefaults(ProxyConfiguration proxyConfiguration, bool? asSystemProxyOption, bool? installCertOption) =>
        (proxyConfiguration.AsSystemProxyDefaultedForUnattended && asSystemProxyOption is null) ||
        (proxyConfiguration.InstallCertDefaultedForUnattended && installCertOption is null);

    internal static Task CheckForNewVersionInBackgroundAsync(UpdateNotification updateNotification, ReleaseType releaseType, ILogger logger, CancellationToken cancellationToken) =>
        Task.Run(() => CheckForNewVersionAsync(updateNotification, releaseType, logger, cancellationToken), CancellationToken.None);

    private static async Task CheckForNewVersionAsync(UpdateNotification updateNotification, ReleaseType releaseType, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var newReleaseInfo = await updateNotification.CheckForNewVersionAsync(releaseType, cancellationToken);
            if (newReleaseInfo is null || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            logger.LogInformation(
                "New Dev Proxy version {Version} is available.{NewLine}See https://aka.ms/devproxy/upgrade for more information.",
                newReleaseInfo.Version,
                Environment.NewLine
            );
        }
        catch
        {
            // The version check is best-effort and must never fail startup or shutdown.
        }
    }

    // Also reports a registration kept because removing it failed, so stop --force and
    // orphan recovery can still clean it up. Doesn't report a registration another
    // instance took over, so stopping this one leaves the other's settings alone.
    private bool IsSystemProxyRegistration(SystemProxySession? session) =>
        session?.YieldedToOtherOwner != true &&
        (_proxyConfiguration.AsSystemProxy || session?.HasRegistration == true);

    // In summary mode, this is the only line on the console when the proxy starts.
    private void LogSummaryStartup(string apiUrl)
    {
        if (!SummaryOutput.Shared.Enabled || SummaryOutput.Shared.LogFilePath is not { } logFile)
        {
            return;
        }

        var startupInfo = new SummaryStartupInfo(
            Environment.ProcessId,
            SystemProxyAddress.ToHttpAuthority(_proxyConfiguration.IPAddress, _proxyConfiguration.Port),
            apiUrl,
            _proxyConfiguration.ConfigFile,
            logFile);
        SummaryOutput.Shared.WriteStartup(startupInfo);
        _logger.Log(LogLevel.Information, LogEvents.SummaryStartup, startupInfo, null, static (info, _) => info.ToString());
    }

    private async Task WriteInstanceStateAsync(string apiUrl)
    {
        // The proxy engine publishes its actually-bound port back to the shared
        // configuration once it binds. Wait briefly for it so the persisted state
        // carries the real proxy port (matters for --port 0).
        var deadline = Environment.TickCount64 + 10_000;
        while (_proxyConfiguration.Port <= 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
        }

        var state = new ProxyInstanceState
        {
            Pid = Environment.ProcessId,
            ApiUrl = apiUrl,
            ProxyUrl = SystemProxyAddress.ToHttpAuthority(_proxyConfiguration.IPAddress, _proxyConfiguration.Port),
            LogFile = IsInternalDaemon ? DetachedLogFilePath : SummaryOutput.Shared.LogFilePath ?? string.Empty,
            StartedAt = DateTimeOffset.UtcNow,
            ProcessStartTime = StateManager.GetCurrentProcessStartTime(),
            ConfigFile = _proxyConfiguration.ConfigFile,
            Port = _proxyConfiguration.Port,
            AsSystemProxy = IsSystemProxyRegistration(_app?.Services.GetService<SystemProxySession>())
        };

        await StateManager.SaveStateAsync(state);
    }
}
