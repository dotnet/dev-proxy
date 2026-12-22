// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Utils;
using System.Text.Json;
using Xunit;

namespace DevProxy.Abstractions.Tests.Utils;

public sealed class ProxyYamlTests
{
    [Theory]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("NaN")]
    public void ConvertConfigYamlToJson_NonFiniteNumber_KeepsItAsString(string value)
    {
        using var document = JsonDocument.Parse(ProxyYaml.ConvertConfigYamlToJson($"value: {value}"));

        Assert.Equal(value, document.RootElement.GetProperty("value").GetString());
    }
}
