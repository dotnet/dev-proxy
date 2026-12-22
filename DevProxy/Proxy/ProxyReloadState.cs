// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using System.Text.Json;

namespace DevProxy.Proxy;

internal sealed class ProxyReloadState
{
    private readonly Dictionary<PluginConfiguration, List<PluginRegistration>> _plugins = [];
    private List<ThrottlerInfo>? _throttlers;

    internal bool WasRecording { get; private set; }

    internal PluginRegistration AddPlugin(Type type, string? configFile, IConfigurationSection? configuration, IEnumerable<UrlToWatch> urls)
    {
        var key = new PluginConfiguration(type, configFile, configuration?.Path,
            JsonSerializer.Serialize(configuration?.AsEnumerable(makePathsRelative: true)
                .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)),
            JsonSerializer.Serialize(urls.Select(u => (u.Exclude ? "!" : "") + u.Url)));
        if (!_plugins.TryGetValue(key, out var registrations))
        {
            _plugins.Add(key, registrations = []);
        }
        var registration = new PluginRegistration();
        registrations.Add(registration);
        return registration;
    }

    internal void ResumeFrom(ProxyReloadState previous, IProxyState state, RunRecorder recorder)
    {
        // The previous host has drained and the new host hasn't started processing requests.
        var retained = new HashSet<PluginReloadIdentity>();
        foreach (var (key, registrations) in _plugins)
        {
            if (!previous._plugins.TryGetValue(key, out var previousRegistrations))
            {
                continue;
            }

            foreach (var (current, old) in registrations.Zip(previousRegistrations))
            {
                current.Identity = old.Identity;
                _ = retained.Add(old.Identity);
            }
        }

        bool RetainThrottler(ThrottlerInfo throttler)
        {
            // Legacy registrations lack ownership and may close over an old plugin.
            if (throttler.Owner is null || !retained.Contains(throttler.Owner))
            {
                return false;
            }
            throttler.DetachFromPlugin();
            return true;
        }

        var checks = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var identity in retained)
        {
            if (identity.RetryAfter is not { } retryAfter)
            {
                continue;
            }
            _ = retryAfter.Periods.RemoveAll(p => !RetainThrottler(p.Throttler));
            _ = retryAfter.RemovedThrottlers.RemoveAll(t => !RetainThrottler(t.Throttler));
            checks.UnionWith(retryAfter.Periods);
        }

        if (previous._throttlers is { } throttlers)
        {
            var now = DateTime.Now;
            _ = throttlers.RemoveAll(t => t.ResetTime < now || !RetainThrottler(t));
            if (throttlers.Count > 0)
            {
                state.GlobalData[RetryAfterReloadState.ThrottledRequestsKey] = throttlers;
            }
        }
        recorder.ResumeAfterReload(checks);
        // The restart loop still holds the previous handoff while this host runs.
        previous._plugins.Clear();
        previous._throttlers = null;
    }

    internal void Capture(IProxyState state, bool wasRecording)
    {
        WasRecording = wasRecording;
        if (state.GlobalData.TryGetValue(RetryAfterReloadState.ThrottledRequestsKey, out var value))
        {
            _throttlers = value as List<ThrottlerInfo>;
        }
    }

    private sealed record PluginConfiguration(Type Type, string? ConfigFile, string? Section, string Configuration, string Urls);

    internal sealed class PluginRegistration
    {
        internal PluginReloadIdentity Identity { get; set; } = new();
    }
}
