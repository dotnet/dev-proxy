// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Proxy;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DevProxy.Tests;

[Collection("console-output")]
public sealed class ProxyStateControllerTests
{
    [Fact]
    public async Task JsonOutput_LogsRecordingIndicatorInsteadOfWritingToStderr()
    {
        var logger = new RecordingLogger<ProxyStateController>();
        var controller = CreateController(OutputFormat.Json, logger);

        var stderr = await CaptureStderrAsync(async () =>
        {
            controller.StartRecording();
            _ = await controller.StopRecordingAsync(CancellationToken.None);
        });

        Assert.Empty(stderr);
        Assert.Contains((LogLevel.Information, default(EventId), "Recording started"), logger.Entries);
        Assert.Contains((LogLevel.Information, default(EventId), "Recording stopped"), logger.Entries);
    }

    [Fact]
    public async Task TextOutput_WritesRecordingIndicatorToStderr()
    {
        var logger = new RecordingLogger<ProxyStateController>();
        var controller = CreateController(OutputFormat.Text, logger);

        var stderr = await CaptureStderrAsync(async () =>
        {
            controller.StartRecording();
            _ = await controller.StopRecordingAsync(CancellationToken.None);
        });

        Assert.Contains("Recording... ", stderr, StringComparison.Ordinal);
        Assert.Contains("○ Stopped recording", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Entries, e => e.Message.StartsWith("Recording ", StringComparison.Ordinal));
    }

    private static ProxyStateController CreateController(OutputFormat output, RecordingLogger<ProxyStateController> logger) =>
        new(new FakeProxyState(), Array.Empty<IHttpPlugin>(), new FakeHostApplicationLifetime(), new RunRecorder(),
            new FakeProxyConfiguration { Output = output }, logger);

    private static async Task<string> CaptureStderrAsync(Func<Task> action)
    {
        var originalError = Console.Error;
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        Console.SetError(writer);
        try
        {
            await action();
        }
        finally
        {
            Console.SetError(originalError);
        }
        return writer.ToString();
    }

    private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
