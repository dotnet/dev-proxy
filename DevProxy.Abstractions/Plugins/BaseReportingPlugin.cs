// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DevProxy.Abstractions.Plugins;

public abstract class BaseReportingPlugin(
    ILogger logger,
    ISet<UrlToWatch> urlsToWatch) : BasePlugin(logger, urlsToWatch)
{
    protected virtual void StoreReport(object report, ProxyEventArgsBase e) =>
        ReportStore.StoreReport(Name, report, e);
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
        configurationSection) where TConfiguration : new()
{
    protected virtual void StoreReport(object report, ProxyEventArgsBase e) =>
        ReportStore.StoreReport(Name, report, e);
}
