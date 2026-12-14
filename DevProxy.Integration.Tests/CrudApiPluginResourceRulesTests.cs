// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DevProxy.Plugins.Mocking;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevProxy.Integration.Tests;

/// <summary>
/// End-to-end coverage of the CrudApiPlugin resource rules (generated values,
/// defaults, required properties, update rules, update responses, error bodies,
/// Location header and pagination) through the Kestrel engine, using a slice
/// of the GitHub Issues API.
/// </summary>
public sealed class CrudApiPluginResourceRulesTests
{
    private const string GitHubActions = """
        "actions": [
          { "action": "getMany", "url": "/{owner}/{repo}/issues?state={state}", "query": "$[?(@.state == '{state}')]" },
          { "action": "getMany", "url": "/{owner}/{repo}/issues", "query": "$[?(@.state == 'open')]" },
          { "action": "getOne", "url": "/{owner}/{repo}/issues/{number}", "query": "$[?(@.number == {number})]" },
          { "action": "create", "url": "/{owner}/{repo}/issues" },
          { "action": "merge", "url": "/{owner}/{repo}/issues/{number}", "query": "$[?(@.number == {number})]" },
          { "action": "update", "url": "/{owner}/{repo}/issues/{number}", "query": "$[?(@.number == {number})]" }
        ]
        """;

    private const string GitHubRules = """
        "generated": { "id": "@sequence", "number": "@sequence", "node_id": "@uuid", "created_at": "@now", "updated_at": "@now" },
        "defaults": { "state": "open", "closed_at": null },
        "required": [ "title" ],
        "updateRules": [
          { "set": { "updated_at": "@now" } },
          { "when": { "state": "closed" }, "set": { "closed_at": "@now" } },
          { "when": { "state": "open" }, "set": { "closed_at": null } }
        ],
        "updateResponse": "resource",
        "errors": {
          "404": { "message": "Not Found", "detail": "{message}", "documentation_url": "https://docs.github.com/rest" },
          "422": { "message": "Validation Failed", "errors": [ { "resource": "Issue", "code": "missing_field", "field": "{field}" } ], "documentation_url": "https://docs.github.com/rest" }
        },
        "locationHeader": true,
        "pagination": { "style": "link", "pageSize": 30, "pageParam": "page", "perPageParam": "per_page" },
        """;

    private const string GitHubData = """
        [
          { "id": 1001, "number": 41, "title": "Seeded open issue", "state": "open", "closed_at": null },
          { "id": 1000, "number": 40, "title": "Seeded closed issue", "state": "closed", "closed_at": "2024-01-01T00:00:00Z" }
        ]
        """;

    [Fact]
    public async Task CreatedItem_CanBeReadAndUpdated()
    {
        await using var api = await CrudApi.StartAsync(GitHubRules + GitHubActions, GitHubData);
        var issuesUrl = api.Url("/repos/octo/hello/issues");

        using var created = await api.Client.PostAsync(new Uri(issuesUrl), Json("""{ "title": "New issue", "number": 41, "id": 1 }"""));
        var createdItem = await ReadObjectAsync(created);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        // generated values override client-supplied ones and don't collide with seed data
        Assert.Equal(42, (int)createdItem["number"]!);
        Assert.Equal(1002, (int)createdItem["id"]!);
        Assert.True(Guid.TryParse((string?)createdItem["node_id"], out _));
        Assert.Equal("open", (string?)createdItem["state"]);
        Assert.NotNull((string?)createdItem["created_at"]);
        Assert.Equal(api.Url("/repos/octo/hello/issues/42"), created.Headers.Location?.ToString());

        using var read = await api.Client.GetAsync(created.Headers.Location);
        var readItem = await ReadObjectAsync(read);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.True(JsonNode.DeepEquals(createdItem, readItem));

        using var openList = await api.Client.GetAsync(new Uri(issuesUrl));
        Assert.Contains(await ReadArrayAsync(openList), i => (int)i!["number"]! == 42);

        using var patch = new HttpRequestMessage(HttpMethod.Patch, created.Headers.Location)
        {
            Content = Json("""{ "state": "closed", "number": 7 }""")
        };
        using var patched = await api.Client.SendAsync(patch);
        var patchedItem = await ReadObjectAsync(patched);

        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        Assert.Equal("closed", (string?)patchedItem["state"]);
        Assert.Equal(42, (int)patchedItem["number"]!);
        Assert.NotNull((string?)patchedItem["closed_at"]);

        using var reread = await api.Client.GetAsync(created.Headers.Location);
        Assert.True(JsonNode.DeepEquals(patchedItem, await ReadObjectAsync(reread)));

        using var closedList = await api.Client.GetAsync(new Uri($"{issuesUrl}?state=closed"));
        var closed = await ReadArrayAsync(closedList);
        Assert.Equal([40, 42], closed.Select(i => (int)i!["number"]!).Order());
    }

