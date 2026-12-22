// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Net;

namespace DevProxy.Proxy.Kestrel.Internal;

/// <summary>
/// Wraps the outbound proxy to remember every proxy address with user info that it hands
/// to the runtime, so errors that echo that address (for example, a rejected CONNECT) can
/// be logged without the credentials.
/// </summary>
internal sealed class ProxyErrorRedactor(IWebProxy proxy) : IWebProxy
{
    private const string Redacted = "***";
    private readonly ConcurrentDictionary<string, string> _replacements = new(StringComparer.Ordinal);

    public ICredentials? Credentials
    {
        get => proxy.Credentials;
        set => proxy.Credentials = value;
    }

    public Uri? GetProxy(Uri destination)
    {
        var address = proxy.GetProxy(destination);
        if (address is not null && address.IsAbsoluteUri && address.UserInfo.Length > 0)
        {
            Remember(address);
        }
        return address;
    }

    public bool IsBypassed(Uri host) => proxy.IsBypassed(host);

    public Exception Redact(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (_replacements.IsEmpty)
        {
            return exception;
        }

        var text = exception.ToString();
        var redactedText = Replace(text);
        return ReferenceEquals(text, redactedText)
            ? exception
            : new RedactedException(Replace(exception.Message), redactedText, ReplaceOptional(exception.StackTrace));
    }

    private void Remember(Uri address)
    {
        var safe = new UriBuilder(address) { UserName = Redacted, Password = "" }.Uri;
        foreach (var form in new[] { address.OriginalString, address.ToString(), address.AbsoluteUri })
        {
            _ = _replacements.TryAdd(form, safe.ToString());
        }

        foreach (var format in new[] { UriFormat.UriEscaped, UriFormat.SafeUnescaped, UriFormat.Unescaped })
        {
            _ = _replacements.TryAdd(address.GetComponents(UriComponents.UserInfo, format), Redacted);
        }
        _ = _replacements.TryAdd(address.UserInfo, Redacted);
    }

    private string Replace(string text)
    {
        var result = text;
        // Longest first so full addresses are replaced before the user info they contain.
        foreach (var (secret, replacement) in _replacements.OrderByDescending(pair => pair.Key.Length))
        {
            if (secret.Length > 0)
            {
                result = result.Replace(secret, replacement, StringComparison.Ordinal);
            }
        }
        return string.Equals(result, text, StringComparison.Ordinal) ? text : result;
    }

    private string? ReplaceOptional(string? text) => text is null ? null : Replace(text);

#pragma warning disable CA1032, CA1064 // Only handed to loggers; never thrown or caught.
    private sealed class RedactedException(string message, string text, string? stackTrace) : Exception(message)
    {
        public override string? StackTrace => stackTrace;

        public override string ToString() => text;
    }
#pragma warning restore CA1032, CA1064
}
