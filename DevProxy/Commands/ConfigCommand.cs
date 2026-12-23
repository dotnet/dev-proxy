// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Logging;
using DevProxy.Plugins;
using DevProxy.Proxy;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core;

namespace DevProxy.Commands;

sealed class ProxyConfigInfo
{
    public IList<string> ConfigFiles { get; set; } = [];
    public IList<string> MockFiles { get; set; } = [];
}

sealed class GitHubTreeResponse
{
    public GitHubTreeItem[] Tree { get; set; } = [];
    public bool Truncated { get; set; }
}

sealed class GitHubTreeItem
{
    public string Path { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
}

sealed partial class ConfigCommand : Command
{
    internal enum ConfigFileFormat
    {
        Json,
        Yaml
    }

    private readonly ILogger _logger;
    private readonly IProxyConfiguration _proxyConfiguration;
    private readonly HttpClient _httpClient;
    private readonly DevProxyConfigOptions _configOptions;
    private const string ConfigTemplatesFolder = "config-templates";
    private const string ValidateSchemasKey = "validateSchemas";
    private const string NoEnabledPluginsWarning = "No enabled plugins configured. Dev Proxy will pass requests through without changing them";
    internal const string ProjectConfigFolderName = ".devproxy";
    private static readonly string[] configFilePatterns = ["*.json", "*.yaml", "*.yml"];

    public ConfigCommand(
        HttpClient httpClient,
        IProxyConfiguration proxyConfiguration,
        DevProxyConfigOptions configOptions,
        ILogger<ConfigCommand> logger) :
        base("config", "Manage Dev Proxy configs")
    {
        _proxyConfiguration = proxyConfiguration;
        _logger = logger;
        _httpClient = httpClient;
        _configOptions = configOptions;
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("dev-proxy", ProxyUtils.ProductVersion));
        ConfigureCommand();
    }

    /// <summary>
    /// Runs config validation standalone, without requiring the full DI container.
    /// Used when the proxy is invoked with 'config validate' to allow validating
    /// even broken config files.
    /// </summary>
    internal static async Task<int> RunValidateStandaloneAsync(string[] args)
    {
        var parseResult = ParseValidateArgs(args, out var configFileOptions, out var portableOptions, out var outputOption);

        OutputFormat? output = null;
        try
        {
            output = parseResult.GetValue(outputOption);
        }
        catch (InvalidOperationException)
        {
            // invalid --output value, reported as a parse error below
        }
        var isJsonOutput = output == OutputFormat.Json;
        var configFile = parseResult.Errors.Count == 0
            ? configFileOptions
                .Select(o => parseResult.GetValue(o))
                .FirstOrDefault(v => v is not null)
            : null;
        var portable = parseResult.Errors.Count == 0 && portableOptions.Any(parseResult.GetValue);

        using var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("dev-proxy", ProxyUtils.ProductVersion));

