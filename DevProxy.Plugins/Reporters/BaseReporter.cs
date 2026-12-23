// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Logging;

namespace DevProxy.Plugins.Reporters;

public abstract class BaseReporter : BasePlugin
{
    private readonly IProxyConfiguration? _proxyConfiguration;

    protected BaseReporter(ILogger logger, ISet<UrlToWatch> urlsToWatch) : base(logger, urlsToWatch)
    {
    }

    protected BaseReporter(
        ILogger logger,
        ISet<UrlToWatch> urlsToWatch,
        IProxyConfiguration proxyConfiguration) : base(logger, urlsToWatch)
    {
        _proxyConfiguration = proxyConfiguration;
    }

    public abstract string FileExtension { get; }

    public override async Task AfterRecordingStopAsync(RecordingArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(AfterRecordingStopAsync));

        ArgumentNullException.ThrowIfNull(e);

        await base.AfterRecordingStopAsync(e, cancellationToken);

        if (!e.GlobalData.TryGetValue(ProxyUtils.ReportsKey, out var value) ||
            value is not Dictionary<string, object> reports ||
            reports.Count == 0)
        {
            Logger.LogDebug("No reports found");
            return;
        }

        foreach (var report in reports)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Logger.LogDebug("Transforming report {ReportKey}...", report.Key);

            var reportContents = GetReport(report);

            if (string.IsNullOrEmpty(reportContents))
            {
                Logger.LogDebug("Report {ReportKey} is empty, ignore", report.Key);
                continue;
            }

            if (!string.IsNullOrEmpty(ReportsFolder))
            {
                _ = Directory.CreateDirectory(ReportsFolder);
            }
            await using var file = CreateReportFile($"{report.Key}_{Name}");
            Logger.LogInformation("Writing report {ReportKey} to {FileName}...", report.Key, file.Name);
            await using (var writer = new StreamWriter(file, leaveOpen: true))
            {
                await writer.WriteAsync(reportContents.AsMemory(), cancellationToken);
            }
            e.ReportFiles.Add(Path.GetFullPath(file.Name));
        }

        Logger.LogTrace("Left {Name}", nameof(AfterRecordingStopAsync));
    }

    protected abstract string? GetReport(KeyValuePair<string, object> report);

    private FileStream CreateReportFile(string stem)
    {
        var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        for (var attempt = 0; ; attempt++)
        {
            var suffix = attempt switch
            {
                0 => "",
                1 => $"_{timestamp}",
                _ => FormattableString.Invariant($"_{timestamp}_{attempt}")
            };
            var path = GetReportFilePath($"{stem}{suffix}{FileExtension}");
            try
            {
                return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 4096, useAsync: true);
            }
            catch (IOException) when (File.Exists(path))
            {
                // A recording may finish more than once in the same second across reloads.
            }
        }
    }

    /// <summary>
    /// Folder where reports are written. When null or empty, reports are written
    /// to the current working directory.
    /// </summary>
    protected string? ReportsFolder => (_proxyConfiguration as IReportsProxyConfiguration)?.ReportsFolder;

    protected string GetReportFilePath(string fileName) =>
        string.IsNullOrEmpty(ReportsFolder) ? fileName : Path.Combine(ReportsFolder, fileName);
}