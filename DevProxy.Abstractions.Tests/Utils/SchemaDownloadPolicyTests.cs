// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DevProxy.Abstractions.Tests.Utils;

public sealed class SchemaDownloadPolicyTests : IDisposable
{
    private readonly string _settingsFolder = Directory.CreateTempSubdirectory("devproxy-settings-").FullName;

    public void Dispose() => Directory.Delete(_settingsFolder, true);

    [Theory]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json", true)]
    [InlineData("https://RAW.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json", true)]
    [InlineData("https://raw.githubusercontent.com:443/dotnet/dev-proxy/main/schemas/rc.schema.json", true)]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/../../../evil/schema.json", false)]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/%2e%2e/%2E%2E/%2e%2e/evil/schema.json", false)]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas-other/rc.schema.json", false)]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/main/Schemas/rc.schema.json", false)]
    [InlineData("https://raw.githubusercontent.com/dotnet/dev-proxy/other/schemas/rc.schema.json", false)]
    [InlineData("http://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/rc.schema.json", false)]
    [InlineData("https://raw.githubusercontent.com:8443/dotnet/dev-proxy/main/schemas/rc.schema.json", false)]
    [InlineData("https://user:pass@raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/rc.schema.json", false)]
    [InlineData("https://raw.githubusercontent.com.evil.test/dotnet/dev-proxy/main/schemas/rc.schema.json", false)]
    [InlineData("http://localhost/schema.json", false)]
    public void IsTrusted_DevProxySchemas_TrustsOnlyUrlsWithThePrefix(string url, bool expectedIsTrusted) =>
        Assert.Equal(expectedIsTrusted, SchemaDownloadPolicy.IsTrusted(new Uri(url), [SchemaDownloadPolicy.DevProxySchemasUrlPrefix]));

    [Theory]
    [InlineData("http://contoso.com/")]
    [InlineData("contoso.com")]
    [InlineData("https://user@contoso.com/")]
    [InlineData("https://contoso.com/?a=b")]
    [InlineData("https://contoso.com/#a")]
    [InlineData("")]
    public void IsTrusted_InvalidPrefix_TrustsNothing(string prefix) =>
        Assert.False(SchemaDownloadPolicy.IsTrusted(new Uri("https://contoso.com/schema.json"), [prefix]));

    [Fact]
    public void Load_MissingFile_ReturnsNoTrustedSchemaDomains()
    {
        var logger = new CapturingLogger();

        var settings = UserSettings.Load(Path.Combine(_settingsFolder, UserSettings.FileName), logger);

        Assert.Empty(settings.TrustedSchemaDomains);
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public void Load_ValidFile_ReturnsTrustedSchemaDomains()
    {
        var logger = new CapturingLogger();
        var path = CreateSettingsFile("""
            {
              // other settings are ignored
              "other": true,
              "trustedSchemaDomains": ["https://contoso.com/schemas/", "https://schemas.fabrikam.com/"],
            }
            """);

        var settings = UserSettings.Load(path, logger);

        Assert.Equal(["https://contoso.com/schemas/", "https://schemas.fabrikam.com/"], settings.TrustedSchemaDomains);
        Assert.Empty(logger.Warnings);
    }

    [Theory]
    [InlineData("""{ "trustedSchemaDomains": [""")]
    [InlineData("""[]""")]
    [InlineData("""{ "trustedSchemaDomains": "https://contoso.com/" }""")]
    [InlineData("""{ "trustedSchemaDomains": ["https://contoso.com/", 1] }""")]
    [InlineData("""{ "trustedSchemaDomains": ["https://contoso.com/", "http://fabrikam.com/"] }""")]
    [InlineData("""{ "trustedSchemaDomains": ["https://contoso.com/", "fabrikam.com"] }""")]
    public void Load_InvalidFile_WarnsAndTrustsNothing(string contents)
    {
        var logger = new CapturingLogger();
        var path = CreateSettingsFile(contents);

        var settings = UserSettings.Load(path, logger);

        Assert.Empty(settings.TrustedSchemaDomains);
        Assert.Contains(logger.Warnings, warning => warning.Contains(path, StringComparison.Ordinal));
    }

    [Fact]
    public void Load_ChangedFile_ReturnsNewSettings()
    {
        var logger = new CapturingLogger();
        var path = CreateSettingsFile("""{ "trustedSchemaDomains": ["https://contoso.com/"] }""");
        _ = UserSettings.Load(path, logger);

        File.WriteAllText(path, """{ "trustedSchemaDomains": ["https://contoso.com/", "https://fabrikam.com/"] }""");
        var settings = UserSettings.Load(path, logger);

        Assert.Equal(["https://contoso.com/", "https://fabrikam.com/"], settings.TrustedSchemaDomains);
    }

    private string CreateSettingsFile(string contents)
    {
        var path = Path.Combine(_settingsFolder, UserSettings.FileName);
        File.WriteAllText(path, contents);
        return path;
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