        var formatterName = isJsonOutput
            ? JsonConsoleFormatter.FormatterName
            : ProxyConsoleFormatter.DefaultCategoryName;

        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            _ = builder
                .SetMinimumLevel(LogLevel.Information)
                .AddConsole(consoleOptions =>
                {
                    consoleOptions.FormatterName = formatterName;
                    consoleOptions.LogToStandardErrorThreshold = LogLevel.Warning;
                })
                .AddConsoleFormatter<ProxyConsoleFormatter, ProxyConsoleFormatterOptions>(formatterOptions =>
                {
                    formatterOptions.IncludeScopes = false;
                    formatterOptions.ShowSkipMessages = true;
                    formatterOptions.ShowTimestamps = false;
                    formatterOptions.PlainOutput = true;
                })
                .AddConsoleFormatter<JsonConsoleFormatter, ProxyConsoleFormatterOptions>(formatterOptions =>
                {
                    formatterOptions.IncludeScopes = false;
                    formatterOptions.ShowSkipMessages = true;
                    formatterOptions.ShowTimestamps = false;
                });
        });
        var logger = loggerFactory.CreateLogger<ConfigCommand>();

        if (parseResult.Errors.Count > 0)
        {
            foreach (var error in parseResult.Errors)
            {
                logger.LogError("{Error}", error.Message);
            }
            return 2;
        }

        return await ValidateConfigCoreAsync(configFile, portable, isJsonOutput, httpClient, logger, CancellationToken.None);
    }

    /// <summary>
    /// Parses 'validate' and 'config validate' arguments with a lightweight
    /// command tree that doesn't require loading the config or plugins.
    /// </summary>
    internal static ParseResult ParseValidateArgs(
        string[] args,
        out IReadOnlyList<Option<string?>> configFileOptions,
        out IReadOnlyList<Option<bool>> portableOptions,
        out Option<OutputFormat?> outputOption)
    {
        outputOption = new Option<OutputFormat?>(DevProxyCommand.OutputOptionName) { Recursive = true };
        var validateConfigFileOption = CreateValidateConfigFileOption();
        var configValidateConfigFileOption = CreateValidateConfigFileOption();
        configFileOptions = [validateConfigFileOption, configValidateConfigFileOption];
        var validatePortableOption = CreateValidatePortableOption();
        var configValidatePortableOption = CreateValidatePortableOption();
        portableOptions = [validatePortableOption, configValidatePortableOption];

        var rootCommand = new RootCommand
        {
            new Command("validate") { validateConfigFileOption, validatePortableOption },
            new Command("config") { new Command("validate") { configValidateConfigFileOption, configValidatePortableOption } }
        };
        rootCommand.Options.Add(outputOption);
        // accepted for consistency with the main command, but not used by validation
        rootCommand.Options.Add(new Option<string?>(DevProxyCommand.LogLevelOptionName) { Recursive = true });
        rootCommand.Options.Add(new Option<bool>(DevProxyCommand.NoColorOptionName) { Arity = ArgumentArity.Zero, Recursive = true });

        return rootCommand.Parse(args);
    }

    internal static Option<string?> CreateValidateConfigFileOption() => new("--config-file", "-c")
    {
        Description = "The path to the configuration file to validate",
        HelpName = "config-file"
    };

    internal static Option<bool> CreateValidatePortableOption() => new("--portable")
    {
        Description = "Report settings that would break on other machines as errors"
    };

    private void ConfigureCommand()
    {
        var configGetCommand = new Command("get", "Download the specified config from the Sample Solution Gallery");
        var configIdArgument = new Argument<string>("config-id")
        {
            Description = "The ID of the config to download"
        };
        var dirOption = new Option<string?>("--dir")
        {
            Description = "Folder in your project to save the config's Dev Proxy files to, for example .devproxy. Without it, the config is saved in the Dev Proxy data folder. Existing files are never overwritten.",
            HelpName = "folder"
        };
        configGetCommand.Add(configIdArgument);
        configGetCommand.Add(dirOption);
        configGetCommand.SetAction(async (parseResult) =>
        {
            var configId = parseResult.GetValue(configIdArgument);
            var dir = parseResult.GetValue(dirOption);
            var outputFormat = parseResult.GetValueOrDefault<OutputFormat?>(DevProxyCommand.OutputOptionName) ?? OutputFormat.Text;
            if (configId is null)
            {
                return 1;
            }
            return dir is null
                ? await DownloadConfigAsync(configId, outputFormat)
                : await DownloadConfigToFolderAsync(configId, dir, Directory.GetCurrentDirectory(), outputFormat);
        });

        var configNewCommand = new Command("new", "Create new Dev Proxy configuration file");
        var nameArgument = new Argument<string>("name")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Name of the configuration file. Defaults to devproxyrc.json (or devproxyrc.yaml with --format yaml). A file name without a folder is created in .devproxy if that folder exists in the current folder."
        };
        var formatOption = new Option<ConfigFileFormat?>("--format")
        {
            Description = "Configuration format to use (json or yaml)"
        };
        configNewCommand.Add(nameArgument);
        configNewCommand.Add(formatOption);
        configNewCommand.SetAction(async (parseResult) =>
        {
            var format = parseResult.GetValue(formatOption);
            var name = parseResult.GetValue(nameArgument);
            var outputFormat = parseResult.GetValueOrDefault<OutputFormat?>(DevProxyCommand.OutputOptionName) ?? OutputFormat.Text;
            return await CreateConfigFileAsync(name, format, outputFormat);
        });

        var configOpenCommand = new Command("open", "Open devproxyrc.json");
        configOpenCommand.SetAction(parseResult =>
        {
            var cfgPsi = new ProcessStartInfo(_proxyConfiguration.ConfigFile)
            {
                UseShellExecute = true
            };
            _ = Process.Start(cfgPsi);
        });
        DevProxyCommand.AddConfigFileOption(configOpenCommand, _configOptions.ConfigFile);

        var configValidateCommand = new Command("validate", "Validate a Dev Proxy configuration file without starting the proxy");
        var validateConfigFileOption = CreateValidateConfigFileOption();
        var validatePortableOption = CreateValidatePortableOption();
        configValidateCommand.Add(validateConfigFileOption);
        configValidateCommand.Add(validatePortableOption);
        configValidateCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var configFile = parseResult.GetValue(validateConfigFileOption);
            var portable = parseResult.GetValue(validatePortableOption);
            var output = parseResult.GetValueOrDefault<OutputFormat?>(DevProxyCommand.OutputOptionName);
            var isJsonOutput = output == OutputFormat.Json;
            return await ValidateConfigCoreAsync(configFile, portable, isJsonOutput, _httpClient, _logger, cancellationToken);
        });

        this.AddCommands(new List<Command>
        {
            configGetCommand,
            configNewCommand,
            configOpenCommand,
            configValidateCommand
        }.OrderByName());

        HelpExamples.Add(this, [
            ("devproxy config new", "Create default devproxyrc.json"),
            ("devproxy config new --format yaml", "Create default devproxyrc.yaml"),
            ("devproxy config new myconfig.json", "Create named config file"),
            ("devproxy config get <config-id>", "Download config from gallery"),
            ("devproxy config get <config-id> --dir .devproxy", "Download config from gallery into the project"),
            ("devproxy config open", "Open config in default editor"),
            ("devproxy config validate -c myconfig.json", "Validate config without starting"),
            ("devproxy config validate --portable", "Check that the config works on other machines"),
        ]);
    }

    private async Task<int> DownloadConfigAsync(string configId, OutputFormat outputFormat)
    {
        try
        {
            var dataFolder = ProxyUtils.DataFolder;

            var configFolderPath = Path.Combine(dataFolder, "configs");
            _logger.LogDebug("Checking if config folder {ConfigFolderPath} exists...", configFolderPath);
            if (!Directory.Exists(configFolderPath))
            {
                _logger.LogDebug("Config folder not found, creating it...");
                _ = Directory.CreateDirectory(configFolderPath);
                _logger.LogDebug("Config folder created");
            }

            _logger.LogDebug("Getting target folder path for config {ConfigId}...", configId);
            var targetFolderPath = GetTargetFolderPath(dataFolder, configId);
            _logger.LogDebug("Creating target folder {TargetFolderPath}...", targetFolderPath);
            _ = Directory.CreateDirectory(targetFolderPath);

            if (outputFormat == OutputFormat.Text)
            {
                _logger.LogInformation("Downloading config {ConfigId}...", configId);
            }

            var sampleFiles = await GetFilesToDownloadAsync(configId);
            if (sampleFiles.Length == 0)
            {
                if (outputFormat == OutputFormat.Text)
                {
                    _logger.LogError("Config {ConfigId} not found in the samples repo", configId);
                }
                return 1;
            }
            foreach (var sampleFile in sampleFiles)
            {
                await DownloadFileAsync(sampleFile, targetFolderPath, configId);
            }

            var configInfo = GetConfigInfo(targetFolderPath);

            if (outputFormat == OutputFormat.Json)
            {
                var json = JsonSerializer.Serialize(new
                {
                    configId,
                    path = targetFolderPath,
                    configFiles = configInfo.ConfigFiles,
                    mockFiles = configInfo.MockFiles
                }, ProxyUtils.JsonSerializerOptions);
                _logger.LogStructuredOutput(json);
                return 0;
            }

            _logger.LogInformation("Config saved in {TargetFolderPath}\r\n", targetFolderPath);

            if (configInfo.ConfigFiles.Count == 0 && configInfo.MockFiles.Count == 0)
            {
                return 0;
            }

            if (configInfo.ConfigFiles.Count > 0)
            {
                _logger.LogInformation("To start Dev Proxy with the config, run:");
                foreach (var configFile in configInfo.ConfigFiles)
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.LogInformation("  devproxy --config-file \"{ConfigFile}\"", configFile.Replace(dataFolder, "~dataFolder", StringComparison.OrdinalIgnoreCase));
                    }
                }
            }
            else
            {
                _logger.LogInformation("To start Dev Proxy with the mock file, enable the MockResponsePlugin or GraphMockResponsePlugin and run:");
                foreach (var mockFile in configInfo.MockFiles)
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.LogInformation("  devproxy --mock-file \"{MockFile}\"", mockFile.Replace(dataFolder, "~dataFolder", StringComparison.OrdinalIgnoreCase));
                    }
                }
            }

            return 0;
        }
        catch (Exception ex)
        {
            if (outputFormat == OutputFormat.Text)
            {
                _logger.LogError(ex, "Error downloading config");
            }
            return 1;
        }
    }

    /// <summary>
    /// Returns the list of files that can be used as entry points for the config
    /// </summary>
    /// <remarks>
    /// A sample in the gallery can have multiple entry points. It can
    /// contain multiple config files or no config files and a multiple
    /// mock files. This method returns the list of files that Dev Proxy
    /// can use as entry points.
    /// If there's one or more config files, it'll return an array of
    /// these file names. If there are no proxy configs, it'll return
    /// an array of all the mock files. If there are no mocks, it'll return
    /// an empty array indicating that there's no entry point.
    /// Files in the .devproxy subfolder are listed before files in the
    /// root folder.
    /// </remarks>
    /// <param name="configFolder">Full path to the folder with config files</param>
    /// <returns>Array of files that can be used to start proxy with</returns>
    private ProxyConfigInfo GetConfigInfo(string configFolder)
    {
        var configInfo = new ProxyConfigInfo();

        _logger.LogDebug("Getting list of config files in {ConfigFolder}...", configFolder);

        // Presets in the samples gallery keep their config in a .devproxy
        // subfolder, so scan it first, followed by the root folder
        var foldersToScan = new[] { Path.Combine(configFolder, ".devproxy"), configFolder }
            .Where(Directory.Exists);
        var allConfigFiles = foldersToScan
            .SelectMany(folder => configFilePatterns
                .SelectMany(pattern => Directory.GetFiles(folder, pattern)))
            .ToArray();

        if (allConfigFiles.Length == 0)
        {
            _logger.LogDebug("No config files found");
            return configInfo;
        }

        foreach (var configFile in allConfigFiles)
        {
            AddFileToConfigInfo(configInfo, configFile);
        }

        if (configInfo.ConfigFiles.Count > 0)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Found {ConfigFilesCount} proxy config files. Clearing mocks...", configInfo.ConfigFiles.Count);
            }
            configInfo.MockFiles.Clear();
        }

        return configInfo;
    }

    private void AddFileToConfigInfo(ProxyConfigInfo configInfo, string configFile)
    {
        _logger.LogDebug("Reading file {ConfigFile}...", configFile);

        var fileContents = File.ReadAllText(configFile);

        // Check for plugins marker (case-insensitive)
        // For JSON: "plugins":
        // For YAML: plugins:
        if (fileContents.Contains("\"plugins\":", StringComparison.OrdinalIgnoreCase) ||
            fileContents.Contains("plugins:", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("File {ConfigFile} contains proxy config", configFile);
            configInfo.ConfigFiles.Add(configFile);
            return;
        }

        // Check for responses/mocks marker (case-insensitive)
        // For JSON: "responses": or "mocks":
        // For YAML: responses: or mocks:
        if (fileContents.Contains("\"responses\":", StringComparison.OrdinalIgnoreCase) ||
            fileContents.Contains("\"mocks\":", StringComparison.OrdinalIgnoreCase) ||
            fileContents.Contains("responses:", StringComparison.OrdinalIgnoreCase) ||
            fileContents.Contains("mocks:", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("File {ConfigFile} contains mock data", configFile);
            configInfo.MockFiles.Add(configFile);
            return;
        }

        _logger.LogDebug("File {ConfigFile} is not a proxy config or mock data", configFile);
    }

    private async Task<string[]> GetFilesToDownloadAsync(string sampleFolderName)
    {
        _logger.LogDebug("Getting list of files in Dev Proxy samples repo...");
        var url = new Uri($"https://api.github.com/repos/pnp/proxy-samples/git/trees/main?recursive=1");
        var response = await _httpClient.GetAsync(url);

        if (response.IsSuccessStatusCode)
        {
            var content = await response.Content.ReadAsStringAsync();
            var tree = JsonSerializer.Deserialize<GitHubTreeResponse>(content, ProxyUtils.JsonSerializerOptions) ??
                throw new HttpRequestException("Failed to get list of files from GitHub");
            var samplePath = $"samples/{sampleFolderName}";

            var filesToDownload = tree.Tree
                .Where(f => f.Path.StartsWith(samplePath, StringComparison.OrdinalIgnoreCase) && f.Type == "blob")
                .Select(f => f.Path)
                .ToArray();

            foreach (var file in filesToDownload)
            {
                _logger.LogDebug("Found file {File}", file);
            }

            return filesToDownload;
        }
        else
        {
            throw new HttpRequestException($"Failed to get list of files from GitHub. Status code: {response.StatusCode}");
        }
    }

    private async Task DownloadFileAsync(string filePath, string targetFolderPath, string configId)
    {
        var content = await DownloadFileContentAsync(filePath);
        var filePathInsideSample = Path.GetRelativePath($"samples/{configId}", filePath);
        var directoryNameInsideSample = Path.GetDirectoryName(filePathInsideSample);
        if (directoryNameInsideSample is not null)
        {
            _ = Directory.CreateDirectory(Path.Combine(targetFolderPath, directoryNameInsideSample));
        }
        var localFilePath = Path.Combine(targetFolderPath, filePathInsideSample);

        await File.WriteAllBytesAsync(localFilePath, content);

        _logger.LogDebug("File downloaded successfully to {LocalFilePath}", localFilePath);
    }

    private async Task<byte[]> DownloadFileContentAsync(string filePath)
    {
        var url = new Uri($"https://raw.githubusercontent.com/pnp/proxy-samples/main/{filePath.Replace("#", "%23", StringComparison.OrdinalIgnoreCase)}");
        _logger.LogDebug("Downloading file {FilePath}...", filePath);

        var response = await _httpClient.GetAsync(url);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Failed to download file {url}. Status code: {response.StatusCode}");
        }

        return await response.Content.ReadAsByteArrayAsync();
    }

    internal async Task<int> DownloadConfigToFolderAsync(string configId, string targetFolder, string workingDirectory, OutputFormat outputFormat)
    {
        var writtenFiles = new List<string>();
        try
        {
            if (outputFormat == OutputFormat.Text)
            {
                _logger.LogInformation("Downloading config {ConfigId}...", configId);
            }

            var sampleFiles = await GetFilesToDownloadAsync(configId);
            if (sampleFiles.Length == 0)
            {
                ReportDownloadToFolderError(outputFormat, configId, "notFound", $"Config {configId} not found in the samples repo");
                return 1;
            }

            var projectFiles = GetProjectFiles(sampleFiles, configId, targetFolder, workingDirectory);
            if (projectFiles.Count == 0)
            {
                ReportDownloadToFolderError(outputFormat, configId, "noDevProxyFiles", $"Config {configId} has no Dev Proxy files in a {ProjectConfigFolderName} folder");
                return 1;
            }

            var conflicts = GetExistingPaths(projectFiles.Select(f => f.TargetPath), workingDirectory);
            if (conflicts.Count > 0)
            {
                ReportDownloadToFolderError(
                    outputFormat,
                    configId,
                    "conflict",
                    $"Config {configId} wasn't saved because these files already exist: {string.Join(", ", conflicts.Select(ToDisplayPath))}",
                    "Choose another folder with --dir",
                    conflicts);
                return 1;
            }

            // Download all files before writing any, so that a failed
            // download doesn't leave an incomplete config in the project
            var contents = new List<(string TargetPath, byte[] Content)>();
            foreach (var (samplePath, targetPath) in projectFiles)
            {
                contents.Add((targetPath, await DownloadFileContentAsync(samplePath)));
            }

            foreach (var (targetPath, content) in contents)
            {
                var fullPath = Path.Combine(workingDirectory, targetPath);
                var folder = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(folder))
                {
                    _ = Directory.CreateDirectory(folder);
                }
                using var fileStream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                writtenFiles.Add(fullPath);
                await fileStream.WriteAsync(content);
            }

            // Like for downloads to the data folder, only consider files
            // directly in the folder as configs or mocks
            var configInfo = new ProxyConfigInfo();
            var fullTargetFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetFolder, workingDirectory));
            foreach (var fullPath in projectFiles
                .Select(f => Path.GetFullPath(f.TargetPath, workingDirectory))
                .Where(f => string.Equals(Path.GetDirectoryName(f), fullTargetFolder, StringComparison.Ordinal)))
            {
                AddFileToConfigInfo(configInfo, fullPath);
            }
            if (configInfo.ConfigFiles.Count > 0)
            {
                configInfo.MockFiles.Clear();
            }
            var configFiles = SortConfigFiles(configInfo.ConfigFiles.Select(f => Path.GetRelativePath(workingDirectory, f)));
            var files = projectFiles.Select(f => f.TargetPath).ToArray();
            var (commands, instruction) = GetRunInstruction(configFiles);

            if (outputFormat == OutputFormat.Json)
            {
                var json = JsonSerializer.Serialize(new
                {
                    configId,
                    path = fullTargetFolder,
                    configFiles = configInfo.ConfigFiles,
                    mockFiles = configInfo.MockFiles,
                    files,
                    commands,
                    instruction
                }, ProxyUtils.JsonSerializerOptions);
                _logger.LogStructuredOutput(json);
                return 0;
            }

            foreach (var file in files)
            {
                _logger.LogInformation("File created at {File}", ToDisplayPath(file));
            }
            LogRunInstruction(commands, instruction);

            return 0;
        }
        catch (Exception ex)
        {
            foreach (var file in writtenFiles)
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception deleteEx) when (deleteEx is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(deleteEx, "Couldn't remove {File}", file);
                }
            }
            ReportDownloadToFolderError(outputFormat, configId, "failed", $"Error downloading config {configId}: {ex.Message}", exception: ex);
            return 1;
        }
    }

    private void ReportDownloadToFolderError(OutputFormat outputFormat, string configId, string status, string message, string? hint = null, IReadOnlyList<string>? conflicts = null, Exception? exception = null)
    {
        if (outputFormat == OutputFormat.Json)
        {
            _logger.LogStructuredOutput(JsonSerializer.Serialize(new { configId, status, message, hint, conflicts }, ProxyUtils.JsonSerializerOptions));
            return;
        }

        if (exception is not null)
        {
            _logger.LogError(exception, "Error downloading config");
            return;
        }
        _logger.LogError("{Message}", hint is null ? message : $"{message}. {hint}");
    }

    /// <summary>
    /// Maps the files in the sample's .devproxy folder to paths in
    /// <paramref name="targetFolder"/>, keeping their layout so that
    /// references between them keep working. Other sample files, like
    /// the sample's app or readme, aren't included.
    /// </summary>
    internal static IReadOnlyList<(string SamplePath, string TargetPath)> GetProjectFiles(IEnumerable<string> sampleFiles, string configId, string targetFolder, string workingDirectory)
    {
        var prefix = $"samples/{configId}/{ProjectConfigFolderName}/";
        var fullTargetFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetFolder, workingDirectory));
        var files = new List<(string, string)>();
        foreach (var sampleFile in sampleFiles)
        {
            if (!sampleFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var targetPath = Path.Combine(targetFolder, sampleFile[prefix.Length..].Replace('/', Path.DirectorySeparatorChar));
            if (!Path.GetFullPath(targetPath, workingDirectory).StartsWith(fullTargetFolder + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }
            files.Add((sampleFile, targetPath));
        }
        return files;
    }

    internal static IReadOnlyList<string> GetExistingPaths(IEnumerable<string> paths, string workingDirectory) =>
        [.. paths.Where(p => Path.Exists(Path.Combine(workingDirectory, p)))];

    // Puts the configs that Dev Proxy discovers by default first
    private static IReadOnlyList<string> SortConfigFiles(IEnumerable<string> configFiles) =>
        [.. configFiles
            .OrderBy(f => Path.GetFileNameWithoutExtension(f).Equals("devproxyrc", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(f => f, StringComparer.Ordinal)];

    internal static string ToDisplayPath(string path) => ToDisplayPath(path, OperatingSystem.IsWindows());

    // Quotes paths with characters that the current OS's shells interpret,
    // so that commands that include them can be copied and run as-is
    internal static string ToDisplayPath(string path, bool isWindows)
    {
        // Backslashes separate folders only on Windows; elsewhere they're part of a name
        var displayPath = isWindows ? path.Replace('\\', '/') : path;
        // A leading @ reads as a response file and a leading - as an option
        if (displayPath.Length > 0 && displayPath[0] is '@' or '-')
        {
            displayPath = "./" + displayPath;
        }
        if (displayPath.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/' or ':' or '+' or '@' or ',' or '='))
        {
            return displayPath;
        }
        if (!isWindows)
        {
            // POSIX single quotes keep every character literal, except
            // a single quote, which needs to close, escape and reopen
            return $"'{displayPath.Replace("'", "'\\''", StringComparison.Ordinal)}'";
        }
        // Double quotes work in cmd and PowerShell. PowerShell expands $ and
        // backticks in them, so use its single quotes for those paths.
        // Windows file names can't contain double quotes.
        return displayPath.Contains('$', StringComparison.Ordinal) || displayPath.Contains('`', StringComparison.Ordinal)
            ? $"'{displayPath.Replace("'", "''", StringComparison.Ordinal)}'"
            : $"\"{displayPath}\"";
    }

    /// <summary>
    /// Returns the commands to start Dev Proxy with the specified configs and
    /// a short instruction to add to the project's contributor or agent
    /// instructions.
    /// </summary>
    internal static (IReadOnlyList<string> Commands, string? Instruction) GetRunInstruction(IReadOnlyList<string> configFiles) =>
        GetRunInstruction(configFiles, OperatingSystem.IsWindows());

    internal static (IReadOnlyList<string> Commands, string? Instruction) GetRunInstruction(IReadOnlyList<string> configFiles, bool isWindows)
    {
        var commands = configFiles.Select(f => $"devproxy --config-file {ToDisplayPath(f, isWindows)}").ToArray();
        var instruction = commands.Length switch
        {
            0 => null,
            1 => $"This project has a Dev Proxy config at {ToDisplayPath(configFiles[0], isWindows)}. To start Dev Proxy with it, run `{commands[0]}`.",
            _ => $"This project has Dev Proxy configs in {ToDisplayPath(Path.GetDirectoryName(configFiles[0]) ?? ".", isWindows)}. To start Dev Proxy, run one of: {string.Join(", ", commands.Select(c => $"`{c}`"))}."
        };
        return (commands, instruction);
    }

    private void LogRunInstruction(IReadOnlyList<string> commands, string? instruction)
    {
        if (instruction is null)
        {
            return;
        }

        _logger.LogInformation("");
        _logger.LogInformation("To start Dev Proxy with the config, run:");
        foreach (var command in commands)
        {
            _logger.LogInformation("  {Command}", command);
        }
        _logger.LogInformation("");
        _logger.LogInformation("To let other contributors and coding agents know about it, add this to your project's instructions, like AGENTS.md:");
        _logger.LogInformation("  {Instruction}", instruction);
    }

    private async Task<int> CreateConfigFileAsync(string? name, ConfigFileFormat? format, OutputFormat outputFormat)
    {
        try
        {
            var selectedFormat = format ?? (name is null ? ConfigFileFormat.Json : GetConfigFileFormatFromFileName(name));
            var templateFileName = selectedFormat == ConfigFileFormat.Yaml ? "devproxyrc.yaml" : "devproxyrc.json";
            var templateFilePath = Path.Combine(AppContext.BaseDirectory, ConfigTemplatesFolder, templateFileName);
            _logger.LogDebug("Reading config template from {TemplateFilePath}...", templateFilePath);
            var template = await File.ReadAllTextAsync(templateFilePath);

            var targetFileName = GetNewConfigFilePath(name, format, Directory.GetCurrentDirectory());
            await File.WriteAllTextAsync(targetFileName, template);
            var (commands, instruction) = GetRunInstruction([targetFileName]);

            if (outputFormat == OutputFormat.Json)
            {
                var json = JsonSerializer.Serialize(new
                {
                    path = targetFileName,
                    files = new[] { targetFileName },
                    commands,
                    instruction
                }, ProxyUtils.JsonSerializerOptions);
                _logger.LogStructuredOutput(json);
            }
            else
            {
                _logger.LogInformation("Config file created at {TargetFileName}", targetFileName);
                _logger.LogInformation("The config has no plugins yet. Add plugins to it, or get a ready-to-use config from the gallery with devproxy config get <config-id> --dir {ProjectConfigFolderName}", ProjectConfigFolderName);
                LogRunInstruction(commands, instruction);
            }
            return 0;
        }
        catch (Exception ex)
        {
            if (outputFormat == OutputFormat.Text)
            {
                _logger.LogError(ex, "Error creating config");
            }
            return 1;
        }
    }

    private static string GetDefaultConfigFileName(ConfigFileFormat? format) =>
        format == ConfigFileFormat.Yaml ? "devproxyrc.yaml" : "devproxyrc.json";

    private static ConfigFileFormat GetConfigFileFormatFromFileName(string name)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return extension is ".yaml" or ".yml" ? ConfigFileFormat.Yaml : ConfigFileFormat.Json;
    }

    /// <summary>
    /// Returns the path, relative to <paramref name="workingDirectory"/>, of the
    /// config file to create. A file name without a folder goes to the project's
    /// .devproxy folder when it exists. Existing files are never overwritten;
    /// a numbered copy is created in the same folder instead. When no name is
    /// specified, the default name is also numbered if the new file would take
    /// precedence over an existing config in the same folder during discovery.
    /// </summary>
    internal static string GetNewConfigFilePath(string? name, ConfigFileFormat? format, string workingDirectory)
    {
        var isDefaultName = name is null;
        name ??= GetDefaultConfigFileName(format);

        if (string.IsNullOrEmpty(Path.GetDirectoryName(name)) &&
            Directory.Exists(Path.Combine(workingDirectory, ProjectConfigFolderName)))
        {
            name = Path.Combine(ProjectConfigFolderName, name);
        }

        var folder = Path.GetDirectoryName(name) ?? string.Empty;
        var nameWithoutExtension = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);

        if (!File.Exists(Path.Combine(workingDirectory, name)) &&
            !(isDefaultName && WouldShadowDiscoverableConfig(name, workingDirectory)))
        {
            return name;
        }

        var counter = 1;
        string newName;
        do
        {
            newName = Path.Combine(folder, $"{nameWithoutExtension}-{++counter}{extension}");
        }
        while (File.Exists(Path.Combine(workingDirectory, newName)));

        return newName;
    }

    // Dev Proxy uses the first existing config it finds, so a new default
    // config shadows any config that is discovered after it in the same folder
    private static bool WouldShadowDiscoverableConfig(string name, string workingDirectory)
    {
        var folder = Path.GetDirectoryName(name) ?? string.Empty;
        var folderCandidates = ProxyUtils.GetConfigFileCandidates(null)
            .OfType<string>()
            .Where(c => string.Equals(Path.GetDirectoryName(c) ?? string.Empty, folder, StringComparison.Ordinal))
            .ToList();
        var index = folderCandidates.FindIndex(c => string.Equals(c, name, StringComparison.Ordinal));
        return index >= 0 &&
            folderCandidates.Skip(index).Any(c => File.Exists(Path.Combine(workingDirectory, c)));
    }

    private static string GetTargetFolderPath(string dataFolder, string configId)
    {
        var baseFolder = Path.Combine(dataFolder, "configs", configId);
        var newFolder = baseFolder;
        var i = 1;
        while (Directory.Exists(newFolder))
        {
            newFolder = baseFolder + i++;
        }

        return newFolder;
    }

    private static string? ResolveConfigFile(string? configFilePath)
    {
        if (!string.IsNullOrEmpty(configFilePath))
        {
            var resolved = Path.GetFullPath(ProxyUtils.ReplacePathTokens(configFilePath));
            return File.Exists(resolved) ? resolved : null;
        }

        foreach (var configFile in ProxyUtils.GetConfigFileCandidates(null))
        {
            if (!string.IsNullOrEmpty(configFile) && File.Exists(configFile))
            {
                return Path.GetFullPath(configFile);
            }
        }

        return null;
    }

    internal static async Task<int> ValidateConfigCoreAsync(
        string? configFilePath,
        bool portable,
        bool isJsonOutput,
        HttpClient httpClient,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var errors = new List<ValidationMessage>();
        var warnings = new List<ValidationMessage>();
        var pluginNames = new List<string>();
        var urlPatterns = new List<string>();
        List<(string Pattern, string? Source)>? stackedUrls = null;
        // Enabled plugins of all config files, in the order in which they run
        var enabledPlugins = new List<PluginOrderLint.PluginInfo>();

        var resolvedConfigFile = ResolveConfigFile(configFilePath);
        if (resolvedConfigFile is null)
        {
            errors.Add(new("configFile", configFilePath is not null
                ? $"Configuration file '{configFilePath}' not found"
                : "No configuration file found"));
            WriteResults(isJsonOutput, null, errors, warnings, pluginNames, urlPatterns, logger);
            return 2;
        }

        var schemas = new SchemaValidator(httpClient, logger);
        var (configJson, configDoc, readError) = await ReadConfigFileAsync(resolvedConfigFile, cancellationToken);
        if (readError is not null)
        {
            errors.Add(readError);
            WriteResults(isJsonOutput, resolvedConfigFile, errors, warnings, pluginNames, urlPatterns, logger);
            return 2;
        }

        using (configDoc)
        {
            // The configuration with resolved environment placeholders, which
            // is what the proxy uses at startup. Null if it can't be loaded.
            IConfiguration? configuration = null;
            try
            {
                configuration = new ConfigurationBuilder().AddConfigFile(resolvedConfigFile).Build();
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or YamlException)
            {
                errors.Add(new("configFile", $"Invalid configuration: {ex.Message}"));
            }

            var hasIncludes = configDoc!.RootElement.TryGetPropertyIgnoreCase(ConfigComposition.IncludeKey, out _);
            schemas.TrustDomains(GetTrustedSchemaDomains(configuration, configDoc.RootElement));
            var hasEnabledPlugins = false;
            bool? validateSchemas = null;
            var includedUrlPatterns = new List<(string Pattern, string Source)>();
            var rootConfigFile = configuration is null ? null : new ConfigPortabilityChecker.ConfigFile(resolvedConfigFile, configuration, null);
            IReadOnlyDictionary<string, ConfigPortabilityChecker.ConfigFile> includedSettings = new Dictionary<string, ConfigPortabilityChecker.ConfigFile>();
            if (hasIncludes && rootConfigFile is not null)
            {
                (hasEnabledPlugins, validateSchemas, includedSettings) = await ValidateIncludesAsync(
                    rootConfigFile, portable, schemas, logger, errors, warnings, pluginNames, includedUrlPatterns, enabledPlugins, cancellationToken);
            }

            hasEnabledPlugins |= await ValidateConfigFileAsync(
                configJson!, configDoc.RootElement, configuration, resolvedConfigFile, null, hasIncludes, validateSchemas, portable,
                schemas, logger, errors, warnings, pluginNames, urlPatterns, enabledPlugins, cancellationToken);

            warnings.AddRange(PluginOrderLint.GetWarnings(enabledPlugins)
                .Select(w => new ValidationMessage($"plugins[{w.Index}]", w.Message, w.ConfigFile)));

            // Global settings of included config files are merged into the
            // root config file, so they're checked once for the composed configuration
            if (rootConfigFile is not null)
            {
                ConfigPortabilityChecker.CheckGlobalSettings(rootConfigFile, includedSettings, portable, errors, warnings);
            }

            if (hasIncludes)
            {
                stackedUrls = [
                    .. GetWatchedUrls(configuration, urlPatterns).Select(p => (p, (string?)null)),
                    .. includedUrlPatterns.Select(u => (u.Pattern, (string?)u.Source))
                ];
                WarnAboutShadowedUrls(stackedUrls, warnings);
                urlPatterns = [.. stackedUrls.Select(u => u.Pattern)];
            }

            if (!hasEnabledPlugins && !errors.Any(e => e.Path == "plugins" && e.Source is null))
            {
                warnings.Add(new("plugins", NoEnabledPluginsWarning));
            }
        }

        var isConfigValid = errors.Count == 0;
        WriteResults(isJsonOutput, resolvedConfigFile, errors, warnings, pluginNames, urlPatterns, logger, stackedUrls, schemas.Checks);
        return isConfigValid ? 0 : 2;
    }

    /// <summary>
    /// Gets the URLs that enabled plugins watch, in the order of the plugins.
    /// Like the proxy, they follow the config file's own URLs in the stacked
    /// list of URLs to watch.
    /// </summary>
    /// <summary>
    /// Gets the URLs that a config file adds to the proxy-wide list of URLs
    /// to watch: its own URLs followed by the URLs of its enabled plugins.
    /// Like the proxy, uses the values with resolved environment placeholders
    /// and falls back to the raw URLs if the configuration couldn't be loaded.
    /// </summary>
    private static IEnumerable<string> GetWatchedUrls(IConfiguration? configuration, List<string> rawUrls) =>
        (configuration is null
            ? rawUrls
            : configuration.GetSection("urlsToWatch").GetChildren()
                .Select(u => u.Value)
                .Where(u => !string.IsNullOrEmpty(u))
                .OfType<string>())
        .Concat(GetEnabledPluginUrls(configuration));

    private static IEnumerable<string> GetEnabledPluginUrls(IConfiguration? configuration) =>
        configuration?.GetSection("plugins").GetChildren()
            .Where(p => !bool.TryParse(p["enabled"], out var enabled) || enabled)
            .SelectMany(p => p.GetSection("urlsToWatch").GetChildren())
            .Select(u => u.Value)
            .OfType<string>() ?? [];

    /// <summary>
    /// Warns about URLs from a config file that the proxy never intercepts,
    /// because an exclusion from another config file earlier in the stacked
    /// list of URLs to watch matches all of them. Like the proxy, the first
    /// matching entry wins, so an earlier entry that watches the URLs takes
    /// precedence over a later exclusion. Like the proxy, compares WebSocket
    /// URLs as their HTTP equivalents.
    /// </summary>
    private static void WarnAboutShadowedUrls(List<(string Pattern, string? Source)> stackedUrls, List<ValidationMessage> warnings)
    {
        static bool IsExclusion(string pattern) => pattern.StartsWith('!', StringComparison.Ordinal);
        static string Normalize(string pattern) =>
            ProxyUtils.NormalizeWebSocketScheme(IsExclusion(pattern) ? pattern[1..] : pattern);
        static Regex ToRegex(string pattern) =>
            new(ProxyUtils.PatternToRegex(Normalize(pattern)), RegexOptions.IgnoreCase);

        // whether two patterns, where * matches any string, match at least one common URL
        static bool Overlap(string a, string b)
        {
            var visited = new HashSet<(int, int)>();
            bool Match(int i, int j)
            {
                if (!visited.Add((i, j)))
                {
                    return false;
                }
                if (i == a.Length && j == b.Length)
                {
                    return true;
                }
                if (i < a.Length && a[i] == '*' && (Match(i + 1, j) || (j < b.Length && Match(i, j + 1))))
                {
                    return true;
                }
                if (j < b.Length && b[j] == '*' && (Match(i, j + 1) || (i < a.Length && Match(i + 1, j))))
                {
                    return true;
                }
                return i < a.Length && j < b.Length && a[i] != '*' && b[j] != '*' &&
                    char.ToUpperInvariant(a[i]) == char.ToUpperInvariant(b[j]) && Match(i + 1, j + 1);
            }
            return Match(0, 0);
        }

        for (var i = 0; i < stackedUrls.Count; i++)
        {
            var (pattern, source) = stackedUrls[i];
            if (IsExclusion(pattern))
            {
                continue;
            }

            foreach (var (earlierPattern, earlierSource) in stackedUrls.Take(i))
            {
                if (ToRegex(earlierPattern).IsMatch(Normalize(pattern)))
                {
                    // the earlier entry decides for all URLs of this pattern
                    if (IsExclusion(earlierPattern) && earlierSource != source)
                    {
                        warnings.Add(new(
                            "urlsToWatch",
                            $"URL '{pattern}' is never intercepted, because the exclusion '{earlierPattern}' from {earlierSource ?? "the root config file"} comes first. Add '{pattern}' to the root config file to watch it.",
                            source));
                    }
                    break;
                }

                if (!IsExclusion(earlierPattern) && Overlap(Normalize(earlierPattern), Normalize(pattern)))
                {
                    // an earlier entry watches some of the URLs of this pattern
                    break;
                }
            }
        }
    }

    private static async Task<(string? Json, JsonDocument? Document, ValidationMessage? Error)> ReadConfigFileAsync(
        string configFile,
        CancellationToken cancellationToken,
        string? source = null)
    {
        string configJson;
        JsonDocument configDoc;
        try
        {
            var configText = await File.ReadAllTextAsync(configFile, cancellationToken);

            if (ProxyYaml.IsYamlFile(configFile))
            {
                if (!ProxyYaml.TryConvertConfigYamlToJson(configText, out var converted, out var yamlError))
                {
                    throw new JsonException($"Could not convert YAML configuration to JSON: {yamlError}");
                }
                configJson = converted!;
            }
            else
            {
                configJson = configText;
            }

            configDoc = JsonDocument.Parse(configJson, ProxyUtils.JsonDocumentOptions);
        }
        catch (JsonException ex)
        {
            return (null, null, new("configFile", $"Invalid configuration: {ex.Message}", source));
        }
        catch (YamlException ex)
        {
            return (null, null, new("configFile", $"Invalid YAML: {ex.Message}", source));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null, new("configFile", $"Could not read configuration file: {ex.Message}", source));
        }

        if (configDoc.RootElement.ValueKind != JsonValueKind.Object)
        {
            var kind = configDoc.RootElement.ValueKind;
            configDoc.Dispose();
            return (null, null, new("configFile", $"Expected the configuration to be an object but got {kind}", source));
        }

        return (configJson, configDoc, null);
    }

    /// <summary>
    /// Validates the config files included by the root config file the same
    /// way as the root config file and reports conflicting global settings.
    /// Messages about included files contain the path of the included file.
    /// </summary>
    /// <returns>Whether any included config file has enabled plugins, whether
    /// plugin settings are validated against their schemas, and the included
    /// config file that supplies each global setting that the root config file doesn't set.</returns>
    private static async Task<(bool HasEnabledPlugins, bool ValidateSchemas, IReadOnlyDictionary<string, ConfigPortabilityChecker.ConfigFile> IncludedSettings)> ValidateIncludesAsync(
        ConfigPortabilityChecker.ConfigFile root,
        bool portable,
        SchemaValidator schemas,
        ILogger logger,
        List<ValidationMessage> errors,
        List<ValidationMessage> warnings,
        List<string> pluginNames,
        List<(string Pattern, string Source)> includedUrlPatterns,
        List<PluginOrderLint.PluginInfo> enabledPlugins,
        CancellationToken cancellationToken)
    {
        var (rootConfigFile, rootConfiguration) = (root.Path, root.Configuration);
        List<string> includePaths;
        try
        {
            includePaths = ConfigComposition.GetIncludePaths(rootConfiguration, rootConfigFile);
        }
        catch (InvalidOperationException ex)
        {
            errors.Add(new(ConfigComposition.IncludeKey, ex.Message));
            return (false, true, new Dictionary<string, ConfigPortabilityChecker.ConfigFile>());
        }

        var loaded = new List<(string Path, string Json, JsonDocument Document, IConfiguration? Configuration)>();
        var includes = new List<IncludedConfig>();
        var environmentVariables = ConfigComposition.GetIncludeEnvironmentVariables(rootConfiguration, null);
        foreach (var includePath in includePaths)
        {
            var (json, document, readError) = await ReadConfigFileAsync(includePath, cancellationToken, includePath);
            if (readError is not null)
            {
                errors.Add(readError);
                continue;
            }

            IConfiguration? configuration = null;
            try
            {
                var include = ConfigComposition.LoadInclude(includePath, environmentVariables);
                includes.Add(include);
                configuration = include.Configuration;
            }
            catch (InvalidOperationException ex)
            {
                errors.Add(new(ConfigComposition.IncludeKey, ex.Message, includePath));
                document!.Dispose();
                continue;
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or YamlException)
            {
                errors.Add(new("configFile", $"Invalid configuration: {ex.Message}", includePath));
            }

            loaded.Add((includePath, json!, document!, configuration));
        }

        var globalSettings = ConfigComposition.MergeGlobalSettings(rootConfiguration, includes, out var conflicts, out var sources);
        var includedSettings = sources.ToDictionary(
            s => s.Key,
            s => new ConfigPortabilityChecker.ConfigFile(s.Value.FilePath, s.Value.Configuration, s.Value.FilePath),
            StringComparer.OrdinalIgnoreCase);
        foreach (var conflict in conflicts)
        {
            errors.Add(new(conflict.Setting, conflict.Message));
        }

        // like at startup, included config files can add trusted schema domains
        // when the root config file doesn't set them
        if (!rootConfiguration.GetSection(SchemaNetworkPolicy.TrustedDomainsKey).GetChildren().Any())
        {
            schemas.TrustDomains(globalSettings
                .Where(s => s.Key.StartsWith(SchemaNetworkPolicy.TrustedDomainsKey + ConfigurationPath.KeyDelimiter, StringComparison.OrdinalIgnoreCase) && s.Value is not null)
                .Select(s => s.Value!));
        }

        // Plugins in included config files are validated with the setting
        // that the proxy uses, which the root config file can override
        var validateSchemasValue = rootConfiguration[ValidateSchemasKey] ??
            globalSettings.GetValueOrDefault(ValidateSchemasKey);
        var validateSchemas = !(bool.TryParse(validateSchemasValue, out var parsedValidateSchemas) && !parsedValidateSchemas);

        var hasEnabledPlugins = false;
        foreach (var (path, json, document, configuration) in loaded)
        {
            using (document)
            {
                var urlPatterns = new List<string>();
                hasEnabledPlugins |= await ValidateConfigFileAsync(
                    json, document.RootElement, configuration, path, path, false, validateSchemas, portable,
                    schemas, logger, errors, warnings, pluginNames, urlPatterns, enabledPlugins, cancellationToken);
                includedUrlPatterns.AddRange(GetWatchedUrls(configuration, urlPatterns).Select(p => (p, path)));
            }
        }

        return (hasEnabledPlugins, validateSchemas, includedSettings);
    }

    /// <summary>
    /// Validates a single config file: its schema, plugins, URLs to watch and
    /// plugin settings.
    /// </summary>
    /// <param name="source">Path of an included config file, or null for the root config file.</param>
    /// <param name="hasIncludes">Whether the config file includes other config files, which can define plugins and URLs to watch instead.</param>
    /// <param name="validateSchemas">Whether to validate plugin settings against their schemas, or null to read it from the config file.</param>
    /// <param name="allEnabledPlugins">The enabled plugins of all config files, to which this file's enabled plugins are added to check their order.</param>
    /// <returns>True if the config file has enabled plugins.</returns>
    private static async Task<bool> ValidateConfigFileAsync(
        string configJson,
        JsonElement rootElement,
        IConfiguration? configuration,
        string configFile,
        string? source,
        bool hasIncludes,
        bool? validateSchemas,
        bool portable,
        SchemaValidator schemas,
        ILogger logger,
        List<ValidationMessage> allErrors,
        List<ValidationMessage> allWarnings,
        List<string> allPluginNames,
        List<string> allUrlPatterns,
        List<PluginOrderLint.PluginInfo> allEnabledPlugins,
        CancellationToken cancellationToken)
    {
        var errors = new List<ValidationMessage>();
        var warnings = new List<ValidationMessage>();
        var pluginNames = new List<string>();
        var urlPatterns = new List<string>();

        string? schemaUrl = null;
        if (rootElement.TryGetPropertyIgnoreCase("$schema", out var schemaProp))
        {
            if (schemaProp.ValueKind == JsonValueKind.String)
            {
                schemaUrl = configuration?["$schema"] ?? schemaProp.GetString();
            }
            else if (schemaProp.ValueKind != JsonValueKind.Null)
            {
                errors.Add(new("$schema", $"Expected a string but got {schemaProp.ValueKind}"));
            }
        }

        // the config schema can also report errors in inline plugin config,
        // which are added after the plugins are validated
        var schemaErrorsIndex = errors.Count;
        List<string> schemaErrors = [];
        if (!string.IsNullOrWhiteSpace(schemaUrl))
        {
            var result = await schemas.ValidateAsync(configJson, schemaUrl, configFile, "$schema", source, cancellationToken);
            if (GetSkippedSchemaWarning(result) is { } skippedWarning)
            {
                warnings.Add(new("$schema", skippedWarning));
            }
            else if (result.Status == SchemaValidationStatus.Invalid)
            {
                schemaErrors.AddRange(result.Errors);
            }

            ValidateSchemaVersion(ProxyUtils.ResolveSchemaUrl(schemaUrl, configFile), logger, warnings);
        }
        else if (schemaProp.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)
        {
            warnings.Add(new("$schema", "No schema URL found, skipping schema validation"));
        }

        var configFileDirectory = Path.GetDirectoryName(configFile) ?? ".";

        // Whether any config file has enabled plugins is checked once for
        // all config files, after they're validated
        var hasEnabledPlugins = false;
        List<PluginEntry>? pluginEntries = null;
        Dictionary<int, Type> pluginTypes = [];
        var hasRawPlugins = rootElement.TryGetPropertyIgnoreCase("plugins", out var pluginsElement);
        if (hasRawPlugins && pluginsElement.ValueKind != JsonValueKind.Array)
        {
            errors.Add(new("plugins", $"Expected an array but got {pluginsElement.ValueKind}"));
        }
        // like at startup, plugins can also be defined with root keys like "plugins:0:name"
        else if (hasRawPlugins || configuration?.GetSection("plugins").Exists() == true)
        {
            pluginEntries = GetPluginEntries(rootElement, pluginsElement, configuration);
            hasEnabledPlugins = ValidatePlugins(pluginEntries, configuration, configFileDirectory, source, errors, pluginNames, allEnabledPlugins, out pluginTypes);
        }

        if (rootElement.TryGetPropertyIgnoreCase("urlsToWatch", out var urlsElement) &&
            urlsElement.ValueKind == JsonValueKind.Array)
        {
            ValidateUrls(urlsElement, errors, warnings, urlPatterns);
        }
        else if (!hasIncludes || pluginEntries?.Count > 0)
        {
            warnings.Add(new("urlsToWatch", "No URLs to watch configured"));
        }

        Dictionary<int, HashSet<string>?> inlineConfigErrors = [];
        if (pluginEntries is not null)
        {
            inlineConfigErrors = await ValidatePluginSettingsAsync(
                rootElement, configuration, pluginEntries, pluginTypes, urlPatterns.Count > 0, validateSchemas, schemas, errors, warnings, configFile, source, cancellationToken);
        }

        // Skip the config schema's errors in inline plugin config that were
        // already reported for the plugin, to report each error once and
        // only when schema validation is enabled
        // The config schema reports both config and configSection with a
        // generic error, which is reported for the plugin instead
        var conflictingConfigErrorKeys = (pluginEntries ?? [])
            .Where(p => p.HasConflictingConfig)
            .Select(p => $"plugins[{p.Index}]")
            .ToHashSet();
        var invalidPluginPaths = (pluginEntries ?? [])
            .Where(p => p.InvalidPluginPathKind is not null)
            .Select(p => $"plugins[{p.Index}].pluginPath")
            .ToList();
        errors.InsertRange(schemaErrorsIndex, schemaErrors
            .Where(error => !IsReportedInlineConfigError(error, inlineConfigErrors) &&
                !invalidPluginPaths.Any(path => GetSchemaErrorKey(error, path) is not null) &&
                !conflictingConfigErrorKeys.Any(path => GetSchemaErrorKey(error, path) == ConflictingConfigSchemaErrorKey))
            .Select(error => new ValidationMessage("schema", error)));

        if (configuration is not null)
        {
            foreach (var name in ConfigComposition.GetUnresolvedEnvironmentVariables(configuration))
            {
                warnings.Add(new("env", $"Environment variable {name} isn't set. Leaving the placeholder as-is"));
            }

            var enabledPlugins = (pluginEntries ?? [])
                .Where(p => p.Enabled && p.Error is null && !p.HasConflictingConfig)
                .Select(p => (p.Index, p.Name, p.PluginPath, p.ConfigPath, p.ConfigDisplayPath));
            ConfigPortabilityChecker.CheckFile(new(configFile, configuration, source), enabledPlugins, portable, errors, warnings);
        }

        allErrors.AddRange(errors.Select(e => e with { Source = source }));
        allWarnings.AddRange(warnings.Select(w => w with { Source = source }));
        allPluginNames.AddRange(pluginNames);
        allUrlPatterns.AddRange(urlPatterns);
        return hasEnabledPlugins;
    }

    // Reads the trusted schema domains like startup does, falling back to
    // the raw JSON if the configuration couldn't be loaded
    private static List<string> GetTrustedSchemaDomains(IConfiguration? configuration, JsonElement rootElement)
    {
        if (configuration is not null)
        {
            return [.. configuration.GetSection(SchemaNetworkPolicy.TrustedDomainsKey).GetChildren()
                .Select(c => c.Value)
                .OfType<string>()];
        }

        return rootElement.TryGetPropertyIgnoreCase(SchemaNetworkPolicy.TrustedDomainsKey, out var domains) && domains.ValueKind == JsonValueKind.Array
            ? [.. domains.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.String).Select(d => d.GetString()!)]
            : [];
    }

    private static string? GetSkippedSchemaWarning(SchemaValidationResult result) => result.Status switch
    {
        SchemaValidationStatus.SchemaUnavailable => $"Could not retrieve schema, skipping schema validation: {string.Join(", ", result.Errors)}",
        SchemaValidationStatus.SchemaNotTrusted => $"Skipping schema validation: {string.Join(", ", result.Errors)}",
        _ => null
    };

    private static void ValidateSchemaVersion(string schemaUrl, ILogger logger, List<ValidationMessage> warnings)
    {
        // extended schemas, like the ones that add custom plugins, have no version
        if (Uri.TryCreate(schemaUrl, UriKind.Absolute, out _) && !ProxyUtils.IsVersionedSchemaUrl(schemaUrl))
        {
            logger.LogDebug(ProxyUtils.UnversionedSchemaMessage, SchemaNetworkPolicy.RemoveUserInfo(schemaUrl));
            return;
        }

        var warning = ProxyUtils.GetSchemaVersionMismatchWarning(schemaUrl);
        if (warning is not null)
        {
            warnings.Add(new("$schema", warning));
        }
    }

    /// <summary>
    /// Reads plugin references the way the proxy does at startup: from the
    /// loaded configuration with environment placeholders resolved. Falls
    /// back to the raw JSON if the configuration couldn't be loaded.
    /// </summary>
    private static List<PluginEntry> GetPluginEntries(JsonElement rootElement, JsonElement pluginsElement, IConfiguration? configuration)
    {
        var entries = new List<PluginEntry>();
        var i = 0;

        PluginEntry CreateEntryFromConfiguration(int index, JsonElement plugin, IConfiguration configuration)
        {
            var pluginSection = configuration.GetSection($"plugins:{index}");
            var enabledValue = pluginSection["enabled"];
            var enabled = true;
            string? error = null;
            if (enabledValue is not null && !bool.TryParse(enabledValue, out enabled))
            {
                error = $"Invalid plugin definition: '{enabledValue}' is not a valid value for 'enabled'";
            }
            // like at startup, the keys can also come from root keys like "plugins:0:configSection"
            var hasInlineConfig = HasInlineConfig(plugin) || PluginReference.HasInlineConfig(configuration, pluginSection.Path);
            return new(index, plugin, pluginSection["name"], enabled, pluginSection["pluginPath"], pluginSection["configSection"],
                hasInlineConfig,
                HasConfigSectionKey(plugin) || PluginReference.SectionExists(configuration, ConfigurationPath.Combine(pluginSection.Path, "configSection")),
                error)
            {
                InlineConfig = GetInlineConfig(rootElement, index, hasInlineConfig)
            };
        }

        foreach (var plugin in pluginsElement.ValueKind == JsonValueKind.Array ? [.. pluginsElement.EnumerateArray()] : new List<JsonElement>())
        {
            if (configuration is not null)
            {
                entries.Add(CreateEntryFromConfiguration(i, plugin, configuration));
            }
            else
            {
                try
                {
                    var name = plugin.TryGetPropertyIgnoreCase("name", out var nameProp) ? nameProp.GetString() : null;
                    var enabled = !plugin.TryGetPropertyIgnoreCase("enabled", out var enabledProp) || enabledProp.GetBoolean();
                    var pluginPath = plugin.TryGetPropertyIgnoreCase("pluginPath", out var pathProp) ? pathProp.GetString() : null;
                    var configSection = plugin.TryGetPropertyIgnoreCase("configSection", out var sectionProp) &&
                        sectionProp.ValueKind == JsonValueKind.String ? sectionProp.GetString() : null;
                    entries.Add(new(i, plugin, name, enabled, pluginPath, configSection, HasInlineConfig(plugin), HasConfigSectionKey(plugin), null)
                    {
                        InlineConfig = GetInlineConfig(rootElement, i, HasInlineConfig(plugin))
                    });
                }
                catch (InvalidOperationException ex)
                {
                    entries.Add(new(i, plugin, null, false, null, null, false, false, $"Invalid plugin definition: {ex.Message}"));
                }
            }
            i++;
        }

        // plugins that are only defined with root keys like "plugins:1:name"
        if (configuration is not null)
        {
            foreach (var child in configuration.GetSection("plugins").GetChildren())
            {
                if (int.TryParse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= i)
                {
                    var plugin = rootElement.TryGetConfigurationSection(child.Path, out var element) ? element : default;
                    entries.Add(CreateEntryFromConfiguration(index, plugin, configuration));
                }
            }
        }

        return entries;
    }

    // the plugin's inline config, resolved like startup does, including
    // from a root key like "plugins:0:config"
    private static JsonElement GetInlineConfig(JsonElement rootElement, int index, bool hasInlineConfig) =>
        hasInlineConfig && rootElement.TryGetConfigurationSection(PluginReference.GetInlineConfigPath(index), out var config) ? config : default;

    private static bool HasInlineConfig(JsonElement plugin) =>
        plugin.TryGetPropertyIgnoreCase(PluginReference.InlineConfigKey, out _);

    private static bool HasConfigSectionKey(JsonElement plugin) =>
        plugin.TryGetPropertyIgnoreCase("configSection", out _);

    /// <returns>True if the config file has enabled plugins.</returns>
    private static bool ValidatePlugins(
        List<PluginEntry> pluginEntries,
        IConfiguration? configuration,
        string configFileDirectory,
        string? source,
        List<ValidationMessage> errors,
        List<string> pluginNames,
        List<PluginOrderLint.PluginInfo> allEnabledPlugins,
        out Dictionary<int, Type> pluginTypes)
    {
        var hasEnabledPlugins = false;
        var enabledPlugins = new List<PluginOrderLint.PluginInfo>();
        pluginTypes = [];

        foreach (var entry in pluginEntries)
        {
            var (i, name, error) = (entry.Index, entry.Name, entry.Error);
            if (error is not null)
            {
                errors.Add(new($"plugins[{i}]", error));
                continue;
            }

            if (string.IsNullOrEmpty(name))
            {
                errors.Add(new($"plugins[{i}].name", "Plugin name is required"));
                continue;
            }

            // an object or array binds as missing, which would load the built-in plugins
            if (entry.InvalidPluginPathKind is { } pluginPathKind)
            {
                errors.Add(new($"plugins[{i}].pluginPath", $"Expected a string but got {pluginPathKind}"));
                continue;
            }

            if (entry.HasInlineConfig && !entry.HasObjectConfig && entry.InlineConfig.ValueKind != JsonValueKind.Undefined)
            {
                errors.Add(new($"plugins[{i}].{PluginReference.InlineConfigKey}", $"Expected an object but got {entry.InlineConfig.ValueKind}"));
            }

            // Dev Proxy doesn't load a plugin that has both. Like the config
            // schema, report it for disabled plugins too
            if (entry.HasConflictingConfig)
            {
                errors.Add(new($"plugins[{i}]", $"Plugin '{name}' has both 'config' and 'configSection'. Remove one of them"));
                continue;
            }

            if (!entry.Enabled)
            {
                continue;
            }

            hasEnabledPlugins = true;
            pluginNames.Add(name);
            // Name-only checks still apply when the plugin assembly can't be loaded
            var lintIndex = enabledPlugins.Count;
            enabledPlugins.Add(new(i, name, null,
                string.IsNullOrEmpty(entry.ConfigPath) ? null : configuration?.GetSection(entry.ConfigPath), source));

            var pluginPath = PluginReference.GetPluginPath(entry.PluginPath);

            var resolvedPluginPath = Path.GetFullPath(
                Path.Combine(
                    configFileDirectory,
                    ProxyUtils.ReplacePathTokens(pluginPath.Replace('\\', Path.DirectorySeparatorChar))));

            if (!File.Exists(resolvedPluginPath))
            {
                errors.Add(new($"plugins[{i}].pluginPath",
                    $"Plugin assembly '{resolvedPluginPath}' not found"));
                continue;
            }

            try
            {
                var pluginLoadContext = new PluginLoadContext(resolvedPluginPath);
                var assembly = pluginLoadContext.LoadFromAssemblyName(
                    new AssemblyName(Path.GetFileNameWithoutExtension(resolvedPluginPath)));
                var pluginType = assembly.GetTypes()
                    .FirstOrDefault(t => t.Name == name && typeof(IPlugin).IsAssignableFrom(t));
                enabledPlugins[lintIndex] = enabledPlugins[lintIndex] with { Type = pluginType };
                if (pluginType is not null)
                {
                    pluginTypes[i] = pluginType;
                }
                else
                {
                    errors.Add(new($"plugins[{i}].name",
                        $"Plugin '{name}' not found in assembly '{Path.GetFileName(resolvedPluginPath)}'"));
                }
            }
            catch (Exception ex)
            {
                errors.Add(new($"plugins[{i}]",
                    $"Failed to load plugin assembly: {ex.Message}"));
            }
        }

        allEnabledPlugins.AddRange(enabledPlugins);
        return hasEnabledPlugins;
    }

    /// <summary>
    /// Validates plugin-level settings that are otherwise only checked when
    /// the proxy starts: each plugin needs URLs to watch, and plugin config
    /// sections must exist and match the plugin's schema.
    /// </summary>
    /// <returns>
    /// By plugin index, the errors reported for the plugin's inline config,
    /// as returned by <see cref="GetSchemaErrorKey"/>, or null when the config
    /// schema's errors in it must be skipped, because the config isn't an
    /// object, which is reported separately, or schema validation is disabled.
    /// </returns>
    private static async Task<Dictionary<int, HashSet<string>?>> ValidatePluginSettingsAsync(
        JsonElement rootElement,
        IConfiguration? configuration,
        List<PluginEntry> pluginEntries,
        Dictionary<int, Type> pluginTypes,
        bool hasGlobalUrls,
        bool? validateSchemas,
        SchemaValidator schemas,
        List<ValidationMessage> errors,
        List<ValidationMessage> warnings,
        string configFile,
        string? source,
        CancellationToken cancellationToken)
    {
        var shouldValidateSchemas = validateSchemas ?? (configuration is not null
            ? !(bool.TryParse(configuration[ValidateSchemasKey], out var validateSchemasValue) && !validateSchemasValue)
            : !rootElement.TryGetPropertyIgnoreCase(ValidateSchemasKey, out var validateSchemasProp) || !IsFalse(validateSchemasProp));

        var inlineConfigErrors = pluginEntries
            .Where(p => p.HasInlineConfig && (!shouldValidateSchemas || (!p.HasObjectConfig && p.Error is null && !string.IsNullOrEmpty(p.Name))))
            .ToDictionary(p => p.Index, _ => (HashSet<string>?)null);
        foreach (var entry in pluginEntries)
        {
            var (i, plugin, name) = (entry.Index, entry.Element, entry.Name);
            if (entry.Error is not null || string.IsNullOrEmpty(name) || !entry.Enabled || entry.HasConflictingConfig)
            {
                continue;
            }

            var hasPluginUrls = plugin.TryGetPropertyIgnoreCase("urlsToWatch", out var pluginUrlsProp) &&
                pluginUrlsProp.ValueKind == JsonValueKind.Array &&
                pluginUrlsProp.GetArrayLength() > 0;
            if (!hasPluginUrls && !hasGlobalUrls)
            {
                warnings.Add(new($"plugins[{i}].urlsToWatch",
                    $"Plugin '{name}' has no URLs to watch and won't be loaded. Add URLs to the global or plugin-level urlsToWatch, or pass --urls-to-watch when starting Dev Proxy"));
            }

            var configPath = entry.ConfigPath;
            if (string.IsNullOrEmpty(configPath))
            {
                continue;
            }

            JsonElement configSection;
            bool hasRawSection;
            string messagePath;
            if (entry.HasInlineConfig)
            {
                configSection = entry.InlineConfig;
                hasRawSection = configSection.ValueKind != JsonValueKind.Undefined;
                messagePath = $"plugins[{i}].{PluginReference.InlineConfigKey}";
            }
            else
            {
                hasRawSection = rootElement.TryGetConfigurationSection(configPath, out configSection);
                messagePath = configPath;
                if (!hasRawSection && configuration?.GetSection(configPath).Exists() != true)
                {
                    warnings.Add(new($"plugins[{i}].configSection",
                        $"Config section '{configPath}' for plugin '{name}' not found. The plugin will use its default configuration"));
                    continue;
                }
            }

            if (!shouldValidateSchemas || !hasRawSection || (entry.HasInlineConfig && !entry.HasObjectConfig))
            {
                continue;
            }

            string? rawSectionSchemaUrl = null;
            if (configSection.TryGetPropertyIgnoreCase("$schema", out var sectionSchemaProp) &&
                sectionSchemaProp.ValueKind != JsonValueKind.Null)
            {
                if (sectionSchemaProp.ValueKind != JsonValueKind.String)
                {
                    errors.Add(new($"{messagePath}.$schema", $"Expected a string but got {sectionSchemaProp.ValueKind}"));
                    continue;
                }
                rawSectionSchemaUrl = sectionSchemaProp.GetString();
            }

            // the schema URL can also come from a root key like "mySection:$schema",
            // which startup reads through IConfiguration
            var sectionSchemaUrl = configuration?.GetSection(configPath)["$schema"] ?? rawSectionSchemaUrl;
            var hasOwnSchema = !string.IsNullOrWhiteSpace(sectionSchemaUrl);
            // like at startup, inline config of built-in plugins is validated against
            // the plugin's schema
            if (!hasOwnSchema && entry.HasInlineConfig &&
                pluginTypes.TryGetValue(i, out var pluginType))
            {
                sectionSchemaUrl = ProxyUtils.GetBuiltInPluginSchemaUrl(pluginType);
            }
            if (string.IsNullOrWhiteSpace(sectionSchemaUrl))
            {
                continue;
            }
            try
            {
                var result = await schemas.ValidateAsync(configSection.GetRawText(), sectionSchemaUrl, configFile, messagePath, source, cancellationToken);
                if (GetSkippedSchemaWarning(result) is { } skippedWarning)
                {
                    warnings.Add(new($"{messagePath}.$schema", skippedWarning));
                }
                else
                {
                    foreach (var error in result.Errors)
                    {
                        errors.Add(new(messagePath, error));
                        if (entry.HasInlineConfig && GetSchemaErrorKey(error, string.Empty) is { } errorKey)
                        {
                            if (!inlineConfigErrors.TryGetValue(i, out var reportedErrors))
                            {
                                reportedErrors = [];
                                inlineConfigErrors[i] = reportedErrors;
                            }
                            // null means that all of the config schema's errors are skipped
                            _ = reportedErrors?.Add(errorKey);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add(new($"{messagePath}.$schema", $"Could not validate schema: {ex.Message}"));
            }

            var versionWarning = hasOwnSchema ? ProxyUtils.GetSchemaVersionMismatchWarning(ProxyUtils.ResolveSchemaUrl(sectionSchemaUrl, configFile)) : null;
            if (versionWarning is not null)
            {
                warnings.Add(new($"{messagePath}.$schema", versionWarning));
            }
        }

        return inlineConfigErrors;
    }

    // the error of the config schema's rule that a plugin can't have both config and configSection
    private const string ConflictingConfigSchemaErrorKey = "\nJSON is valid against schema from 'not'.";

    private static bool IsReportedInlineConfigError(string error, Dictionary<int, HashSet<string>?> inlineConfigErrors)
    {
        foreach (var (pluginIndex, reportedErrors) in inlineConfigErrors)
        {
            var errorKey = GetSchemaErrorKey(error, $"plugins[{pluginIndex}].{PluginReference.InlineConfigKey}");
            if (errorKey is not null && (reportedErrors is null || reportedErrors.Contains(errorKey)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns the message and the JSON path relative to <paramref name="rootPath"/>
    /// of a schema error like "... Path 'plugins[0].config.rate', line 5, position 15.",
    /// or null if the error isn't under <paramref name="rootPath"/>. Line positions
    /// are ignored, because they're relative to the validated document.
    /// </summary>
    private static string? GetSchemaErrorKey(string error, string rootPath)
    {
        var match = SchemaErrorRegex().Match(error);
        if (!match.Success)
        {
            return null;
        }

        var path = match.Groups["path"].Value;
        if (rootPath.Length > 0)
        {
            if (!path.StartsWith(rootPath, StringComparison.Ordinal) ||
                (path.Length > rootPath.Length && path[rootPath.Length] is not ('.' or '[')))
            {
                return null;
            }
            path = path[rootPath.Length..].TrimStart('.');
        }
        return $"{path}\n{match.Groups["message"].Value}";
    }

    [GeneratedRegex(@"^(?<message>.*) Path '(?<path>.*)'(?:, line \d+, position \d+)?\.$", RegexOptions.Singleline)]
    private static partial Regex SchemaErrorRegex();

    private static bool IsFalse(JsonElement element) =>
        element.ValueKind == JsonValueKind.False ||
        (element.ValueKind == JsonValueKind.String &&
            bool.TryParse(element.GetString(), out var value) && !value);

    private static void ValidateUrls(
        JsonElement urlsElement,
        List<ValidationMessage> errors,
        List<ValidationMessage> warnings,
        List<string> urlPatterns)
    {
        var i = 0;
        foreach (var url in urlsElement.EnumerateArray())
        {
            if (url.ValueKind != JsonValueKind.String)
            {
                errors.Add(new($"urlsToWatch[{i}]", $"Expected a string but got {url.ValueKind}"));
                i++;
                continue;
            }

            var pattern = url.GetString();
            if (string.IsNullOrEmpty(pattern))
            {
                warnings.Add(new($"urlsToWatch[{i}]", "Empty URL pattern"));
            }
            else
            {
                urlPatterns.Add(pattern);
                try
                {
                    var cleanPattern = pattern.StartsWith('!', StringComparison.Ordinal) ? pattern[1..] : pattern;
                    _ = new Regex(
                        $"^{Regex.Escape(cleanPattern).Replace("\\*", ".*", StringComparison.OrdinalIgnoreCase)}$");
                }
                catch (ArgumentException ex)
                {
                    errors.Add(new($"urlsToWatch[{i}]",
                        $"Invalid URL pattern '{pattern}': {ex.Message}"));
                }
            }
            i++;
        }
    }

    private static void WriteResults(
        bool isJsonOutput,
        string? configFile,
        List<ValidationMessage> errors,
        List<ValidationMessage> warnings,
        List<string> pluginNames,
        List<string> urlPatterns,
        ILogger logger,
        List<(string Pattern, string? Source)>? stackedUrls = null,
        IReadOnlyList<SchemaCheck>? schemaChecks = null)
    {
        var isValid = errors.Count == 0;

        if (isJsonOutput)
        {
            WriteJsonResults(configFile, errors, warnings, pluginNames, urlPatterns, schemaChecks ?? [], isValid, logger);
        }
        else
        {
            WriteTextResults(configFile, errors, warnings, pluginNames, urlPatterns, stackedUrls, isValid, logger);
        }
    }

    private static void WriteJsonResults(
        string? configFile,
        List<ValidationMessage> errors,
        List<ValidationMessage> warnings,
        List<string> pluginNames,
        List<string> urlPatterns,
        IReadOnlyList<SchemaCheck> schemaChecks,
        bool isValid,
        ILogger logger)
    {
        var result = new
        {
            valid = isValid,
            configFile,
            plugins = pluginNames,
            urlsToWatch = urlPatterns,
            errors = errors.Select(e => new { path = e.Path, message = e.Message, source = e.Source }),
            warnings = warnings.Select(w => new { path = w.Path, message = w.Message, source = w.Source }),
            schemas = schemaChecks.Select(c => new { path = c.Path, source = c.Source, url = c.Url, status = c.Status, copy = c.Copy, date = c.Date, reason = c.Reason })
        };

        var json = JsonSerializer.Serialize(result, ProxyUtils.JsonSerializerOptions);
        logger.LogStructuredOutput(json);
    }

    private static void WriteTextResults(
        string? configFile,
        List<ValidationMessage> errors,
        List<ValidationMessage> warnings,
        List<string> pluginNames,
        List<string> urlPatterns,
        List<(string Pattern, string? Source)>? stackedUrls,
        bool isValid,
        ILogger logger)
    {
        if (isValid)
        {
            logger.LogInformation("\u2713 Configuration is valid");
        }
        else
        {
            logger.LogError("\u2717 Configuration is invalid");
        }

        if (configFile is not null)
        {
            logger.LogInformation("  Config file: {ConfigFile}", configFile);
        }
        if (pluginNames.Count > 0)
        {
            logger.LogInformation("  Plugins: {Count} loaded", pluginNames.Count);
        }
        if (urlPatterns.Count > 0)
        {
            logger.LogInformation("  URLs to watch: {Count} pattern{Plural}", urlPatterns.Count, urlPatterns.Count != 1 ? "s" : "");
            // With included config files, show the stacked list that the proxy
            // uses to decide which requests to intercept. The first match wins.
            foreach (var (pattern, source) in stackedUrls ?? [])
            {
                logger.LogInformation("    {Pattern} ({Source})", pattern, source ?? "root");
            }
        }

        if (errors.Count > 0)
        {
            logger.LogInformation("");
            foreach (var error in errors)
            {
                if (error.Source is null)
                {
                    logger.LogError("  - {Path}: {Message}", error.Path, error.Message);
                }
                else
                {
                    logger.LogError("  - {Source}: {Path}: {Message}", error.Source, error.Path, error.Message);
                }
            }
        }

        if (warnings.Count > 0)
        {
            logger.LogInformation("");
            foreach (var warning in warnings)
            {
                if (warning.Source is null)
                {
                    logger.LogWarning("  - {Path}: {Message}", warning.Path, warning.Message);
                }
                else
                {
                    logger.LogWarning("  - {Source}: {Path}: {Message}", warning.Source, warning.Path, warning.Message);
                }
            }
        }
    }

    // Source is the path of the included config file that the message is
    // about, or null for messages about the root config file
    internal sealed record ValidationMessage(string Path, string Message, string? Source = null);

    /// <summary>
    /// The outcome of validating part of a config file against a schema, so
    /// that a skipped validation isn't mistaken for a successful one.
    /// </summary>
    /// <param name="Path">The validated part of the config file: <c>$schema</c> for the config file, otherwise the plugin's configuration.</param>
    /// <param name="Source">The included config file, or null for the root config file.</param>
    /// <param name="Status"><c>validated</c>, <c>skipped</c> when the schema couldn't be retrieved, or <c>untrusted</c> when the domain of the schema, or of a schema it references, isn't trusted.</param>
    /// <param name="Copy">The copy of the schema that was used: <c>downloaded</c>, <c>cached</c>, <c>installed</c>, or <c>local</c> for a schema file on the machine.</param>
    /// <param name="Date">When the copy was last confirmed to match the published schema, or for an installed copy, when it was installed.</param>
    /// <param name="Reason">Why the validation was skipped.</param>
    internal sealed record SchemaCheck(string Path, string? Source, string Url, string Status, string? Copy, DateTimeOffset? Date, string? Reason);

    /// <summary>
    /// Validates parts of config files against their schemas, with the schema
    /// domains that the config files trust, and records the outcomes. Because
    /// config validate runs on demand, it checks cached schemas for updates first.
    /// </summary>
    private sealed class SchemaValidator(HttpClient httpClient, ILogger logger)
    {
        private readonly List<string> _trustedDomains = [];

        public List<SchemaCheck> Checks { get; } = [];

        public void TrustDomains(IEnumerable<string> domains) => _trustedDomains.AddRange(domains);

        /// <param name="configFile">The file that references the schema, against which a relative schema path is resolved.</param>
        public async Task<SchemaValidationResult> ValidateAsync(string json, string schemaUrl, string configFile, string path, string? source, CancellationToken cancellationToken)
        {
            schemaUrl = ProxyUtils.ResolveSchemaUrl(schemaUrl, configFile);
            var result = await ProxyUtils.ValidateConfigurationAgainstSchemaAsync(
                json, schemaUrl, httpClient, logger, checkSchemasForUpdates: true, SchemaNetworkPolicy.GetTrustedDomains(_trustedDomains), cancellationToken);
            var (status, reason) = result.Status switch
            {
                SchemaValidationStatus.SchemaNotTrusted => ("untrusted", string.Join(", ", result.Errors)),
                SchemaValidationStatus.SchemaUnavailable => ("skipped", string.Join(", ", result.Errors)),
                _ => ("validated", (string?)null)
            };
            Checks.Add(new(path, source, SchemaNetworkPolicy.RemoveUserInfo(schemaUrl), status, result.Origin?.Source.ToString().ToLowerInvariant(), result.Origin?.Date, reason));
            return result;
        }
    }

    private sealed record PluginEntry(
        int Index,
        JsonElement Element,
        string? Name,
        bool Enabled,
        string? PluginPath,
        string? ConfigSection,
        bool HasInlineConfig,
        bool HasConfigSectionKey,
        string? Error)
    {
        // like the config schema, the keys conflict even when configSection is empty
        public bool HasConflictingConfig => HasInlineConfig && HasConfigSectionKey;

        public JsonElement InlineConfig { get; init; }

        public bool HasObjectConfig => InlineConfig.ValueKind == JsonValueKind.Object;

        public JsonValueKind? InvalidPluginPathKind =>
            Element.ValueKind == JsonValueKind.Object &&
            Element.TryGetPropertyIgnoreCase("pluginPath", out var pluginPath) &&
            pluginPath.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
                ? pluginPath.ValueKind
                : null;

        // the configuration path of the plugin's settings, which startup passes to the plugin
        public string? ConfigPath => HasInlineConfig ? PluginReference.GetInlineConfigPath(Index) : ConfigSection;

        public string? ConfigDisplayPath => HasInlineConfig
            ? $"plugins[{Index}].{PluginReference.InlineConfigKey}"
            : ConfigSection?.Replace(':', '.');
    }
}
