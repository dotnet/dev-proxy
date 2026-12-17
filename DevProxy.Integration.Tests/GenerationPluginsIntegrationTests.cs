// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.CommandLine;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevProxy.Abstractions.Models;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using DevProxy.Plugins.Generation;
using MockResponsePlugin = DevProxy.Plugins.Mocking.MockResponsePlugin;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevProxy.Integration.Tests;

/// <summary>
/// Coverage for generation plugins, which turn the recorded <c>InterceptedResponse</c> log
/// stream into an artifact (HAR, .http, OpenAPI/TypeSpec spec, mock file) on
/// <c>AfterRecordingStopAsync</c>. These plugins write their output to the process current
/// working directory, so each test redirects the CWD to a temp folder (assembly test
/// parallelization is disabled — see TestParallelization.cs) and asserts both the stored
/// report and the generated file.
/// </summary>
public sealed class GenerationPluginsIntegrationTests
{
    private static ISet<UrlToWatch> Watch => KestrelProxyHarness.BuildUrlsToWatch("api.contoso.com");

    private static RecordingArgs Recording(IEnumerable<RequestLog> logs) =>
        new(logs)
        {
            GlobalData = new() { [ProxyUtils.ReportsKey] = new Dictionary<string, object>() },
        };

    private static RequestLog SampleExchange() =>
        TestExchange
            .Request("GET", "https://api.contoso.com/users", headers: [("Accept", "application/json")])
            .WithResponse(
                HttpStatusCode.OK,
                headers: [("Content-Type", "application/json")],
                body: """[ { "id": 1, "name": "alpha" } ]""")
            .AsRequestLog(MessageType.InterceptedResponse);

    /// <summary>
    /// Runs <paramref name="action"/> with the process CWD redirected to a fresh temp
    /// directory, returning the directory so the caller can inspect generated files.
    /// </summary>
    private static async Task<DirectoryInfo> InTempCwdAsync(Func<Task> action)
    {
        var dir = Directory.CreateTempSubdirectory("devproxy-gen-");
        var originalCwd = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(dir.FullName);
        try
        {
            await action();
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
        }

        return dir;
    }

    [Fact]
    public async Task HarGenerator_WritesHarFile()
    {
        var plugin = new HarGeneratorPlugin(
            TestDefaults.HttpClient,
            NullLogger<HarGeneratorPlugin>.Instance,
            Watch,
            new TestProxyConfiguration(),
            PluginConfig.Empty());

        var args = Recording([SampleExchange()]);
        var dir = await InTempCwdAsync(() => plugin.AfterRecordingStopAsync(args, CancellationToken.None));
        try
        {
            var har = dir.GetFiles("devproxy-*.har").Single();
            var content = await File.ReadAllTextAsync(har.FullName);
            Assert.Contains("api.contoso.com/users", content, StringComparison.Ordinal);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HarGenerator_RedactsCookiesAndSensitiveQueryParameters()
    {
        var plugin = new HarGeneratorPlugin(
            TestDefaults.HttpClient,
            NullLogger<HarGeneratorPlugin>.Instance,
            Watch,
            new TestProxyConfiguration(),
            PluginConfig.Empty());

        var entry = await GenerateSingleHarEntryAsync(plugin, CookieAndSecretsExchange());
        var request = entry.GetProperty("request");
        var response = entry.GetProperty("response");

        Assert.All(request.GetProperty("cookies").EnumerateArray(), c => Assert.Equal("REDACTED", c.GetProperty("value").GetString()));
        Assert.All(response.GetProperty("cookies").EnumerateArray(), c => Assert.Equal("REDACTED", c.GetProperty("value").GetString()));
        Assert.Equal("session", response.GetProperty("cookies")[0].GetProperty("name").GetString());

        var url = request.GetProperty("url").GetString()!;
        Assert.DoesNotContain("s3cr3t", url, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", url, StringComparison.Ordinal);
        Assert.Contains("access_token=REDACTED", url, StringComparison.Ordinal);
        Assert.Contains("sig=REDACTED", url, StringComparison.Ordinal);
        Assert.Contains("page=2", url, StringComparison.Ordinal);

        var query = request.GetProperty("queryString").EnumerateArray()
            .ToDictionary(q => q.GetProperty("name").GetString()!, q => q.GetProperty("value").GetString());
        Assert.Equal("REDACTED", query["access_token"]);
        Assert.Equal("REDACTED", query["sig"]);
        Assert.Equal("2", query["page"]);
    }

    [Theory]
    [InlineData("?page")]
    [InlineData("??page")]
    [InlineData("?access_token")]
    public async Task HarGenerator_PreservesParameterLeadingQuestionMarks(string parameterName)
    {
        var plugin = new HarGeneratorPlugin(
            TestDefaults.HttpClient,
            NullLogger<HarGeneratorPlugin>.Instance,
            Watch,
            new TestProxyConfiguration(),
            PluginConfig.Empty());

        var log = TestExchange
            .Request("GET", $"https://api.contoso.com/users?{parameterName}=2&access_token=secret")
            .WithResponse(HttpStatusCode.OK)
            .AsRequestLog(MessageType.InterceptedResponse);

        var entry = await GenerateSingleHarEntryAsync(plugin, log);
        var request = entry.GetProperty("request");

        Assert.Equal($"https://api.contoso.com/users?{parameterName}=2&access_token=REDACTED",
            request.GetProperty("url").GetString());
        var query = request.GetProperty("queryString").EnumerateArray()
            .ToDictionary(q => q.GetProperty("name").GetString()!, q => q.GetProperty("value").GetString());
        Assert.Equal("2", query[parameterName]);
        Assert.Equal("REDACTED", query["access_token"]);
    }

    [Fact]
    public async Task HarGenerator_KeepsCookiesAndQueryParametersWhenIncludingSensitiveInformation()
    {
        var plugin = new HarGeneratorPlugin(
            TestDefaults.HttpClient,
            NullLogger<HarGeneratorPlugin>.Instance,
            Watch,
            new TestProxyConfiguration(),
            PluginConfig.FromJson("""{ "includeSensitiveInformation": true }"""));

        var entry = await GenerateSingleHarEntryAsync(plugin, CookieAndSecretsExchange());
        var request = entry.GetProperty("request");
        var response = entry.GetProperty("response");

        Assert.Equal("abc123", request.GetProperty("cookies")[0].GetProperty("value").GetString());
        Assert.Equal("xyz789", response.GetProperty("cookies")[0].GetProperty("value").GetString());
        Assert.Contains("access_token=s3cr3t", request.GetProperty("url").GetString(), StringComparison.Ordinal);
    }

    private static RequestLog CookieAndSecretsExchange() =>
        TestExchange
            .Request(
                "GET",
                "https://api.contoso.com/users?access_token=s3cr3t&page=2&sig=s3cr3t",
                headers: [("Cookie", "sid=abc123; theme=dark")])
            .WithResponse(
                HttpStatusCode.OK,
                headers: [("Content-Type", "application/json"), ("Set-Cookie", "session=xyz789; Path=/; HttpOnly")],
                body: "[]")
            .AsRequestLog(MessageType.InterceptedResponse);

    private static async Task<JsonElement> GenerateSingleHarEntryAsync(HarGeneratorPlugin plugin, RequestLog log)
    {
        var dir = await InTempCwdAsync(() => plugin.AfterRecordingStopAsync(Recording([log]), CancellationToken.None));
        try
        {
            var har = dir.GetFiles("devproxy-*.har").Single();
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(har.FullName));
            return doc.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray().Single().Clone();
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HarGenerator_WritesWebSocketMessages()
    {
        var plugin = new HarGeneratorPlugin(
            TestDefaults.HttpClient,
            NullLogger<HarGeneratorPlugin>.Instance,
            Watch,
            new TestProxyConfiguration(),
            PluginConfig.Empty());

        var t0 = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_500);
        var wsExchange = TestExchange.WebSocket(
            "https://api.contoso.com/socket",
            new WebSocketMessageRecord(WebSocketMessageDirection.Send, WebSocketMessageType.Text, Encoding.UTF8.GetBytes("ping"), t0),
            new WebSocketMessageRecord(WebSocketMessageDirection.Receive, WebSocketMessageType.Text, Encoding.UTF8.GetBytes("pong"), t0.AddMilliseconds(10)),
            new WebSocketMessageRecord(WebSocketMessageDirection.Send, WebSocketMessageType.Binary, new byte[] { 0x01, 0x02, 0x03 }, t0.AddMilliseconds(20)))
            .AsRequestLog(MessageType.InterceptedResponse);

        var args = Recording([wsExchange]);
        var dir = await InTempCwdAsync(() => plugin.AfterRecordingStopAsync(args, CancellationToken.None));
        try
        {
            var har = dir.GetFiles("devproxy-*.har").Single();
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(har.FullName));
            var entry = doc.RootElement.GetProperty("log").GetProperty("entries").EnumerateArray().Single();

            Assert.Equal("websocket", entry.GetProperty("_resourceType").GetString());

            var messages = entry.GetProperty("_webSocketMessages").EnumerateArray().ToArray();
            Assert.Equal(3, messages.Length);

            // send text "ping": type=send, opcode=1 (RFC 6455 text), data is raw UTF-8.
            Assert.Equal("send", messages[0].GetProperty("type").GetString());
            Assert.Equal(1, messages[0].GetProperty("opcode").GetInt32());
            Assert.Equal("ping", messages[0].GetProperty("data").GetString());
            Assert.Equal(1_700_000_000.5, messages[0].GetProperty("time").GetDouble(), 3);

            // receive text "pong".
            Assert.Equal("receive", messages[1].GetProperty("type").GetString());
            Assert.Equal(1, messages[1].GetProperty("opcode").GetInt32());
            Assert.Equal("pong", messages[1].GetProperty("data").GetString());

            // send binary: opcode=2 (RFC 6455 binary), data is base64.
            Assert.Equal("send", messages[2].GetProperty("type").GetString());
            Assert.Equal(2, messages[2].GetProperty("opcode").GetInt32());
            Assert.Equal(Convert.ToBase64String(new byte[] { 0x01, 0x02, 0x03 }), messages[2].GetProperty("data").GetString());
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static MockGeneratorPlugin CreateMockGenerator(string configJson = "{}", params string[] urlsToWatch) =>
        new(
            TestDefaults.HttpClient,
            NullLogger<MockGeneratorPlugin>.Instance,
            UrlsToWatch(urlsToWatch.Length > 0 ? urlsToWatch : ["https://api.contoso.com/*"]),
            new TestProxyConfiguration(),
            PluginConfig.FromJson(configJson));

    // builds urlsToWatch the way Dev Proxy does from config patterns
    private static HashSet<UrlToWatch> UrlsToWatch(IEnumerable<string> patterns) =>
        [.. patterns.Select(p => new UrlToWatch(
            new Regex(ProxyUtils.PatternToRegex(p.TrimStart('!')), RegexOptions.IgnoreCase),
            p.StartsWith('!')))];

    private static async Task<(DirectoryInfo Dir, DirectoryInfo Folder)> GenerateMocksAsync(MockGeneratorPlugin plugin, IEnumerable<RequestLog> logs)
    {
        var dir = await InTempCwdAsync(() => plugin.AfterRecordingStopAsync(Recording(logs), CancellationToken.None));
        return (dir, dir.GetDirectories("mocks-*").Single());
    }

    private static JsonElement[] ReadMocks(DirectoryInfo folder)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder.FullName, "mocks.json")));
        return [.. doc.RootElement.GetProperty("mocks").EnumerateArray().Select(m => m.Clone())];
    }

