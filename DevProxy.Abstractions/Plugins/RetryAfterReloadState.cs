// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("DevProxy")]
[assembly: InternalsVisibleTo("DevProxy.Plugins")]

namespace DevProxy.Abstractions.Plugins;

internal sealed class PluginReloadIdentity
{
    internal static readonly ConditionalWeakTable<IPlugin, PluginReloadIdentity> Instances = new();

    private RetryAfterReloadState? _retryAfter;

    internal RetryAfterReloadState GetRetryAfterState() => LazyInitializer.EnsureInitialized(ref _retryAfter);

    internal RetryAfterReloadState? RetryAfter => _retryAfter;
}

internal sealed class RetryAfterReloadState
{
    internal static readonly string ThrottledRequestsKey = ThrottlingRegistry.GlobalDataKey;

    internal List<RetryAfterPeriod> Periods { get; } = [];
    // A delayed response may still announce a throttler removed after its reset.
    internal List<(ThrottlerInfo Throttler, DateTime RemovedAt)> RemovedThrottlers { get; } = [];
    internal Lock Sync { get; } = new();
}

// Time between delivery of a Retry-After response and when it told the client to retry.
internal sealed class RetryAfterPeriod(ThrottlerInfo throttler, DateTime deliveredAt, DateTime deadline)
{
    private long _deadlineTicks = deadline.Ticks;

    internal ThrottlerInfo Throttler { get; } = throttler;
    internal DateTime DeliveredAt { get; } = deliveredAt;
    internal DateTime Deadline => new(Interlocked.Read(ref _deadlineTicks), DateTimeKind.Utc);
    internal volatile bool Violated;

    internal void ExtendDeadline(DateTime deadline)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref _deadlineTicks);
            if (deadline.Ticks <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _deadlineTicks, deadline.Ticks, current) != current);
    }
}
