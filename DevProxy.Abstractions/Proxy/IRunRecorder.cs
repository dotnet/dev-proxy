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
    /// Registers an expectation that the client meets by not doing something
    /// between <paramref name="monitoredFrom"/> and a deadline, such as
    /// waiting for the Retry-After period. Once the deadline passes and
    /// plugins checked every request that arrived in that interval, the
    /// expectation counts as a passed check, also when the client sends no
    /// further requests. Registering the same expectation again has no effect.
    /// </summary>
    /// <param name="pluginName">Name of the plugin that evaluates the expectation.</param>
    /// <param name="expectation">Object that identifies the expectation.</param>
    /// <param name="monitoredFrom">Local time from which requests can violate the expectation, such as when the client received the throttling response.</param>
    /// <param name="deadline">Returns the UTC time when the expectation is met. Evaluated each time Dev Proxy computes the verdict.</param>
    void ExpectCheck(string pluginName, object expectation, DateTime monitoredFrom, Func<DateTime> deadline);

    /// <summary>
    /// Marks a watched request that plugins are still checking. Expectations
    /// whose monitored interval includes when the request arrived stay pending
    /// until the returned object is disposed, so that a request that a plugin
    /// delayed, for example to simulate latency, is checked before the
    /// expectation counts as passed.
    /// </summary>
    /// <param name="requestReceivedAt">UTC time when Dev Proxy received the request.</param>
    IDisposable BeginRequestChecks(DateTime requestReceivedAt);

    /// <summary>
    /// Records that a plugin evaluated an applicable expectation and the
    /// client didn't meet it. When <paramref name="expectation"/> was
    /// registered with <see cref="ExpectCheck"/>, it no longer counts as a
    /// passed check, also when it was already counted as passed because the
    /// request was checked after the deadline.
    /// </summary>
    void RecordViolation(string pluginName, object? expectation = null);
}