    [Fact]
    public async Task UpdateRuleWithCondition_AppliesOnlyOnTransition()
    {
        await using var api = await CrudApi.StartAsync(GitHubRules + GitHubActions, GitHubData);
        var issueUrl = new Uri(api.Url("/repos/octo/hello/issues/40"));

        // already closed: closed_at must not change
        using var patch = new HttpRequestMessage(HttpMethod.Patch, issueUrl) { Content = Json("""{ "state": "closed" }""") };
        using var patched = await api.Client.SendAsync(patch);
        Assert.Equal("2024-01-01T00:00:00Z", (string?)(await ReadObjectAsync(patched))["closed_at"]);

        using var reopen = new HttpRequestMessage(HttpMethod.Patch, issueUrl) { Content = Json("""{ "state": "open" }""") };
        using var reopened = await api.Client.SendAsync(reopen);
        var reopenedItem = await ReadObjectAsync(reopened);
        Assert.True(reopenedItem.ContainsKey("closed_at"));
        Assert.Null(reopenedItem["closed_at"]);
    }

    [Fact]
    public async Task UpdateRuleWithTimestampCondition_MatchesTimestampFromRequest()
    {
        await using var api = await CrudApi.StartAsync("""
            "updateResponse": "resource",
            "updateRules": [ { "when": { "due_at": "2024-01-01T00:00:00Z" }, "set": { "overdue": true } } ],
            "actions": [ { "action": "merge", "url": "/tasks/{id}", "query": "$[?(@.id == {id})]" } ]
            """, """[ { "id": 1, "due_at": "2025-01-01T00:00:00Z", "overdue": false } ]""");

        using var patch = new HttpRequestMessage(HttpMethod.Patch, new Uri(api.Url("/repos/tasks/1")))
        {
            Content = Json("""{ "due_at": "2024-01-01T00:00:00Z" }""")
        };
        using var patched = await api.Client.SendAsync(patch);

        Assert.True((bool)(await ReadObjectAsync(patched))["overdue"]!);
    }

    [Fact]
    public async Task LocationHeader_ResolvesQueryParametersOfGetOneAction()
    {
        await using var api = await CrudApi.StartAsync("""
            "generated": { "id": "@sequence" },
            "locationHeader": true,
            "actions": [
              { "action": "getOne", "url": "/items?id={id}", "query": "$[?(@.id == {id})]" },
              { "action": "getAll", "url": "/items" },
              { "action": "create", "url": "/items" }
            ]
            """, """[ { "id": 1, "name": "alpha" } ]""");

        using var created = await api.Client.PostAsync(new Uri(api.Url("/repos/items")), Json("""{ "name": "beta" }"""));
        Assert.Equal(api.Url("/repos/items?id=2"), created.Headers.Location?.ToString());

        using var read = await api.Client.GetAsync(created.Headers.Location);
        var item = await ReadObjectAsync(read);
        Assert.Equal("beta", (string?)item["name"]);
    }

