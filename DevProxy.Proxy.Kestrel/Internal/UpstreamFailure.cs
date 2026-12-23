// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Net.Sockets;

namespace DevProxy.Proxy.Kestrel.Internal;

/// <summary>
/// Decides how an exception thrown while forwarding a request to the origin should be
/// surfaced to the client. The key subtlety is that an <see cref="HttpClient"/> request
/// timeout throws <see cref="TaskCanceledException"/> — which derives from
/// <see cref="OperationCanceledException"/>, the same type a genuine client-driven
/// cancellation produces. They are told apart by whether the connection's own token was
/// cancelled: if it was, the client went away (silent teardown); if it was not, the
/// origin timed out and the client deserves a gateway error.
///
/// <code>
///   forward throws
///        │
///        ├─ OperationCanceledException ──┬─ client token cancelled ─► null (silent teardown)
///        │                               └─ token NOT cancelled ─────► 504 Gateway Timeout
///        │
///        └─ anything else (TLS failure, ─────────────────────────────► 502 Bad Gateway
///           DNS, connection refused, …)
/// </code>
/// </summary>
internal static class UpstreamFailure
{
    private const string NameResolutionDiagnostic =
        "Could not resolve the upstream host. Check the hostname and DNS settings.";
    private const string ConnectionDiagnostic =
        "Could not connect to the upstream host. Check that the service is running and reachable.";

    public const string ProxyAuthenticationDiagnostic =
        "The upstream proxy rejected Dev Proxy's credentials. Check the credentials in the HTTP_PROXY variable Dev Proxy started with.";

    // SocketsHttpHandler reports only HostNotFound and TryAgain as NameResolutionError, so other
    // lookup failures (NoData, NoRecovery) arrive as ConnectionError. Check the socket error
    // first so they still get the DNS guidance.
    public static string? GetConnectivityDiagnostic(Exception exception) => exception switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => NameResolutionDiagnostic,
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError, InnerException: SocketException socketException } =>
            GetConnectivityDiagnostic(socketException),
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => ConnectionDiagnostic,
        SocketException socketException => GetConnectivityDiagnostic(socketException),
        _ => null
    };

    private static string GetConnectivityDiagnostic(SocketException exception) =>
        exception.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.NoRecovery or SocketError.TryAgain
            ? NameResolutionDiagnostic
            : ConnectionDiagnostic;

    /// <summary>
    /// Maps a forward exception to the status/message the client should see, or
    /// <see langword="null"/> when it is a genuine client cancellation that should be
    /// treated as a silent connection teardown (no response written).
    /// </summary>
    public static (HttpStatusCode Status, string Message)? Classify(Exception exception, bool clientCancelled)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is OperationCanceledException)
        {
            return clientCancelled
                ? null
                : (HttpStatusCode.GatewayTimeout, "Upstream request timed out");
        }

        return (HttpStatusCode.BadGateway, "Upstream request failed");
    }
}
