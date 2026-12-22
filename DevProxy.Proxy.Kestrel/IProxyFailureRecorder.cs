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
    /// Records an occurrence and returns true if this is a newly tracked host and diagnostic
    /// that should be shown at error level. Implementations may limit the groups they track.
    /// </summary>
    bool RecordProxyFailure(string host, string diagnostic);
}
