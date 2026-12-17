// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy;
using Xunit;

namespace DevProxy.Tests;

public sealed class RootCertificateTrustTests
{
    [Fact]
    public void PromptForTrust_JsonOutput_WritesNothingToStdout()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var input = new StringReader("y\n");

        _ = RootCertificateTrust.PromptForTrust(OutputFormat.Json, stdout, stderr, input);

        Assert.Empty(stdout.ToString());
        Assert.Contains("self-signed certificate", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void PromptForTrust_JsonOutputInteractive_WritesQuestionToStderrAndReadsAnswer()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var input = new StringReader(" n \n");

        var answer = RootCertificateTrust.PromptForTrust(OutputFormat.Json, stdout, stderr, input);

        Assert.Equal("n", answer);
        Assert.Empty(stdout.ToString());
        Assert.Contains("(Y/n)", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void PromptForTrust_TextOutput_WritesPromptToStdout()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var input = new StringReader("y\n");

        var answer = RootCertificateTrust.PromptForTrust(OutputFormat.Text, stdout, stderr, input);

        Assert.Equal("y", answer);
        Assert.Empty(stderr.ToString());
        Assert.Contains("self-signed certificate", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("(Y/n)", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void GetFirstRunAnswer_Unattended_TrustsWithoutPrompting()
    {
        // Unattended runs only reach the trust step when installCert was set explicitly.
        var answer = RootCertificateTrust.GetFirstRunAnswer(isUnattended: true, canPrompt: false, () => throw new InvalidOperationException("Prompted"));

        Assert.Equal("y", answer);
    }

    [Fact]
    public void GetFirstRunAnswer_CantPrompt_ReturnsNoAnswer()
    {
        var answer = RootCertificateTrust.GetFirstRunAnswer(isUnattended: false, canPrompt: false, () => throw new InvalidOperationException("Prompted"));

        Assert.Null(answer);
    }

    [Fact]
    public void GetFirstRunAnswer_Interactive_ReturnsPromptAnswer()
    {
        var answer = RootCertificateTrust.GetFirstRunAnswer(isUnattended: false, canPrompt: true, () => "n");

        Assert.Equal("n", answer);
    }

    [Fact]
    public void PromptForTrust_EndOfInput_ReturnsNoAnswer()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var input = new StringReader("");

        var answer = RootCertificateTrust.PromptForTrust(OutputFormat.Text, stdout, stderr, input);

        Assert.Null(answer);
    }
}
