// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Abstractions.Proxy;

/// <summary>
/// Collects the evidence for the run verdict: how much traffic Dev Proxy
/// watched, which faults it injected and which checks plugins evaluated.
/// The verdict is derived from this evidence, not from log severity.
/// </summary>
public interface IRunRecorder
{
    /// <summary>
    /// Records a request that matched the URLs to watch.
    /// </summary>
    void RecordWatchedRequest();

    /// <summary>
    /// Records a fault that a plugin injected on purpose, such as an error
    /// response, throttling or latency.
    /// </summary>
    void RecordFault(string pluginName);

    /// <summary>
    /// Records that a plugin evaluated an applicable expectation and the
    /// client met it.
    /// </summary>
    void RecordCheck(string pluginName);

    /// <summary>
    /// Records that a plugin evaluated an applicable expectation and the
    /// client didn't meet it.
    /// </summary>
    void RecordViolation(string pluginName);
}
