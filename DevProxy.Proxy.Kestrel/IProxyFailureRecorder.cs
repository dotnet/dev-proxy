// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Proxy.Kestrel;

/// <summary>
/// Optional capability of the run recorder for failures reported by the proxy engine,
/// independently of plugin faults and checks.
/// </summary>
public interface IProxyFailureRecorder
{
    /// <summary>
    /// Records an occurrence and returns true only for the first occurrence of this
    /// diagnostic for the host during the run.
    /// </summary>
    bool RecordProxyFailure(string host, string diagnostic);
}
