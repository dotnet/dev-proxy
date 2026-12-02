// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy;

namespace DevProxy.Proxy;

/// <summary>
/// An <see cref="ISystemProxyManager"/> that reports whether enabling the system proxy
/// succeeded.
/// </summary>
internal interface IConfirmingSystemProxyManager : ISystemProxyManager
{
    /// <summary>
    /// Registers Dev Proxy as the system proxy. Returns false when the settings may not
    /// have been applied.
    /// </summary>
    bool TryEnable(string? ipAddress, int port);

    /// <summary>
    /// Removes Dev Proxy as the system proxy. Returns false when the settings may not
    /// have been removed.
    /// </summary>
    bool TryDisable();

    /// <summary>
    /// Whether this process still owns the system proxy registration it made.
    /// </summary>
    SystemProxyOwnership Ownership { get; }
}

internal enum SystemProxyOwnership
{
    /// <summary>This process owns the registration or hasn't registered.</summary>
    Owned,
    /// <summary>
    /// The registration was released, for example by <c>system-proxy reset</c>, or its
    /// owner exited without restoring the settings.
    /// </summary>
    Released,
    /// <summary>Another running process took over the registration.</summary>
    TakenOver,
}

/// <summary>
/// Keeps the system proxy registered across in-process hot-reload restarts.
///
/// <para>
/// Created once per process, outside the restart loop. Each host run wraps its
/// <see cref="ISystemProxyManager"/> with <see cref="Track"/>, so:
/// </para>
/// <list type="bullet">
///   <item>stopping the host for a restart keeps the system proxy registered,</item>
///   <item>the next run skips re-registering when the endpoint is unchanged and was
///         applied successfully, and otherwise applies it (without turning the proxy
///         off first),</item>
///   <item>a restarted run that no longer uses the system proxy releases it once it
///         has started (<see cref="ReleaseUnclaimed"/>),</item>
///   <item>until the next run binds, its HTTP requests skip the kept registration
///         (<see cref="RetainedSystemProxyBypass"/>),</item>
///   <item>the process releases anything still registered after the restart loop ends
///         (<see cref="Release"/>), for example when a restart fails.</item>
/// </list>
/// <para>
/// Known limitations:
/// </para>
/// <list type="bullet">
///   <item>The bypass only covers DI-created <see cref="HttpClient"/>s. Clients with their
///         own transport, such as Azure.Identity token requests (for example, from the
///         API Center plugins), still use the OS proxy and can reach the stopped listener
///         until the new run binds.</item>
///   <item>When removing the registration fails, the session keeps it and retries in
///         <see cref="Release"/>. Until then, <see cref="HasRegistration"/> keeps the
///         instance state marked as the system proxy so <c>stop --force</c> and orphan
///         recovery can still clean it up.</item>
///   <item>When applying a changed endpoint fails, the OS can keep pointing at the
///         previous run's stopped endpoint until a later run applies it or the process
///         exits. The bypass keeps covering that endpoint in the meantime.</item>
/// </list>
/// </summary>
internal sealed class SystemProxySession(Func<bool> isRestarting)
{
    private readonly Lock _lock = new();
    private IConfirmingSystemProxyManager? _currentManager;
    // Endpoint confirmed as applied; null when not registered or when the last attempt failed.
    private string? _appliedEndpoint;
    // Endpoints the system proxy may point to: the last confirmed endpoint plus any
    // attempted since, because a failed attempt can leave the OS on the previous one.
    // Empty when Dev Proxy isn't registered.
    private readonly HashSet<string> _registeredEndpoints = new(StringComparer.Ordinal);
    private bool _claimedInCurrentRun;
    private bool _yieldedToOtherOwner;

    public SystemProxySession() : this(() => ConfigFileWatcher.IsRestarting)
    {
    }

    /// <summary>
    /// The endpoint (host:port) the system proxy was confirmed to point to, or null.
    /// </summary>
    public string? AppliedEndpoint
    {
        get
        {
            lock (_lock)
            {
                return _appliedEndpoint;
            }
        }
    }

    /// <summary>
    /// Returns true when the system proxy may still point to Dev Proxy, including a
    /// registration kept because removing it failed.
    /// </summary>
    public bool HasRegistration
    {
        get
        {
            lock (_lock)
            {
                return _registeredEndpoints.Count > 0;
            }
        }
    }

    /// <summary>
    /// Returns true when a restarted run skipped registering because another running
    /// process took over the system proxy, so this instance isn't the system proxy.
    /// </summary>
    public bool YieldedToOtherOwner
    {
        get
        {
            lock (_lock)
            {
                return _yieldedToOtherOwner;
            }
        }
    }

