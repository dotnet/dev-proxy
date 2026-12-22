// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace DevProxy.Abstractions.Proxy;

/// <summary>
/// Collects the evidence for the run verdict: how much traffic Dev Proxy
/// watched, which faults it injected and which checks plugins evaluated.
/// The verdict is derived from this evidence, not from log severity.
/// </summary>
/// <remarks>
/// Dev Proxy also records faults and violations from the request logs that
/// plugins write: a log with a <see cref="RequestLogEvent"/> of kind
/// <see cref="RequestLogEventKind.Fault"/> or
/// <see cref="RequestLogEventKind.Violation"/>, or, for a log without
/// structured data, a log with <see cref="MessageType.Chaos"/> or
/// <see cref="MessageType.Violation"/>. When a plugin calls
/// <see cref="RecordFault"/> or <see cref="RecordViolation"/> while Dev Proxy
/// handles a request, the explicit call replaces the faults or violations,
/// respectively, that Dev Proxy derived from that plugin's logs for the same
/// request.
/// </remarks>
public interface IRunRecorder
{
    /// <summary>
    /// Records a request that matched the URLs to watch.
    /// </summary>
    void RecordWatchedRequest();

    /// <summary>
    /// Records a fault that a plugin injected on purpose, such as an error
    /// response, throttling or latency. Prefer logging the fault with a
    /// <see cref="RequestLogEvent"/>, which records it automatically.
    /// </summary>
    /// <param name="pluginName">Name of the plugin that injected the fault.</param>
    /// <param name="finding">Short, stable description of the fault, such as <c>429 TooManyRequests</c>. Faults with the same plugin and finding are reported together. Don't include request-specific values, such as URLs or IDs.</param>
    /// <param name="url">URL of the affected request, or <see langword="null"/> when the fault doesn't apply to an HTTP request. The first URL is reported as an example, without its query string.</param>
    void RecordFault(string pluginName, string finding, string? url);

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
    /// <param name="monitoredFrom">UTC time from which requests can violate the expectation, such as when the client received the throttling response.</param>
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
    /// Marks the asynchronous flow that handles a watched request, from when
    /// Dev Proxy receives it until plugins processed its response. Faults and
    /// violations derived from the request logs that plugins write in this
    /// flow are recorded when the returned object is disposed, so that
    /// explicit <see cref="RecordFault"/> and <see cref="RecordViolation"/>
    /// calls for the same request take precedence over them. Disposing the
    /// returned object more than once has no effect.
    /// </summary>
    IDisposable BeginRequest() => NoOpScope.Instance;

    private sealed class NoOpScope : IDisposable
    {
        public static readonly NoOpScope Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Records that a plugin evaluated an applicable expectation and the
    /// client didn't meet it. When <paramref name="expectation"/> was
    /// registered with <see cref="ExpectCheck"/>, it no longer counts as a
    /// passed check, also when it was already counted as passed because the
    /// request was checked after the deadline. Violations that don't resolve
    /// an expectation are recorded automatically when the plugin logs them
    /// with a <see cref="RequestLogEvent"/>.
    /// </summary>
    /// <param name="pluginName">Name of the plugin that evaluated the expectation.</param>
    /// <param name="finding">Short, stable description of the violation, such as <c>retried before Retry-After</c>. Violations with the same plugin and finding are reported together. Don't include request-specific values, such as URLs or IDs.</param>
    /// <param name="url">URL of the request that violated the expectation, or <see langword="null"/> when it isn't an HTTP request. The first URL is reported as an example, without its query string.</param>
    /// <param name="expectation">Object that identifies the expectation registered with <see cref="ExpectCheck"/>, if any.</param>
    void RecordViolation(string pluginName, string finding, string? url, object? expectation = null);
}
