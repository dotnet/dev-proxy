// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Proxy;

// Remember each listener's bound port only while it is configured as 0.
sealed class HotReloadPorts
{
    public int? ProxyPort { get; set; }
    public int? ApiPort { get; set; }
}
