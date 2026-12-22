// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Abstractions.Plugins;

/// <summary>
/// Throttling that plugins applied to requests. Plugins that throttle
/// requests, like error and rate-limiting plugins, register it here, so that
/// RetryAfterPlugin can check that clients wait for the Retry-After period.
/// </summary>
public interface IThrottlingRegistry
{
    /// <summary>
    /// Registers throttling that the plugin applied.
    /// </summary>
    void Register(ThrottlerInfo throttler);

    /// <summary>
    /// Removes the throttling, for example after its throttling window reset.
    /// </summary>
    /// <returns><see langword="true"/> if the throttling was registered.</returns>
    bool Remove(ThrottlerInfo throttler);

    /// <summary>
    /// Returns a snapshot of the registered throttling.
    /// </summary>
    IReadOnlyList<ThrottlerInfo> GetThrottlers();
}

/// <summary>
/// Throttling registry stored in the proxy's global data, so that it's shared
/// with plugins that register throttling under <see cref="GlobalDataKey"/>.
/// </summary>
public sealed class ThrottlingRegistry(Dictionary<string, object> globalData) : IThrottlingRegistry
{
    /// <summary>
    /// Global data key under which the registered throttling is stored as
    /// <c>List&lt;ThrottlerInfo&gt;</c>.
    /// </summary>
    public static readonly string GlobalDataKey = "ThrottledRequests";

    private readonly Dictionary<string, object> _globalData = globalData ?? throw new ArgumentNullException(nameof(globalData));

    public void Register(ThrottlerInfo throttler)
    {
        ArgumentNullException.ThrowIfNull(throttler);

        var throttlers = GetList(create: true);
        if (throttlers is null)
        {
            return;
        }
        lock (throttlers)
        {
            throttlers.Add(throttler);
        }
    }

    public bool Remove(ThrottlerInfo throttler)
    {
        ArgumentNullException.ThrowIfNull(throttler);

        var throttlers = GetList(create: false);
        if (throttlers is null)
        {
            return false;
        }
        lock (throttlers)
        {
            return throttlers.Remove(throttler);
        }
    }

    public IReadOnlyList<ThrottlerInfo> GetThrottlers()
    {
        var throttlers = GetList(create: false);
        if (throttlers is null)
        {
            return [];
        }
        lock (throttlers)
        {
            return [.. throttlers];
        }
    }

    // Returns null when the key holds a value of another type, which plugins
    // ignore, like they did before the registry
    private List<ThrottlerInfo>? GetList(bool create)
    {
        lock (_globalData)
        {
            if (_globalData.TryGetValue(GlobalDataKey, out var value))
            {
                return value as List<ThrottlerInfo>;
            }
            if (!create)
            {
                return null;
            }
            var throttlers = new List<ThrottlerInfo>();
            _globalData.Add(GlobalDataKey, throttlers);
            return throttlers;
        }
    }
}
