// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy.Http;

namespace DevProxy.Abstractions.Plugins;

public class ThrottlerInfo(string throttlingKey, Func<IHttpRequest, string, ThrottlingInfo> shouldThrottle, DateTime resetTime)
{
    /// <summary>
    /// Time when the throttling window will be reset
    /// </summary>
    public DateTime ResetTime { get; set; } = resetTime;
    /// <summary>
    /// Function responsible for matching the request to the throttling key.
    /// Takes as arguments:
    /// - intercepted request
    /// - the throttling key
    /// Returns an instance of ThrottlingInfo that contains information
    /// whether the request should be throttled or not.
    /// </summary>
    public Func<IHttpRequest, string, ThrottlingInfo> ShouldThrottle { get; private set; } = shouldThrottle ?? throw new ArgumentNullException(nameof(shouldThrottle));
    /// <summary>
    /// Throttling key used to identify which requests should be throttled.
    /// Can be set to a hostname, full URL or a custom string value, that
    /// represents for example a portion of the API
    /// </summary>
    public string ThrottlingKey { get; private set; } = throttlingKey ?? throw new ArgumentNullException(nameof(throttlingKey));
    /// <summary>
    /// Optional function that returns whether the request matches the
    /// throttling key, regardless of whether the throttling window already
    /// reset. Takes the same arguments as <see cref="ShouldThrottle"/>.
    /// When not set, a request matches when <see cref="ShouldThrottle"/>
    /// returns a positive number of seconds.
    /// </summary>
    public Func<IHttpRequest, string, bool>? MatchesRequest { get; init; }

    internal PluginReloadIdentity? Owner { get; set; }

    // A generation-independent callback for registrations whose live callback uses plugin state.
    internal Func<IHttpRequest, string, ThrottlingInfo>? ReloadCallback { private get; set; }

    internal void DetachFromPlugin()
    {
        if (ReloadCallback is not null)
        {
            ShouldThrottle = ReloadCallback;
            ReloadCallback = null;
        }
    }
}

public class ThrottlingInfo(int throttleForSeconds, string retryAfterHeaderName)
{
    public string RetryAfterHeaderName { get; set; } = retryAfterHeaderName ?? throw new ArgumentNullException(nameof(retryAfterHeaderName));
    public int ThrottleForSeconds { get; set; } = throttleForSeconds;
}
