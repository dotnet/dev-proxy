// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using System.CommandLine;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevProxy.Abstractions.Proxy;

public class ProxyEventArgsBase
{
    public Dictionary<string, object> SessionData { get; init; } = [];
    public Dictionary<string, object> GlobalData { get; init; } = [];
}

public class ProxyHttpEventArgsBase(IProxySession proxySession) : ProxyEventArgsBase
{
    public IProxySession ProxySession { get; } = proxySession ??
        throw new ArgumentNullException(nameof(proxySession));

    public bool HasRequestUrlMatch(ISet<UrlToWatch> watchedUrls) =>
        ProxyUtils.MatchesUrlToWatch(watchedUrls, ProxySession.Request.OriginalUrl);
}

public class ProxyRequestArgs(IProxySession proxySession, ResponseState responseState) :
    ProxyHttpEventArgsBase(proxySession)
{
    public ResponseState ResponseState { get; } = responseState ??
        throw new ArgumentNullException(nameof(responseState));

    /// <summary>
    /// UTC time when Dev Proxy received the request, before any plugin,
    /// such as one that simulates latency, delayed it.
    /// </summary>
    public DateTime RequestReceivedAt { get; init; } = DateTime.UtcNow;

    public bool ShouldExecute(ISet<UrlToWatch> watchedUrls) =>
        !ResponseState.HasBeenSet
        && HasRequestUrlMatch(watchedUrls);
}

public class ProxyResponseArgs(IProxySession proxySession, ResponseState responseState) :
    ProxyHttpEventArgsBase(proxySession)
{
    public ResponseState ResponseState { get; } = responseState ??
        throw new ArgumentNullException(nameof(responseState));
}

public class InitArgs
{
    public required IServiceProvider ServiceProvider { get; init; }
    /// <summary>
    /// Indicates whether the command starts the proxy (the root command or
    /// <c>devproxy run</c>). Plugins are initialized only for commands that
    /// run them. When false, <c>devproxy stdio</c> or a command that a plugin
    /// contributes is being executed and plugins should skip initialization
    /// that is only relevant for proxy operation (e.g., opening browsers,
    /// starting listeners).
    /// </summary>
    public bool IsProxyCommand { get; init; } = true;
}

public class OptionsLoadedArgs(ParseResult parseResult)
{
    public ParseResult ParseResult { get; set; } = parseResult ??
        throw new ArgumentNullException(nameof(parseResult));
}

public class RequestLog
{
    [JsonIgnore]
    public LoggingContext? Context { get; set; }
    public string Message { get; set; }
    public MessageType MessageType { get; set; }
    public string? Method { get; init; }
    public string? PluginName { get; set; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string? Url { get; init; }
    /// <summary>
    /// Optional structured data that describes what happened, so that
    /// consumers don't need to parse <see cref="Message"/>. When it contains
    /// a <see cref="RequestLogEvent"/>, Dev Proxy uses the event to build the
    /// run summary. Read it with <see cref="TryGetEvent"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Data { get; init; }

    public RequestLog(string message, MessageType messageType, LoggingContext? context) :
        this(message, messageType, context?.Session.Request.Method, context?.Session.Request.OriginalUrl, context)
    {
    }

    public RequestLog(string message, MessageType messageType, string method, string url) :
        this(message, messageType, method, url, context: null)
    {
    }

    private RequestLog(string message, MessageType messageType, string? method, string? url, LoggingContext? context)
    {
        Message = message ?? throw new ArgumentNullException(nameof(message));
        MessageType = messageType;
        Context = context;
        Method = method;
        Url = url;
    }

    public void Deconstruct(out string message, out MessageType messageType, out LoggingContext? context, out string? method, out string? url)
    {
        message = Message;
        messageType = MessageType;
        context = Context;
        method = Method;
        url = Url;
    }

    /// <summary>
    /// Reads the <see cref="RequestLogEvent"/> from <see cref="Data"/>.
    /// </summary>
    public bool TryGetEvent([NotNullWhen(true)] out RequestLogEvent? requestLogEvent)
    {
        requestLogEvent = null;
        return Data is { } data && RequestLogEvent.TryParse(data, out requestLogEvent);
    }
}

public class RecordingArgs(IEnumerable<RequestLog> requestLogs) : ProxyEventArgsBase
{
    public IEnumerable<RequestLog> RequestLogs { get; set; } = requestLogs ??
        throw new ArgumentNullException(nameof(requestLogs));
    /// <summary>
    /// Absolute paths of the report files written by reporters while
    /// processing this recording.
    /// </summary>
    public ICollection<string> ReportFiles { get; } = [];
}

public class RequestLogArgs(RequestLog requestLog)
{
    public RequestLog RequestLog { get; set; } = requestLog ??
        throw new ArgumentNullException(nameof(requestLog));
}
