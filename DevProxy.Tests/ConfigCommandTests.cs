// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using DevProxy.Commands;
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

        var exitCode = await ConfigCommand.ValidateConfigCoreAsync(configFile, isJsonOutput: true, httpClient, logger, CancellationToken.None);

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

    private const string JsonTemplate = """
        {
          "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v1.2.3/rc.schema.json",
          "plugins": [],
          "urlsToWatch": [],
          "logLevel": "information"
        }
        """;

    [Fact]
    public void ConfigScenarioGenerator_Mock_CreatesEnabledPluginWithMockForEachUrl()
    {
        var configPath = Path.Combine(".devproxy", "devproxyrc.json");
        string[] urls = ["https://api.contoso.com/*", "http://localhost:3000/api/*"];

        var generated = ConfigScenarioGenerator.Create(ConfigScenario.Mock, urls, configPath, ConfigCommand.ConfigFileFormat.Json, JsonTemplate, _folder);

        using var config = JsonDocument.Parse(generated.Config.Content);
        var root = config.RootElement;
        Assert.Equal(["$schema", "plugins", "urlsToWatch", "mockResponsePlugin", "logLevel"], root.EnumerateObject().Select(p => p.Name));
        var plugin = Assert.Single(root.GetProperty("plugins").EnumerateArray());
        Assert.Equal("MockResponsePlugin", plugin.GetProperty("name").GetString());
        Assert.True(plugin.GetProperty("enabled").GetBoolean());
        Assert.Equal(urls, root.GetProperty("urlsToWatch").EnumerateArray().Select(u => u.GetString()));
        Assert.Equal("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v1.2.3/mockresponseplugin.schema.json",
            root.GetProperty("mockResponsePlugin").GetProperty("$schema").GetString());
        Assert.Equal("devproxyrc.mocks.json", root.GetProperty("mockResponsePlugin").GetProperty("mocksFile").GetString());

        var mocksFile = Assert.Single(generated.SupportingFiles);
        Assert.Equal(Path.Combine(".devproxy", "devproxyrc.mocks.json"), mocksFile.Path);
        using var mocks = JsonDocument.Parse(mocksFile.Content);
        var mockList = mocks.RootElement.GetProperty("mocks").EnumerateArray().ToList();
        Assert.Equal(urls, mockList.Select(m => m.GetProperty("request").GetProperty("url").GetString()));
        Assert.All(mockList, m => Assert.Equal(ConfigScenarioGenerator.MockMessage,
            m.GetProperty("response").GetProperty("body").GetProperty("message").GetString()));

        Assert.Equal("devproxy --config-file .devproxy/devproxyrc.json", generated.Command);
        Assert.Contains($"`{generated.Command}`", generated.Instruction, StringComparison.Ordinal);
        Assert.Contains(".devproxy/devproxyrc.mocks.json", generated.Instruction, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigScenarioGenerator_SupportingFileExists_UsesNumberedName()
    {
        CreateFile(".devproxy", "devproxyrc.errors.json");
        CreateFile(".devproxy", "devproxyrc.errors-2.json");

        var generated = ConfigScenarioGenerator.Create(ConfigScenario.Errors, ["https://api.contoso.com/*"],
            Path.Combine(".devproxy", "devproxyrc.json"), ConfigCommand.ConfigFileFormat.Json, JsonTemplate, _folder);

        Assert.Equal(Path.Combine(".devproxy", "devproxyrc.errors-3.json"), Assert.Single(generated.SupportingFiles).Path);
        using var config = JsonDocument.Parse(generated.Config.Content);
        Assert.Equal("devproxyrc.errors-3.json", config.RootElement.GetProperty("genericRandomErrorPlugin").GetProperty("errorsFile").GetString());
    }

    [Fact]
    public void ConfigScenarioGenerator_Yaml_ReferencesSchemaInComment()
    {
        var generated = ConfigScenarioGenerator.Create(ConfigScenario.RateLimit, ["https://api.contoso.com/*"],
            "devproxyrc.yaml", ConfigCommand.ConfigFileFormat.Yaml, JsonTemplate, _folder);

        Assert.StartsWith("# yaml-language-server: $schema=https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v1.2.3/rc.schema.json",
            generated.Config.Content, StringComparison.Ordinal);
        using var config = JsonDocument.Parse(ProxyYaml.ConvertYamlToJson(generated.Config.Content));
        Assert.False(config.RootElement.TryGetProperty("$schema", out _));
        Assert.Equal(["RetryAfterPlugin", "RateLimitingPlugin"],
            config.RootElement.GetProperty("plugins").EnumerateArray().Select(p => p.GetProperty("name").GetString()));
        Assert.True(config.RootElement.GetProperty("plugins")[1].GetProperty("enabled").GetBoolean());
        Assert.Empty(generated.SupportingFiles);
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
