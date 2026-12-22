// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using System.Text.Json;
using Xunit;

namespace DevProxy.Abstractions.Tests.Extensions;

public sealed class JsonExtensionsTests
{
    [Fact]
    public void TryGetConfigurationSection_FlatKeyAddsArrayElement_AppendsItLikeTheBinder()
    {
        using var document = JsonDocument.Parse("""{ "config": { "allowedErrors": [429] }, "config:allowedErrors:2": 503 }""");

        Assert.True(document.RootElement.TryGetConfigurationSection("config", out var section));

        Assert.Equal("[429,503]", section.GetProperty("allowedErrors").GetRawText());
    }

    [Fact]
    public void TryGetConfigurationSection_SectionWithCommentsAndTrailingCommas_ReturnsIt()
    {
        using var document = JsonDocument.Parse("""
            {
              "config": {
                // a comment
                "minMs": 10,
                "items": [1, 2,],
              },
              "config:maxMs": 20,
            }
            """, ProxyUtils.JsonDocumentOptions);

        Assert.True(document.RootElement.TryGetConfigurationSection("config", out var section));

        Assert.Equal(10, section.GetProperty("minMs").GetInt32());
        Assert.Equal(20, section.GetProperty("maxMs").GetInt32());
        Assert.Equal(2, section.GetProperty("items").GetArrayLength());
    }
}
