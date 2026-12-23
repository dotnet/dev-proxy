// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;

namespace DevProxy.Abstractions.Plugins;

/// <summary>
/// Reports that plugins produced, keyed by the name of the plugin. Reporters
/// read them to write report files.
/// </summary>
public interface IReportStore
{
    /// <summary>
    /// Stores the report of the plugin, replacing its previous report.
    /// </summary>
    void Store(string pluginName, object report);

    /// <summary>
    /// Removes the report of the plugin.
    /// </summary>
    /// <returns><see langword="true"/> if the plugin had a report.</returns>
    bool Remove(string pluginName);

    /// <summary>
    /// Returns a snapshot of the stored reports.
    /// </summary>
    IReadOnlyDictionary<string, object> GetReports();
}

/// <summary>
/// Report store kept in the proxy's global data, so that it's shared with
/// plugins that read and write reports under <see cref="ProxyUtils.ReportsKey"/>.
/// </summary>
public sealed class ReportStore(Dictionary<string, object> globalData) : IReportStore
{
    private readonly Dictionary<string, object> _globalData = globalData ?? throw new ArgumentNullException(nameof(globalData));

    public void Store(string pluginName, object report)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginName);
        ArgumentNullException.ThrowIfNull(report);

        var reports = GetReportsDictionary(create: true) ??
            throw new InvalidOperationException($"Global data {ProxyUtils.ReportsKey} isn't a Dictionary<string, object>.");
        lock (reports)
        {
            reports[pluginName] = report;
        }
    }

    public bool Remove(string pluginName)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginName);

        var reports = GetReportsDictionary(create: false);
        if (reports is null)
        {
            return false;
        }
        lock (reports)
        {
            return reports.Remove(pluginName);
        }
    }

    public IReadOnlyDictionary<string, object> GetReports()
    {
        var reports = GetReportsDictionary(create: false);
        if (reports is null)
        {
            return new Dictionary<string, object>();
        }
        lock (reports)
        {
            return new Dictionary<string, object>(reports);
        }
    }

    internal static void StoreReport(string pluginName, object? report, ProxyEventArgsBase e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (report is null)
        {
            return;
        }

        new ReportStore(e.GlobalData).Store(pluginName, report);
    }

    // Returns null when the key holds a value of another type
    private Dictionary<string, object>? GetReportsDictionary(bool create)
    {
        lock (_globalData)
        {
            if (_globalData.TryGetValue(ProxyUtils.ReportsKey, out var value))
            {
                return value as Dictionary<string, object>;
            }
            if (!create)
            {
                return null;
            }
            var reports = new Dictionary<string, object>();
            _globalData.Add(ProxyUtils.ReportsKey, reports);
            return reports;
        }
    }
}
