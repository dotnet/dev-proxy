// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace DevProxy.Tests;

/// <summary>
/// Guards the agent skills in <c>skills/</c>: agents must be able to load them, and their
/// examples must reference the schemas of the current Dev Proxy version, because Dev Proxy
/// expects <c>$schema</c> to match the installed version.
/// </summary>
public partial class AgentSkillTests
{
    // The Agent Skills specification limits descriptions to 1024 characters. Agents may
    // truncate or reject longer descriptions, which drops the triggers at their end.
    private const int MaxDescriptionLength = 1024;

    private static readonly string _repoRoot = FindRepoRoot();

    [Fact]
    public void SkillDescriptions_FitAgentSkillsLimit()
    {
        var descriptions = Directory.EnumerateFiles(Path.Combine(_repoRoot, "skills"), "SKILL.md", SearchOption.AllDirectories)
            .Select(file => (File: Path.GetRelativePath(_repoRoot, file), Match: DescriptionRegex().Match(File.ReadAllText(file))))
            .ToArray();

        Assert.NotEmpty(descriptions);
        Assert.All(descriptions, d =>
        {
            Assert.True(d.Match.Success, $"{d.File} has no description in its frontmatter");
            var description = d.Match.Groups[1].Value.Replace("\\\"", "\"", StringComparison.Ordinal);
            Assert.True(description.Length <= MaxDescriptionLength,
                $"The description in {d.File} has {description.Length} characters but agents allow at most {MaxDescriptionLength}");
        });
    }

    [Fact]
    public void SkillSchemaUrls_MatchCurrentVersion()
    {
        var currentVersion = XDocument.Load(Path.Combine(_repoRoot, "DevProxy", "DevProxy.csproj"))
            .Descendants("Version").First().Value;

        var references = Directory.EnumerateFiles(Path.Combine(_repoRoot, "skills"), "*.md", SearchOption.AllDirectories)
            .SelectMany(file => SchemaVersionRegex().Matches(File.ReadAllText(file))
                .Select(m => (File: Path.GetRelativePath(_repoRoot, file), Version: m.Groups[1].Value)))
            .ToArray();

        Assert.NotEmpty(references);
        var stale = references
            .Where(r => r.Version != currentVersion)
            .Select(r => $"{r.File}: v{r.Version}")
            .Distinct()
            .ToArray();
        Assert.True(stale.Length == 0,
            $"Skill schema URLs must use v{currentVersion} (run the upgrade-devproxy-version skill's script). Stale references:{Environment.NewLine}{string.Join(Environment.NewLine, stale)}");
    }

    [GeneratedRegex(@"^description:\s*""(.*)""\s*$", RegexOptions.Multiline)]
    private static partial Regex DescriptionRegex();

    [GeneratedRegex(@"dotnet/dev-proxy/main/schemas/v([^/]+)/")]
    private static partial Regex SchemaVersionRegex();

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DevProxy.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException($"Couldn't find DevProxy.sln above {AppContext.BaseDirectory}");
    }
}
