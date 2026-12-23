// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Plugins.Behavior;
using DevProxy.Plugins.Inspection;
using DevProxy.Proxy;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevProxy.Integration.Tests;

/// <summary>
/// Per-plugin integration coverage for the <c>Behavior/</c> plugins, proving each still
/// works end-to-end through the Kestrel engine (real request/response data reaching the
/// plugin's hooks). Behaviour is asserted purely from the HTTP response the client sees.
///
/// <code>
///   client ─▶ Kestrel engine ─▶ [behavior plugin] ─▶ FakeOrigin
///                                      │
///                       overrides status / adds latency / throttles
/// </code>
/// </summary>
public sealed class BehaviorPluginsIntegrationTests
{
    private static readonly HttpClient SharedHttpClient = new();
    private static readonly TestProxyConfiguration ProxyConfig = new();

    [Fact]
    public async Task GenericRandomError_Rate100_OverridesOriginWithConfiguredError()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        // rate:100 ⇒ always fail; a single configured 503 error keyed by a wildcard URL.
        var config = PluginConfig.FromJson($$"""
            {
              "rate": 100,
              "errors": [
                {
                  "request": { "url": "http://{{origin.Host}}/*" },
                  "responses": [ { "statusCode": 503 } ]
                }
              ]
            }
            """);
        var plugin = new GenericRandomErrorPlugin(
            SharedHttpClient,
            NullLogger<GenericRandomErrorPlugin>.Instance,
            urls,
            ProxyConfig,
            config);

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        // /get would return 200 "hello get" if the plugin did NOT override it.
        using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task GenericRandomError_StringBody_IsSentAsIs()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        var config = PluginConfig.FromJson($$"""
            {
              "rate": 100,
              "errors": [
                {
                  "request": { "url": "http://{{origin.Host}}/*" },
                  "responses": [ { "statusCode": 503, "body": "service down" } ]
                }
              ]
            }
            """);
        var plugin = new GenericRandomErrorPlugin(
            SharedHttpClient,
            NullLogger<GenericRandomErrorPlugin>.Instance,
            urls,
            ProxyConfig,
            config);

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        // string bodies must not be JSON-serialized (no surrounding quotes)
        Assert.Equal("service down", body);
    }

    [Theory]
    [InlineData("/Get")]
    [InlineData("/Ge*")]
    public async Task GenericRandomError_MatchesUrlCaseInsensitively(string errorPath)
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        var config = PluginConfig.FromJson($$"""
            {
              "rate": 100,
              "errors": [
                {
                  "request": { "url": "http://{{origin.Host}}{{errorPath}}" },
                  "responses": [ { "statusCode": 503 } ]
                }
              ]
            }
            """);
        var plugin = new GenericRandomErrorPlugin(
            SharedHttpClient,
            NullLogger<GenericRandomErrorPlugin>.Instance,
            urls,
            ProxyConfig,
            config);

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        // urlsToWatch matching ignores case, so error URL matching must too.
        using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task GenericRandomError_Rate99_SometimesPassesThrough()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        // rate:99 ⇒ ~1% of requests pass through. Previously rate:99 behaved like rate:100.
        var config = PluginConfig.FromJson($$"""
            {
              "rate": 99,
              "errors": [
                {
                  "request": { "url": "http://{{origin.Host}}/*" },
                  "responses": [ { "statusCode": 503 } ]
                }
              ]
            }
            """);
        var plugin = new GenericRandomErrorPlugin(
            SharedHttpClient,
            NullLogger<GenericRandomErrorPlugin>.Instance,
            urls,
            ProxyConfig,
            config);

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        // Probability of 2000 consecutive failures at 99% is ~2e-9.
        var passedThrough = false;
        for (var i = 0; i < 2000 && !passedThrough; i++)
        {
            using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
            passedThrough = response.StatusCode == HttpStatusCode.OK;
        }

        Assert.True(passedThrough);
    }

    [Fact]
    public async Task GenericRandomError_DynamicRetryAfterOnNon429_IsResolved()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        var config = PluginConfig.FromJson($$"""
            {
              "rate": 100,
              "errors": [
                {
                  "request": { "url": "http://{{origin.Host}}/*" },
                  "responses": [
                    {
                      "statusCode": 503,
                      "headers": [ { "name": "RETRY-after", "value": "@dynamic=7" } ]
                    }
                  ]
                }
              ]
            }
            """);
        var plugin = new GenericRandomErrorPlugin(
            SharedHttpClient,
            NullLogger<GenericRandomErrorPlugin>.Instance,
            urls,
            ProxyConfig,
            config);
        var retryAfter = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            urls);

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [retryAfter, plugin]);
        using var client = proxy.CreateHttpClient();

        using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
        // an immediate retry must be throttled by RetryAfterPlugin, proving the
        // non-429 error registered the request for throttling
        using var retry = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Retry-After", out var values));
        Assert.Equal("7", Assert.Single(values));
        Assert.Equal(HttpStatusCode.TooManyRequests, retry.StatusCode);
    }

    [Fact]
    public async Task GenericRandomError_BodyWithoutContentType_DefaultsToApplicationJson()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var dir = Directory.CreateTempSubdirectory("devproxy-errors-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(dir.FullName, "errors.json"),
                $$"""
                {
                  "errors": [
                    {
                      "request": { "url": "http://{{origin.Host}}/*" },
                      "responses": [ { "statusCode": 500, "body": { "error": "boom" } } ]
                    }
                  ]
                }
                """);
            var proxyConfig = new TestProxyConfiguration
            {
                ConfigFile = Path.Combine(dir.FullName, "devproxyrc.json"),
            };
            var plugin = new GenericRandomErrorPlugin(
                SharedHttpClient,
                NullLogger<GenericRandomErrorPlugin>.Instance,
                KestrelProxyHarness.BuildUrlsToWatch(origin.Host),
                proxyConfig,
                PluginConfig.FromJson("""{ "rate": 100 }"""));

            using var host = new PluginTestHost(proxyConfig);
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);

            await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
            using var client = proxy.CreateHttpClient();

            using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GenericRandomError_ExplicitContentType_IsPreserved()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var dir = Directory.CreateTempSubdirectory("devproxy-errors-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(dir.FullName, "errors.json"),
                $$"""
                {
                  "errors": [
                    {
                      "request": { "url": "http://{{origin.Host}}/*" },
                      "responses": [
                        {
                          "statusCode": 500,
                          "headers": [ { "name": "Content-Type", "value": "text/plain" } ],
                          "body": "boom"
                        }
                      ]
                    }
                  ]
                }
                """);
            var proxyConfig = new TestProxyConfiguration
            {
                ConfigFile = Path.Combine(dir.FullName, "devproxyrc.json"),
            };
            var plugin = new GenericRandomErrorPlugin(
                SharedHttpClient,
                NullLogger<GenericRandomErrorPlugin>.Instance,
                KestrelProxyHarness.BuildUrlsToWatch(origin.Host),
                proxyConfig,
                PluginConfig.FromJson("""{ "rate": 100 }"""));

            using var host = new PluginTestHost(proxyConfig);
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);

            await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
            using var client = proxy.CreateHttpClient();

            using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Content.Headers.TryGetValues("Content-Type", out var values));
            _ = Assert.Single(values);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GenericRandomError_ErrorWithOnlyNullResponses_IsIgnored()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var dir = Directory.CreateTempSubdirectory("devproxy-errors-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(dir.FullName, "errors.json"),
                $$"""
                {
                  "errors": [
                    {
                      "request": { "url": "http://{{origin.Host}}/*" },
                      "responses": [ null ]
                    }
                  ]
                }
                """);
            var proxyConfig = new TestProxyConfiguration
            {
                ConfigFile = Path.Combine(dir.FullName, "devproxyrc.json"),
            };
            using var loggerFactory = new CapturingLoggerFactory();
            var plugin = new GenericRandomErrorPlugin(
                SharedHttpClient,
                new Microsoft.Extensions.Logging.Logger<GenericRandomErrorPlugin>(loggerFactory),
                KestrelProxyHarness.BuildUrlsToWatch(origin.Host),
                proxyConfig,
                PluginConfig.FromJson("""{ "rate": 100 }"""));

            using var host = new PluginTestHost(proxyConfig);
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);

            await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
            using var client = proxy.CreateHttpClient();

            using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            // the error without responses is skipped instead of crashing the plugin
            Assert.Contains(loggerFactory.LogsOfType(MessageType.Skipped), l => l.Message == "No matching error response found");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GenericRandomError_NullEntriesInErrorsFile_AreIgnored()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var dir = Directory.CreateTempSubdirectory("devproxy-errors-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(dir.FullName, "errors.json"),
                $$"""
                {
                  "errors": [
                    null,
                    {
                      "request": { "url": "http://{{origin.Host}}/*" },
                      "responses": [ null, { "statusCode": 503, "headers": [ null ] } ]
                    }
                  ]
                }
                """);
            var proxyConfig = new TestProxyConfiguration
            {
                ConfigFile = Path.Combine(dir.FullName, "devproxyrc.json"),
            };
            var plugin = new GenericRandomErrorPlugin(
                SharedHttpClient,
                NullLogger<GenericRandomErrorPlugin>.Instance,
                KestrelProxyHarness.BuildUrlsToWatch(origin.Host),
                proxyConfig,
                PluginConfig.FromJson("""{ "rate": 100 }"""));

            using var host = new PluginTestHost(proxyConfig);
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);

            await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
            using var client = proxy.CreateHttpClient();

            using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Latency_AddsConfiguredDelayBeforeForwarding()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        const int minMs = 400;
        var config = PluginConfig.FromJson($$"""
            { "minMs": {{minMs}}, "maxMs": {{minMs + 50}} }
            """);
        var plugin = new LatencyPlugin(
            SharedHttpClient,
            NullLogger<LatencyPlugin>.Instance,
            urls,
            ProxyConfig,
            config);

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        var stopwatch = Stopwatch.StartNew();
        using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
        stopwatch.Stop();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // Allow scheduling slack below the configured floor, but it must clearly exceed
        // an un-delayed localhost round-trip (single-digit ms).
        Assert.True(
            stopwatch.ElapsedMilliseconds >= minMs - 100,
            $"Expected >= {minMs - 100}ms of injected latency, saw {stopwatch.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public void Latency_DelayRangeIncludesMaxMs()
    {
        var random = new Random(42);
        var seen = new HashSet<int>();
        for (var i = 0; i < 1000; i++)
        {
            var delay = LatencyPlugin.GetDelay(random, 0, 1);
            Assert.InRange(delay, 0, 1);
            _ = seen.Add(delay);
        }

        Assert.Contains(1, seen);
        Assert.Equal(5, LatencyPlugin.GetDelay(random, 5, 5));
        Assert.InRange(LatencyPlugin.GetDelay(random, int.MaxValue - 1, int.MaxValue), int.MaxValue - 1, int.MaxValue);
    }

    [Fact]
    public async Task Latency_InitializeFailsWhenMinMsGreaterThanMaxMs()
    {
        var config = PluginConfig.FromJson("""
            { "minMs": 500, "maxMs": 100 }
            """);
        var plugin = new LatencyPlugin(
            SharedHttpClient,
            NullLogger<LatencyPlugin>.Instance,
            KestrelProxyHarness.BuildUrlsToWatch("localhost"),
            ProxyConfig,
            config);

        using var host = new PluginTestHost(ProxyConfig);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None));

        Assert.Contains("minMs (500)", ex.Message, StringComparison.Ordinal);
        Assert.Contains("maxMs (100)", ex.Message, StringComparison.Ordinal);
        Assert.False(plugin.Enabled);
    }

    [Fact]
    public async Task Latency_InitializeSucceedsWhenMinMsEqualsMaxMs()
    {
        var config = PluginConfig.FromJson("""
            { "minMs": 100, "maxMs": 100 }
            """);
        var plugin = new LatencyPlugin(
            SharedHttpClient,
            NullLogger<LatencyPlugin>.Instance,
            KestrelProxyHarness.BuildUrlsToWatch("localhost"),
            ProxyConfig,
            config);

        using var host = new PluginTestHost(ProxyConfig);
        await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);

        Assert.True(plugin.Enabled);
    }

    [Fact]
    public async Task RateLimiting_ThrottlesOnceResourcesAreExhausted()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        // rateLimit:2 / costPerRequest:2 ⇒ request #1 drains to 0 (passes through),
        // request #2 goes negative and is throttled with 429.
        var config = PluginConfig.FromJson("""
            { "rateLimit": 2, "costPerRequest": 2, "resetTimeWindowSeconds": 300 }
            """);
        var plugin = new RateLimitingPlugin(
            SharedHttpClient,
            NullLogger<RateLimitingPlugin>.Instance,
            urls,
            ProxyConfig,
            config);

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        using var first = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
        using var second = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    [Fact]
    public async Task RateLimiting_CustomResponseStringBody_IsSentAsIs()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        var dir = Directory.CreateTempSubdirectory("devproxy-ratelimit-");
        try
        {
            var responseFile = Path.Combine(dir.FullName, "rate-limit-response.json");
            await File.WriteAllTextAsync(responseFile, """
                { "statusCode": 403, "body": "slow down" }
                """);
            var proxyConfig = new TestProxyConfiguration
            {
                ConfigFile = Path.Combine(dir.FullName, "devproxyrc.json"),
            };
            var plugin = new RateLimitingPlugin(
                SharedHttpClient,
                NullLogger<RateLimitingPlugin>.Instance,
                urls,
                proxyConfig,
                PluginConfig.FromJson("""
                    {
                      "rateLimit": 2,
                      "costPerRequest": 2,
                      "resetTimeWindowSeconds": 300,
                      "whenLimitExceeded": "custom",
                      "customResponseFile": "rate-limit-response.json"
                    }
                    """));

            using var host = new PluginTestHost(proxyConfig);
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);

            await using var proxy = await KestrelProxyHarness.StartAsync(
                origin.Host, [plugin]);
            using var client = proxy.CreateHttpClient();

            using var first = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
            using var throttled = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
            var body = await throttled.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, throttled.StatusCode);
            // string bodies must not be JSON-serialized (no surrounding quotes)
            Assert.Equal("slow down", body);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RateLimiting_CustomResponseWithBody_DefaultsToApplicationJson()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var dir = Directory.CreateTempSubdirectory("devproxy-ratelimit-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(dir.FullName, "rate-limit-response.json"),
                """
                { "statusCode": 403, "body": { "error": "quota exceeded" } }
                """);
            var proxyConfig = new TestProxyConfiguration
            {
                ConfigFile = Path.Combine(dir.FullName, "devproxyrc.json"),
            };
            var plugin = new RateLimitingPlugin(
                SharedHttpClient,
                NullLogger<RateLimitingPlugin>.Instance,
                KestrelProxyHarness.BuildUrlsToWatch(origin.Host),
                proxyConfig,
                PluginConfig.FromJson("""
                    { "rateLimit": 2, "costPerRequest": 2, "resetTimeWindowSeconds": 300, "whenLimitExceeded": "Custom" }
                    """));

            using var host = new PluginTestHost(proxyConfig);
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);

            await using var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
            using var client = proxy.CreateHttpClient();

            using var first = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
            using var limited = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, limited.StatusCode);
            Assert.Equal("application/json", limited.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("Custom", HttpStatusCode.OK, 0)]
    [InlineData("Throttle", HttpStatusCode.TooManyRequests, 1)]
    public async Task RateLimiting_LimitExceeded_RecordsFaultOnlyWhenRequestIsAnswered(string whenLimitExceeded, HttpStatusCode expectedStatus, long expectedFaults)
    {
        // Without a custom response file, the request passes through
        await using var origin = await FakeOrigin.StartAsync();
        var dir = Directory.CreateTempSubdirectory("devproxy-ratelimit-");
        try
        {
            var proxyConfig = new TestProxyConfiguration
            {
                ConfigFile = Path.Combine(dir.FullName, "devproxyrc.json"),
            };
            var runRecorder = new RunRecorder();
            var plugin = new RateLimitingPlugin(
                SharedHttpClient,
                new RunRecorderTestLogger<RateLimitingPlugin>(runRecorder),
                KestrelProxyHarness.BuildUrlsToWatch(origin.Host),
                proxyConfig,
                PluginConfig.FromJson($$"""
                    { "rateLimit": 2, "costPerRequest": 2, "resetTimeWindowSeconds": 300, "whenLimitExceeded": "{{whenLimitExceeded}}" }
                    """));

            using var host = new PluginTestHost(proxyConfig);
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);

            HttpStatusCode secondStatus;
            await using (var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin], runRecorder: runRecorder))
            {
                using var client = proxy.CreateHttpClient();
                using var first = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
                using var second = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
                secondStatus = second.StatusCode;
            }

            // Stopping the proxy waits until it finished the exchanges
            Assert.Equal(expectedStatus, secondStatus);
            var summary = runRecorder.GetSummary();
            Assert.Equal(expectedFaults, summary.Faults);
            if (expectedFaults > 0)
            {
                Assert.Equal("rate limit exceeded", Assert.Single(summary.Findings).Finding);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RateLimitingPlusRetryAfter_ThrottledResponseCarriesRetryAfter()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        var rateLimiting = new RateLimitingPlugin(
            SharedHttpClient,
            NullLogger<RateLimitingPlugin>.Instance,
            urls,
            ProxyConfig,
            PluginConfig.FromJson("""
                { "rateLimit": 2, "costPerRequest": 2, "resetTimeWindowSeconds": 300 }
                """));
        var retryAfter = new RetryAfterPlugin(
            NullLogger<RetryAfterPlugin>.Instance,
            urls);

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [rateLimiting, retryAfter]);
        using var client = proxy.CreateHttpClient();

        // #1 passes, #2 is throttled (429 + Retry-After) once resources are exhausted.
        using var first = await client.GetAsync(new Uri($"http://{origin.Host}/get"));
        using var throttled = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.True(
            throttled.Headers.TryGetValues("Retry-After", out var values),
            "Throttled response should carry a Retry-After header.");
        Assert.True(
            int.TryParse(
                string.Join(string.Empty, values!),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out _),
            "Retry-After header should be an integer seconds value.");
    }

    [Fact]
    public async Task RetryAfter_ImmediateRetryOnNewConnection_IsViolation()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);
        using var loggerFactory = new CapturingLoggerFactory();

        var rateLimiting = new RateLimitingPlugin(
            SharedHttpClient,
            NullLogger<RateLimitingPlugin>.Instance,
            urls,
            ProxyConfig,
            PluginConfig.FromJson("""
                { "rateLimit": 2, "costPerRequest": 2, "resetTimeWindowSeconds": 300 }
                """));
        var retryAfter = new RetryAfterPlugin(
            new Microsoft.Extensions.Logging.Logger<RetryAfterPlugin>(loggerFactory),
            urls);
        // Holds the response phase of the 429 after Dev Proxy wrote it, until
        // the client retried, so that the retry deterministically arrives
        // before the plugins that follow observe the 429 response
        using var gate = new HoldThrottledResponsePlugin(urls);

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [gate, retryAfter, rateLimiting]);
        using var client = proxy.CreateHttpClient();
        using var retryClient = proxy.CreateHttpClient();
        var url = new Uri($"http://{origin.Host}/get");

        // #1 passes, #2 is throttled, and the retry on a new connection is sent
        // as soon as the client received the 429
        using var first = await client.GetAsync(url);
        using var throttled = await client.GetAsync(url);
        HttpResponseMessage retry;
        try
        {
            retry = await retryClient.GetAsync(url);
        }
        finally
        {
            gate.Release();
        }
        using (retry)
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, retry.StatusCode);
            Assert.Contains(
                loggerFactory.LogsOfType(MessageType.Violation),
                l => l.Message.Contains("before waiting for the Retry-After period", StringComparison.Ordinal));
        }
    }

    private sealed class HoldThrottledResponsePlugin(ISet<UrlToWatch> urlsToWatch)
        : BasePlugin(NullLogger.Instance, urlsToWatch)
    {
        private readonly SemaphoreSlim _released = new(0);
        private int _held;

        public override string Name => nameof(HoldThrottledResponsePlugin);

        public void Release() => _released.Release();

        public override async Task AfterResponseAsync(ProxyResponseArgs e, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(e);
            // Only the first 429, so that the retry's response isn't held
            if (e.ProxySession.Response?.StatusCode == HttpStatusCode.TooManyRequests &&
                Interlocked.Exchange(ref _held, 1) == 0)
            {
                _ = await _released.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _released.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task RateLimiting_TwoInstancesMatchingSameRequest_MergeTheirHeaders()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        // warningThresholdPercent:0 ⇒ both instances add rate limiting headers to every response
        RateLimitingPlugin CreatePlugin(int rateLimit) => new(
            SharedHttpClient,
            NullLogger<RateLimitingPlugin>.Instance,
            urls,
            ProxyConfig,
            PluginConfig.FromJson($$"""
                { "rateLimit": {{rateLimit}}, "warningThresholdPercent": 0, "resetTimeWindowSeconds": 300 }
                """));

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [CreatePlugin(10), CreatePlugin(20)]);
        using var client = proxy.CreateHttpClient();

        using var response = await client.GetAsync(new Uri($"http://{origin.Host}/get"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("RateLimit-Limit", out var values));
        // the instance that runs last wins
        Assert.Equal("20", Assert.Single(values));
    }

    [Fact]
    public async Task OpenAITelemetry_TwoInstancesMatchingSameRequest_EachEmitsItsOwnActivity()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);
        var environments = new List<string?>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "DevProxy.OpenAI",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("http.url") is string url && url.Contains(origin.Host, StringComparison.Ordinal))
                {
                    lock (environments)
                    {
                        environments.Add(activity.GetTagItem("gen_ai.environment") as string);
                    }
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        OpenAITelemetryPlugin CreatePlugin(string environment) => new(
            SharedHttpClient,
            NullLogger<OpenAITelemetryPlugin>.Instance,
            urls,
            ProxyConfig,
            PluginConfig.FromJson($$"""{ "environment": "{{environment}}" }"""));

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [CreatePlugin("first"), CreatePlugin("second")]);
        using var client = proxy.CreateHttpClient();
        using var content = new StringContent(
            """{ "model": "gpt-4o", "messages": [ { "role": "user", "content": "Hi" } ] }""",
            Encoding.UTF8,
            "application/json");

        using var response = await client.PostAsync(new Uri($"http://{origin.Host}/echo"), content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // plugins can process the response after the client received it
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            lock (environments)
            {
                if (environments.Count >= 2)
                {
                    break;
                }
            }
            await Task.Delay(50);
        }
        lock (environments)
        {
            Assert.Equal(["first", "second"], environments.Order());
        }
    }

    [Fact]
    public async Task OpenAITelemetry_TwoInstances_ExportOnlyTheirOwnTelemetryToTheirOwnCollector()
    {
        await using var origin = await FakeOrigin.StartAsync();
        await using var alphaCollector = await FakeOtlpCollector.StartAsync();
        await using var bravoCollector = await FakeOtlpCollector.StartAsync();
        using var host = new PluginTestHost(ProxyConfig);
        var stopped = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "DevProxy.OpenAI",
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("http.url") is string url && url.Contains(origin.Host, StringComparison.Ordinal))
                {
                    _ = Interlocked.Increment(ref stopped);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        async Task<OpenAITelemetryPlugin> CreatePluginAsync(string name, FakeOtlpCollector collector)
        {
            var plugin = new OpenAITelemetryPlugin(
                SharedHttpClient,
                NullLogger<OpenAITelemetryPlugin>.Instance,
                new HashSet<UrlToWatch> { new(new Regex($"^http://{Regex.Escape(origin.Host)}/echo\\?{name}$")) },
                ProxyConfig,
                PluginConfig.FromJson($$"""
                    { "environment": "env-{{name}}", "exporterEndpoint": "{{collector.Endpoint}}", "includeCosts": false }
                    """));
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);
            return plugin;
        }

        using var alpha = await CreatePluginAsync("alpha", alphaCollector);
        using var bravo = await CreatePluginAsync("bravo", bravoCollector);

        await using (var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [alpha, bravo]))
        {
            using var client = proxy.CreateHttpClient();
            foreach (var name in new[] { "alpha", "bravo" })
            {
                // /echo returns the body, so the response carries the model and usage
                using var content = new StringContent(
                    $$"""
                    {
                      "model": "model-{{name}}",
                      "messages": [ { "role": "user", "content": "Hi" } ],
                      "usage": { "prompt_tokens": 3, "completion_tokens": 5, "total_tokens": 8 }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json");
                using var response = await client.PostAsync(new Uri($"http://{origin.Host}/echo?{name}"), content);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            // plugins can process the response after the client received it
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && Volatile.Read(ref stopped) < 2)
            {
                await Task.Delay(50);
            }
        }

        // disposing flushes the exporters
        alpha.Dispose();
        bravo.Dispose();

        Assert.True(alphaCollector.Received("/v1/traces", "env-alpha"));
        Assert.True(alphaCollector.Received("/v1/traces", "service.name"));
        Assert.True(alphaCollector.Received("/v1/metrics", "model-alpha"));
        Assert.False(alphaCollector.Received("/v1/traces", "env-bravo"));
        Assert.False(alphaCollector.Received("/v1/metrics", "model-bravo"));

        Assert.True(bravoCollector.Received("/v1/traces", "env-bravo"));
        Assert.True(bravoCollector.Received("/v1/metrics", "model-bravo"));
        Assert.False(bravoCollector.Received("/v1/traces", "env-alpha"));
        Assert.False(bravoCollector.Received("/v1/metrics", "model-alpha"));
    }

    [Fact]
    public async Task LanguageModelRateLimiting_Throttle_ReturnsOpenAIRateLimitError()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var urls = KestrelProxyHarness.BuildUrlsToWatch(origin.Host);

        var plugin = new LanguageModelRateLimitingPlugin(
            SharedHttpClient,
            NullLogger<LanguageModelRateLimitingPlugin>.Instance,
            urls,
            ProxyConfig,
            PluginConfig.FromJson("""
                { "promptTokenLimit": 10, "completionTokenLimit": 100, "resetTimeWindowSeconds": 300 }
                """));

        await using var proxy = await KestrelProxyHarness.StartAsync(
            origin.Host, [plugin]);
        using var client = proxy.CreateHttpClient();

        // /echo returns the request body, so the usage below is read back as the
        // response's token usage. #1 exceeds the prompt token limit, #2 is throttled.
        const string requestBody = """
            {
              "model": "gpt-4o",
              "messages": [ { "role": "user", "content": "hi" } ],
              "usage": { "prompt_tokens": 15, "completion_tokens": 5, "total_tokens": 20 }
            }
            """;
        using var firstContent = new StringContent(requestBody, Encoding.UTF8, "application/json");
        using var first = await client.PostAsync(new Uri($"http://{origin.Host}/echo"), firstContent);
        using var secondContent = new StringContent(requestBody, Encoding.UTF8, "application/json");
        using var throttled = await client.PostAsync(new Uri($"http://{origin.Host}/echo"), secondContent);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.True(throttled.Headers.Contains("retry-after"));

        using var json = JsonDocument.Parse(await throttled.Content.ReadAsStringAsync());
        var error = json.RootElement.GetProperty("error");
        Assert.Equal("rate_limit_exceeded", error.GetProperty("code").GetString());
        Assert.Equal("tokens", error.GetProperty("type").GetString());
        var message = error.GetProperty("message").GetString();
        Assert.StartsWith("Rate limit reached for gpt-4o on tokens per min (TPM): Limit 10, Used 15.", message, StringComparison.Ordinal);
    }
}
