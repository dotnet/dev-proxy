// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Plugins.Utils;

/// <summary>
/// Builds keys for the per-request state that a plugin keeps in
/// <c>SessionData</c> between the request and response phases.
/// </summary>
static class SessionDataKey
{
    /// <summary>
    /// Returns a key that's unique to the calling plugin instance, so that
    /// several instances of the same plugin, for example from included
    /// config files, don't read or overwrite each other's state.
    /// </summary>
    internal static string ForInstance(string pluginName, string name) =>
        $"{pluginName}.{Guid.NewGuid():N}.{name}";
}
