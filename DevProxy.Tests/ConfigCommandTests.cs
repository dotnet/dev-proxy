// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using DevProxy.Commands;
using DevProxy.Logging;
using DevProxy.Plugins.Behavior;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Xunit;

namespace DevProxy.Tests;

public sealed class ConfigCommandTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("devproxy-config").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, true);
        }
        // On Windows, the plugin assembly loaded during validation stays locked
        // for the lifetime of the test host, so leave the temp folder behind
        catch (UnauthorizedAccessException)
        {
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task ValidateConfigCoreAsync_SchemaCannotBeRetrieved_ReportsWarningInsteadOfError()
    {
        var configFile = Path.Combine(_folder, "devproxyrc.json");
        // Copy only the plugin assembly so that its dependencies, like IPlugin,
        // resolve from the default load context as they do in a real install
        var pluginAssemblyPath = Path.Combine(_folder, Path.GetFileName(typeof(RetryAfterPlugin).Assembly.Location));
        File.Copy(typeof(RetryAfterPlugin).Assembly.Location, pluginAssemblyPath);
        var pluginPath = JsonSerializer.Serialize(pluginAssemblyPath);
        await File.WriteAllTextAsync(configFile, $$"""
            {
              "$schema": "https://schemas.example.test/rc.schema.json",
              "plugins": [{ "name": "RetryAfterPlugin", "enabled": true, "pluginPath": {{pluginPath}} }],
              "urlsToWatch": ["https://api.example.test/*"]
            }
            """, CancellationToken.None);
        var logger = new RecordingLogger();
        using var handler = new FakeHttpMessageHandler(_ => throw new HttpRequestException("Connection refused"));
        using var httpClient = new HttpClient(handler);

        var exitCode = await ConfigCommand.ValidateConfigCoreAsync(configFile, portable: false, isJsonOutput: true, httpClient, logger, CancellationToken.None);

        using var result = JsonDocument.Parse(Assert.Single(logger.Messages, m => m.LogLevel == LogLevel.Information).Message);
        Assert.Equal(0, exitCode);
        Assert.True(result.RootElement.GetProperty("valid").GetBoolean());
        Assert.Empty(result.RootElement.GetProperty("errors").EnumerateArray());
        Assert.Contains(result.RootElement.GetProperty("warnings").EnumerateArray(),
            w => w.GetProperty("path").GetString() == "$schema" &&
                w.GetProperty("message").GetString()!.Contains("Connection refused", StringComparison.Ordinal));
    }
    [Theory]
    [InlineData(null, false, "devproxyrc.json")]
    [InlineData(null, true, "devproxyrc.yaml")]
    [InlineData("myconfig.json", false, "myconfig.json")]
    public void GetNewConfigFilePath_NoDevProxyFolder_CreatesInCurrentFolder(string? name, bool isYaml, string expected)
    {
        Assert.Equal(expected, ConfigCommand.GetNewConfigFilePath(name, isYaml ? ConfigCommand.ConfigFileFormat.Yaml : null, _folder));
    }

    [Theory]
    [InlineData(null, false, "devproxyrc.json")]
    [InlineData(null, true, "devproxyrc.yaml")]
    [InlineData("myconfig.json", false, "myconfig.json")]
    public void GetNewConfigFilePath_DevProxyFolderExists_CreatesInDevProxyFolder(string? name, bool isYaml, string expectedFileName)
    {
        _ = Directory.CreateDirectory(Path.Combine(_folder, ".devproxy"));

        Assert.Equal(Path.Combine(".devproxy", expectedFileName), ConfigCommand.GetNewConfigFilePath(name, isYaml ? ConfigCommand.ConfigFileFormat.Yaml : null, _folder));
    }

    [Fact]
    public void GetNewConfigFilePath_DefaultConfigExistsInDevProxyFolder_CreatesNumberedCopyInDevProxyFolder()
    {
        CreateFile(".devproxy", "devproxyrc.json");

        Assert.Equal(Path.Combine(".devproxy", "devproxyrc-2.json"), ConfigCommand.GetNewConfigFilePath(null, null, _folder));
    }

    [Fact]
    public void GetNewConfigFilePath_ExistingPathInDevProxyFolder_CreatesNumberedCopyInDevProxyFolder()
    {
        CreateFile(".devproxy", "devproxyrc.json");
        CreateFile(".devproxy", "devproxyrc-2.json");

        Assert.Equal(Path.Combine(".devproxy", "devproxyrc-3.json"),
            ConfigCommand.GetNewConfigFilePath(Path.Combine(".devproxy", "devproxyrc.json"), null, _folder));
    }

    [Fact]
    public void GetNewConfigFilePath_ExplicitFolder_UsesPathAsGivenAndNumbersInThatFolder()
    {
        _ = Directory.CreateDirectory(Path.Combine(_folder, ".devproxy"));
        var name = Path.Combine("configs", "x.json");

        Assert.Equal(name, ConfigCommand.GetNewConfigFilePath(name, null, _folder));

        CreateFile("configs", "x.json");

        Assert.Equal(Path.Combine("configs", "x-2.json"), ConfigCommand.GetNewConfigFilePath(name, null, _folder));
    }

    [Fact]
    public void GetNewConfigFilePath_CurrentFolderPrefix_UsesCurrentFolder()
    {
        _ = Directory.CreateDirectory(Path.Combine(_folder, ".devproxy"));
        var name = Path.Combine(".", "myconfig.json");

        Assert.Equal(name, ConfigCommand.GetNewConfigFilePath(name, null, _folder));
    }

    [Fact]
    public void GetNewConfigFilePath_NoNameAndNewFileWouldShadowYamlConfig_CreatesNumberedCopy()
    {
        CreateFile(".devproxy", "devproxyrc.yaml");

        var path = ConfigCommand.GetNewConfigFilePath(null, null, _folder);
        CreateFile(path);

        Assert.Equal(Path.Combine(".devproxy", "devproxyrc-2.json"), path);
        Assert.Equal(Path.Combine(_folder, ".devproxy", "devproxyrc.yaml"), FindDiscoveredConfigFile());
    }

    [Fact]
    public void GetNewConfigFilePath_NoNameAndExistingConfigTakesPrecedence_CreatesDefaultName()
    {
        CreateFile(".devproxy", "devproxyrc.json");

        var path = ConfigCommand.GetNewConfigFilePath(null, ConfigCommand.ConfigFileFormat.Yaml, _folder);
        CreateFile(path);

        Assert.Equal(Path.Combine(".devproxy", "devproxyrc.yaml"), path);
        Assert.Equal(Path.Combine(_folder, ".devproxy", "devproxyrc.json"), FindDiscoveredConfigFile());
    }

    [Fact]
    public void GetNewConfigFilePath_NoNameWithoutDevProxyFolderAndNewFileWouldShadowYamlConfig_CreatesNumberedCopy()
    {
        CreateFile("devproxyrc.yaml");

        Assert.Equal("devproxyrc-2.json", ConfigCommand.GetNewConfigFilePath(null, null, _folder));
    }

    [Fact]
    public void GetNewConfigFilePath_ExplicitNameMatchingDefault_DoesNotCheckShadowing()
    {
        CreateFile(".devproxy", "devproxyrc.yaml");

        Assert.Equal(Path.Combine(".devproxy", "devproxyrc.json"), ConfigCommand.GetNewConfigFilePath("devproxyrc.json", null, _folder));
    }

    [Fact]
    public void GetProjectFiles_CopiesOnlyDevProxyFolderKeepingLayout()
    {
        string[] sampleFiles =
        [
            "samples/demo/.devproxy/devproxyrc.json",
            "samples/demo/.devproxy/responses/mocks.json",
            "samples/demo/package.json",
            "samples/demo/README.md",
            "samples/demo/.vscode/extensions.json",
            "samples/demo-2/.devproxy/devproxyrc.json"
        ];

        var files = ConfigCommand.GetProjectFiles(sampleFiles, "demo", ".devproxy", _folder);

        Assert.Equal(
            [
                ("samples/demo/.devproxy/devproxyrc.json", Path.Combine(".devproxy", "devproxyrc.json")),
                ("samples/demo/.devproxy/responses/mocks.json", Path.Combine(".devproxy", "responses", "mocks.json"))
            ],
            files);
    }

    [Fact]
    public void GetProjectFiles_SkipsPathsOutsideTargetFolder()
    {
        var files = ConfigCommand.GetProjectFiles(["samples/demo/.devproxy/../../escape.json"], "demo", ".devproxy", _folder);

        Assert.Empty(files);
    }

    [Fact]
    public void GetExistingPaths_ReturnsOnlyExistingFiles()
    {
        CreateFile(".devproxy", "devproxyrc.json");

        var existing = ConfigCommand.GetExistingPaths(
            [Path.Combine(".devproxy", "devproxyrc.json"), Path.Combine(".devproxy", "mocks.json")],
            _folder);

        Assert.Equal([Path.Combine(".devproxy", "devproxyrc.json")], existing);
    }

    [Fact]
    public void GetRunInstruction_SingleConfig_NamesConfigAndCommand()
    {
        var (commands, instruction) = ConfigCommand.GetRunInstruction([Path.Combine(".devproxy", "devproxyrc.json")]);

        Assert.Equal(["devproxy --config-file .devproxy/devproxyrc.json"], commands);
        Assert.Equal("This project has a Dev Proxy config at .devproxy/devproxyrc.json. To start Dev Proxy with it, run `devproxy --config-file .devproxy/devproxyrc.json`.", instruction);
    }

    [Theory]
    [InlineData(".devproxy/devproxyrc.json", ".devproxy/devproxyrc.json")]
    [InlineData("my configs/devproxyrc.json", "'my configs/devproxyrc.json'")]
    [InlineData("a&b/devproxyrc.json", "'a&b/devproxyrc.json'")]
    [InlineData("cash$TESTPATH/devproxyrc.json", "'cash$TESTPATH/devproxyrc.json'")]
    [InlineData("tick`printf expanded`/devproxyrc.json", "'tick`printf expanded`/devproxyrc.json'")]
    [InlineData("quote\"folder/devproxyrc.json", "'quote\"folder/devproxyrc.json'")]
    [InlineData("it's/devproxyrc.json", "'it'\\''s/devproxyrc.json'")]
    [InlineData("~/devproxyrc.json", "'~/devproxyrc.json'")]
    [InlineData(@"back\slash/devproxyrc.json", @"'back\slash/devproxyrc.json'")]
    [InlineData("@configs/devproxyrc.json", "./@configs/devproxyrc.json")]
    [InlineData("-configs/devproxyrc.json", "./-configs/devproxyrc.json")]
    public void ToDisplayPath_NonWindows_UsesPosixSingleQuotes(string path, string expected) =>
        Assert.Equal(expected, ConfigCommand.ToDisplayPath(path, isWindows: false));

    [Theory]
    [InlineData(@".devproxy\devproxyrc.json", ".devproxy/devproxyrc.json")]
    [InlineData("my configs/devproxyrc.json", "\"my configs/devproxyrc.json\"")]
    [InlineData("a&b/devproxyrc.json", "\"a&b/devproxyrc.json\"")]
    [InlineData("cash$TESTPATH/devproxyrc.json", "'cash$TESTPATH/devproxyrc.json'")]
    [InlineData("it's `tick`/devproxyrc.json", "'it''s `tick`/devproxyrc.json'")]
    [InlineData(@"@configs\devproxyrc.json", "./@configs/devproxyrc.json")]
    public void ToDisplayPath_Windows_UsesDoubleQuotesOrPowerShellSingleQuotes(string path, string expected) =>
        Assert.Equal(expected, ConfigCommand.ToDisplayPath(path, isWindows: true));

    [Fact]
    public async Task DownloadConfigToFolderAsync_UnknownSampleJson_ReportsStructuredError()
    {
        var logger = new RecordingLogger<ConfigCommand>();
        var command = CreateConfigCommand(logger);

        var exitCode = await command.DownloadConfigToFolderAsync("missing", ".devproxy", _folder, OutputFormat.Json);

        Assert.Equal(1, exitCode);
        var result = GetStructuredOutput(logger);
        Assert.Equal("missing", result.GetProperty("configId").GetString());
        Assert.Equal("notFound", result.GetProperty("status").GetString());
        Assert.Contains("missing", result.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DownloadConfigToFolderAsync_ConflictJson_ReportsConflictsAndWritesNothing()
    {
        CreateFile(".devproxy", "devproxyrc.json");
        var logger = new RecordingLogger<ConfigCommand>();
        var command = CreateConfigCommand(logger);

        var exitCode = await command.DownloadConfigToFolderAsync("demo", ".devproxy", _folder, OutputFormat.Json);

        Assert.Equal(1, exitCode);
        var result = GetStructuredOutput(logger);
        Assert.Equal("conflict", result.GetProperty("status").GetString());
        Assert.Equal([Path.Combine(".devproxy", "devproxyrc.json")], result.GetProperty("conflicts").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("--dir", result.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(Path.Combine(_folder, ".devproxy", "devproxyrc.json")));
        Assert.False(File.Exists(Path.Combine(_folder, ".devproxy", "mocks.json")));
    }

    [Fact]
    public void GetRunInstruction_MultipleConfigs_ListsEachCommand()
    {
        var (commands, instruction) = ConfigCommand.GetRunInstruction(
            [Path.Combine("my configs", "devproxyrc.json"), Path.Combine("my configs", "errors.json")], isWindows: true);

        Assert.Equal(["devproxy --config-file \"my configs/devproxyrc.json\"", "devproxy --config-file \"my configs/errors.json\""], commands);
        Assert.Equal("This project has Dev Proxy configs in \"my configs\". To start Dev Proxy, run one of: `devproxy --config-file \"my configs/devproxyrc.json\"`, `devproxy --config-file \"my configs/errors.json\"`.", instruction);
    }

    private static ConfigCommand CreateConfigCommand(RecordingLogger<ConfigCommand> logger) =>
        new(new HttpClient(new SamplesHandler()), new FakeProxyConfiguration(), new DevProxyConfigOptions(), logger);

    private static JsonElement GetStructuredOutput(RecordingLogger<ConfigCommand> logger) =>
        JsonSerializer.Deserialize<JsonElement>(Assert.Single(logger.Entries, e => e.EventId == LogEvents.StructuredOutput).Message);

    // Serves a gallery with one sample, demo, with a config and a mock file
    private sealed class SamplesHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.RequestUri!.Host == "api.github.com"
                ? """{"tree":[{"path":"samples/demo/.devproxy/devproxyrc.json","type":"blob"},{"path":"samples/demo/.devproxy/mocks.json","type":"blob"}]}"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(content) });
        }
    }

    private void CreateFile(params string[] pathSegments)
    {
        var path = Path.Combine([_folder, .. pathSegments]);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
    }

    private string? FindDiscoveredConfigFile() =>
        ProxyUtils.GetConfigFileCandidates(null)
            .OfType<string>()
            .Where(c => !Path.IsPathRooted(c))
            .Select(c => Path.Combine(_folder, c))
            .FirstOrDefault(File.Exists);
}