    [Fact]
    public async Task LocationHeader_MapsParametersThroughGetOneQuery()
    {
        await using var api = await CrudApi.StartAsync("""
            "generated": { "id": "@sequence" },
            "locationHeader": true,
            "actions": [
              { "action": "getOne", "url": "/customers/{customer-id}?source=https://contoso.com", "query": "$.[?(@.id == {customer-id})]" },
              { "action": "create", "url": "/customers" }
            ]
            """, """[ { "id": 1, "name": "alpha" } ]""");

        using var created = await api.Client.PostAsync(new Uri(api.Url("/repos/customers")), Json("""{ "name": "beta" }"""));
        Assert.Equal(api.Url("/repos/customers/2?source=https://contoso.com"), created.Headers.Location?.OriginalString);

        using var read = await api.Client.GetAsync(created.Headers.Location);
        Assert.Equal("beta", (string?)(await ReadObjectAsync(read))["name"]);
    }

    [Fact]
    public async Task LocationHeader_ResolvesBaseUrlParameters()
    {
        await using var api = await CrudApi.StartAsync("""
            "generated": { "number": "@sequence" },
            "locationHeader": true,
            "actions": [
              { "action": "getOne", "url": "/issues/{number}", "query": "$.[?(@.number == {number})]" },
              { "action": "create", "url": "/issues" }
            ]
            """, """[ { "number": 1, "title": "first" } ]""", "/repos/{owner}/{repo}");

        using var created = await api.Client.PostAsync(new Uri(api.Url("/repos/octo/hello/issues")), Json("""{ "title": "second" }"""));
        Assert.Equal(api.Url("/repos/octo/hello/issues/2"), created.Headers.Location?.OriginalString);

        using var read = await api.Client.GetAsync(created.Headers.Location);
        Assert.Equal("second", (string?)(await ReadObjectAsync(read))["title"]);
    }

