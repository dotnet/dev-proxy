// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevProxy.Abstractions.Proxy;

/// <summary>
/// Kinds of <see cref="RequestLogEvent"/>.
/// </summary>
public static class RequestLogEventKind
{
    /// <summary>
    /// A fault that a plugin injected on purpose, such as an error response,
    /// throttling or latency. Counts as an injected fault in the run summary.
    /// </summary>
    public const string Fault = "fault";
    /// <summary>
    /// An expectation that the client didn't meet. Counts as a violation in
    /// the run summary.
    /// </summary>
    public const string Violation = "violation";
    /// <summary>
    /// Something that a plugin did or noticed that doesn't affect the run
    /// summary.
    /// </summary>
    public const string Info = "info";
}

/// <summary>
/// Describes what a plugin did to a request. Stored as JSON in
/// <see cref="RequestLog.Data"/>, so that Dev Proxy and other plugins don't
/// need to parse the log message.
/// </summary>
public sealed class RequestLogEvent
{
    /// <summary>
    /// What happened, for example <see cref="RequestLogEventKind.Fault"/>.
    /// Kinds that Dev Proxy doesn't know don't affect the run summary.
    /// </summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>
    /// Short, stable description of what happened, such as
    /// <c>429 TooManyRequests</c>. Faults and violations with the same plugin
    /// and finding are reported together, and count once per request. Don't
    /// include request-specific values, such as URLs or IDs. When not set,
    /// the run summary uses the log message.
    /// </summary>
    [JsonPropertyName("finding")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Finding { get; init; }

    public static RequestLogEvent CreateFault(string finding) =>
        new() { Kind = RequestLogEventKind.Fault, Finding = finding };

    public static RequestLogEvent CreateViolation(string finding) =>
        new() { Kind = RequestLogEventKind.Violation, Finding = finding };

    public static RequestLogEvent CreateInfo() =>
        new() { Kind = RequestLogEventKind.Info };

    public JsonElement ToJsonElement() => JsonSerializer.SerializeToElement(this);

    /// <summary>
    /// Reads an event from the structured data of a request log.
    /// </summary>
    /// <returns><see langword="false"/> when <paramref name="data"/> isn't an object with a string <c>kind</c> property.</returns>
    public static bool TryParse(JsonElement data, [NotNullWhen(true)] out RequestLogEvent? requestLogEvent)
    {
        requestLogEvent = null;
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("kind", out var kind) ||
            kind.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        requestLogEvent = new()
        {
            Kind = kind.GetString()!,
            Finding = data.TryGetProperty("finding", out var finding) && finding.ValueKind == JsonValueKind.String
                ? finding.GetString()
                : null
        };
        return true;
    }
}