    /// <summary>
    /// Returns true when <paramref name="proxy"/> is a system proxy registration kept from
    /// a previous run that the current run hasn't bound yet, so nothing listens there.
    /// </summary>
    public bool IsRetainedUnboundEndpoint(Uri proxy)
    {
        ArgumentNullException.ThrowIfNull(proxy);

        lock (_lock)
        {
            if (_claimedInCurrentRun)
            {
                return false;
            }

            // Compare as URIs so different spellings of the same address match
            // (for example, an expanded IPv6 address and its compressed form).
            return _registeredEndpoints.Any(endpoint =>
                Uri.TryCreate($"http://{endpoint}", UriKind.Absolute, out var registered) &&
                string.Equals(registered.Host, proxy.Host, StringComparison.OrdinalIgnoreCase) &&
                registered.Port == proxy.Port);
        }
    }

    /// <summary>
    /// Marks the start of a host run. Call before each run of the restart loop.
    /// </summary>
    public void BeginRun()
    {
        lock (_lock)
        {
            _claimedInCurrentRun = false;
        }
    }

    /// <summary>
    /// Wraps the manager of the current host run so its calls go through this session.
    /// </summary>
    public ISystemProxyManager Track(IConfirmingSystemProxyManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);

        lock (_lock)
        {
            _currentManager = manager;
        }
        return new TrackedSystemProxyManager(this, manager);
    }

    /// <summary>
    /// Releases a system proxy registration kept from a previous run when the current
    /// run started without registering the system proxy (for example, after a reload set
    /// <c>asSystemProxy</c> to false). Call once the proxy engine has started.
    /// </summary>
    public void ReleaseUnclaimed()
    {
        lock (_lock)
        {
            if (_registeredEndpoints.Count == 0 || _claimedInCurrentRun || _currentManager is null)
            {
                return;
            }

            _ = TryRelease(_currentManager);
        }
    }

    /// <summary>
    /// Releases the system proxy if it's still registered. Call after the restart loop
    /// ends, when the host that registered it has already been disposed. Returns false
    /// when the system proxy may still point to Dev Proxy.
    /// </summary>
    public bool Release(IConfirmingSystemProxyManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);

        lock (_lock)
        {
            return _registeredEndpoints.Count == 0 || TryRelease(manager);
        }
    }

    // Forgets the registration only once removing it succeeded, so a failed attempt
    // keeps it for a later retry and for cleanup by other processes.
    private bool TryRelease(IConfirmingSystemProxyManager manager)
    {
        if (!manager.TryDisable())
        {
            return false;
        }

        _appliedEndpoint = null;
        _registeredEndpoints.Clear();
        return true;
    }

    private void Enable(IConfirmingSystemProxyManager manager, string? ipAddress, int port)
    {
        var endpoint = SystemProxyAddress.ToHostPort(ipAddress, port);
        lock (_lock)
        {
            _claimedInCurrentRun = true;
            var ownership = manager.Ownership;
            // A reload must not take the system proxy back from another running
            // instance, so leave its settings alone and stop reporting this instance
            // as the system proxy.
            _yieldedToOtherOwner = ownership == SystemProxyOwnership.TakenOver;
            if (_yieldedToOtherOwner)
            {
                _appliedEndpoint = null;
                _registeredEndpoints.Clear();
                return;
            }

            // After a reset, register again like a regular start.
            if (string.Equals(_appliedEndpoint, endpoint, StringComparison.Ordinal) &&
                ownership == SystemProxyOwnership.Owned)
            {
                return;
            }

            _ = _registeredEndpoints.Add(endpoint);
            if (manager.TryEnable(ipAddress, port))
            {
                _registeredEndpoints.Clear();
                _ = _registeredEndpoints.Add(endpoint);
                _appliedEndpoint = endpoint;
            }
            else
            {
                _appliedEndpoint = null;
            }
        }
    }

    private void Disable(IConfirmingSystemProxyManager manager)
    {
        lock (_lock)
        {
            if (_registeredEndpoints.Count > 0 && isRestarting())
            {
                // The listener is stopping, so requests made during shutdown, such as
                // report flushes, must bypass the kept registration.
                _claimedInCurrentRun = false;
                return;
            }

            _ = TryRelease(manager);
        }
    }

    private sealed class TrackedSystemProxyManager(SystemProxySession session, IConfirmingSystemProxyManager manager) : ISystemProxyManager
    {
        public void Enable(string? ipAddress, int port) => session.Enable(manager, ipAddress, port);

        public void Disable() => session.Disable(manager);
    }
}
