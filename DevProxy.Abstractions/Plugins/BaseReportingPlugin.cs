// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DevProxy.Abstractions.Plugins;

/// <summary>
/// Lets Dev Proxy give each instance of a reporting plugin its own report key,
/// so that several instances of the same plugin don't overwrite each other's reports.
/// </summary>
internal interface IReportKeyAssignable
{
    void AssignReportKey(string reportKey);
}

public abstract class BaseReportingPlugin(
    ILogger logger,
    ISet<UrlToWatch> urlsToWatch) : BasePlugin(logger, urlsToWatch), IReportKeyAssignable
{
    private string? _reportKey;

    /// <summary>
    /// Key under which this instance stores its report. Equals <see cref="BasePlugin.Name"/>
    /// unless the plugin is used more than once.
    /// </summary>
    protected string ReportKey => _reportKey ?? Name;

    void IReportKeyAssignable.AssignReportKey(string reportKey) => _reportKey = reportKey;

    protected virtual void StoreReport(object report, ProxyEventArgsBase e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (report is null)
        {
            return;
        }

        ((Dictionary<string, object>)e.GlobalData[ProxyUtils.ReportsKey])[ReportKey] = report;
    }
}

public abstract class BaseReportingPlugin<TConfiguration>(
    HttpClient httpClient,
    ILogger logger,
    ISet<UrlToWatch> urlsToWatch,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection configurationSection) :
    BasePlugin<TConfiguration>(
        httpClient,
        logger,
        urlsToWatch,
        proxyConfiguration,
        configurationSection), IReportKeyAssignable where TConfiguration : new()
{
    private string? _reportKey;

    /// <summary>
    /// Key under which this instance stores its report. Equals <see cref="BasePlugin.Name"/>
    /// unless the plugin is used more than once.
    /// </summary>
    protected string ReportKey => _reportKey ?? Name;

    void IReportKeyAssignable.AssignReportKey(string reportKey) => _reportKey = reportKey;

    protected virtual void StoreReport(object report, ProxyEventArgsBase e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (report is null)
        {
            return;
        }

        ((Dictionary<string, object>)e.GlobalData[ProxyUtils.ReportsKey])[ReportKey] = report;
    }
}
