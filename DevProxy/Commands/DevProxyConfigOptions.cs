using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;

namespace DevProxy.Commands;

sealed class DevProxyConfigOptions : RootCommand
{
    public string? ConfigFile { get; private set; }

    // devproxy run always listens on free ports and never registers as the system proxy
    public int? ApiPort => IsRunMode ? 0 : _parseResult?.GetValueOrDefault<int?>(DevProxyCommand.ApiPortOptionName);
    public string? ApiIpAddress => _parseResult?.GetValueOrDefault<string?>(DevProxyCommand.ApiIpAddressOptionName);
    public bool? AsSystemProxy => IsRunMode ? false : _parseResult?.GetValueOrDefault<bool?>(DevProxyCommand.AsSystemProxyOptionName);
    public int? Port => IsRunMode ? 0 : _parseResult?.GetValueOrDefault<int?>(DevProxyCommand.PortOptionName);
    public bool Discover => _parseResult?.GetValueOrDefault<bool?>(DevProxyCommand.DiscoverOptionName) ?? false;
    public string? IPAddress => _parseResult?.GetValueOrDefault<string?>(DevProxyCommand.IpAddressOptionName);
    public bool IsStdioMode => _parseResult?.CommandResult.Command.Name == "stdio";
    public bool IsRunMode { get; private set; }
    public OutputFormat? Output => _parseResult?.GetValueOrDefault<OutputFormat?>(DevProxyCommand.OutputOptionName);
    public bool? Summary => _parseResult?.GetValueOrDefault<bool?>(DevProxyCommand.SummaryOptionName);
    public string? LogFile => _parseResult?.GetValueOrDefault<string?>(DevProxyCommand.LogFileOptionName);
    public LogLevel? LogLevel => _parseResult?.GetValueOrDefault<LogLevel?>(DevProxyCommand.LogLevelOptionName);

    public Dictionary<string, string>? Env => ParseEnv(_parseResult?.GetValueOrDefault<string[]?>(DevProxyCommand.EnvOptionName));

    internal static Dictionary<string, string>? ParseEnv(string[]? env)
    {
        if (env is null || env.Length == 0)
        {
            return null;
        }

        var result = new Dictionary<string, string>();
        foreach (var e in env)
        {
            // Split on first '=' only
            var parts = e.Split('=', 2);
            if (parts.Length == 2 && parts[0].Length > 0)
            {
                result[parts[0]] = parts[1];
            }
        }

        return result;
    }

    public List<string>? UrlsToWatch
    {
        get
        {
            var value = _parseResult?.GetValueOrDefault<List<string>?>(DevProxyCommand.UrlsToWatchOptionName);
            if (value is null || value.Count == 0)
            {
                return null;
            }

            return value;
        }
    }

    private ParseResult? _parseResult;
    private readonly Command _stdioCommand;

