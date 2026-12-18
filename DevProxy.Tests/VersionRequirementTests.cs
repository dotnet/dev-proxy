// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Proxy;
using Xunit;

namespace DevProxy.Tests;

public class VersionRequirementTests
{
    [Theory]
    [InlineData("4.1.0", "4.1.0", true)]
    [InlineData("v4.1.0", "4.1.0", true)]
    [InlineData("=4.1.0", "4.1.0", true)]
    [InlineData("4.1.0", "4.1.1", false)]
    [InlineData("4.1.0", "4.1.0-beta.1", false)]
    [InlineData("4.1.0-beta.1", "4.1.0-beta.1", true)]
    [InlineData(">=4.1.0", "4.2.0", true)]
    [InlineData(">= 4.1.0", "4.0.9", false)]
    [InlineData(">4.1.0", "4.1.0", false)]
    [InlineData("<=4.1.0", "4.1.0", true)]
    [InlineData("<4.1.0", "4.1.0", false)]
    [InlineData(">=4.1.0 <5.0.0", "4.9.9", true)]
    [InlineData(">=4.1.0 <5.0.0", "5.0.0", false)]
    [InlineData("^4.1.0", "4.9.0", true)]
    [InlineData("^4.1.0", "4.0.0", false)]
    [InlineData("^4.1.0", "5.0.0", false)]
    [InlineData("^4.1.0", "5.0.0-beta.1", false)]
    [InlineData("^4.1.0", "5.0.0-0", false)]
    [InlineData("^0.2.0", "0.3.0-beta.1", false)]
    [InlineData("^0.0.2", "0.0.3-beta.1", false)]
    [InlineData("^0.2.0", "0.2.5", true)]
    [InlineData("^0.2.0", "0.3.0", false)]
    [InlineData("^0.0.2", "0.0.3", false)]
    [InlineData("~4.1.0", "4.1.9", true)]
    [InlineData("~4.1.0", "4.2.0", false)]
    [InlineData("~4.1.0", "4.1.5-beta.1", true)]
    [InlineData("~4.1.0", "4.2.0-beta.1", false)]
    [InlineData("4.0.0 || 4.1.0", "4.1.0", true)]
    [InlineData("4.0.0 || ^5.0.0", "4.1.0", false)]
    [InlineData("^4.1.0", "4.2.0-beta.1", true)]
    [InlineData(">=4.1.0 <5.0.0", "4.2.0-beta.1", true)]
    [InlineData(">=4.1.0 <5.0.0-0", "5.0.0-beta.1", false)]
    [InlineData(">=4.1.0", "4.1.0-beta.1", false)]
    [InlineData("^4.1.0-beta.1", "4.1.0-beta.2", true)]
    [InlineData("^4.1.0-beta.1", "4.1.1", true)]
    [InlineData("^4.1.0-beta.1", "4.1.1-beta.1", true)]
    [InlineData(">=4.1.0-beta.1", "4.1.0-beta.2", true)]
    [InlineData(">=4.1.0-beta.2", "4.1.0-beta.10", true)]
    [InlineData(">=4.1.0-beta.2", "4.1.0-beta.1", false)]
    [InlineData(">=4.1.0-alpha", "4.1.0-alpha.1", true)]
    [InlineData(">=4.1.0-1", "4.1.0-alpha", true)]
    [InlineData("4.1.0-beta-1", "4.1.0-beta-2", false)]
    [InlineData("4.1.0", "4.1.0+build.5", true)]
    [InlineData("4.1.0", "not-a-version", false)]
    public void ChecksIfVersionSatisfiesRange(string range, string version, bool expected)
    {
        Assert.True(VersionRequirement.TryIsSatisfiedBy(range, version, out var isSatisfied));
        Assert.Equal(expected, isSatisfied);
    }

    [Theory]
    [InlineData("4")]
    [InlineData("4.1")]
    [InlineData("4.1.0.0")]
    [InlineData("latest")]
    [InlineData("4.1.0-")]
    [InlineData(">=")]
    [InlineData(">= >=4.1.0")]
    [InlineData("4.1.0 ||")]
    [InlineData("4.x")]
    [InlineData(">=4.1.0-!")]
    [InlineData(">=4.1.0-beta..1")]
    [InlineData("4.1.0-beta.01")]
    [InlineData("04.1.0")]
    [InlineData("4.1.0+")]
    public void RejectsInvalidRange(string range)
    {
        Assert.False(VersionRequirement.TryIsSatisfiedBy(range, "4.1.0", out _));
        Assert.Contains("is not a valid value for 'requiredVersion'", VersionRequirement.GetError(range, "4.1.0"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("4.2.0-beta.1", "4.2.0", true)]
    [InlineData("^4.2.0-beta.1", "4.2.0", true)]
    [InlineData("<4.2.0", "4.2.0", true)]
    [InlineData(">=4.1.0 <4.2.0-beta.2", "4.2.0", true)]
    [InlineData("^4.2.0", "4.2.0", true)]
    [InlineData(">4.2.0", "4.2.0", false)]
    [InlineData("<4.2.0-0", "4.2.0", false)]
    [InlineData("^4.2.1-beta.1", "4.2.0", false)]
    [InlineData("4.1.0-beta.1", "4.2.0", false)]
    [InlineData("^4.1.0", "4.2.0", true)]
    [InlineData("^4.2.0", "4.1.0", false)]
    [InlineData("4.1.0 || 4.2.0-rc.1", "4.2.0", true)]
    [InlineData("4.2.0", "not-a-version", false)]
    public void ChecksIfAnyBuildOfVersionSatisfiesRange(string range, string version, bool expected)
    {
        Assert.True(VersionRequirement.TryIsSatisfiedByAnyBuildOf(range, version, out var isSatisfied));
        Assert.Equal(expected, isSatisfied);
    }

    [Theory]
    [InlineData("4.2.0 || latest")]
    [InlineData("")]
    public void RejectsInvalidRangeForAnyBuildOfVersion(string range) =>
        Assert.False(VersionRequirement.TryIsSatisfiedByAnyBuildOf(range, "4.2.0", out _));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("4.1.0")]
    public void ReturnsNoErrorWhenNotRequiredOrSatisfied(string? requiredVersion) =>
        Assert.Null(VersionRequirement.GetError(requiredVersion, "4.1.0"));

    [Fact]
    public void ReturnsErrorWithRequiredAndInstalledVersion()
    {
        var error = VersionRequirement.GetError("^5.0.0", "4.1.0");

        Assert.NotNull(error);
        Assert.Contains("requires Dev Proxy ^5.0.0", error, StringComparison.Ordinal);
        Assert.Contains("version 4.1.0 is installed", error, StringComparison.Ordinal);
    }
}