    private static RequestLog JsonExchange(string method, string url, string responseBody, string? requestBody = null, string requestContentType = "application/json") =>
        TestExchange
            .Request(method, url, headers: requestBody is null ? null : [("Content-Type", requestContentType)], body: requestBody)
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: responseBody)
            .AsRequestLog(MessageType.InterceptedResponse);

    [Fact]
    public async Task MockGenerator_WritesSelfContainedFolder()
    {
        var plugin = CreateMockGenerator();

        var (dir, folder) = await GenerateMocksAsync(plugin, [
            SampleExchange(),
            TestExchange
                .Request("GET", "https://api.contoso.com/logo")
                .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "image/png")], body: "png-bytes")
                .AsRequestLog(MessageType.InterceptedResponse)]);
        try
        {
            var mocks = ReadMocks(folder);
            Assert.Contains(mocks, m => m.GetProperty("request").GetProperty("url").GetString() == "https://api.contoso.com/users");
            var binary = Assert.Single(mocks, m => m.GetProperty("request").GetProperty("url").GetString() == "https://api.contoso.com/logo");
            var bodyFile = binary.GetProperty("response").GetProperty("body").GetString()!;
            Assert.Equal("png-bytes", await File.ReadAllTextAsync(Path.Combine(folder.FullName, bodyFile[1..])));

            using var config = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder.FullName, "devproxyrc.json")));
            Assert.Equal("MockResponsePlugin", config.RootElement.GetProperty("plugins")[0].GetProperty("name").GetString());
            Assert.Equal("https://api.contoso.com/*", config.RootElement.GetProperty("urlsToWatch").EnumerateArray().Single().GetString());
            var mockResponsePlugin = config.RootElement.GetProperty("mockResponsePlugin");
            Assert.Equal("mocks.json", mockResponsePlugin.GetProperty("mocksFile").GetString());
            Assert.True(mockResponsePlugin.GetProperty("blockUnmockedRequests").GetBoolean());

            Assert.Empty(dir.GetFiles());
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_KeepsRecordedOrderAndNumbersRepeatedRequests()
    {
        var plugin = CreateMockGenerator();

        // enough entries to exceed the insertion-sort threshold of an unstable sort
        const int count = 40;
        var logs = Enumerable.Range(0, count)
            .Select(i => JsonExchange("GET", i % 2 == 0 ? "https://api.contoso.com/a" : "https://api.contoso.com/b", $$"""{ "seq": {{i}} }"""))
            .ToList();

        var (dir, folder) = await GenerateMocksAsync(plugin, logs);
        try
        {
            var mocks = ReadMocks(folder)
                .Select(m => (
                    Url: m.GetProperty("request").GetProperty("url").GetString()!,
                    Nth: m.GetProperty("request").GetProperty("nth").GetInt32(),
                    Seq: m.GetProperty("response").GetProperty("body").GetProperty("seq").GetInt32()))
                .ToArray();

            var expected = Enumerable.Range(0, count).Where(i => i % 2 == 1)
                .Select(i => ("https://api.contoso.com/b", (i / 2) + 1, i))
                .Concat(Enumerable.Range(0, count).Where(i => i % 2 == 0)
                    .Select(i => ("https://api.contoso.com/a", (i / 2) + 1, i)));
            Assert.Equal(expected, mocks);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_WritesEachRecordingToANewFolder()
    {
        var plugin = CreateMockGenerator();
        var dir = await InTempCwdAsync(async () =>
        {
            await plugin.AfterRecordingStopAsync(Recording([SampleExchange()]), CancellationToken.None);
            await plugin.AfterRecordingStopAsync(Recording([JsonExchange("GET", "https://api.contoso.com/other", "{}")]), CancellationToken.None);
        });
        try
        {
            // exports in the same second get separate folders
            var folders = dir.GetDirectories("mocks-*");
            Assert.Equal(2, folders.Length);
            Assert.All(folders, f => Assert.Single(ReadMocks(f)));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_GivesConcurrentExportsSeparateFolders()
    {
        var plugin = CreateMockGenerator();
        var urls = Enumerable.Range(1, 16).Select(i => $"https://api.contoso.com/items/{i}").ToArray();
        var dir = await InTempCwdAsync(() => Task.WhenAll(urls.Select(url => Task.Run(() =>
            plugin.AfterRecordingStopAsync(Recording([JsonExchange("GET", url, "{}")]), CancellationToken.None)))));
        try
        {
            var folders = dir.GetDirectories("mocks-*");
            Assert.Equal(urls.Length, folders.Length);
            Assert.Equal(urls.Order(), folders.Select(f => Assert.Single(ReadMocks(f)).GetProperty("request").GetProperty("url").GetString()).Order());
            // no temporary folders are left behind
            Assert.Equal(folders.Length, dir.GetFileSystemInfos().Length);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_NumbersConcurrentRequestsInArrivalOrder()
    {
        var plugin = CreateMockGenerator();
        static TestExchange Exchange(string body) => TestExchange
            .Request("GET", "https://api.contoso.com/status")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: body);
        var beforeRecording = Exchange("""{ "call": 0 }""");
        var first = Exchange("""{ "call": 1 }""");
        var second = Exchange("""{ "call": 2 }""");

        // the response to the second request completes before the first one
        var (dir, folder) = await GenerateMocksAsync(plugin, [
            first.AsRequestLog(MessageType.InterceptedRequest),
            second.AsRequestLog(MessageType.InterceptedRequest),
            second.AsRequestLog(MessageType.InterceptedResponse),
            first.AsRequestLog(MessageType.InterceptedResponse),
            beforeRecording.AsRequestLog(MessageType.InterceptedResponse)]);
        try
        {
            Assert.Equal(
                [(0, 1), (1, 2), (2, 3)],
                ReadMocks(folder).Select(m => (
                    m.GetProperty("response").GetProperty("body").GetProperty("call").GetInt32(),
                    m.GetProperty("request").GetProperty("nth").GetInt32())));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_CollapsesRepeatedRequestsWithTheSameResponse()
    {
        var plugin = CreateMockGenerator();

        var (dir, folder) = await GenerateMocksAsync(plugin, [
            JsonExchange("GET", "https://api.contoso.com/items", "[]"),
            JsonExchange("GET", "https://api.contoso.com/items", "[]")]);
        try
        {
            var mock = Assert.Single(ReadMocks(folder));
            Assert.False(mock.GetProperty("request").TryGetProperty("nth", out _));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_KeepsResponsesWithDifferentRepeatedHeaderOrder()
    {
        var plugin = CreateMockGenerator();

        RequestLog Response(string first, string second) => TestExchange
            .Request("GET", "https://api.contoso.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json"), ("Link", first), ("Link", second)], body: "[]")
            .AsRequestLog(MessageType.InterceptedResponse);

        var (dir, folder) = await GenerateMocksAsync(plugin, [
            Response("<https://api.contoso.com/a>", "<https://api.contoso.com/b>"),
            Response("<https://api.contoso.com/b>", "<https://api.contoso.com/a>")]);
        try
        {
            Assert.Equal(2, ReadMocks(folder).Length);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_NumbersRepeatedRequestsWhoseResponseHeadersDiffer()
    {
        var plugin = CreateMockGenerator();

        RequestLog Redirect(string location, string date) => TestExchange
            .Request("GET", "https://api.contoso.com/next")
            .WithResponse(HttpStatusCode.Found, headers: [("Location", location), ("Date", date)])
            .AsRequestLog(MessageType.InterceptedResponse);

        var (dir, folder) = await GenerateMocksAsync(plugin, [
            Redirect("https://api.contoso.com/a", "Mon, 01 Jan 2024 00:00:00 GMT"),
            Redirect("https://api.contoso.com/b", "Mon, 01 Jan 2024 00:00:01 GMT"),
            Redirect("https://api.contoso.com/b", "Mon, 01 Jan 2024 00:00:02 GMT")]);
        try
        {
            var mocks = ReadMocks(folder);
            Assert.Equal([1, 2, 3], mocks.Select(m => m.GetProperty("request").GetProperty("nth").GetInt32()));
            Assert.Equal(
                ["https://api.contoso.com/a", "https://api.contoso.com/b", "https://api.contoso.com/b"],
                mocks.Select(m => m.GetProperty("response").GetProperty("headers").EnumerateArray()
                    .Single(h => h.GetProperty("name").GetString() == "Location").GetProperty("value").GetString()));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_RedactsStructuredJsonAndKeepsLargeNumbers()
    {
        var plugin = CreateMockGenerator();

        var (dir, folder) = await GenerateMocksAsync(plugin, [
            TestExchange
                .Request("GET", "https://api.contoso.com/session")
                .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/vnd.api+json; charset=utf-8")], body: """{ "access_token": "canary-token", "value": 1e100, "price": 0.1234567890123456789012345678, "items": [{ "secret": "canary-item", "id": 12345678901234567890123 }, { "secret": "canary-item" }], "refresh_token": "canary-token" }""")
                .AsRequestLog(MessageType.InterceptedResponse),
            JsonExchange("GET", "https://api.contoso.com/duplicate", """{ "access_token": "canary-duplicate", "access_token": "x" }""")]);
        try
        {
            Assert.Empty(folder.GetFiles("*.bin"));
            Assert.DoesNotContain("canary", await ReadFolderAsync(folder), StringComparison.Ordinal);
            var body = Assert.Single(ReadMocks(folder), m => m.GetProperty("request").GetProperty("url").GetString()!.EndsWith("/session", StringComparison.Ordinal)).GetProperty("response").GetProperty("body");
            Assert.Equal("REDACTED", body.GetProperty("access_token").GetString());
            Assert.Equal("1e100", body.GetProperty("value").GetRawText());
            Assert.Equal("0.1234567890123456789012345678", body.GetProperty("price").GetRawText());
            Assert.Equal("REDACTED", body.GetProperty("items")[0].GetProperty("secret").GetString());
            Assert.Equal("12345678901234567890123", body.GetProperty("items")[0].GetProperty("id").GetRawText());
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_SkipsRecordingWithoutCompletedRequests()
    {
        var plugin = CreateMockGenerator();
        var dir = await InTempCwdAsync(() => plugin.AfterRecordingStopAsync(
            Recording([TestExchange.Request("GET", "https://api.contoso.com/pending").AsRequestLog(MessageType.InterceptedRequest)]),
            CancellationToken.None));
        try
        {
            Assert.Empty(dir.GetFileSystemInfos());
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static IEnumerable<RequestLog> SessionWithSecrets() => [
        TestExchange
            .Request(
                "GET",
                "https://api.contoso.com/me?api_key=canary-query&page=2&x-api-key=canary-apikey",
                headers: [("Authorization", "Bearer canary-auth")])
            .WithResponse(
                HttpStatusCode.OK,
                headers: [("Content-Type", "application/json"), ("Set-Cookie", "session=canary-cookie; Path=/; HttpOnly")],
                body: """{ "name": "Alex", "email": "canary-email@contoso.com", "createdAt": "2024-01-01T00:00:00Z" }""")
            .AsRequestLog(MessageType.InterceptedResponse),
        TestExchange
            .Request("POST", "https://api.contoso.com/token", headers: [("Content-Type", "application/x-www-form-urlencoded")], body: "client_secret=canary-secret")
            .WithResponse(
                HttpStatusCode.OK,
                headers: [("Content-Type", "application/json")],
                body: """{ "token_type": "Bearer", "access_token": "canary-token", "expires_in": 3599, "nested": { "refresh_token": "canary-refresh", "ClientSecret": "canary-pascal" } }""")
            .AsRequestLog(MessageType.InterceptedResponse),
        TestExchange
            .Request("GET", "https://api.contoso.com/authorize")
            .WithResponse(
                HttpStatusCode.Redirect,
                headers: [("Location", "https://app.contoso.com/callback?code=canary-code&state=s1#access_token=canary-fragment&state=s1")])
            .AsRequestLog(MessageType.InterceptedResponse),
        TestExchange
            .Request("GET", "https://api.contoso.com/items")
            .WithResponse(
                HttpStatusCode.OK,
                headers: [("Content-Type", "application/json"), ("Link", "<https://api.contoso.com/items?page=2&api_key=canary-link>; rel=\"next\", <https://api.contoso.com/items?page=9>; rel=\"last\"")],
                body: "[]")
            .AsRequestLog(MessageType.InterceptedResponse)];

    private static readonly string[] Canaries = ["canary-query", "canary-auth", "canary-cookie", "canary-email", "canary-secret", "canary-token", "canary-refresh", "canary-pascal", "canary-code", "canary-fragment", "canary-apikey", "canary-link"];

    private static async Task<string> ReadFolderAsync(DirectoryInfo folder) =>
        string.Join('\n', await Task.WhenAll(folder.GetFiles("*", SearchOption.AllDirectories).Select(f => File.ReadAllTextAsync(f.FullName))));

    [Fact]
    public async Task MockGenerator_RedactsSecretsByDefault()
    {
        var plugin = CreateMockGenerator("""{ "redactJsonPaths": [ "$..email" ], "matchRequestBody": true }""");

        var (dir, folder) = await GenerateMocksAsync(plugin, SessionWithSecrets());
        try
        {
            var content = await ReadFolderAsync(folder);
            Assert.All(Canaries, c => Assert.DoesNotContain(c, content, StringComparison.Ordinal));

            var mocks = ReadMocks(folder);
            var me = mocks.Single(m => m.GetProperty("request").GetProperty("url").GetString()!.Contains("/me", StringComparison.Ordinal));
            Assert.Equal("https://api.contoso.com/me?api_key=*&page=2&x-api-key=*", me.GetProperty("request").GetProperty("url").GetString());
            Assert.Contains(me.GetProperty("response").GetProperty("headers").EnumerateArray(), h =>
                h.GetProperty("name").GetString() == "Set-Cookie" &&
                h.GetProperty("value").GetString() == "session=REDACTED; Path=/; HttpOnly");
            var meBody = me.GetProperty("response").GetProperty("body");
            Assert.Equal("Alex", meBody.GetProperty("name").GetString());
            Assert.Equal("REDACTED", meBody.GetProperty("email").GetString());
            Assert.Equal("2024-01-01T00:00:00Z", meBody.GetProperty("createdAt").GetString());

            var token = mocks.Single(m => m.GetProperty("request").GetProperty("method").GetString() == "POST").GetProperty("response").GetProperty("body");
            Assert.Equal("REDACTED", token.GetProperty("access_token").GetString());
            Assert.Equal("REDACTED", token.GetProperty("nested").GetProperty("refresh_token").GetString());
            Assert.Equal(3599, token.GetProperty("expires_in").GetInt32());
            Assert.Equal("REDACTED", token.GetProperty("nested").GetProperty("ClientSecret").GetString());

            var redirect = mocks.Single(m => m.GetProperty("request").GetProperty("url").GetString()!.EndsWith("/authorize", StringComparison.Ordinal));
            Assert.Contains(redirect.GetProperty("response").GetProperty("headers").EnumerateArray(), h =>
                h.GetProperty("name").GetString() == "Location" &&
                h.GetProperty("value").GetString() == "https://app.contoso.com/callback?code=REDACTED&state=s1#access_token=REDACTED&state=s1");

            var items = mocks.Single(m => m.GetProperty("request").GetProperty("url").GetString()!.EndsWith("/items", StringComparison.Ordinal));
            Assert.Contains(items.GetProperty("response").GetProperty("headers").EnumerateArray(), h =>
                h.GetProperty("name").GetString() == "Link" &&
                h.GetProperty("value").GetString() == "<https://api.contoso.com/items?page=2&api_key=REDACTED>; rel=\"next\", <https://api.contoso.com/items?page=9>; rel=\"last\"");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_KeepsSecretsWhenIncludingSensitiveInformation()
    {
        var plugin = CreateMockGenerator("""{ "includeSensitiveInformation": true }""");

        var (dir, folder) = await GenerateMocksAsync(plugin, SessionWithSecrets());
        try
        {
            var content = await ReadFolderAsync(folder);
            Assert.Contains("canary-query", content, StringComparison.Ordinal);
            Assert.Contains("canary-cookie", content, StringComparison.Ordinal);
            Assert.Contains("canary-token", content, StringComparison.Ordinal);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_MatchesWriteRequestsByBodyWhenConfigured()
    {
        var plugin = CreateMockGenerator("""{ "matchRequestBody": true }""");

        var (dir, folder) = await GenerateMocksAsync(plugin, [
            JsonExchange("POST", "https://api.contoso.com/items", """{ "id": 1 }""", """{"name":"alpha"}"""),
            JsonExchange("POST", "https://api.contoso.com/items", """{ "id": 2 }""", """{"name":"beta"}"""),
            JsonExchange("POST", "https://api.contoso.com/login", """{ "ok": true }""", """{"password":"p1"}"""),
            JsonExchange("POST", "https://api.contoso.com/login", """{ "ok": false }""", """{"password":"p2"}"""),
            JsonExchange("POST", "https://api.contoso.com/search", """{ "hits": 1 }""", "q=a", "application/x-www-form-urlencoded"),
            JsonExchange("POST", "https://api.contoso.com/search", """{ "hits": 2 }""", "q=ab", "application/x-www-form-urlencoded"),
            JsonExchange("POST", "https://api.contoso.com/events", """{ "ok": 1 }""", "{\"a\":1}\n{\"password\":\"p1\"}", "application/x-ndjson"),
            JsonExchange("POST", "https://api.contoso.com/events", """{ "ok": 2 }""", "{\"a\":2}\n{\"b\":2}", "application/x-ndjson"),
            JsonExchange("POST", "https://api.contoso.com/orders", """{ "id": 1 }""", """{"payload":{"password":"p1"},"payload":{}}"""),
            JsonExchange("POST", "https://api.contoso.com/orders", """{ "id": 2 }""", """{"payload":{"name":"b"}}""")]);
        try
        {
            var requests = ReadMocks(folder).Select(m => m.GetProperty("request")).ToArray();
            var items = requests.Where(r => r.GetProperty("url").GetString()!.EndsWith("/items", StringComparison.Ordinal)).ToArray();
            Assert.Equal(["""{"name":"alpha"}""", """{"name":"beta"}"""], items.Select(r => r.GetProperty("bodyFragment").GetString()));
            Assert.All(items, r => Assert.False(r.TryGetProperty("nth", out _)));

            // bodies with sensitive values (also after the first NDJSON value or
            // in a duplicate property), and bodies that overlap, aren't told
            // apart by fragment and replay in order instead
            foreach (var path in new[] { "/login", "/search", "/events", "/orders" })
            {
                var replayedInOrder = requests.Where(r => r.GetProperty("url").GetString()!.EndsWith(path, StringComparison.Ordinal)).ToArray();
                Assert.All(replayedInOrder, r => Assert.False(r.TryGetProperty("bodyFragment", out _)));
                Assert.Equal([1, 2], replayedInOrder.Select(r => r.GetProperty("nth").GetInt32()));
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_KeepsCamelCaseFormCredentialsOutOfBodyFragments()
    {
        var plugin = CreateMockGenerator("""{ "matchRequestBody": true }""");

        var (dir, folder) = await GenerateMocksAsync(plugin, [
            JsonExchange("POST", "https://api.contoso.com/token", """{ "ok": 1 }""", "clientSecret=canary-one", "application/x-www-form-urlencoded"),
            JsonExchange("POST", "https://api.contoso.com/token", """{ "ok": 2 }""", "clientSecret=canary-two", "application/x-www-form-urlencoded")]);
        try
        {
            var content = await ReadFolderAsync(folder);
            Assert.DoesNotContain("canary-", content, StringComparison.Ordinal);
            Assert.Equal([1, 2], ReadMocks(folder).Select(m => m.GetProperty("request").GetProperty("nth").GetInt32()));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_ReplaysMovedFolderInRecordedOrder()
    {
        var generator = CreateMockGenerator();
        var (dir, folder) = await GenerateMocksAsync(generator, [
            JsonExchange("GET", "https://api.contoso.com/items", "[]"),
            JsonExchange("POST", "https://api.contoso.com/items", """{ "id": 1 }""", """{ "name": "alpha" }"""),
            JsonExchange("GET", "https://api.contoso.com/items", """[ { "id": 1 } ]""")]);
        var moved = Directory.CreateTempSubdirectory("devproxy-replay-");
        try
        {
            var replayFolder = Path.Combine(moved.FullName, "recording");
            Directory.Move(folder.FullName, replayFolder);

            using var replay = await ReplayHost.StartAsync(replayFolder);

            Task<(HttpStatusCode Status, string Body)> SendAsync(string method, string? body = null) =>
                replay.SendAsync(method, "https://api.contoso.com/items", body);

            var first = await SendAsync("GET");
            Assert.Equal(HttpStatusCode.OK, first.Status);
            Assert.Equal("[]", JsonSerializer.Serialize(JsonElement.Parse(first.Body)));

            var created = await SendAsync("POST", """{ "name": "alpha" }""");
            Assert.Equal(1, JsonElement.Parse(created.Body).GetProperty("id").GetInt32());

            var second = await SendAsync("GET");
            Assert.Equal(1, JsonElement.Parse(second.Body)[0].GetProperty("id").GetInt32());

            // an unexpected request fails locally instead of reaching the API
            var third = await SendAsync("GET");
            Assert.Equal(HttpStatusCode.BadGateway, third.Status);
        }
        finally
        {
            dir.Delete(recursive: true);
            moved.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_ReplaysRedactedQueriesThatOverlapInRecordedOrder()
    {
        var generator = CreateMockGenerator();
        var (dir, folder) = await GenerateMocksAsync(generator, [
            JsonExchange("GET", "https://api.contoso.com/items?api_key=secret", """{ "page": 1 }"""),
            JsonExchange("GET", "https://api.contoso.com/items?api_key=secret&page=2", """{ "page": 2 }"""),
            JsonExchange("GET", "https://api.contoso.com/items?api_key=secret", """{ "page": 1, "updated": true }""")]);
        try
        {
            using var replay = await ReplayHost.StartAsync(folder.FullName);

            // the wildcard for the redacted key also matches the URL with the
            // extra parameter, which advances its nth counter during replay
            Assert.Equal("""{"page":1}""", JsonSerializer.Serialize(JsonElement.Parse((await replay.SendAsync("GET", "https://api.contoso.com/items?api_key=other")).Body)));
            Assert.Equal("""{"page":2}""", JsonSerializer.Serialize(JsonElement.Parse((await replay.SendAsync("GET", "https://api.contoso.com/items?api_key=other&page=2")).Body)));
            var third = await replay.SendAsync("GET", "https://api.contoso.com/items?api_key=other");
            Assert.Equal(HttpStatusCode.OK, third.Status);
            Assert.Equal("""{"page":1,"updated":true}""", JsonSerializer.Serialize(JsonElement.Parse(third.Body)));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_ReplaysJsonStringResponsesVerbatim()
    {
        var plugin = CreateMockGenerator();
        var (dir, folder) = await GenerateMocksAsync(plugin, [
            JsonExchange("GET", "https://api.contoso.com/status", "\"ok\""),
            JsonExchange("GET", "https://api.contoso.com/file", "\"@devproxyrc.json\"")]);
        try
        {
            using var replay = await ReplayHost.StartAsync(folder.FullName);
            Assert.Equal("\"ok\"", (await replay.SendAsync("GET", "https://api.contoso.com/status")).Body);
            Assert.Equal("\"@devproxyrc.json\"", (await replay.SendAsync("GET", "https://api.contoso.com/file")).Body);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_KeepsNonUtf8JsonInItsCharset()
    {
        var plugin = CreateMockGenerator();
        var latin1 = Encoding.Latin1;
        var (dir, folder) = await GenerateMocksAsync(plugin, [
            TestExchange
                .Request("GET", "https://api.contoso.com/latin1")
                .WithResponse(HttpStatusCode.OK, [("Content-Type", "application/json; charset=iso-8859-1")], latin1.GetBytes("""{ "name": "Zoë", "city": "\u6771\u4eac", "access_token": "canary" }"""))
                .AsRequestLog(MessageType.InterceptedResponse)]);
        try
        {
            var mock = Assert.Single(ReadMocks(folder));
            var file = mock.GetProperty("response").GetProperty("body").GetString()!;
            Assert.StartsWith("@", file, StringComparison.Ordinal);
            var json = JsonElement.Parse(latin1.GetString(await File.ReadAllBytesAsync(Path.Combine(folder.FullName, file[1..]))));
            Assert.Equal("Zoë", json.GetProperty("name").GetString());
            Assert.Equal("東京", json.GetProperty("city").GetString());
            Assert.Equal("REDACTED", json.GetProperty("access_token").GetString());
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_ReplayWatchesRecordedUrls()
    {
        var generator = CreateMockGenerator("{}",
            "!https://api.contoso.com/health",
            "https://api.contoso.com/*",
            "https://*.fabrikam.com/*");
        var (dir, folder) = await GenerateMocksAsync(generator, [
            JsonExchange("GET", "https://api.contoso.com/items", "[]")]);
        try
        {
            using var config = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder.FullName, "devproxyrc.json")));
            Assert.Equal(
                ["!https://api.contoso.com/health", "https://api.contoso.com/*", "https://*.fabrikam.com/*"],
                config.RootElement.GetProperty("urlsToWatch").EnumerateArray().Select(u => u.GetString()));

            using var replay = await ReplayHost.StartAsync(folder.FullName);

            Assert.Equal(HttpStatusCode.OK, (await replay.SendIfWatchedAsync("GET", "https://api.contoso.com/items"))?.Status);
            // watched hosts without recorded mocks fail locally instead of reaching the API
            Assert.Equal(HttpStatusCode.BadGateway, (await replay.SendIfWatchedAsync("GET", "https://api.contoso.com/orders"))?.Status);
            Assert.Equal(HttpStatusCode.BadGateway, (await replay.SendIfWatchedAsync("GET", "https://login.fabrikam.com/token"))?.Status);
            // excluded and unwatched URLs pass through
            Assert.Null(await replay.SendIfWatchedAsync("GET", "https://api.contoso.com/health"));
            Assert.Null(await replay.SendIfWatchedAsync("GET", "https://example.com/"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_ReplayWatchesUrlsWithLiteralDollarSigns()
    {
        var generator = CreateMockGenerator("{}", "https://api.contoso.com/price$");
        var (dir, folder) = await GenerateMocksAsync(generator, [
            JsonExchange("GET", "https://api.contoso.com/price$", "[]")]);
        try
        {
            using var config = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder.FullName, "devproxyrc.json")));
            Assert.Equal("https://api.contoso.com/price$", config.RootElement.GetProperty("urlsToWatch").EnumerateArray().Single().GetString());

            using var replay = await ReplayHost.StartAsync(folder.FullName);
            Assert.Equal(HttpStatusCode.OK, (await replay.SendIfWatchedAsync("GET", "https://api.contoso.com/price$"))?.Status);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_RedactsCredentialsInWatchedUrls()
    {
        var generator = CreateMockGenerator("{}", "https://api.contoso.com/items?api_key=canary");
        var (dir, folder) = await GenerateMocksAsync(generator, [
            JsonExchange("GET", "https://api.contoso.com/items?api_key=canary", "[]")]);
        try
        {
            using var config = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder.FullName, "devproxyrc.json")));
            Assert.Equal("https://api.contoso.com/items?api_key=*", config.RootElement.GetProperty("urlsToWatch").EnumerateArray().Single().GetString());

            using var replay = await ReplayHost.StartAsync(folder.FullName);
            Assert.Equal(HttpStatusCode.OK, (await replay.SendIfWatchedAsync("GET", "https://api.contoso.com/items?api_key=other"))?.Status);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_DropsRedactedExclusionsThatMatchRecordedRequests()
    {
        var generator = CreateMockGenerator("{}",
            "!https://api.contoso.com/items?api_key=excluded",
            "!https://api.contoso.com/health?token=excluded",
            "https://api.contoso.com/*");
        var (dir, folder) = await GenerateMocksAsync(generator, [
            JsonExchange("GET", "https://api.contoso.com/items?api_key=recorded", "[]")]);
        try
        {
            using var config = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder.FullName, "devproxyrc.json")));
            Assert.Equal(
                ["!https://api.contoso.com/health?token=*", "https://api.contoso.com/*"],
                config.RootElement.GetProperty("urlsToWatch").EnumerateArray().Select(u => u.GetString()));

            using var replay = await ReplayHost.StartAsync(folder.FullName);
            Assert.Equal(HttpStatusCode.OK, (await replay.SendIfWatchedAsync("GET", "https://api.contoso.com/items?api_key=recorded"))?.Status);
            Assert.Null(await replay.SendIfWatchedAsync("GET", "https://api.contoso.com/health?token=other"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_RecordsTheOriginalUrlOfRewrittenRequests()
    {
        var generator = CreateMockGenerator();
        var rewritten = JsonExchange("GET", "https://api.contoso.com/items?api_key=canary", "[]");
        // RewritePlugin routes the request to an emulator but keeps its original URL
        rewritten.Context!.Session.Request.Url = "http://localhost:5000/items?api_key=canary";

        var (dir, folder) = await GenerateMocksAsync(generator, [rewritten]);
        try
        {
            var mock = Assert.Single(ReadMocks(folder));
            Assert.Equal("https://api.contoso.com/items?api_key=*", mock.GetProperty("request").GetProperty("url").GetString());

            using var replay = await ReplayHost.StartAsync(folder.FullName);
            Assert.Equal(HttpStatusCode.OK, (await replay.SendIfWatchedAsync("GET", "https://api.contoso.com/items?api_key=other"))?.Status);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MockGenerator_KeepsEmptyResponsesInRecordedSequences()
    {
        var generator = CreateMockGenerator();
        static RequestLog Empty(string url) => TestExchange
            .Request("GET", url)
            .WithResponse(HttpStatusCode.OK)
            .AsRequestLog(MessageType.InterceptedResponse);

        var (dir, folder) = await GenerateMocksAsync(generator, [
            JsonExchange("GET", "https://api.contoso.com/status", """{ "state": "a" }"""),
            Empty("https://api.contoso.com/status"),
            JsonExchange("GET", "https://api.contoso.com/status", """{ "state": "b" }"""),
            Empty("https://api.contoso.com/ping")]);
        try
        {
            // a lone empty response is skipped
            Assert.DoesNotContain(ReadMocks(folder), m => m.GetProperty("request").GetProperty("url").GetString() == "https://api.contoso.com/ping");

            using var replay = await ReplayHost.StartAsync(folder.FullName);
            var first = await replay.SendAsync("GET", "https://api.contoso.com/status");
            var second = await replay.SendAsync("GET", "https://api.contoso.com/status");
            var third = await replay.SendAsync("GET", "https://api.contoso.com/status");

            Assert.Equal((HttpStatusCode.OK, "a"), (first.Status, JsonElement.Parse(first.Body).GetProperty("state").GetString()));
            Assert.Equal((HttpStatusCode.OK, string.Empty), second);
            Assert.Equal((HttpStatusCode.OK, "b"), (third.Status, JsonElement.Parse(third.Body).GetProperty("state").GetString()));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Replays a generated mocks folder with MockResponsePlugin, configured
    /// with the folder's devproxyrc.json.
    /// </summary>
    private sealed class ReplayHost : IDisposable
    {
        private readonly MockResponsePlugin _plugin;
        private readonly PluginTestHost _host;
        private readonly ISet<UrlToWatch> _urlsToWatch;

        private ReplayHost(MockResponsePlugin plugin, PluginTestHost host, ISet<UrlToWatch> urlsToWatch)
        {
            _plugin = plugin;
            _host = host;
            _urlsToWatch = urlsToWatch;
        }

        public static async Task<ReplayHost> StartAsync(string folder)
        {
            var configFile = Path.Combine(folder, "devproxyrc.json");
            using var rc = JsonDocument.Parse(await File.ReadAllTextAsync(configFile));
            var proxyConfig = new TestProxyConfiguration { ConfigFile = configFile };
            var urlsToWatch = UrlsToWatch(rc.RootElement.GetProperty("urlsToWatch").EnumerateArray().Select(u => u.GetString()!));
            var plugin = new MockResponsePlugin(
                TestDefaults.HttpClient,
                NullLogger<MockResponsePlugin>.Instance,
                urlsToWatch,
                proxyConfig,
                PluginConfig.FromJson(rc.RootElement.GetProperty("mockResponsePlugin").GetRawText()));
            var host = new PluginTestHost(proxyConfig);
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);
            var command = new RootCommand();
            foreach (var option in plugin.GetOptions())
            {
                command.Options.Add(option);
            }
            plugin.OptionsLoaded(new OptionsLoadedArgs(command.Parse([])));
            return new(plugin, host, urlsToWatch);
        }

        /// <summary>
        /// Returns <c>null</c> when the URL isn't watched, so the proxy would pass
        /// the request through to the live API.
        /// </summary>
        public async Task<(HttpStatusCode Status, string Body)?> SendIfWatchedAsync(string method, string url) =>
            ProxyUtils.MatchesUrlToWatch(_urlsToWatch, url) ? await SendAsync(method, url) : null;

        public async Task<(HttpStatusCode Status, string Body)> SendAsync(string method, string url, string? body = null)
        {
            var exchange = TestExchange.Request(method, url, headers: body is null ? null : [("Content-Type", "application/json")], body: body);
            await _plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);
            Assert.True(exchange.State.HasBeenSet);
            return (exchange.Session.Response!.StatusCode, exchange.Session.Response.BodyString);
        }

        public void Dispose()
        {
            _plugin.Dispose();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task HttpFileGenerator_WritesHttpFile()
    {
        var plugin = new HttpFileGeneratorPlugin(
            TestDefaults.HttpClient,
            NullLogger<HttpFileGeneratorPlugin>.Instance,
            Watch,
            new TestProxyConfiguration(),
            PluginConfig.Empty());

        var args = Recording([SampleExchange()]);
        var dir = await InTempCwdAsync(() => plugin.AfterRecordingStopAsync(args, CancellationToken.None));
        try
        {
            var report = Assert.IsType<HttpFileGeneratorPluginReport>(
                ((Dictionary<string, object>)args.GlobalData[ProxyUtils.ReportsKey])[plugin.Name]);
            Assert.NotEmpty(report);

            var httpFile = dir.GetFiles("requests_*.http").Single();
            var content = await File.ReadAllTextAsync(httpFile.FullName);
            Assert.Contains("api.contoso.com/users", content, StringComparison.Ordinal);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OpenApiSpecGenerator_WritesSpec()
    {
        var plugin = new OpenApiSpecGeneratorPlugin(
            TestDefaults.HttpClient,
            NullLogger<OpenApiSpecGeneratorPlugin>.Instance,
            Watch,
            new DisabledLanguageModelClient(),
            new TestProxyConfiguration(),
            PluginConfig.Empty());

        var args = Recording([SampleExchange()]);
        var dir = await InTempCwdAsync(() => plugin.AfterRecordingStopAsync(args, CancellationToken.None));
        try
        {
            var report = Assert.IsType<OpenApiSpecGeneratorPluginReport>(
                ((Dictionary<string, object>)args.GlobalData[ProxyUtils.ReportsKey])[plugin.Name]);
            Assert.NotEmpty(report);
            Assert.NotEmpty(dir.GetFiles("*.json"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static async Task<JsonDocument> GenerateOpenApiSpecAsync(params RequestLog[] logs)
    {
        var plugin = new OpenApiSpecGeneratorPlugin(
            TestDefaults.HttpClient,
            NullLogger<OpenApiSpecGeneratorPlugin>.Instance,
            Watch,
            new DisabledLanguageModelClient(),
            new TestProxyConfiguration(),
            PluginConfig.Empty());

        var args = Recording(logs);
        var dir = await InTempCwdAsync(() => plugin.AfterRecordingStopAsync(args, CancellationToken.None));
        try
        {
            var spec = dir.GetFiles("*.json").Single();
            return JsonDocument.Parse(await File.ReadAllTextAsync(spec.FullName));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static string[] ParameterNames(JsonElement element, string location) =>
        [.. element.GetProperty("parameters").EnumerateArray()
            .Where(p => p.GetProperty("in").GetString() == location)
            .Select(p => p.GetProperty("name").GetString()!)];

    [Fact]
    public async Task OpenApiSpecGenerator_IncludesParametersAndResponseHeaders()
    {
        var exchange = TestExchange
            .Request(
                "GET",
                "https://api.contoso.com/users/123?$select=name",
                headers: [("Accept", "application/json"), ("X-Custom-Request", "foo")])
            .WithResponse(
                HttpStatusCode.OK,
                headers: [("Content-Type", "application/json"), ("X-Custom-Response", "bar")],
                body: """{ "id": 123, "name": "alpha" }""")
            .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(exchange);

        var pathItem = spec.RootElement.GetProperty("paths").GetProperty("/users/{users-id}");
        Assert.Equal(["users-id"], ParameterNames(pathItem, "path"));

        var operation = pathItem.GetProperty("get");
        Assert.Equal(["$select"], ParameterNames(operation, "query"));
        Assert.Equal(["X-Custom-Request"], ParameterNames(operation, "header"));

        var response = operation.GetProperty("responses").GetProperty("200");
        var responseHeaders = response.GetProperty("headers").EnumerateObject().Select(h => h.Name).ToArray();
        Assert.Equal(["X-Custom-Response"], responseHeaders);
        Assert.True(response.GetProperty("content").TryGetProperty("application/json", out _));
    }

    [Fact]
    public async Task OpenApiSpecGenerator_MergesParametersAcrossRequests()
    {
        static RequestLog Exchange(string url) =>
            TestExchange
                .Request("GET", url)
                .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: """[]""")
                .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(
            Exchange("https://api.contoso.com/users?$top=1"),
            Exchange("https://api.contoso.com/users?$top=2&$skip=1"));

        var operation = spec.RootElement.GetProperty("paths").GetProperty("/users").GetProperty("get");
        Assert.Equal(["$top", "$skip"], ParameterNames(operation, "query"));
    }

    [Fact]
    public async Task OpenApiSpecGenerator_DeduplicatesRepeatedHeaders()
    {
        var exchange = TestExchange
            .Request("GET", "https://api.contoso.com/users", headers: [("X-Custom-Request", "a"), ("x-custom-request", "b")])
            .WithResponse(
                HttpStatusCode.OK,
                headers: [("Content-Type", "application/json"), ("X-Custom-Response", "a"), ("x-custom-response", "b")],
                body: """[]""")
            .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(exchange);

        var operation = spec.RootElement.GetProperty("paths").GetProperty("/users").GetProperty("get");
        Assert.Equal(["X-Custom-Request"], ParameterNames(operation, "header"));
        var responseHeaders = operation.GetProperty("responses").GetProperty("200").GetProperty("headers").EnumerateObject().Select(h => h.Name).ToArray();
        Assert.Equal(["X-Custom-Response"], responseHeaders);
    }

    [Fact]
    public async Task OpenApiSpecGenerator_GeneratesUniquePathParameterNames()
    {
        var exchange = TestExchange
            .Request("GET", "https://api.contoso.com/tiles/12/3456/7890")
            .WithResponse(HttpStatusCode.NoContent)
            .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(exchange);

        var pathItem = spec.RootElement.GetProperty("paths").GetProperty("/tiles/{tiles-id}/{tiles-id-2}/{tiles-id-3}");
        Assert.Equal(["tiles-id", "tiles-id-2", "tiles-id-3"], ParameterNames(pathItem, "path"));
    }

    [Fact]
    public async Task OpenApiSpecGenerator_MergesHeadersAcrossRequests()
    {
        static RequestLog Exchange(string requestHeader, (string Name, string Value)[] responseHeaders) =>
            TestExchange
                .Request("GET", "https://api.contoso.com/users", headers: [(requestHeader, "a")])
                .WithResponse(HttpStatusCode.NoContent, headers: responseHeaders)
                .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(
            Exchange("X-Custom-Request", []),
            Exchange("x-custom-request", [("X-Custom-Response", "a")]),
            Exchange("X-Custom-Request", [("x-custom-response", "b")]));

        var operation = spec.RootElement.GetProperty("paths").GetProperty("/users").GetProperty("get");
        Assert.Equal(["X-Custom-Request"], ParameterNames(operation, "header"));
        var responseHeaders = operation.GetProperty("responses").GetProperty("204").GetProperty("headers").EnumerateObject().Select(h => h.Name).ToArray();
        Assert.Equal(["X-Custom-Response"], responseHeaders);
    }

    [Fact]
    public async Task OpenApiSpecGenerator_MergesBodySchemasAcrossRequests()
    {
        static RequestLog Exchange(string requestBody, string responseBody) =>
            TestExchange
                .Request("POST", "https://api.contoso.com/users", headers: [("Content-Type", "application/json")], body: requestBody)
                .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: responseBody)
                .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(
            Exchange("""{ "id": 1 }""", """{ "id": 1 }"""),
            Exchange("""{ "id": 2, "name": "alpha" }""", """{ "id": 2, "name": "alpha" }"""));

        var operation = spec.RootElement.GetProperty("paths").GetProperty("/users").GetProperty("post");
        static string[] PropertyNames(JsonElement content) =>
            [.. content.GetProperty("application/json").GetProperty("schema").GetProperty("properties").EnumerateObject().Select(p => p.Name)];

        Assert.Equal(["id", "name"], PropertyNames(operation.GetProperty("requestBody").GetProperty("content")));
        Assert.Equal(["id", "name"], PropertyNames(operation.GetProperty("responses").GetProperty("200").GetProperty("content")));
    }

    [Fact]
    public async Task OpenApiSpecGenerator_MergesArraySchemasAcrossRequests()
    {
        static RequestLog Exchange(string responseBody) =>
            TestExchange
                .Request("GET", "https://api.contoso.com/users")
                .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: responseBody)
                .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(
            Exchange("""[ { "id": 1, "tags": [ { "id": 1 } ] } ]"""),
            Exchange("""[ { "id": 2, "name": "alpha", "tags": [ { "id": 2, "label": "beta" } ] } ]"""));

        var items = spec.RootElement.GetProperty("paths").GetProperty("/users").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("items");
        static string[] PropertyNames(JsonElement schema) =>
            [.. schema.GetProperty("properties").EnumerateObject().Select(p => p.Name)];

        Assert.Equal(["id", "tags", "name"], PropertyNames(items));
        Assert.Equal(["id", "label"], PropertyNames(items.GetProperty("properties").GetProperty("tags").GetProperty("items")));
    }

    [Theory]
    [InlineData("[]", """[ { "id": 1, "name": "alpha" } ]""", "items")]
    [InlineData("{}", """{ "id": 1, "name": "alpha" }""", null)]
    public async Task OpenApiSpecGenerator_MergesIntoEmptySchemaRecordedFirst(string firstBody, string secondBody, string? itemsProperty)
    {
        static RequestLog Exchange(string responseBody) =>
            TestExchange
                .Request("GET", "https://api.contoso.com/users")
                .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: responseBody)
                .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(Exchange(firstBody), Exchange(secondBody));

        var schema = spec.RootElement.GetProperty("paths").GetProperty("/users").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema");
        if (itemsProperty is not null)
        {
            schema = schema.GetProperty(itemsProperty);
        }

        Assert.Equal(["id", "name"], schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task OpenApiSpecGenerator_ReplacesUntypedItemsOfEmptyArrayRecordedFirst()
    {
        static RequestLog Exchange(string responseBody) =>
            TestExchange
                .Request("GET", "https://api.contoso.com/users")
                .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: responseBody)
                .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(
            Exchange("""{ "tags": [] }"""),
            Exchange("""{ "tags": [ "a", "b" ] }"""));

        var tags = spec.RootElement.GetProperty("paths").GetProperty("/users").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("properties").GetProperty("tags");
        Assert.Equal("array", tags.GetProperty("type").GetString());
        Assert.Equal("string", tags.GetProperty("items").GetProperty("type").GetString());
    }

    [Fact]
    public async Task OpenApiSpecGenerator_EmitsUntypedItemsForEmptyArray()
    {
        var exchange = TestExchange
            .Request("GET", "https://api.contoso.com/users")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: "[]")
            .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(exchange);

        var schema = spec.RootElement.GetProperty("paths").GetProperty("/users").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema");
        Assert.Equal("array", schema.GetProperty("type").GetString());
        Assert.Empty(schema.GetProperty("items").EnumerateObject());
    }

    [Fact]
    public async Task OpenApiSpecGenerator_SkipsResponseBodyWithoutContentType()
    {
        var exchange = TestExchange
            .Request("GET", "https://api.contoso.com/users")
            .WithResponse(HttpStatusCode.OK, body: "alpha")
            .AsRequestLog(MessageType.InterceptedResponse);

        using var spec = await GenerateOpenApiSpecAsync(exchange);

        var response = spec.RootElement.GetProperty("paths").GetProperty("/users").GetProperty("get").GetProperty("responses").GetProperty("200");
        Assert.False(response.TryGetProperty("content", out _));
    }

    [Fact]
    public async Task TypeSpecGenerator_WritesSpec()
    {
        var logger = new MessageCapturingLogger<TypeSpecGeneratorPlugin>();
        var plugin = new TypeSpecGeneratorPlugin(
            TestDefaults.HttpClient,
            logger,
            Watch,
            new DisabledLanguageModelClient(),
            new TestProxyConfiguration(),
            PluginConfig.Empty());

        var args = Recording([SampleExchange()]);
        var dir = await InTempCwdAsync(() => plugin.AfterRecordingStopAsync(args, CancellationToken.None));
        try
        {
            var report = Assert.IsType<TypeSpecGeneratorPluginReport>(
                ((Dictionary<string, object>)args.GlobalData[ProxyUtils.ReportsKey])[plugin.Name]);
            Assert.NotEmpty(report);
            Assert.NotEmpty(dir.GetFiles("*.tsp"));
            Assert.Contains(logger.Messages, m => m.StartsWith("Writing TypeSpec file to ", StringComparison.Ordinal));
            Assert.Contains(logger.Messages, m => m.StartsWith("Created TypeSpec file ", StringComparison.Ordinal));
            Assert.DoesNotContain(logger.Messages, m => m.Contains("OpenAPI", StringComparison.Ordinal));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private sealed class MessageCapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
