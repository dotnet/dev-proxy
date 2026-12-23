// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;

namespace DevProxy.Abstractions.Plugins;

/// <summary>
/// Builds the keys that identify which requests throttling applies to.
/// Keys are based on the original URL of the request, so that they don't
/// change when a plugin routes the request elsewhere.
/// </summary>
public static class ThrottleKeys
{
    /// <summary>
    /// Throttles requests per host.
    /// </summary>
    public static string ForHost(IHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new Uri(request.OriginalUrl).Host;
    }

    /// <summary>
    /// Throttles Microsoft Graph requests per workload, like <c>users</c>,
    /// and other requests per host.
    /// </summary>
    public static string ForGraphWorkloadOrHost(IHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var uri = new Uri(request.OriginalUrl);
        return ProxyUtils.IsGraphUrl(uri) ? ForGraphWorkload(uri) : uri.Host;
    }

    /// <summary>
    /// Throttles Microsoft Graph requests per workload, like <c>users</c>.
    /// </summary>
    public static string ForGraphWorkload(IHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ForGraphWorkload(new Uri(request.OriginalUrl));
    }

    /// <summary>
    /// Throttles Microsoft Graph requests per workload, like <c>users</c>.
    /// Returns the host for URLs without a workload.
    /// </summary>
    public static string ForGraphWorkload(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (uri.Segments.Length < 3)
        {
            return uri.Host;
        }

        // first segment is /
        // second segment is Graph version (v1.0, beta)
        // third segment is the workload (users, groups, etc.)
        // segment can end with / if there are other segments following
        return uri.Segments[2].Trim('/');
    }
}
