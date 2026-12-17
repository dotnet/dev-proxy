// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using System.Collections.Concurrent;

namespace DevProxy.Plugins.Mocking;

/// <summary>
/// In-process registry of identity providers simulated by <see cref="OAuthProviderMockPlugin"/>,
/// keyed by their metadata URL. Lets <see cref="AuthPlugin"/> validate tokens issued by a
/// simulated provider without fetching its metadata over the network, which isn't possible
/// because the simulated issuer only exists inside the proxy.
/// </summary>
internal static class SimulatedIdentityProviders
{
    private static readonly ConcurrentDictionary<string, OpenIdConnectConfiguration> _providers = new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string metadataUrl, OpenIdConnectConfiguration configuration) =>
        _providers[Normalize(metadataUrl)] = configuration;

    public static void Unregister(string metadataUrl, OpenIdConnectConfiguration configuration) =>
        _ = _providers.TryRemove(new KeyValuePair<string, OpenIdConnectConfiguration>(Normalize(metadataUrl), configuration));

    public static OpenIdConnectConfiguration? Get(string metadataUrl) =>
        _providers.TryGetValue(Normalize(metadataUrl), out var configuration) ? configuration : null;

    private static string Normalize(string metadataUrl) => metadataUrl.TrimEnd('/');
}