    [Fact]
    public async Task LocationHeader_PrefersGeneratedIdOverRequestParameter()
    {
        await using var api = await CrudApi.StartAsync("""
            "generated": { "id": "@sequence" },
            "locationHeader": true,
            "actions": [
              { "action": "getOne", "url": "/items/{id}", "query": "$.[?(@.id == {id})]" },
              { "action": "create", "url": "/items?id={id}" }
            ]
            """, """[ { "id": 1, "title": "first" } ]""");

        using var created = await api.Client.PostAsync(new Uri(api.Url("/repos/items?id=1")), Json("""{ "title": "second" }"""));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(api.Url("/repos/items/2"), created.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task ConcurrentUpdates_OfSameItem_AllSucceed()
    {
        await using var api = await CrudApi.StartAsync("""
            "actions": [
              { "action": "getOne", "url": "/items/{id}", "query": "$.[?(@.id == {id})]" },
              { "action": "update", "url": "/items/{id}", "query": "$.[?(@.id == {id})]" }
            ]
            """, """[ { "id": 1, "value": 0 } ]""");
        var itemUrl = new Uri(api.Url("/repos/items/1"));

        var statuses = new ConcurrentBag<HttpStatusCode>();
        await Parallel.ForEachAsync(Enumerable.Range(1, 200), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, ct) =>
        {
            using var response = await api.Client.PutAsync(itemUrl, Json($$"""{ "id": 1, "value": {{i}} }"""), ct);
            statuses.Add(response.StatusCode);
        });

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.NoContent, status));
    }

    [Fact]
    public async Task ConcurrentCreatesAndPaginatedReads_AllSucceed()
    {
        await using var api = await CrudApi.StartAsync("""
            "generated": { "id": "@sequence" },
            "pagination": { "pageSize": 5 },
            "actions": [
              { "action": "getMany", "url": "/items?state={state}", "query": "$.[?(@.state == '{state}')]" },
              { "action": "create", "url": "/items" }
            ]
            """, """[ { "id": 1, "state": "open" } ]""");

        var statuses = new ConcurrentBag<HttpStatusCode>();
        await Parallel.ForEachAsync(Enumerable.Range(1, 400), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, ct) =>
        {
            using var response = i % 2 == 0
                ? await api.Client.PostAsync(new Uri(api.Url("/repos/items")), Json("""{ "state": "open" }"""), ct)
                : await api.Client.GetAsync(new Uri(api.Url("/repos/items?state=open&page=2")), ct);
            statuses.Add(response.StatusCode);
        });

        Assert.DoesNotContain(HttpStatusCode.InternalServerError, statuses);
    }

    [Fact]
    public async Task CreateWithoutRequiredProperty_ReturnsConfiguredErrorAndDoesNotStoreItem()
    {
        await using var api = await CrudApi.StartAsync(GitHubRules + GitHubActions, GitHubData);
        var issuesUrl = api.Url("/repos/octo/hello/issues");

        using var response = await api.Client.PostAsync(new Uri(issuesUrl), Json("""{ "body": "no title" }"""));
        var error = await ReadObjectAsync(response);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("Validation Failed", (string?)error["message"]);
        Assert.Equal("title", (string?)error["errors"]![0]!["field"]);
        Assert.Null(response.Headers.Location);

        using var all = await api.Client.GetAsync(new Uri($"{issuesUrl}?state=open"));
        Assert.Single(await ReadArrayAsync(all));

        // the failed create doesn't consume a number
        using var created = await api.Client.PostAsync(new Uri(issuesUrl), Json("""{ "title": "ok" }"""));
        Assert.Equal(42, (int)(await ReadObjectAsync(created))["number"]!);
    }

    [Fact]
    public async Task UnknownItem_ReturnsConfiguredNotFoundBody()
    {
        await using var api = await CrudApi.StartAsync(GitHubRules + GitHubActions, GitHubData);

        using var response = await api.Client.GetAsync(new Uri(api.Url("/repos/octo/hello/issues/999")));
        var error = await ReadObjectAsync(response);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Not Found", (string?)error["message"]);
        Assert.Equal("Not found", (string?)error["detail"]);
        Assert.Equal("https://docs.github.com/rest", (string?)error["documentation_url"]);
    }

    [Fact]
    public async Task Replace_PreservesGeneratedValuesAndAppliesDefaults()
    {
        await using var api = await CrudApi.StartAsync(GitHubRules + GitHubActions, GitHubData);
        var issueUrl = new Uri(api.Url("/repos/octo/hello/issues/41"));

        using var put = new HttpRequestMessage(HttpMethod.Put, issueUrl) { Content = Json("""{ "title": "Replaced", "id": 5 }""") };
        using var replaced = await api.Client.SendAsync(put);
        var item = await ReadObjectAsync(replaced);

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal("Replaced", (string?)item["title"]);
        Assert.Equal(1001, (int)item["id"]!);
        Assert.Equal(41, (int)item["number"]!);
        Assert.Equal("open", (string?)item["state"]);

        using var invalidPut = new HttpRequestMessage(HttpMethod.Put, issueUrl) { Content = Json("""{ "title": null }""") };
        using var invalid = await api.Client.SendAsync(invalidPut);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Fact]
    public async Task Pagination_ReturnsLinkHeaderThatClientsCanFollow()
    {
        var data = new JsonArray([.. Enumerable.Range(1, 5).Select(n => (JsonNode)new JsonObject
        {
            ["number"] = n,
            ["title"] = $"Issue {n}",
            ["state"] = "open"
        })]);
        await using var api = await CrudApi.StartAsync(GitHubRules + GitHubActions, data.ToJsonString());

        var numbers = new List<int>();
        Uri? next = new(api.Url("/repos/octo/hello/issues?state=open&per_page=2"));
        var pages = 0;
        while (next is not null)
        {
            using var response = await api.Client.GetAsync(next);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            numbers.AddRange((await ReadArrayAsync(response)).Select(i => (int)i!["number"]!));

            var links = ParseLinks(response);
            if (pages == 0)
            {
                Assert.False(links.ContainsKey("prev"));
                Assert.Contains("page=3", links["last"], StringComparison.Ordinal);
                Assert.Contains("state=open", links["next"], StringComparison.Ordinal);
                Assert.Contains("per_page=2", links["next"], StringComparison.Ordinal);
            }
            next = links.TryGetValue("next", out var url) ? new Uri(url) : null;
            pages++;
        }

        Assert.Equal(3, pages);
        Assert.Equal([1, 2, 3, 4, 5], numbers);
    }

    [Fact]
    public async Task Pagination_SinglePage_OmitsLinkHeader()
    {
        await using var api = await CrudApi.StartAsync(GitHubRules + GitHubActions, GitHubData);

        using var response = await api.Client.GetAsync(new Uri(api.Url("/repos/octo/hello/issues")));

        Assert.Single(await ReadArrayAsync(response));
        Assert.False(response.Headers.Contains("Link"));
    }

    [Fact]
    public async Task ApiWithoutRules_KeepsExistingBehavior()
    {
        await using var api = await CrudApi.StartAsync(GitHubActions, GitHubData);
        var issuesUrl = api.Url("/repos/octo/hello/issues");

        using var created = await api.Client.PostAsync(new Uri(issuesUrl), Json("""{ "number": 50 }"""));
        var createdItem = await ReadObjectAsync(created);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("""{"number":50}""", createdItem.ToJsonString());
        Assert.Null(created.Headers.Location);

        using var patch = new HttpRequestMessage(HttpMethod.Patch, new Uri(api.Url("/repos/octo/hello/issues/41")))
        {
            Content = Json("""{ "state": "closed" }""")
        };
        using var patched = await api.Client.SendAsync(patch);
        Assert.Equal(HttpStatusCode.NoContent, patched.StatusCode);

        using var notFound = await api.Client.GetAsync(new Uri(api.Url("/repos/octo/hello/issues/999")));
        Assert.Equal("""{"error":{"message":"Not found"}}""", JsonNode.Parse(await notFound.Content.ReadAsStringAsync())!.ToJsonString());
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonObject> ReadObjectAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

    private static async Task<JsonArray> ReadArrayAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();

    private static Dictionary<string, string> ParseLinks(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var values))
        {
            return [];
        }

        return string.Join(", ", values)
            .Split(", ")
            .Select(link => link.Split("; rel="))
            .ToDictionary(parts => parts[1].Trim('"'), parts => parts[0].Trim('<', '>'));
    }

    private sealed class CrudApi : IAsyncDisposable
    {
        private readonly FakeOrigin _origin;
        private readonly DirectoryInfo _dir;
        private readonly CrudApiPlugin _plugin;
        private readonly PluginTestHost _host;
        private readonly KestrelProxyHarness _proxy;

        private CrudApi(FakeOrigin origin, DirectoryInfo dir, CrudApiPlugin plugin, PluginTestHost host, KestrelProxyHarness proxy)
        {
            _origin = origin;
            _dir = dir;
            _plugin = plugin;
            _host = host;
            _proxy = proxy;
            Client = proxy.CreateHttpClient();
        }

        public HttpClient Client { get; }

        public string Url(string path) => $"http://{_origin.Host}{path}";

        public static async Task<CrudApi> StartAsync(string apiDefinition, string data, string basePath = "/repos")
        {
            var origin = await FakeOrigin.StartAsync();
            var dir = Directory.CreateTempSubdirectory("devproxy-crud-");
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "data.json"), data);
            await File.WriteAllTextAsync(
                Path.Combine(dir.FullName, "api.json"),
                $$"""
                {
                  "baseUrl": "http://{{origin.Host}}{{basePath}}",
                  "dataFile": "data.json",
                  {{apiDefinition}}
                }
                """);

            var apiFile = Path.Combine(dir.FullName, "api.json");
            var proxyConfig = new TestProxyConfiguration
            {
                ConfigFile = Path.Combine(dir.FullName, "devproxyrc.json"),
            };
            var config = PluginConfig.FromJson($$"""{ "apiFile": "{{apiFile.Replace("\\", "\\\\", StringComparison.Ordinal)}}" }""");

            var plugin = new CrudApiPlugin(
                TestDefaults.HttpClient,
                NullLogger<CrudApiPlugin>.Instance,
                KestrelProxyHarness.BuildUrlsToWatch(origin.Host),
                proxyConfig,
                config);

            var host = new PluginTestHost(proxyConfig);
            await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);

            var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]);
            return new CrudApi(origin, dir, plugin, host, proxy);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _proxy.DisposeAsync();
            _plugin.Dispose();
            _host.Dispose();
            await _origin.DisposeAsync();
            _dir.Delete(recursive: true);
        }
    }
}