    public DevProxyConfigOptions()
    {
        // here we only use custom parsers for the initial options
        // general parsing and error handling is done in the DevProxyCommand
        var configFileOption = new Option<string?>(DevProxyCommand.ConfigFileOptionName, "-c")
        {
            CustomParser = result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return null;
                }

                var value = result.Tokens[0].Value;
                if (string.IsNullOrEmpty(value))
                {
                    return null;
                }

                // Replace path tokens in the configuration file path
                value = ProxyUtils.ReplacePathTokens(value);
                return value;
            }
        };

        var ipAddressOption = new Option<string?>(DevProxyCommand.IpAddressOptionName)
        {
            CustomParser = result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return null;
                }

                var value = result.Tokens[0].Value;
                if (string.IsNullOrEmpty(value))
                {
                    return null;
                }

                if (System.Net.IPAddress.TryParse(value, out _))
                {
                    return value;
                }
                else
                {
                    return null;
                }
            }
        };

        var urlsToWatchOption = new Option<List<string>?>(DevProxyCommand.UrlsToWatchOptionName, "-u")
        {
            AllowMultipleArgumentsPerToken = true,
            Arity = ArgumentArity.ZeroOrMore
        };

        var logLevelOption = new Option<LogLevel?>(DevProxyCommand.LogLevelOptionName)
        {
            CustomParser = result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return null;
                }

                if (Enum.TryParse<LogLevel>(result.Tokens[0].Value, true, out var logLevel))
                {
                    return logLevel;
                }
                else
                {
                    return null;
                }
            }
        };

        var outputOption = new Option<OutputFormat?>(DevProxyCommand.OutputOptionName)
        {
            CustomParser = result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return null;
                }

                if (Enum.TryParse<OutputFormat>(result.Tokens[0].Value, true, out var output))
                {
                    return output;
                }

                return null;
            }
        };

        // Out-of-range ports are ignored here so they don't reach Kestrel
        // before DevProxyCommand reports them as validation errors
        static int? ParsePort(ArgumentResult result)
        {
            if (result.Tokens.Count == 0)
            {
                return null;
            }

            if (int.TryParse(result.Tokens[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
                port <= System.Net.IPEndPoint.MaxPort)
            {
                return port;
            }

            return null;
        }

        var apiPortOption = new Option<int?>(DevProxyCommand.ApiPortOptionName)
        {
            CustomParser = ParsePort
        };
        var apiIpAddressOption = new Option<string?>(DevProxyCommand.ApiIpAddressOptionName);
        var asSystemProxyOption = new Option<bool?>(DevProxyCommand.AsSystemProxyOptionName);
        var portOption = new Option<int?>(DevProxyCommand.PortOptionName, "-p")
        {
            CustomParser = ParsePort
        };

        var discoverOption = new Option<bool?>(DevProxyCommand.DiscoverOptionName);

        var noColorOption = new Option<bool>(DevProxyCommand.NoColorOptionName)
        {
            Arity = ArgumentArity.Zero
        };

        var summaryOption = new Option<bool?>(DevProxyCommand.SummaryOptionName);
        var logFileOption = new Option<string?>(DevProxyCommand.LogFileOptionName);

        var envOption = new Option<string[]?>(DevProxyCommand.EnvOptionName, "-e")
        {
            AllowMultipleArgumentsPerToken = true,
            Arity = ArgumentArity.ZeroOrMore
        };

        var options = new List<Option>
        {
            apiPortOption,
            apiIpAddressOption,
            asSystemProxyOption,
            ipAddressOption,
            configFileOption,
            portOption,
            urlsToWatchOption,
            logLevelOption,
            outputOption,
            discoverOption,
            envOption,
            noColorOption,
            summaryOption,
            logFileOption
        };
        this.AddOptions(options.OrderByName());

        // Add stdio subcommand with config-file option so it can be parsed early
        var stdioConfigFileOption = new Option<string?>(DevProxyCommand.ConfigFileOptionName, "-c")
        {
            CustomParser = result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return null;
                }

                var value = result.Tokens[0].Value;
                if (string.IsNullOrEmpty(value))
                {
                    return null;
                }

                value = ProxyUtils.ReplacePathTokens(value);
                return value;
            }
        };
        var stdioCommand = new Command("stdio", """
            Proxy stdin/stdout/stderr of local executables.
            Dev Proxy intercepts and processes the stdio streams of the specified command,
            applying configured plugins (mocking, error simulation, etc.) to the traffic.
            Logs are written to a timestamped file (devproxy-stdio-YYYYMMDD-HHmmss.log)
            to avoid interfering with the proxied streams.
            Usage errors and exceptions are written to stderr.

            Examples:
              devproxy stdio npx -y @devproxy/mcp          Proxy MCP server
              devproxy stdio node server.js                Proxy Node.js app
              devproxy stdio -c myconfig.json node app.js  With custom config
            """)
        {
            stdioConfigFileOption,
            // Add a catch-all argument to consume remaining args (command to execute)
            new Argument<string[]>("command") { Arity = ArgumentArity.ZeroOrMore }
        };
        Add(stdioCommand);
        _stdioCommand = stdioCommand;
    }

    public void ParseOptions(string[] args)
    {
        // Don't let an option value such as `jwt create --name stdio` select
        // the stdio subcommand and swallow the options that follow it.
        if (!DevProxyCommand.IsStdioSubcommand(args))
        {
            _ = Subcommands.Remove(_stdioCommand);
        }

        // Parse the options of devproxy run like root options, without the
        // command after -- whose arguments aren't Dev Proxy options.
        IsRunMode = DevProxyCommand.IsRunSubcommand(args);
        if (IsRunMode)
        {
            args = RunCommand.SplitArgs(args[1..]).DevProxyArgs;
        }

        _parseResult = Parse(args);
        var configFile = _parseResult.GetValueOrDefault<string?>(DevProxyCommand.ConfigFileOptionName);
        ConfigFile = configFile is not null ? Path.GetFullPath(configFile) : null;
    }
}