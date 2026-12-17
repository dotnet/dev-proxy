// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using DevProxy.Plugins.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevProxy.Plugins.Models;

namespace DevProxy.Plugins.Behavior;

enum GraphRandomErrorFailMode
{
    Random,
    PassThru
}

public sealed class GraphRandomErrorConfiguration
{
    public IEnumerable<int> AllowedErrors { get; set; } = [];
    public int Rate { get; set; } = 50;
    public int RetryAfterInSeconds { get; set; } = 5;
}

public sealed class GraphRandomErrorPlugin(
    HttpClient httpClient,
    ILogger<GraphRandomErrorPlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection pluginConfigurationSection,
    IRunRecorder? runRecorder = null) :
    BasePlugin<GraphRandomErrorConfiguration>(
        httpClient,
        logger,
        urlsToWatch,
        proxyConfiguration,
        pluginConfigurationSection)
{
    private const string _allowedErrorsOptionName = "--allowed-errors";
    private const string _rateOptionName = "--failure-rate";

    private readonly Dictionary<string, HttpStatusCode[]> _methodStatusCode = new()
    {
        {
            "GET", new[] {
                HttpStatusCode.TooManyRequests,
                HttpStatusCode.InternalServerError,
                HttpStatusCode.BadGateway,
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.GatewayTimeout
            }
        },
        {
            "POST", new[] {
                HttpStatusCode.TooManyRequests,
                HttpStatusCode.InternalServerError,
                HttpStatusCode.BadGateway,
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.GatewayTimeout,
                HttpStatusCode.InsufficientStorage
            }
        },
        {
            "PUT", new[] {
                HttpStatusCode.TooManyRequests,
                HttpStatusCode.InternalServerError,
                HttpStatusCode.BadGateway,
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.GatewayTimeout,
                HttpStatusCode.InsufficientStorage
            }
        },
        {
            "PATCH", new[] {
                HttpStatusCode.TooManyRequests,
                HttpStatusCode.InternalServerError,
                HttpStatusCode.BadGateway,
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.GatewayTimeout
            }
        },
        {
            "DELETE", new[] {
                HttpStatusCode.TooManyRequests,
                HttpStatusCode.InternalServerError,
                HttpStatusCode.BadGateway,
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.GatewayTimeout,
                HttpStatusCode.InsufficientStorage
            }
        }
    };
    private readonly Random _random = new();

    public override string Name => nameof(GraphRandomErrorPlugin);

    public override Option[] GetOptions()
    {
        var _allowedErrors = new Option<IEnumerable<int>>(_allowedErrorsOptionName, "-a")
        {
            AllowMultipleArgumentsPerToken = true,
            Description = "List of errors that Dev Proxy may produce",
            HelpName = "allowed-errors"
        };

        var _rateOption = new Option<int?>(_rateOptionName, "-f")
        {
            Description = "The percentage of chance that a request will fail",
            HelpName = "failure-rate"
        };
        _rateOption.Validators.Add((input) =>
        {
            try
            {
                var value = input.GetValue(_rateOption);
                if (value.HasValue && (value < 0 || value > 100))
                {
                    input.AddError($"{value} is not a valid failure rate. Specify a number between 0 and 100");
                }
            }
            catch (InvalidOperationException ex)
            {
                input.AddError(ex.Message);
            }
        });

        return [_allowedErrors, _rateOption];
    }

    public override void OptionsLoaded(OptionsLoadedArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        base.OptionsLoaded(e);

        var parseResult = e.ParseResult;

        // Configure the allowed errors
        var allowedErrors = parseResult.GetValueOrDefault<IEnumerable<int>?>(_allowedErrorsOptionName);
        if (allowedErrors?.Any() ?? false)
        {
            Configuration.AllowedErrors = [.. allowedErrors];
        }

        if (Configuration.AllowedErrors.Any())
        {
            foreach (var k in _methodStatusCode.Keys)
            {
                _methodStatusCode[k] = [.. _methodStatusCode[k].Where(e => Configuration.AllowedErrors.Any(a => (int)e == a))];
            }
        }

        var rate = parseResult.GetValueOrDefault<int?>(_rateOptionName);
        if (rate is not null)
        {
            Configuration.Rate = rate.Value;
        }
    }

    public override Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
    {
        Logger.LogTrace("{Method} called", nameof(BeforeRequestAsync));

        ArgumentNullException.ThrowIfNull(e);

        var state = e.ResponseState;
        if (state.HasBeenSet)
        {
            Logger.LogRequest("Response already set", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }
        if (!e.HasRequestUrlMatch(UrlsToWatch))
        {
            Logger.LogRequest("URL not matched", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }

        var failMode = ShouldFail();
        if (failMode == GraphRandomErrorFailMode.PassThru && Configuration.Rate != 100)
        {
            Logger.LogRequest("Pass through", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }
        if (ProxyUtils.IsGraphBatchUrl(e.ProxySession.Request.RequestUri))
        {
            if (!FailBatch(e))
            {
                Logger.LogRequest("No allowed errors for one or more batch request methods", MessageType.Skipped, new LoggingContext(e.ProxySession));
                return Task.CompletedTask;
            }
        }
        else if (!FailResponse(e))
        {
            Logger.LogRequest($"No allowed errors for {e.ProxySession.Request.Method} requests", MessageType.Skipped, new LoggingContext(e.ProxySession));
            return Task.CompletedTask;
        }
        state.HasBeenSet = true;

        Logger.LogTrace("Left {Name}", nameof(BeforeRequestAsync));
        return Task.CompletedTask;
    }

    // uses config to determine if a request should be failed
    private GraphRandomErrorFailMode ShouldFail() => _random.Next(0, 100) < Configuration.Rate ? GraphRandomErrorFailMode.Random : GraphRandomErrorFailMode.PassThru;

    private bool HasAllowedErrors(string method) =>
        _methodStatusCode.TryGetValue(method, out var statusCodes) && statusCodes.Length > 0;

    private bool FailResponse(ProxyRequestArgs e)
    {
        if (!HasAllowedErrors(e.ProxySession.Request.Method))
        {
            return false;
        }

        // pick a random error response for the current request method
        var methodStatusCodes = _methodStatusCode[e.ProxySession.Request.Method];
        var errorStatus = methodStatusCodes[_random.Next(0, methodStatusCodes.Length)];
        UpdateProxyResponse(e, errorStatus);
        return true;
    }

    private bool FailBatch(ProxyRequestArgs e)
    {
        var batchResponse = new GraphBatchResponsePayload();

        var batch = JsonSerializer.Deserialize<GraphBatchRequestPayload>(e.ProxySession.Request.BodyString, ProxyUtils.JsonSerializerOptions);
        if (batch == null)
        {
            UpdateProxyBatchResponse(e, batchResponse);
            return true;
        }

        // a batch response must contain a response for every request, so if
        // any request can't be failed, pass the whole batch through
        if (batch.Requests.Any(r => !HasAllowedErrors(r.Method)))
        {
            return false;
        }

        var responses = new List<GraphBatchResponsePayloadResponse>();
        foreach (var request in batch.Requests)
        {
            try
            {
                // pick a random error response for the current request method
                // if the request has dependencies, use FailedDependency status code
                // https://learn.microsoft.com/en-us/graph/json-batching?tabs=http#sequencing-requests-with-the-dependson-property
                var methodStatusCodes = _methodStatusCode[request.Method];
                var errorStatus = request.DependsOn is not null && request.DependsOn.Any() ?
                    HttpStatusCode.FailedDependency :
                    methodStatusCodes[_random.Next(0, methodStatusCodes.Length)];

                var response = new GraphBatchResponsePayloadResponse
                {
                    Id = request.Id,
                    Status = (int)errorStatus,
                    Body = new GraphBatchResponsePayloadResponseBody
                    {
                        Error = new()
                        {
                            Code = new Regex("([A-Z])").Replace(errorStatus.ToString(), m => { return $" {m.Groups[1]}"; }).Trim(),
                            Message = "Some error was generated by the proxy.",
                        }
                    }
                };

                if (errorStatus == HttpStatusCode.TooManyRequests)
                {
                    var retryAfterDate = DateTime.Now.AddSeconds(Configuration.RetryAfterInSeconds);
                    var requestUrl = ProxyUtils.GetAbsoluteRequestUrlFromBatch(e.ProxySession.Request.RequestUri, request.Url);

                    if (!e.GlobalData.TryGetValue(RetryAfterPlugin.ThrottledRequestsKey, out var value))
                    {
                        value = new List<ThrottlerInfo>();
                        e.GlobalData.Add(RetryAfterPlugin.ThrottledRequestsKey, value);
                    }
                    var throttledRequests = value as List<ThrottlerInfo>;
                    throttledRequests?.Add(new(GraphUtils.BuildThrottleKey(requestUrl), ShouldThrottle, retryAfterDate));
                    response.Headers = new() { { "Retry-After", Configuration.RetryAfterInSeconds.ToString(CultureInfo.InvariantCulture) } };
                }

                responses.Add(response);
            }
            catch { }
        }
        batchResponse.Responses = [.. responses];

        UpdateProxyBatchResponse(e, batchResponse);
        return true;
    }

    private ThrottlingInfo ShouldThrottle(IHttpRequest request, string throttlingKey)
    {
        var throttleKeyForRequest = GraphUtils.BuildThrottleKey(request);
        return new(throttleKeyForRequest == throttlingKey ? Configuration.RetryAfterInSeconds : 0, "Retry-After");
    }

    private void UpdateProxyResponse(ProxyRequestArgs e, HttpStatusCode errorStatus)
    {
        var requestId = Guid.NewGuid().ToString();
        var now = DateTime.Now;
        var requestDateHeader = now.ToString("r", CultureInfo.InvariantCulture);
        var requestDateInnerError = now.ToString("s", CultureInfo.InvariantCulture);
        var request = e.ProxySession.Request;
        var headers = ProxyUtils.BuildGraphResponseHeaders(request, requestId, requestDateHeader);
        if (errorStatus == HttpStatusCode.TooManyRequests)
        {
            var retryAfterDate = DateTime.Now.AddSeconds(Configuration.RetryAfterInSeconds);
            if (!e.GlobalData.TryGetValue(RetryAfterPlugin.ThrottledRequestsKey, out var value))
            {
                value = new List<ThrottlerInfo>();
                e.GlobalData.Add(RetryAfterPlugin.ThrottledRequestsKey, value);
            }

            var throttledRequests = value as List<ThrottlerInfo>;
            throttledRequests?.Add(new(GraphUtils.BuildThrottleKey(request), ShouldThrottle, retryAfterDate));
            headers.Add(new("Retry-After", Configuration.RetryAfterInSeconds.ToString(CultureInfo.InvariantCulture)));
        }

        var body = JsonSerializer.Serialize(new GraphErrorResponseBody(
            new()
            {
                Code = new Regex("([A-Z])").Replace(errorStatus.ToString(), m => { return $" {m.Groups[1]}"; }).Trim(),
                Message = BuildApiErrorMessage(request),
                InnerError = new()
                {
                    RequestId = requestId,
                    Date = requestDateInnerError
                }
            }),
            ProxyUtils.JsonSerializerOptions
        );
        Logger.LogRequest($"{(int)errorStatus} {errorStatus}", MessageType.Chaos, new LoggingContext(e.ProxySession));
        runRecorder?.RecordFault(Name, $"{(int)errorStatus} {errorStatus}", request.OriginalUrl);
        e.ProxySession.Respond(body ?? string.Empty, errorStatus, headers.Select(h => new HttpHeader(h.Name, h.Value)));
    }

    private void UpdateProxyBatchResponse(ProxyRequestArgs ev, GraphBatchResponsePayload response)
    {
        // failed batch uses 200 OK status code
        var errorStatus = HttpStatusCode.OK;

        var requestId = Guid.NewGuid().ToString();
        var requestDate = DateTime.Now.ToString("r", CultureInfo.InvariantCulture);
        var request = ev.ProxySession.Request;
        var headers = ProxyUtils.BuildGraphResponseHeaders(request, requestId, requestDate);

        var body = JsonSerializer.Serialize(response, ProxyUtils.JsonSerializerOptions);
        Logger.LogRequest($"{(int)errorStatus} {errorStatus}", MessageType.Chaos, new LoggingContext(ev.ProxySession));
        runRecorder?.RecordFault(Name, "failed batch requests", request.OriginalUrl);
        ev.ProxySession.Respond(body, errorStatus, headers.Select(h => new HttpHeader(h.Name, h.Value)));
    }

    private static string BuildApiErrorMessage(IHttpRequest r) => $"Some error was generated by the proxy. {(ProxyUtils.IsGraphRequest(r) ? ProxyUtils.IsSdkRequest(r) ? "" : string.Join(' ', MessageUtils.BuildUseSdkForErrorsMessage()) : "")}";
}
