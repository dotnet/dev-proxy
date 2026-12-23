// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text;
using System.Text.Json;
using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace DevProxy.Tests;

public class YamlMergeTests
{
    private const string _yaml = """
        first: &first { port: 1, retries: 1 }
        second: &second { port: 2, retries: 2, timeout: 3 }
        config:
          retries: 4
          <<: [*first, *second]
        """;

    [Fact]
    public void ConvertYamlToJsonPrefersEarlierMappingsInMergeSequence()
    {
        using var document = JsonDocument.Parse(ProxyYaml.ConvertYamlToJson(_yaml));
        var config = document.RootElement.GetProperty("config");

        Assert.Equal(1, config.GetProperty("port").GetInt32());
        Assert.Equal(3, config.GetProperty("timeout").GetInt32());
        Assert.Equal(4, config.GetProperty("retries").GetInt32());
    }

    [Fact]
    public void YamlConfigurationPrefersEarlierMappingsInMergeSequence()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(_yaml));
        var provider = new YamlConfigurationProvider(new YamlConfigurationSource());
        provider.Load(stream);

        Assert.True(provider.TryGet("config:port", out var port));
        Assert.Equal("1", port);
        Assert.True(provider.TryGet("config:timeout", out var timeout));
        Assert.Equal("3", timeout);
        Assert.True(provider.TryGet("config:retries", out var retries));
        Assert.Equal("4", retries);
    }
}
