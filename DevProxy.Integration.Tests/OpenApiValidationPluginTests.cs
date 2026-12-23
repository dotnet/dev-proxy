// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Net;
using System.Text;
using System.Text.Json;
using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using DevProxy.Plugins.Mocking;
using DevProxy.Plugins.Reporting;
using DevProxy.Proxy;
using DevProxy.Proxy.Kestrel.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DevProxy.Integration.Tests;

/// <summary>
/// Coverage for <see cref="OpenApiValidationPlugin"/>, which validates intercepted
/// requests and responses against local OpenAPI specs.
/// </summary>
public sealed class OpenApiValidationPluginTests : IDisposable
{
    private const string Spec = """
    {
      "openapi": "3.0.3",
      "info": { "title": "Contoso", "version": "1.0" },
      "servers": [ { "url": "https://api.contoso.com/v1" } ],
      "paths": {
        "/users": {
          "get": {
            "parameters": [
              { "name": "top", "in": "query", "schema": { "type": "integer" } },
              { "name": "status", "in": "query", "schema": { "type": "string", "enum": [ "active", "inactive" ] } },
              { "name": "x-tenant", "in": "header", "required": true, "schema": { "type": "string" } }
            ],
            "responses": {
              "200": {
                "description": "ok",
                "headers": {
                  "x-total-count": { "required": true, "schema": { "type": "integer" } }
                },
                "content": {
                  "application/json": {
                    "schema": { "type": "array", "items": { "$ref": "#/components/schemas/User" } }
                  }
                }
              },
              "4XX": {
                "description": "client error",
                "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Error" } } }
              }
            }
          },
          "post": {
            "requestBody": {
              "required": true,
              "content": {
                "application/json": { "schema": { "$ref": "#/components/schemas/User" } }
              }
            },
            "responses": {
              "201": {
                "description": "created",
                "content": { "application/json": { "schema": { "$ref": "#/components/schemas/User" } } }
              }
            }
          }
        },
        "/users/{id}": {
          "parameters": [ { "name": "id", "in": "path", "required": true, "schema": { "type": "integer" } } ],
          "get": {
            "responses": {
              "200": {
                "description": "ok",
                "content": { "application/json": { "schema": { "$ref": "#/components/schemas/User" } } }
              }
            }
          }
        },
        "/users/me": {
          "get": {
            "responses": {
              "200": {
                "description": "ok",
                "content": { "application/json": { "schema": { "$ref": "#/components/schemas/User" } } }
              }
            }
          }
        },
        "/pets": {
          "get": {
            "responses": {
              "default": {
                "description": "pets",
                "content": {
                  "application/json": {
                    "schema": {
                      "type": "array",
                      "items": {
                        "oneOf": [ { "$ref": "#/components/schemas/Cat" }, { "$ref": "#/components/schemas/Dog" } ]
                      }
                    }
                  }
                }
              }
            }
          }
        }
      },
      "components": {
        "schemas": {
          "User": {
            "type": "object",
            "required": [ "id", "name" ],
            "additionalProperties": false,
            "properties": {
              "id": { "type": "integer", "readOnly": true },
              "name": { "type": "string" },
              "nickname": { "type": "string", "nullable": true },
              "role": { "type": "string", "enum": [ "admin", "user" ] },
              "tags": { "type": "array", "items": { "type": "string" } }
            }
          },
          "Error": {
            "type": "object",
            "required": [ "message" ],
            "properties": { "message": { "type": "string" } }
          },
          "Cat": {
            "type": "object",
            "required": [ "meows" ],
            "additionalProperties": false,
            "properties": { "meows": { "type": "boolean" } }
          },
          "Dog": {
            "type": "object",
            "required": [ "barks" ],
            "additionalProperties": false,
            "properties": { "barks": { "type": "boolean" } }
          }
        }
      }
    }
    """;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("devproxy-oasvalidation-");

    public void Dispose() => _dir.Delete(recursive: true);

    private static RecordingArgs Recording(IEnumerable<RequestLog> logs) =>
        new(logs)
        {
            GlobalData = new() { [ProxyUtils.ReportsKey] = new Dictionary<string, object>() },
        };

    private async Task<OpenApiValidationPlugin> CreatePluginAsync(string configJson = """{ "specFiles": [ "contoso.json" ] }""",
        ILogger<OpenApiValidationPlugin>? logger = null, string watchedHost = "api.contoso.com")
    {
        await File.WriteAllTextAsync(Path.Combine(_dir.FullName, "contoso.json"), Spec);

        var proxyConfig = new TestProxyConfiguration
        {
            ConfigFile = Path.Combine(_dir.FullName, "devproxyrc.json"),
        };
        var plugin = new OpenApiValidationPlugin(
            TestDefaults.HttpClient,
            logger ?? NullLogger<OpenApiValidationPlugin>.Instance,
            KestrelProxyHarness.BuildUrlsToWatch(watchedHost),
            proxyConfig,
            PluginConfig.FromJson(configJson));

        using var host = new PluginTestHost(proxyConfig);
        await plugin.InitializeAsync(host.CreateInitArgs(), CancellationToken.None);
        return plugin;
    }

    private static TestExchange Get(string url, HttpStatusCode status, string? body,
        IEnumerable<(string, string)>? requestHeaders = null,
        IEnumerable<(string, string)>? responseHeaders = null) =>
        TestExchange
            .Request("GET", url, headers: requestHeaders)
            .WithResponse(
                status,
                headers: [("Content-Type", "application/json"), .. responseHeaders ?? []],
                body: body);

    // the pipeline calls AfterResponse only for responses that were fully sent
    private static async Task<RequestLog> CompleteAsync(OpenApiValidationPlugin plugin, TestExchange exchange)
    {
        await plugin.AfterResponseAsync(exchange.ResponseArgs, CancellationToken.None);
        return exchange.AsRequestLog(MessageType.FinishedProcessingRequest);
    }

    private static string[] Messages(OpenApiValidationResult? result) =>
        [.. Assert.IsType<OpenApiValidationResult>(result).Issues.Select(i => i.ToString())];

    [Fact]
    public async Task ValidRequestAndResponse_HasNoIssues()
    {
        var plugin = await CreatePluginAsync();
        var exchange = Get("https://api.contoso.com/v1/users?top=10&status=active", HttpStatusCode.OK,
            """[ { "id": 1, "name": "Alex", "nickname": null, "role": "admin", "tags": [ "a" ] } ]""",
            requestHeaders: [("x-tenant", "contoso")],
            responseHeaders: [("x-total-count", "1")]);

        var result = plugin.Validate(exchange.Session);

        Assert.NotNull(result);
        Assert.Equal("GET /users", result.Operation);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task ReportsParameterIssues()
    {
        var plugin = await CreatePluginAsync();
        var exchange = Get("https://api.contoso.com/v1/users?top=abc&status=deleted&foo=bar", HttpStatusCode.OK,
            "[]", responseHeaders: [("x-total-count", "0")]);

        var messages = Messages(plugin.Validate(exchange.Session));

        Assert.Contains(messages, m => m.Contains("Missing required header parameter 'x-tenant'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.StartsWith("top:", StringComparison.Ordinal) && m.Contains("Expected integer", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.StartsWith("status:", StringComparison.Ordinal) && m.Contains("allowed values", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("Query parameter 'foo' isn't documented", StringComparison.Ordinal));
        Assert.Equal(4, messages.Length);
    }

    [Fact]
    public async Task ReportsInvalidPathParameter()
    {
        var plugin = await CreatePluginAsync();
        var exchange = Get("https://api.contoso.com/v1/users/abc", HttpStatusCode.OK, """{ "id": 1, "name": "Alex" }""");

        var result = plugin.Validate(exchange.Session);

        Assert.Equal("GET /users/{id}", result?.Operation);
        var issue = Assert.Single(result!.Issues);
        Assert.Equal("id", issue.Path);
        Assert.Contains("Expected integer", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrefersLiteralPathOverTemplate()
    {
        var plugin = await CreatePluginAsync();
        var exchange = Get("https://api.contoso.com/v1/users/me", HttpStatusCode.OK, """{ "id": 1, "name": "Alex" }""");

        var result = plugin.Validate(exchange.Session);

        Assert.Equal("GET /users/me", result?.Operation);
        Assert.Empty(result!.Issues);
    }

    [Fact]
    public async Task ReportsUndocumentedPathAndMethod()
    {
        var plugin = await CreatePluginAsync();

        var path = plugin.Validate(Get("https://api.contoso.com/v1/orders", HttpStatusCode.OK, "[]").Session);
        var method = plugin.Validate(TestExchange.Request("DELETE", "https://api.contoso.com/v1/users").WithResponse(HttpStatusCode.NoContent).Session);

        Assert.Contains("Path '/orders' isn't documented", Assert.Single(Messages(path)), StringComparison.Ordinal);
        Assert.Contains("Method DELETE isn't documented for path '/users'", Assert.Single(Messages(method)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsRequestBodyIssues()
    {
        var plugin = await CreatePluginAsync();
        var exchange = TestExchange
            .Request("POST", "https://api.contoso.com/v1/users",
                headers: [("Content-Type", "application/json")],
                body: """{ "name": 42, "role": "guest", "unknown": true }""")
            .WithResponse(HttpStatusCode.Created, headers: [("Content-Type", "application/json")],
                body: """{ "id": 1, "name": "Alex" }""");

        var result = plugin.Validate(exchange.Session);
        var messages = Messages(result);

        // id is readOnly so it's not required in the request
        Assert.DoesNotContain(messages, m => m.Contains("'id'", StringComparison.Ordinal));
        Assert.Contains("$.name: Expected string but got integer", messages);
        Assert.Contains(messages, m => m.StartsWith("$.role:", StringComparison.Ordinal));
        Assert.Contains("$.unknown: Property 'unknown' isn't defined in the schema", messages);
        Assert.All(result!.Issues, i => Assert.Equal(OpenApiValidationIssueLocation.Request, i.Location));
    }

    [Fact]
    public async Task ReportsMissingRequiredRequestBodyAndUndocumentedContentType()
    {
        var plugin = await CreatePluginAsync();

        var missing = plugin.Validate(TestExchange.Request("POST", "https://api.contoso.com/v1/users")
            .WithResponse(HttpStatusCode.Created).Session);
        var xml = plugin.Validate(TestExchange.Request("POST", "https://api.contoso.com/v1/users",
                headers: [("Content-Type", "application/xml")], body: "<user />")
            .WithResponse(HttpStatusCode.Created).Session);

        Assert.Equal("Missing required request body", Assert.Single(Messages(missing)));
        Assert.Contains("Content type 'application/xml' isn't documented", Assert.Single(Messages(xml)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsResponseIssues()
    {
        var plugin = await CreatePluginAsync();
        var headers = new[] { ("x-tenant", "contoso") };

        var undocumentedStatus = plugin.Validate(Get("https://api.contoso.com/v1/users", HttpStatusCode.InternalServerError, "{}", headers).Session);
        var badBody = plugin.Validate(Get("https://api.contoso.com/v1/users", HttpStatusCode.OK, """[ { "id": "1" } ]""", headers,
            responseHeaders: [("x-total-count", "1")]).Session);
        var missingHeader = plugin.Validate(Get("https://api.contoso.com/v1/users", HttpStatusCode.OK, "[]", headers).Session);
        var range = plugin.Validate(Get("https://api.contoso.com/v1/users", HttpStatusCode.NotFound, """{ "message": "nope" }""", headers).Session);

        Assert.Contains("Status code 500 isn't documented", Assert.Single(Messages(undocumentedStatus)), StringComparison.Ordinal);
        var badBodyMessages = Messages(badBody);
        Assert.Contains("$[0].id: Expected integer but got string", badBodyMessages);
        Assert.Contains("$[0]: Missing required property 'name'", badBodyMessages);
        Assert.Contains("Missing required response header 'x-total-count'", Assert.Single(Messages(missingHeader)), StringComparison.Ordinal);
        Assert.Empty(range!.Issues);
    }

    [Fact]
    public async Task ValidatesOneOf()
    {
        var plugin = await CreatePluginAsync();

        var valid = plugin.Validate(Get("https://api.contoso.com/v1/pets", HttpStatusCode.OK, """[ { "meows": true }, { "barks": false } ]""").Session);
        var invalid = plugin.Validate(Get("https://api.contoso.com/v1/pets", HttpStatusCode.OK, """[ { "quacks": true } ]""").Session);

        Assert.Empty(valid!.Issues);
        Assert.Contains("$[0]: Value doesn't match any of the schemas in 'oneOf'", Messages(invalid));
    }

    [Fact]
    public async Task IgnoresRequestsNotMatchingAnySpec()
    {
        var plugin = await CreatePluginAsync();

        Assert.Null(plugin.Validate(Get("https://api.contoso.com/v2/users", HttpStatusCode.OK, "[]").Session));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoresReportOnRecordingStop(bool reportUnmatchedRequests)
    {
        var plugin = await CreatePluginAsync($$"""{ "specsFolder": ".", "reportUnmatchedRequests": {{(reportUnmatchedRequests ? "true" : "false")}} }""");
        var args = Recording([
            await CompleteAsync(plugin, Get("https://api.contoso.com/v1/users/1", HttpStatusCode.OK, """{ "id": 1, "name": "Alex" }""")),
            await CompleteAsync(plugin, Get("https://api.contoso.com/v1/users/1", HttpStatusCode.OK, """{ "id": 1 }""")),
            await CompleteAsync(plugin, Get("https://api.contoso.com/other", HttpStatusCode.OK, "{}")),
        ]);

        await plugin.AfterRecordingStopAsync(args, CancellationToken.None);

        var report = Assert.IsType<OpenApiValidationPluginReport>(
            ((Dictionary<string, object>)args.GlobalData[ProxyUtils.ReportsKey])[plugin.Name]);
        Assert.Equal(2, report.ValidatedRequests);
        var result = Assert.Single(report.Results);
        Assert.Equal("GET /users/{id}", result.Operation);
        if (reportUnmatchedRequests)
        {
            Assert.Equal(["GET https://api.contoso.com/other"], report.UnmatchedRequests);
        }
        else
        {
            Assert.Null(report.UnmatchedRequests);
        }
        Assert.Contains("Missing required property 'name'", report.ToMarkdown(), StringComparison.Ordinal);
        Assert.Contains("Missing required property 'name'", report.ToPlainText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsSkippedValidations()
    {
        var plugin = await CreatePluginAsync();
        var args = Recording([
            await CompleteAsync(plugin, Get("https://api.contoso.com/v1/users/1", HttpStatusCode.OK, """{ "id": 1, "name": "Alex" }""")),
            await CompleteAsync(plugin, Get("https://api.contoso.com/v1/users/2", HttpStatusCode.OK, $$"""{ "id": 2, "name": "{{new string('a', 5 * 1024 * 1024)}}" }""")),
        ]);

        await plugin.AfterRecordingStopAsync(args, CancellationToken.None);

        var report = Assert.IsType<OpenApiValidationPluginReport>(
            ((Dictionary<string, object>)args.GlobalData[ProxyUtils.ReportsKey])[plugin.Name]);
        Assert.Equal(2, report.ValidatedRequests);
        Assert.Empty(report.Results);
        var skipped = Assert.Single(report.SkippedValidations!);
        Assert.StartsWith("GET https://api.contoso.com/v1/users/2: Skipped validating the response body", skipped, StringComparison.Ordinal);
        var markdown = report.ToMarkdown()!;
        Assert.DoesNotContain("All validated requests", markdown, StringComparison.Ordinal);
        Assert.Contains("## Skipped validations", markdown, StringComparison.Ordinal);
        Assert.Contains(skipped, report.ToPlainText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadsYamlOpenApi31SpecsFromFolder()
    {
        var specsDir = Directory.CreateDirectory(Path.Combine(_dir.FullName, "specs", "nested"));
        await File.WriteAllTextAsync(Path.Combine(specsDir.FullName, "fabrikam.yaml"), """
        openapi: 3.1.0
        info:
          title: Fabrikam
          version: '1.0'
        servers:
          - url: https://{region}.fabrikam.com
            variables:
              region:
                default: eu
        paths:
          /items:
            get:
              responses:
                '200':
                  description: ok
                  content:
                    application/json:
                      schema:
                        type: object
                        properties:
                          name:
                            type: [string, 'null']
        """);
        var plugin = await CreatePluginAsync("""{ "specsFolder": "specs" }""");

        var valid = plugin.Validate(TestExchange.Request("GET", "https://eu.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json; charset=utf-8")], body: """{ "name": null }""").Session);
        var invalid = plugin.Validate(TestExchange.Request("GET", "https://eu.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: """{ "name": 1 }""").Session);

        Assert.Equal("GET /items", valid?.Operation);
        Assert.Empty(valid!.Issues);
        Assert.Contains("$.name: Expected string or null but got integer", Messages(invalid));
    }

    [Fact]
    public async Task ThrowsWhenNoSpecsConfigured()
    {
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => CreatePluginAsync("{}"));
    }

    private async Task<OpenApiValidationPlugin> CreatePluginWithSpecsAsync(params (string Name, string Content)[] specs)
    {
        foreach (var (name, content) in specs)
        {
            await File.WriteAllTextAsync(Path.Combine(_dir.FullName, name), content);
        }
        var files = string.Join(", ", specs.Select(s => $"\"{s.Name}\""));
        return await CreatePluginAsync($$"""{ "specFiles": [ {{files}} ] }""");
    }

    private static TestExchange Call(string method, string url, IEnumerable<(string, string)>? requestHeaders = null) =>
        TestExchange.Request(method, url, headers: requestHeaders).WithResponse(HttpStatusCode.NoContent);

    [Fact]
    public async Task FindsMethodAcrossSpecsSharingServerAndPath()
    {
        var plugin = await CreatePluginWithSpecsAsync(
            ("read.yaml", """
            openapi: 3.0.3
            info: { title: Read, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /users:
                get:
                  responses: { '204': { description: ok } }
            """),
            ("write.yaml", """
            openapi: 3.0.3
            info: { title: Write, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /users:
                post:
                  responses: { '204': { description: ok } }
            """));

        var post = plugin.Validate(Call("POST", "https://api.fabrikam.com/users").Session);
        var delete = plugin.Validate(Call("DELETE", "https://api.fabrikam.com/users").Session);

        Assert.Equal("POST /users", post?.Operation);
        Assert.EndsWith("write.yaml", post!.SpecFile, StringComparison.Ordinal);
        Assert.Empty(post.Issues);
        Assert.Contains("Method DELETE isn't documented", Assert.Single(Messages(delete)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatchesPathAndOperationLevelServers()
    {
        var plugin = await CreatePluginWithSpecsAsync(("servers.yaml", """
            openapi: 3.0.3
            info: { title: Servers, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /users:
                get:
                  responses: { '204': { description: ok } }
                post:
                  servers:
                    - url: https://write.fabrikam.com
                  responses: { '204': { description: ok } }
              /files:
                servers:
                  - url: https://files.fabrikam.com
                get:
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/users").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("POST", "https://write.fabrikam.com/users").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("GET", "https://files.fabrikam.com/files").Session)!.Issues);
        Assert.Contains("Method POST isn't documented", Assert.Single(Messages(plugin.Validate(Call("POST", "https://api.fabrikam.com/users").Session))), StringComparison.Ordinal);
        Assert.Contains("Path '/files' isn't documented", Assert.Single(Messages(plugin.Validate(Call("GET", "https://api.fabrikam.com/files").Session))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatchesPathsCaseSensitivelyAndStrictlyOnTrailingSlash()
    {
        var plugin = await CreatePluginAsync();

        Assert.Null(plugin.Validate(Get("https://API.contoso.com/V1/users/me", HttpStatusCode.OK, "{}").Session));
        Assert.Equal("GET /users/me", plugin.Validate(Get("https://API.contoso.com/v1/users/me", HttpStatusCode.OK, """{ "id": 1, "name": "Alex" }""").Session)?.Operation);
        Assert.Contains("Path '/Users/me' isn't documented", Assert.Single(Messages(plugin.Validate(Get("https://api.contoso.com/v1/Users/me", HttpStatusCode.OK, "{}").Session))), StringComparison.Ordinal);
        Assert.Contains("Path '/users/me/' isn't documented", Assert.Single(Messages(plugin.Validate(Get("https://api.contoso.com/v1/users/me/", HttpStatusCode.OK, "{}").Session))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DecodesParametersAccordingToStyleAndExplode()
    {
        var plugin = await CreatePluginWithSpecsAsync(("styles.yaml", """
            openapi: 3.0.3
            info: { title: Styles, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items/{ids}:
                get:
                  parameters:
                    - { name: ids, in: path, required: true, style: label, schema: { type: array, items: { type: integer } } }
                    - { name: form, in: query, schema: { type: array, items: { type: integer } } }
                    - { name: csv, in: query, explode: false, schema: { type: array, items: { type: integer } } }
                    - { name: pipes, in: query, style: pipeDelimited, explode: false, schema: { type: array, items: { type: integer } } }
                    - { name: x-ids, in: header, schema: { type: array, items: { type: integer } } }
                    - { name: filter, in: query, required: true, style: deepObject, schema: { type: object } }
                    - { name: score, in: query, schema: { type: number } }
                  responses: { '204': { description: ok } }
            """));

        var valid = plugin.Validate(Call("GET",
            "https://api.fabrikam.com/items/.1,2?form=1&form=2&csv=1,2&pipes=1%7C2&filter[name]=Alex&score=1.5",
            [("x-ids", "1, 2")]).Session);
        var invalid = plugin.Validate(Call("GET",
            "https://api.fabrikam.com/items/.1,2?form=1,2&filter[name]=Alex&score=NaN").Session);

        Assert.Empty(valid!.Issues);
        var messages = Messages(invalid);
        Assert.Contains(messages, m => m.StartsWith("form[0]:", StringComparison.Ordinal) && m.Contains("Expected integer", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.StartsWith("score:", StringComparison.Ordinal) && m.Contains("Expected number", StringComparison.Ordinal));
        Assert.Equal(2, messages.Length);
    }

    [Fact]
    public async Task HandlesObjectQueryParameters()
    {
        var plugin = await CreatePluginWithSpecsAsync(("objects.yaml", """
            openapi: 3.0.3
            info: { title: Objects, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - name: filter
                      in: query
                      required: true
                      schema: { type: object, properties: { status: { type: string }, owner: { type: string } } }
                    - { name: top, in: query, schema: { type: integer } }
                  responses: { '204': { description: ok } }
            """));

        var exploded = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?status=active&owner=me&top=5").Session);
        var bracketed = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?status=active&top[foo]=bar").Session);
        var missing = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?top=5").Session);

        Assert.Empty(exploded!.Issues);
        Assert.Equal("top[foo]: Query parameter 'top[foo]' isn't documented", Assert.Single(Messages(bracketed)));
        Assert.Equal("filter: Missing required query parameter 'filter'", Assert.Single(Messages(missing)));
    }

    [Fact]
    public async Task CoercesParametersUsingComposedSchemaTypes()
    {
        var plugin = await CreatePluginWithSpecsAsync(("composed.yaml", """
            openapi: 3.0.3
            info: { title: Composed, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - { name: count, in: query, schema: { allOf: [ { type: integer } ] } }
                    - { name: ids, in: query, schema: { allOf: [ { type: array, items: { allOf: [ { type: integer } ] } } ] } }
                  responses: { '204': { description: ok } }
            """));

        var valid = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?count=42&ids=1&ids=2").Session);
        var invalid = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?count=abc").Session);

        Assert.Empty(valid!.Issues);
        Assert.Contains("Expected integer", Assert.Single(Messages(invalid)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InspectsRepeatedParameterSchemaReferencesEfficiently()
    {
        var schemas = string.Join(",\n", Enumerable.Range(0, 30).Select(i =>
            $$"""      "S{{i}}": { "allOf": [ { "$ref": "#/components/schemas/S{{i + 1}}" }, { "$ref": "#/components/schemas/S{{i + 1}}" } ] }"""));
        var plugin = await CreatePluginWithSpecsAsync(("wideparams.json", $$"""
            {
              "openapi": "3.1.0",
              "info": { "title": "Wide", "version": "1.0" },
              "servers": [ { "url": "https://api.fabrikam.com" } ],
              "paths": {
                "/wide": {
                  "get": {
                    "parameters": [
                      { "name": "count", "in": "query", "schema": { "$ref": "#/components/schemas/S0" } },
                      { "name": "ids", "in": "query", "schema": { "type": "array", "allOf": [ { "$ref": "#/components/schemas/S0" } ] } },
                      { "name": "filter", "in": "query", "schema": { "type": "object", "allOf": [ { "$ref": "#/components/schemas/S0" } ] } }
                    ],
                    "responses": { "204": { "description": "ok" } }
                  }
                }
              },
              "components": {
                "schemas": {
            {{schemas}},
                  "S30": { "properties": { "status": { "type": "string" } } }
                }
              }
            }
            """));

        var result = plugin.Validate(Call("GET", "https://api.fabrikam.com/wide?count=1&ids=1&status=active").Session);

        Assert.Empty(result!.Issues);
    }

    [Fact]
    public async Task AcceptsParameterValuesValidAsStrings()
    {
        var plugin = await CreatePluginWithSpecsAsync(("strings.yaml", """
            openapi: 3.0.3
            info: { title: Strings, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - { name: x, in: query, schema: { anyOf: [ { type: integer, enum: [1, 2] }, { type: string } ] } }
                    - { name: n, in: query, schema: { type: integer, enum: [1, 2] } }
                  responses: { '204': { description: ok } }
            """));

        var valid = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?x=42&n=1").Session);
        var invalid = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?n=42").Session);

        Assert.Empty(valid!.Issues);
        Assert.Contains("isn't one of the allowed values", Assert.Single(Messages(invalid)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsInvalidJsonForMediaTypesWithoutSchema()
    {
        var plugin = await CreatePluginWithSpecsAsync(("noschema.yaml", """
            openapi: 3.0.3
            info: { title: No schema, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  responses:
                    '200': { description: ok, content: { application/json: {} } }
            """));

        var valid = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: "{}").Session);
        var invalid = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: "{").Session);

        Assert.Empty(valid!.Issues);
        Assert.Contains("isn't valid JSON", Assert.Single(Messages(invalid)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatchesServersWithExplicitDefaultPorts()
    {
        var plugin = await CreatePluginWithSpecsAsync(("ports.yaml", """
            openapi: 3.0.3
            info: { title: Ports, version: '1.0' }
            servers:
              - url: https://api.contoso.com:443/v1
              - url: http://api.contoso.com:80/v1
            paths:
              /items:
                get:
                  responses: { '204': { description: ok } }
            """));

        Assert.NotNull(plugin.Validate(Call("GET", "https://api.contoso.com/v1/items").Session));
        Assert.NotNull(plugin.Validate(Call("GET", "http://api.contoso.com/v1/items").Session));
    }

    [Fact]
    public async Task DistinguishesDottedPropertyNamesFromNestedProperties()
    {
        var plugin = await CreatePluginWithSpecsAsync(("dotted.yaml", """
            openapi: 3.0.3
            info: { title: Dotted, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  responses:
                    '200':
                      description: ok
                      content:
                        application/json:
                          schema:
                            type: object
                            properties:
                              a: { type: object, properties: { b: { allOf: [ { $ref: '#/components/schemas/Str' } ] } } }
                              a.b: { allOf: [ { $ref: '#/components/schemas/Str' } ] }
            components:
              schemas:
                Str: { type: string }
            """));

        var result = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: """{"a":{"b":"ok"},"a.b":123}""").Session);

        Assert.Equal("$[\"a.b\"]: Expected string but got integer", Assert.Single(Messages(result)));
    }

    [Fact]
    public async Task HintsWhenAllOfBranchRejectsPropertyDeclaredInSibling()
    {
        var plugin = await CreatePluginWithSpecsAsync(("allof.yaml", """
            openapi: 3.0.3
            info: { title: AllOf, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  responses:
                    '200':
                      description: ok
                      content:
                        application/json:
                          schema:
                            allOf:
                              - { type: object, properties: { id: { type: integer } }, additionalProperties: false }
                              - { type: object, properties: { name: { type: string } } }
            """));

        var result = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: """{"id":1,"name":"Alex","other":true}""").Session);

        var messages = Messages(result);
        Assert.Equal(2, messages.Length);
        Assert.Contains("$.name: Property 'name' isn't defined in the schema. The property is declared in a sibling allOf schema; additionalProperties: false applies per subschema", messages);
        Assert.Contains("$.other: Property 'other' isn't defined in the schema", messages);
    }

    [Fact]
    public async Task SkipsValidatingLargeBodies()
    {
        var plugin = await CreatePluginWithSpecsAsync(("large.yaml", """
            openapi: 3.0.3
            info: { title: Large, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  responses:
                    '200': { description: ok, content: { application/json: { schema: { type: integer } } } }
            """));

        var large = TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")],
                body: $"\"{new string('a', 5 * 1024 * 1024)}\"").Session;
        var small = TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: "\"a\"").Session;

        Assert.Empty(plugin.Validate(large)!.Issues);
        Assert.Contains("exceeds the maximum of 5,242,880 bytes", Assert.Single(plugin.GetNotes(large)), StringComparison.Ordinal);
        Assert.Contains("Expected integer", Assert.Single(Messages(plugin.Validate(small))), StringComparison.Ordinal);
        Assert.Empty(plugin.GetNotes(small));
    }

    [Fact]
    public async Task DoesNotReuseDepthLimitedResultsAtShallowerDepths()
    {
        // the chain reaches Str exactly beyond the depth limit, while the
        // second anyOf branch reaches it at a shallow depth
        var schemas = string.Join(",\n", Enumerable.Range(0, 63).Select(i =>
            $$"""      "S{{i}}": { "allOf": [ { "$ref": "#/components/schemas/S{{i + 1}}" } ] }"""));
        var plugin = await CreatePluginWithSpecsAsync(("depthcache.json", $$"""
            {
              "openapi": "3.0.3",
              "info": { "title": "Depth cache", "version": "1.0" },
              "servers": [ { "url": "https://api.fabrikam.com" } ],
              "paths": {
                "/items": {
                  "get": {
                    "responses": {
                      "200": { "description": "ok", "content": { "application/json": { "schema": {
                        "anyOf": [ { "$ref": "#/components/schemas/S0" }, { "$ref": "#/components/schemas/Str" } ]
                      } } } }
                    }
                  }
                }
              },
              "components": {
                "schemas": {
            {{schemas}},
                  "S63": { "allOf": [ { "$ref": "#/components/schemas/Str" } ] },
                  "Str": { "type": "string" }
                }
              }
            }
            """));

        var result = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: "\"ok\"").Session);

        Assert.Empty(result!.Issues);
    }

    [Fact]
    public async Task ReportsMethodNotDocumentedOnMoreSpecificLiteralPath()
    {
        var plugin = await CreatePluginWithSpecsAsync(("literal.yaml", """
            openapi: 3.0.3
            info: { title: Literal, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /users/me:
                get:
                  responses: { '204': { description: ok } }
              /users/{id}:
                post:
                  parameters:
                    - { name: id, in: path, required: true, schema: { type: string } }
                  responses: { '204': { description: ok } }
            """));

        var result = plugin.Validate(Call("POST", "https://api.fabrikam.com/users/me").Session);

        Assert.Equal("Method POST isn't documented for path '/users/me'", Assert.Single(Messages(result)));
    }

    [Fact]
    public async Task RejectsNullNotInEnumForOpenApi31TypeArrays()
    {
        var plugin = await CreatePluginWithSpecsAsync(("nullenum.yaml", """
            openapi: 3.1.0
            info: { title: Null enum, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  responses:
                    '200':
                      description: ok
                      content:
                        application/json:
                          schema: { type: [string, 'null'], enum: [active, inactive] }
            """));

        var result = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: "null").Session);

        Assert.Contains("isn't one of the allowed values", Assert.Single(Messages(result)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExemptsReadOnlyPropertiesDeclaredInComposedSchemas()
    {
        var plugin = await CreatePluginWithSpecsAsync(("readonly.yaml", """
            openapi: 3.0.3
            info: { title: Read-only, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                post:
                  requestBody:
                    content:
                      application/json:
                        schema:
                          required: [id, name]
                          allOf:
                            - $ref: '#/components/schemas/Base'
                            - { type: object, properties: { name: { type: string } } }
                  responses: { '204': { description: ok } }
            components:
              schemas:
                Base: { type: object, properties: { id: { type: integer, readOnly: true } } }
            """));

        var valid = plugin.Validate(TestExchange.Request("POST", "https://api.fabrikam.com/items",
            headers: [("Content-Type", "application/json")], body: """{"name":"Alex"}""").WithResponse(HttpStatusCode.NoContent).Session);
        var invalid = plugin.Validate(TestExchange.Request("POST", "https://api.fabrikam.com/items",
            headers: [("Content-Type", "application/json")], body: """{"id":1}""").WithResponse(HttpStatusCode.NoContent).Session);

        Assert.Empty(valid!.Issues);
        Assert.Equal("$: Missing required property 'name'", Assert.Single(Messages(invalid)));
    }

    [Fact]
    public async Task ReportsSchemasExceedingMaxDepth()
    {
        var schemas = string.Join(",\n", Enumerable.Range(0, 70).Select(i =>
            $$"""      "S{{i}}": { "allOf": [ { "$ref": "#/components/schemas/S{{i + 1}}" } ] }"""));
        var plugin = await CreatePluginWithSpecsAsync(("deep.json", $$"""
            {
              "openapi": "3.0.3",
              "info": { "title": "Deep", "version": "1.0" },
              "servers": [ { "url": "https://api.fabrikam.com" } ],
              "paths": {
                "/deep": {
                  "get": {
                    "responses": {
                      "200": { "description": "ok", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/S0" } } } }
                    }
                  }
                }
              },
              "components": {
                "schemas": {
            {{schemas}},
                  "S70": { "type": "string" }
                }
              }
            }
            """));

        var result = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/deep")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: "1").Session);

        Assert.Contains(Messages(result), m => m.Contains("supported maximum", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidatesRepeatedSchemaReferencesEfficiently()
    {
        var schemas = string.Join(",\n", Enumerable.Range(0, 30).Select(i =>
            $$"""      "S{{i}}": { "allOf": [ { "$ref": "#/components/schemas/S{{i + 1}}" }, { "$ref": "#/components/schemas/S{{i + 1}}" } ] }"""));
        var plugin = await CreatePluginWithSpecsAsync(("wide.json", $$"""
            {
              "openapi": "3.0.3",
              "info": { "title": "Wide", "version": "1.0" },
              "servers": [ { "url": "https://api.fabrikam.com" } ],
              "paths": {
                "/wide": {
                  "get": {
                    "responses": {
                      "200": { "description": "ok", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/S0" } } } }
                    }
                  }
                }
              },
              "components": {
                "schemas": {
            {{schemas}},
                  "S30": { "type": "string" }
                }
              }
            }
            """));

        var valid = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/wide")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: "\"ok\"").Session);
        var invalid = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/wide")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: "1").Session);

        Assert.Empty(valid!.Issues);
        Assert.Equal("$: Expected string but got integer", Assert.Single(Messages(invalid)));
    }

    [Fact]
    public async Task ValidatesLargeInvalidArraysInLinearTime()
    {
        var plugin = await CreatePluginWithSpecsAsync(("array.yaml", """
            openapi: 3.0.3
            info: { title: Array, version: "1.0" }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  responses:
                    "200":
                      description: ok
                      content:
                        application/json:
                          schema:
                            type: array
                            items:
                              allOf:
                                - type: string
            """));
        const int count = 20_000;
        var body = $"[{string.Join(',', Enumerable.Repeat("1", count))}]";

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: body).Session);
        stopwatch.Stop();

        Assert.Equal(count, result!.Issues.Count());
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Validation took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task WarnsAboutSpecErrors()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir.FullName, "broken.yaml"), """
            openapi: 3.0.3
            info: { title: Broken, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - { name: id, in: nowhere, schema: { type: integer } }
                  responses: { '204': { description: ok } }
            """);
        var logger = new WarningLogger();

        var plugin = await CreatePluginAsync("""{ "specFiles": [ "broken.yaml" ] }""", logger);

        Assert.NotNull(plugin.Validate(Call("GET", "https://api.fabrikam.com/items").Session));
        Assert.Contains(logger.Warnings, w => w.Contains("broken.yaml' has errors", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1.00000000000000000000000000001", false)]
    [InlineData("10000000000000000000000000000.1", false)]
    [InlineData("1.5", false)]
    [InlineData("1e-1", false)]
    [InlineData("1e100", true)]
    [InlineData("1.5e1", true)]
    [InlineData("-2.55E1", false)]
    [InlineData("-2.50E1", true)]
    [InlineData("1.000", true)]
    [InlineData("0.0e-5", true)]
    [InlineData("18446744073709551615", true)]
    public async Task ClassifiesIntegerBodiesExactly(string body, bool isInteger)
    {
        var plugin = await CreatePluginWithSpecsAsync(("integer.yaml", """
            openapi: 3.0.3
            info: { title: Integer, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /integer-body:
                get:
                  responses:
                    '200':
                      description: ok
                      content:
                        application/json:
                          schema: { type: integer }
            """));

        var messages = Messages(plugin.Validate(Get("https://api.fabrikam.com/integer-body", HttpStatusCode.OK, body).Session));

        if (isInteger)
        {
            Assert.Empty(messages);
        }
        else
        {
            Assert.Equal("$: Expected integer but got number", Assert.Single(messages));
        }
    }

    [Fact]
    public async Task ValidatesBodiesUsingDeclaredCharset()
    {
        var plugin = await CreatePluginAsync();
        var exchange = TestExchange.Request("GET", "https://api.contoso.com/v1/users/me");
        var headers = new HeaderCollection();
        headers.Add(new HttpHeader("Content-Type", "application/json; charset=utf-16"));
        exchange.Session.SetOriginResponse(new MutableHttpResponse(
            HttpStatusCode.OK,
            HttpVersion.Version11,
            headers,
            Encoding.Unicode.GetBytes("""{ "id": "1", "name": "Alex" }""")));

        Assert.Equal("$.id: Expected integer but got string", Assert.Single(Messages(plugin.Validate(exchange.Session))));
    }

    [Fact]
    public async Task ValidatesContentTypeOfUncapturedResponseBodies()
    {
        var plugin = await CreatePluginAsync();

        static TestExchange Uncaptured(string contentType)
        {
            var exchange = TestExchange.Request("GET", "https://api.contoso.com/v1/users/me");
            var headers = new HeaderCollection();
            headers.Add(new HttpHeader("Content-Type", contentType));
            var response = new MutableHttpResponse(HttpStatusCode.OK, HttpVersion.Version11, headers, ReadOnlyMemory<byte>.Empty);
            response.MarkBodyNotCaptured();
            exchange.Session.SetOriginResponse(response);
            return exchange;
        }

        var undocumented = Uncaptured("text/event-stream");
        Assert.StartsWith("Content type 'text/event-stream' isn't documented",
            Assert.Single(Messages(plugin.Validate(undocumented.Session))), StringComparison.Ordinal);

        var documented = Uncaptured("application/json");
        Assert.Empty(plugin.Validate(documented.Session)!.Issues);
        Assert.Contains("didn't capture it", Assert.Single(plugin.GetNotes(documented.Session)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptsScalarValuesForSchemasAllowingArraysAndScalars()
    {
        var plugin = await CreatePluginWithSpecsAsync(("mixed.yaml", """
            openapi: 3.0.3
            info: { title: Mixed, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - { name: q, in: query, schema: { anyOf: [ { type: array, items: { type: integer } }, { type: string } ] } }
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=hello").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=2").Session)!.Issues);
    }

    [Fact]
    public async Task CoercesParametersUsingTypesReachedThroughShorterBranches()
    {
        // Wrap is first reached through a chain ending at the depth limit,
        // and then directly from anyOf
        var chain = string.Join(",\n", Enumerable.Range(0, 63).Select(i =>
            $$"""      "L{{i}}": { "allOf": [ { "$ref": "#/components/schemas/{{(i < 62 ? $"L{i + 1}" : "Wrap")}}" } ] }"""));
        var plugin = await CreatePluginWithSpecsAsync(("depth.json", $$"""
            {
              "openapi": "3.1.0",
              "info": { "title": "Depth", "version": "1.0" },
              "servers": [ { "url": "https://api.fabrikam.com" } ],
              "paths": {
                "/items": {
                  "get": {
                    "parameters": [
                      { "name": "n", "in": "query", "schema": { "anyOf": [ { "$ref": "#/components/schemas/L0" }, { "$ref": "#/components/schemas/Wrap" } ] } }
                    ],
                    "responses": { "204": { "description": "ok" } }
                  }
                }
              },
              "components": {
                "schemas": {
            {{chain}},
                  "Wrap": { "allOf": [ { "type": "integer" } ] }
                }
              }
            }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?n=42").Session)!.Issues);
    }

    [Fact]
    public async Task ValidatesEachOccurrenceOfDuplicateProperties()
    {
        var plugin = await CreatePluginWithSpecsAsync(("duplicates.yaml", """
            openapi: 3.0.3
            info: { title: Duplicates, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  responses:
                    '200':
                      description: ok
                      content:
                        application/json:
                          schema:
                            type: object
                            properties:
                              x: { allOf: [ { type: string } ] }
            """));

        var result = plugin.Validate(TestExchange.Request("GET", "https://api.fabrikam.com/items")
            .WithResponse(HttpStatusCode.OK, headers: [("Content-Type", "application/json")], body: """{"x":"ok","x":123}""").Session);

        Assert.Equal("$.x: Expected string but got integer", Assert.Single(Messages(result)));
    }

    [Fact]
    public async Task OverridesPathLevelHeaderParametersCaseInsensitively()
    {
        var plugin = await CreatePluginWithSpecsAsync(("headers.yaml", """
            openapi: 3.0.3
            info: { title: Headers, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                parameters:
                  - { name: X-Tenant, in: header, required: true, schema: { type: string } }
                get:
                  parameters:
                    - { name: x-tenant, in: header, schema: { type: string } }
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items").Session)!.Issues);
    }

    [Fact]
    public async Task KeepsEncodedDelimitersInArrayItems()
    {
        var plugin = await CreatePluginWithSpecsAsync(("delimiters.yaml", """
            openapi: 3.0.3
            info: { title: Delimiters, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items/{names}:
                get:
                  parameters:
                    - { name: names, in: path, required: true, schema: { type: array, items: { type: string, enum: [ 'a,b', c ] } } }
                    - { name: tags, in: query, explode: false, schema: { type: array, items: { type: string, enum: [ 'a,b', c ] } } }
                  responses: { '204': { description: ok } }
            """));

        var valid = plugin.Validate(Call("GET", "https://api.fabrikam.com/items/a%2Cb,c?tags=a%2Cb,c").Session);
        var invalid = plugin.Validate(Call("GET", "https://api.fabrikam.com/items/c?tags=d").Session);

        Assert.Empty(valid!.Issues);
        Assert.Contains("isn't one of the allowed values", Assert.Single(Messages(invalid)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParsesUtf8BodiesWithByteOrderMark()
    {
        var plugin = await CreatePluginAsync();
        var exchange = TestExchange.Request("GET", "https://api.contoso.com/v1/users/me");
        var headers = new HeaderCollection();
        headers.Add(new HttpHeader("Content-Type", "application/json"));
        exchange.Session.SetOriginResponse(new MutableHttpResponse(
            HttpStatusCode.OK,
            HttpVersion.Version11,
            headers,
            (byte[])[.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("""{ "id": "1", "name": "Alex" }""")]));

        Assert.Equal("$.id: Expected integer but got string", Assert.Single(Messages(plugin.Validate(exchange.Session))));
    }

    [Theory]
    [InlineData("anyOf", "integer", "boolean")]
    [InlineData("anyOf", "boolean", "integer")]
    [InlineData("oneOf", "integer", "boolean")]
    [InlineData("oneOf", "boolean", "integer")]
    public async Task CoercesArrayItemsUsingEachComposedItemsSchema(string composition, string firstType, string secondType)
    {
        var plugin = await CreatePluginWithSpecsAsync(("items.yaml", $$"""
            openapi: 3.0.3
            info: { title: Items, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - { name: q, in: query, schema: { {{composition}}: [ { type: array, items: { type: {{firstType}} } }, { type: array, items: { type: {{secondType}} } } ] } }
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=true&q=false").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=2").Session)!.Issues);
        Assert.NotEmpty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=true").Session)!.Issues);
    }

    [Fact]
    public async Task AcceptsQueryApiKeysDocumentedBySecuritySchemes()
    {
        var plugin = await CreatePluginWithSpecsAsync(("security.yaml", """
            openapi: 3.0.3
            info: { title: Security, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            security:
              - docKey: []
            paths:
              /document:
                get:
                  responses: { '204': { description: ok } }
              /operation:
                get:
                  security:
                    - opKey: []
                  responses: { '204': { description: ok } }
              /public:
                get:
                  security: []
                  responses: { '204': { description: ok } }
            components:
              securitySchemes:
                docKey: { type: apiKey, in: query, name: api_key }
                opKey: { type: apiKey, in: query, name: key }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/document?api_key=secret").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/operation?key=secret").Session)!.Issues);
        Assert.Equal("api_key: Query parameter 'api_key' isn't documented",
            Assert.Single(Messages(plugin.Validate(Call("GET", "https://api.fabrikam.com/operation?api_key=secret").Session))));
        Assert.Equal("api_key: Query parameter 'api_key' isn't documented",
            Assert.Single(Messages(plugin.Validate(Call("GET", "https://api.fabrikam.com/public?api_key=secret").Session))));
    }

    [Fact]
    public async Task SkipsResponsesThatHaventCompletedWhenRecordingStops()
    {
        var plugin = await CreatePluginAsync();
        var pending = Get("https://api.contoso.com/v1/users/1", HttpStatusCode.OK, """{ "id": 1, "name": "Alex" }""");
        // e.g. a stream that failed or was canceled, which still logs FinishedProcessingRequest
        var interrupted = Get("https://api.contoso.com/v1/users/2", HttpStatusCode.OK, string.Empty);
        var unmatched = Get("https://api.contoso.com/other", HttpStatusCode.OK, "{}");
        var args = Recording([
            pending.AsRequestLog(MessageType.InterceptedResponse),
            interrupted.AsRequestLog(MessageType.InterceptedResponse),
            interrupted.AsRequestLog(MessageType.FinishedProcessingRequest),
            unmatched.AsRequestLog(MessageType.InterceptedResponse),
        ]);

        await plugin.AfterRecordingStopAsync(args, CancellationToken.None);

        var report = Assert.IsType<OpenApiValidationPluginReport>(
            ((Dictionary<string, object>)args.GlobalData[ProxyUtils.ReportsKey])[plugin.Name]);
        Assert.Equal(0, report.ValidatedRequests);
        Assert.Empty(report.Results);
        Assert.Collection(report.SkippedValidations!,
            s => Assert.StartsWith("GET https://api.contoso.com/v1/users/1: Skipped validating because the response didn't complete", s, StringComparison.Ordinal),
            s => Assert.StartsWith("GET https://api.contoso.com/v1/users/2: Skipped validating because the response didn't complete", s, StringComparison.Ordinal));
        Assert.DoesNotContain("All validated requests", report.ToMarkdown()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IgnoresUnfinishedRequestsNotMatchingAnySpecWhenNotReportingUnmatchedRequests()
    {
        var plugin = await CreatePluginAsync();
        var args = Recording([Get("https://api.contoso.com/other", HttpStatusCode.OK, "{}").AsRequestLog(MessageType.InterceptedResponse)]);
        var reports = (Dictionary<string, object>)args.GlobalData[ProxyUtils.ReportsKey];
        reports[plugin.Name] = new OpenApiValidationPluginReport { Results = [], ValidatedRequests = 1 };

        await plugin.AfterRecordingStopAsync(args, CancellationToken.None);

        Assert.False(reports.ContainsKey(plugin.Name));
    }

    [Fact]
    public async Task RemovesPreviousReportWhenRecordingHasNoRequests()
    {
        var plugin = await CreatePluginAsync();
        var args = Recording([]);
        var reports = (Dictionary<string, object>)args.GlobalData[ProxyUtils.ReportsKey];
        reports[plugin.Name] = new OpenApiValidationPluginReport { Results = [], ValidatedRequests = 1 };

        await plugin.AfterRecordingStopAsync(args, CancellationToken.None);

        Assert.False(reports.ContainsKey(plugin.Name));
    }

    [Fact]
    public async Task RemovesOnlyOwnPreviousReportWhenAnotherInstanceOfThePluginIsUsed()
    {
        var active = await CreatePluginAsync();
        var idle = await CreatePluginAsync(watchedHost: "api.fabrikam.com");
        ((IReportKeyAssignable)active).AssignReportKey("OpenApiValidationPlugin-contoso");
        ((IReportKeyAssignable)idle).AssignReportKey("OpenApiValidationPlugin-fabrikam");
        var args = Recording([
            await CompleteAsync(active, Get("https://api.contoso.com/v1/users/1", HttpStatusCode.OK, """{ "id": 1, "name": "Alex" }""")),
        ]);
        var reports = (Dictionary<string, object>)args.GlobalData[ProxyUtils.ReportsKey];
        reports["OpenApiValidationPlugin-fabrikam"] = new OpenApiValidationPluginReport { Results = [], ValidatedRequests = 1 };

        await active.AfterRecordingStopAsync(args, CancellationToken.None);
        await idle.AfterRecordingStopAsync(args, CancellationToken.None);

        var report = Assert.IsType<OpenApiValidationPluginReport>(Assert.Single(reports).Value);
        Assert.Equal("OpenApiValidationPlugin-contoso", reports.Keys.Single());
        Assert.Equal(1, report.ValidatedRequests);
    }

    [Fact]
    public async Task HandlesExplodedFormDictionaryQueryParameters()
    {
        var plugin = await CreatePluginWithSpecsAsync(("dictionary.yaml", """
            openapi: 3.0.3
            info: { title: Dictionary, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /typed:
                get:
                  parameters:
                    - { name: filter, in: query, required: true, style: form, explode: true, schema: { type: object, additionalProperties: { type: string } } }
                    - { name: top, in: query, schema: { type: integer } }
                  responses: { '204': { description: ok } }
              /freeform:
                get:
                  parameters:
                    - { name: filter, in: query, required: true, schema: { type: object } }
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/typed?owner=Alex&top=5").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/freeform?owner=Alex").Session)!.Issues);
        Assert.Equal("filter: Missing required query parameter 'filter'",
            Assert.Single(Messages(plugin.Validate(Call("GET", "https://api.fabrikam.com/typed?top=5").Session))));
    }

    [Fact]
    public async Task MatchesServerVariablesSpanningMultiplePathSegments()
    {
        var plugin = await CreatePluginWithSpecsAsync(("basepath.yaml", """
            openapi: 3.0.3
            info: { title: Base path, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com/{basePath}
                variables:
                  basePath:
                    default: api/v1
                    enum: [ api/v1, api/beta ]
            paths:
              /items:
                get:
                  responses: { '204': { description: ok } }
            """));

        var v1 = plugin.Validate(Call("GET", "https://api.fabrikam.com/api/v1/items").Session);
        var beta = plugin.Validate(Call("GET", "https://api.fabrikam.com/api/beta/items").Session);

        Assert.Equal("GET /items", v1?.Operation);
        Assert.Empty(v1!.Issues);
        Assert.Equal("GET /items", beta?.Operation);
        Assert.Empty(beta!.Issues);
    }

    [Fact]
    public async Task TriesShorterServerVariableValuesToFindDocumentedOperations()
    {
        var plugin = await CreatePluginWithSpecsAsync(("basepath.yaml", """
            openapi: 3.0.3
            info: { title: Base path, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com/{basePath}
                variables:
                  basePath:
                    default: api
                    enum: [ api, api/v1 ]
            paths:
              /v1/items:
                get:
                  responses: { '204': { description: ok } }
            """));

        var result = plugin.Validate(Call("GET", "https://api.fabrikam.com/api/v1/items").Session);

        Assert.Equal("GET /v1/items", result?.Operation);
        Assert.Empty(result!.Issues);
        Assert.Equal("Path '/other' isn't documented in the spec",
            Assert.Single(Messages(plugin.Validate(Call("GET", "https://api.fabrikam.com/api/v1/other").Session))));
    }

    [Fact]
    public async Task CoercesParametersUsingEnumValueTypesAndWideIntegers()
    {
        var plugin = await CreatePluginWithSpecsAsync(("enums.yaml", """
            openapi: 3.0.3
            info: { title: Enums, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - { name: n, in: query, schema: { enum: [1, 2] } }
                    - { name: flag, in: query, schema: { enum: [true, false] } }
                    - { name: big, in: query, schema: { type: integer } }
                  responses: { '204': { description: ok } }
            """));

        var valid = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?n=1&flag=true&big=18446744073709551615").Session);
        var invalid = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?n=3").Session);

        Assert.Empty(valid!.Issues);
        Assert.Contains("isn't one of the allowed values", Assert.Single(Messages(invalid)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeepsNumberParametersLosslessWhenComparingToEnums()
    {
        var plugin = await CreatePluginWithSpecsAsync(("numbers.yaml", """
            openapi: 3.0.3
            info: { title: Numbers, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - { name: big, in: query, schema: { type: number, enum: [9007199254740992] } }
                    - { name: dec, in: query, schema: { type: number, enum: [1] } }
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?big=9007199254740992&dec=1.0").Session)!.Issues);
        var big = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?big=9007199254740993").Session);
        var dec = plugin.Validate(Call("GET", "https://api.fabrikam.com/items?dec=1.00000000000000001").Session);
        Assert.Contains("isn't one of the allowed values", Assert.Single(Messages(big)), StringComparison.Ordinal);
        Assert.Contains("isn't one of the allowed values", Assert.Single(Messages(dec)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatchesServersWithDefaultPortsFromVariables()
    {
        var plugin = await CreatePluginWithSpecsAsync(("variable-ports.yaml", """
            openapi: 3.0.3
            info: { title: Ports, version: '1.0' }
            servers:
              - url: https://api.contoso.com:{port}/v1
                variables: { port: { default: '443' } }
              - url: http://api.fabrikam.com:{port}/v1
                variables: { port: { default: '80' } }
            paths:
              /items:
                get:
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.contoso.com/v1/items").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("GET", "https://api.contoso.com:443/v1/items").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("GET", "https://api.contoso.com:8443/v1/items").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("GET", "http://api.fabrikam.com/v1/items").Session)!.Issues);
        Assert.Empty(plugin.Validate(Call("GET", "http://api.fabrikam.com:8080/v1/items").Session)!.Issues);
    }

    [Fact]
    public async Task InterpretsArrayItemsWithCompositionIndividually()
    {
        var plugin = await CreatePluginWithSpecsAsync(("items.yaml", """
            openapi: 3.0.3
            info: { title: Items, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - name: q
                      in: query
                      schema:
                        type: array
                        items: { anyOf: [ { type: integer, enum: [1] }, { type: string, enum: ['2'] } ] }
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=2").Session)!.Issues);
        Assert.NotEmpty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=3").Session)!.Issues);
    }

    [Fact]
    public async Task InterpretsArrayItemsUsingItemsSchemasOfComposedBranches()
    {
        var plugin = await CreatePluginWithSpecsAsync(("items.yaml", """
            openapi: 3.1.0
            info: { title: Items, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - name: q
                      in: query
                      schema:
                        type: array
                        items: { type: [ integer, string ] }
                        allOf:
                          - items: { anyOf: [ { type: integer, enum: [1] }, { type: string, enum: ['2'] } ] }
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=2").Session)!.Issues);
    }

    [Fact]
    public async Task InterpretsArrayItemsUsingIntersectionOfAllOfItemsSchemas()
    {
        var plugin = await CreatePluginWithSpecsAsync(("items.yaml", """
            openapi: 3.0.3
            info: { title: Items, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - name: q
                      in: query
                      schema:
                        type: array
                        items: { anyOf: [ { type: integer, enum: [1, 2] }, { type: string, enum: ['2', '3'] } ] }
                        allOf:
                          - items: { anyOf: [ { type: integer, enum: [1, 3] }, { type: string, enum: ['2', '3'] } ] }
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=2&q=3").Session)!.Issues);
        Assert.NotEmpty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=4").Session)!.Issues);
    }

    [Fact]
    public async Task InterpretsArrayItemsUsingIntersectionOfAnyOfAndOneOfItemsSchemas()
    {
        var plugin = await CreatePluginWithSpecsAsync(("items.yaml", """
            openapi: 3.0.3
            info: { title: Items, version: '1.0' }
            servers:
              - url: https://api.fabrikam.com
            paths:
              /items:
                get:
                  parameters:
                    - name: q
                      in: query
                      schema:
                        type: array
                        anyOf:
                          - items: { anyOf: [ { type: integer, enum: [1, 2] }, { type: string, enum: ['2', '3'] } ] }
                        oneOf:
                          - items: { anyOf: [ { type: integer, enum: [1, 3] }, { type: string, enum: ['2', '3'] } ] }
                  responses: { '204': { description: ok } }
            """));

        Assert.Empty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=2&q=3").Session)!.Issues);
        Assert.NotEmpty(plugin.Validate(Call("GET", "https://api.fabrikam.com/items?q=1&q=4").Session)!.Issues);
    }

    private sealed class WarningLogger : ILogger<OpenApiValidationPlugin>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private const string DiscriminatorSpec = """
        openapi: 3.0.3
        info: { title: Pets, version: '1.0' }
        servers:
          - url: https://api.fabrikam.com
        paths:
          /pets:
            post:
              requestBody:
                content:
                  application/json:
                    schema:
                      oneOf:
                        - $ref: '#/components/schemas/Cat'
                        - $ref: '#/components/schemas/Dog'
                        - $ref: '#/components/schemas/Lizard'
                      discriminator:
                        propertyName: petType
                        mapping:
                          doggo: '#/components/schemas/Dog'
              responses:
                '204': { description: ok }
        components:
          schemas:
            Cat:
              type: object
              required: [ petType ]
              properties: { petType: { type: string }, name: { type: string }, meows: { type: boolean } }
            Dog:
              type: object
              required: [ petType ]
              properties: { petType: { type: string }, name: { type: string }, barks: { type: boolean } }
            Lizard:
              type: object
              required: [ petType ]
              properties: { petType: { type: string }, name: { type: string } }
        """;

    private static TestExchange PostPet(string body) =>
        TestExchange.Request("POST", "https://api.fabrikam.com/pets",
                headers: [("Content-Type", "application/json")], body: body)
            .WithResponse(HttpStatusCode.NoContent);

    [Fact]
    public async Task UsesDiscriminatorToSelectOneOfBranch()
    {
        var plugin = await CreatePluginWithSpecsAsync(("pets.yaml", DiscriminatorSpec));

        // without the discriminator, these would match all overlapping branches
        var implicitName = plugin.Validate(PostPet("""{ "petType": "Cat", "name": "Tom" }""").Session);
        var mapped = plugin.Validate(PostPet("""{ "petType": "doggo", "name": "Rex" }""").Session);
        var implicitNameWithMapping = plugin.Validate(PostPet("""{ "petType": "Dog", "name": "Rex" }""").Session);
        var invalidBranch = plugin.Validate(PostPet("""{ "petType": "doggo", "barks": "loud" }""").Session);

        Assert.Empty(implicitName!.Issues);
        Assert.Empty(mapped!.Issues);
        Assert.Empty(implicitNameWithMapping!.Issues);
        Assert.Equal("$.barks: Expected boolean but got string", Assert.Single(Messages(invalidBranch)));
    }

    [Fact]
    public async Task ReportsMissingOrUnknownDiscriminatorValues()
    {
        var plugin = await CreatePluginWithSpecsAsync(("pets.yaml", DiscriminatorSpec));

        var missing = plugin.Validate(PostPet("""{ "name": "Tom" }""").Session);
        var unknown = plugin.Validate(PostPet("""{ "petType": "Fish" }""").Session);
        var notString = plugin.Validate(PostPet("""{ "petType": 1 }""").Session);

        Assert.Equal("$: Missing discriminator property 'petType' required to select a schema in 'oneOf'", Assert.Single(Messages(missing)));
        Assert.Equal("$.petType: Discriminator value 'Fish' doesn't map to any schema in 'oneOf'. Allowed values: 'doggo', 'Cat', 'Dog', 'Lizard'", Assert.Single(Messages(unknown)));
        Assert.Equal("$.petType: Discriminator property 'petType' must be a string but got integer", Assert.Single(Messages(notString)));
    }

    [Fact]
    public async Task ReportsDiscriminatorMappingsOutsideOneOf()
    {
        var spec = DiscriminatorSpec.ReplaceLineEndings("\n")
            .Replace("doggo: '#/components/schemas/Dog'", "doggo: '#/components/schemas/Dog'\n                  fish: '#/components/schemas/Fish'", StringComparison.Ordinal)
            .Replace("    Lizard:", "    Fish:\n      type: object\n      properties: { fins: { type: integer } }\n    Lizard:", StringComparison.Ordinal);
        var defaultSpec = spec
            .Replace("openapi: 3.0.3", "openapi: 3.2.0", StringComparison.Ordinal)
            .Replace("propertyName: petType", "propertyName: petType\n                defaultMapping: '#/components/schemas/Fish'", StringComparison.Ordinal);
        var plugin = await CreatePluginWithSpecsAsync(("pets.yaml", spec));

        var stale = plugin.Validate(PostPet("""{ "petType": "fish", "fins": 2 }""").Session);
        var unknown = plugin.Validate(PostPet("""{ "petType": "Bird" }""").Session);

        Assert.Equal("$.petType: Discriminator value 'fish' maps to schema 'Fish', which isn't one of the schemas in 'oneOf'", Assert.Single(Messages(stale)));
        Assert.DoesNotContain("'fish'", Assert.Single(Messages(unknown)), StringComparison.Ordinal);

        plugin = await CreatePluginWithSpecsAsync(("pets-default.yaml", defaultSpec));

        var missing = plugin.Validate(PostPet("""{ "fins": 2 }""").Session);

        Assert.Equal("$: Discriminator default mapping maps to schema 'Fish', which isn't one of the schemas in 'oneOf'", Assert.Single(Messages(missing)));
    }

    [Fact]
    public async Task ExcludesRemappedSchemaNamesFromAllowedDiscriminatorValues()
    {
        var spec = DiscriminatorSpec.ReplaceLineEndings("\n")
            .Replace("    Lizard:", "    Fish:\n      type: object\n      properties: { fins: { type: integer } }\n    Lizard:", StringComparison.Ordinal)
            .Replace("doggo: '#/components/schemas/Dog'", "doggo: '#/components/schemas/Dog'\n                  Cat: '#/components/schemas/Lizard'\n                  Lizard: '#/components/schemas/Fish'", StringComparison.Ordinal);
        var plugin = await CreatePluginWithSpecsAsync(("pets.yaml", spec));

        var unknown = plugin.Validate(PostPet("""{ "petType": "Bird" }""").Session);

        Assert.Equal("$.petType: Discriminator value 'Bird' doesn't map to any schema in 'oneOf'. Allowed values: 'doggo', 'Cat', 'Dog'", Assert.Single(Messages(unknown)));
    }

    [Fact]
    public async Task DoesNotMatchSameNamedSchemasFromDifferentDocuments()
    {
        var spec = DiscriminatorSpec.ReplaceLineEndings("\n")
            .Replace("doggo: '#/components/schemas/Dog'", "doggo: '#/components/schemas/Dog'\n                  kitty: 'other.yaml#/components/schemas/Cat'", StringComparison.Ordinal);
        var externalBranchSpec = DiscriminatorSpec.ReplaceLineEndings("\n")
            .Replace("- $ref: '#/components/schemas/Cat'", "- $ref: 'other.yaml#/components/schemas/Cat'", StringComparison.Ordinal)
            .Replace("doggo: '#/components/schemas/Dog'", "doggo: '#/components/schemas/Dog'\n                  kitty: 'other.yaml#/components/schemas/Cat'\n                  tom: '#/components/schemas/Cat'", StringComparison.Ordinal);
        var plugin = await CreatePluginWithSpecsAsync(("pets.yaml", spec));

        var external = plugin.Validate(PostPet("""{ "petType": "kitty", "meows": true }""").Session);
        var unknown = plugin.Validate(PostPet("""{ "petType": "Bird" }""").Session);

        Assert.Equal("$.petType: Discriminator value 'kitty' maps to schema 'Cat', which isn't one of the schemas in 'oneOf'", Assert.Single(Messages(external)));
        Assert.Equal("$.petType: Discriminator value 'Bird' doesn't map to any schema in 'oneOf'. Allowed values: 'doggo', 'Cat', 'Dog', 'Lizard'", Assert.Single(Messages(unknown)));

        plugin = await CreatePluginWithSpecsAsync(("pets-external.yaml", externalBranchSpec));

        var local = plugin.Validate(PostPet("""{ "petType": "tom", "meows": true }""").Session);
        unknown = plugin.Validate(PostPet("""{ "petType": "Bird" }""").Session);

        Assert.Equal("$.petType: Discriminator value 'tom' maps to schema 'Cat', which isn't one of the schemas in 'oneOf'", Assert.Single(Messages(local)));
        Assert.Contains("Allowed values: 'doggo', 'kitty', ", Assert.Single(Messages(unknown)), StringComparison.Ordinal);
        Assert.DoesNotContain("'tom'", Assert.Single(Messages(unknown)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pets.yaml#/components/schemas/Cat")]
    [InlineData("./pets.yaml#/components/schemas/Cat")]
    public async Task MatchesSelfRelativeDiscriminatorMappings(string catReference)
    {
        var spec = DiscriminatorSpec.ReplaceLineEndings("\n")
            .Replace("doggo: '#/components/schemas/Dog'", $"doggo: '#/components/schemas/Dog'\n                  kitty: '{catReference}'", StringComparison.Ordinal);
        var plugin = await CreatePluginWithSpecsAsync(("pets.yaml", spec));

        var mapped = plugin.Validate(PostPet("""{ "petType": "kitty", "meows": true }""").Session);
        var unknown = plugin.Validate(PostPet("""{ "petType": "Bird" }""").Session);

        Assert.Empty(mapped!.Issues);
        Assert.Equal("$.petType: Discriminator value 'Bird' doesn't map to any schema in 'oneOf'. Allowed values: 'doggo', 'kitty', 'Cat', 'Dog', 'Lizard'", Assert.Single(Messages(unknown)));
    }

    [Fact]
    public async Task MatchesSelfRelativeDiscriminatorDefaultMapping()
    {
        var spec = DiscriminatorSpec.ReplaceLineEndings("\n")
            .Replace("openapi: 3.0.3", "openapi: 3.2.0", StringComparison.Ordinal)
            .Replace("propertyName: petType", "propertyName: petType\n                defaultMapping: 'defaults.yaml#/components/schemas/Lizard'", StringComparison.Ordinal)
            .Replace("Lizard:\n      type: object\n      required: [ petType ]", "Lizard:\n      type: object\n      required: [ name ]", StringComparison.Ordinal);
        var plugin = await CreatePluginWithSpecsAsync(("defaults.yaml", spec));

        var missing = plugin.Validate(PostPet("""{ "name": "Spike" }""").Session);

        Assert.Empty(missing!.Issues);
    }

    [Fact]
    public async Task FallsBackToDiscriminatorDefaultMapping()
    {
        var spec = DiscriminatorSpec.ReplaceLineEndings("\n")
            .Replace("openapi: 3.0.3", "openapi: 3.2.0", StringComparison.Ordinal)
            .Replace("propertyName: petType", "propertyName: petType\n                defaultMapping: '#/components/schemas/Lizard'", StringComparison.Ordinal)
            .Replace("Lizard:\n      type: object\n      required: [ petType ]", "Lizard:\n      type: object\n      required: [ name ]", StringComparison.Ordinal);
        var plugin = await CreatePluginWithSpecsAsync(("pets.yaml", spec));

        var missing = plugin.Validate(PostPet("""{ "name": "Spike" }""").Session);
        var unknown = plugin.Validate(PostPet("""{ "petType": "Gecko" }""").Session);

        Assert.Empty(missing!.Issues);
        Assert.Equal("$: Missing required property 'name'", Assert.Single(Messages(unknown)));
    }

    private const string RequestValidationSpec = """
        openapi: 3.0.3
        info: { title: Items, version: '1.0' }
        servers:
          - url: https://api.contoso.com
        paths:
          /items:
            get:
              operationId: listItems
              parameters:
                - { name: q, in: query, required: true, schema: { type: string } }
              responses:
                '200':
                  description: ok
                  content:
                    application/json:
                      schema: { type: object }
            post:
              operationId: createItem
              requestBody:
                required: true
                content:
                  application/json:
                    schema:
                      type: object
                      required: [ name ]
                      properties:
                        name: { type: string }
              responses:
                '201': { description: created }
                '422':
                  description: invalid item
                  content:
                    application/json:
                      schema: { type: object }
                      example: { code: invalid }
        """;

    private async Task<OpenApiValidationPlugin> CreateRequestValidationPluginAsync(string onInvalidRequest, RunRecorder runRecorder,
        RequestLogger? logger = null, string spec = RequestValidationSpec, string host = "api.contoso.com")
    {
        logger ??= new RequestLogger();
        // Dev Proxy derives violations from the plugin's request logs
        logger.RunRecorder = runRecorder;
        await File.WriteAllTextAsync(Path.Combine(_dir.FullName, "items.yaml"), spec);

        var proxyConfig = new TestProxyConfiguration
        {
            ConfigFile = Path.Combine(_dir.FullName, "devproxyrc.json"),
        };
        var plugin = new OpenApiValidationPlugin(
            TestDefaults.HttpClient,
            logger,
            KestrelProxyHarness.BuildUrlsToWatch(host),
            proxyConfig,
            PluginConfig.FromJson($$"""
                { "specFiles": [ "items.yaml" ], "validateRequests": true, "onInvalidRequest": "{{onInvalidRequest}}" }
                """),
            runRecorder);

        using var pluginHost = new PluginTestHost(proxyConfig);
        await plugin.InitializeAsync(pluginHost.CreateInitArgs(), CancellationToken.None);
        return plugin;
    }

    private static TestExchange InvalidRequest(string kind) => kind switch
    {
        "path" => TestExchange.Request("GET", "https://api.contoso.com/unknown"),
        "method" => TestExchange.Request("DELETE", "https://api.contoso.com/items"),
        "query" => TestExchange.Request("GET", "https://api.contoso.com/items"),
        "body" => TestExchange.Request("POST", "https://api.contoso.com/items",
            headers: [("Content-Type", "application/json")], body: "{ invalid"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Fact]
    public async Task ValidateRequests_RecordsViolationFindingWithSpecPathTemplate()
    {
        var runRecorder = new RunRecorder();
        var plugin = await CreateRequestValidationPluginAsync("report", runRecorder, spec: """
            openapi: 3.0.3
            info: { title: Items, version: '1.0' }
            servers:
              - url: https://api.contoso.com
            paths:
              /items/{id}:
                get:
                  parameters:
                    - { name: id, in: path, required: true, schema: { type: string } }
                    - { name: q, in: query, required: true, schema: { type: string } }
                  responses:
                    '204': { description: ok }
            """);

        foreach (var id in new[] { "1", "2" })
        {
            var exchange = TestExchange.Request("GET", $"https://api.contoso.com/items/{id}");
            await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);
        }

        var summary = runRecorder.GetSummary();
        Assert.Equal(2, summary.Violations);
        var finding = Assert.Single(summary.Findings);
        Assert.Equal("request doesn't match spec for GET /items/{id}", finding.Finding);
        Assert.Equal(2, finding.Count);
        Assert.Equal("https://api.contoso.com/items/1", finding.ExampleUrl);
    }

    [Theory]
    [InlineData("path", "paths")]
    [InlineData("method", "operation")]
    [InlineData("query", "parameter.required")]
    [InlineData("body", "requestBody.content.schema")]
    public async Task ValidateRequests_ReportMode_ReportsOneViolationWithoutChangingTheResponse(string kind, string rule)
    {
        var runRecorder = new RunRecorder();
        var logger = new RequestLogger();
        var plugin = await CreateRequestValidationPluginAsync("report", runRecorder, logger);
        var exchange = InvalidRequest(kind);

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        Assert.False(exchange.State.HasBeenSet);
        Assert.False(exchange.Session.HasResponse);
        Assert.Equal(1, runRecorder.GetSummary().Violations);
        var violation = Assert.Single(logger.Logs, l => l.MessageType == MessageType.Violation);
        Assert.Contains($"(rule: {rule})", violation.Message, StringComparison.Ordinal);
        var issue = Assert.Single(plugin.Validate(exchange.Session)!.Issues);
        Assert.Equal(kind, issue.Part);
        Assert.Equal(rule, issue.Rule);
    }

    [Theory]
    [InlineData("path", HttpStatusCode.NotFound, "application/problem+json")]
    [InlineData("method", HttpStatusCode.MethodNotAllowed, "application/problem+json")]
    [InlineData("query", HttpStatusCode.BadRequest, "application/problem+json")]
    [InlineData("body", HttpStatusCode.UnprocessableEntity, "application/json")]
    public async Task ValidateRequests_RejectMode_RespondsWithDocumentedErrorOrFallback(string kind, HttpStatusCode statusCode, string contentType)
    {
        var runRecorder = new RunRecorder();
        var plugin = await CreateRequestValidationPluginAsync("reject", runRecorder);
        var exchange = InvalidRequest(kind);

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        Assert.True(exchange.State.HasBeenSet);
        var response = exchange.Session.Response!;
        Assert.Equal(statusCode, response.StatusCode);
        Assert.Equal(contentType, response.ContentType);
        Assert.Equal(1, runRecorder.GetSummary().Violations);
        if (kind == "body")
        {
            Assert.Equal("""{"code":"invalid"}""", response.BodyString.Replace(" ", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal));
        }
        else
        {
            using var problem = JsonDocument.Parse(response.BodyString);
            Assert.Equal((int)statusCode, problem.RootElement.GetProperty("status").GetInt32());
            var error = Assert.Single(problem.RootElement.GetProperty("errors").EnumerateArray());
            Assert.Equal(kind, error.GetProperty("part").GetString());
            Assert.False(string.IsNullOrEmpty(error.GetProperty("message").GetString()));
        }
        if (kind == "method")
        {
            Assert.Equal("GET, POST", Assert.Single(response.Headers.GetAll("Allow")).Value);
        }

        // the rejection comes from the proxy, so it isn't validated as an API response
        await plugin.AfterResponseAsync(exchange.ResponseArgs, CancellationToken.None);
        Assert.All(plugin.Validate(exchange.Session)!.Issues, i => Assert.Equal(OpenApiValidationIssueLocation.Request, i.Location));
    }

    [Fact]
    public async Task ValidateRequests_ValidRequest_RecordsCheck()
    {
        var runRecorder = new RunRecorder();
        var plugin = await CreateRequestValidationPluginAsync("reject", runRecorder);
        var exchange = TestExchange.Request("GET", "https://api.contoso.com/items?q=a");

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        Assert.False(exchange.State.HasBeenSet);
        var summary = runRecorder.GetSummary();
        Assert.Equal(1, summary.Checks);
        Assert.Equal(0, summary.Violations);
    }

    [Fact]
    public async Task ValidateRequests_RejectMode_DoesNotOverrideResponseFromEarlierPlugin()
    {
        var runRecorder = new RunRecorder();
        var plugin = await CreateRequestValidationPluginAsync("reject", runRecorder);
        var exchange = InvalidRequest("query");
        exchange.Session.Respond("mocked", HttpStatusCode.OK, []);
        exchange.State.HasBeenSet = true;

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, exchange.Session.Response!.StatusCode);
        Assert.Equal(1, runRecorder.GetSummary().Violations);
    }

    [Fact]
    public async Task ValidateRequests_Disabled_DoesNotValidateBeforeRequest()
    {
        var runRecorder = new RunRecorder();
        var plugin = await CreatePluginAsync();
        var exchange = TestExchange.Request("GET", "https://api.contoso.com/v1/unknown");

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        Assert.False(exchange.State.HasBeenSet);
        Assert.Equal(0, runRecorder.GetSummary().Violations);
    }

    [Fact]
    public async Task ValidateRequests_ReportsBodyIssueWithJsonPointer()
    {
        var runRecorder = new RunRecorder();
        var logger = new RequestLogger();
        var plugin = await CreateRequestValidationPluginAsync("report", runRecorder, logger);
        var exchange = TestExchange.Request("POST", "https://api.contoso.com/items",
            headers: [("Content-Type", "application/json")], body: """{ "name": 1 }""");

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        var issue = Assert.Single(plugin.Validate(exchange.Session)!.Issues);
        Assert.Equal("/name", issue.JsonPointer);
        var violation = Assert.Single(logger.Logs, l => l.MessageType == MessageType.Violation);
        Assert.StartsWith("OpenAPI request violation of POST /items (createItem): body /name (rule: requestBody.content.schema):", violation.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("$", "")]
    [InlineData("$.items[0].name", "/items/0/name")]
    [InlineData("$[\"a/b~c\"]", "/a~1b~0c")]
    [InlineData("$[\"x]y\"].z", "/x]y/z")]
    [InlineData("tags[1]", "/1")]
    public void ToJsonPointer_ConvertsValidatorPaths(string path, string expected) =>
        Assert.Equal(expected, OpenApiValidationPlugin.ToJsonPointer(path, path.StartsWith('$') ? "$" : "tags"));

    private static string EndToEndSpec(string host) => $$"""
        openapi: 3.0.3
        info: { title: Origin, version: '1.0' }
        servers:
          - url: http://{{host}}
        paths:
          /json:
            get:
              parameters:
                - { name: q, in: query, required: true, schema: { type: string } }
              responses:
                '200':
                  description: ok
                  content:
                    application/json:
                      schema: { type: object }
        """;

    [Fact]
    public async Task ValidateRequests_ReportMode_InvalidRequestAndResponse_ReportedSeparately()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var runRecorder = new RunRecorder();
        var logger = new RequestLogger();
        var plugin = await CreateRequestValidationPluginAsync("report", runRecorder, logger, EndToEndSpec(origin.Host), origin.Host);

        await using (var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]))
        {
            using var client = proxy.CreateHttpClient();
            using var response = await client.GetAsync(new Uri($"http://{origin.Host}/json"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await logger.WaitForAsync(l => l.MessageType == MessageType.Warning);
        }

        Assert.Single(origin.ReceivedRequests, r => r.PathAndQuery == "/json");
        Assert.Single(logger.Logs, l => l.MessageType == MessageType.Violation);
        var warning = Assert.Single(logger.Logs, l => l.MessageType == MessageType.Warning);
        Assert.StartsWith("OpenAPI response validation:", warning.Message, StringComparison.Ordinal);
        var summary = runRecorder.GetSummary();
        // a violation counts as a failed check; the response finding isn't recorded
        Assert.Equal(1, summary.Violations);
        Assert.Equal(1, summary.Checks);
    }

    [Fact]
    public async Task ValidateRequests_RejectMode_InvalidRequest_IsNotForwarded()
    {
        await using var origin = await FakeOrigin.StartAsync();
        var runRecorder = new RunRecorder();
        var plugin = await CreateRequestValidationPluginAsync("reject", runRecorder, spec: EndToEndSpec(origin.Host), host: origin.Host);

        await using (var proxy = await KestrelProxyHarness.StartAsync(origin.Host, [plugin]))
        {
            using var client = proxy.CreateHttpClient();
            using var response = await client.GetAsync(new Uri($"http://{origin.Host}/json"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }

        Assert.DoesNotContain(origin.ReceivedRequests, r => r.PathAndQuery.StartsWith("/json", StringComparison.Ordinal));
        Assert.Equal(1, runRecorder.GetSummary().Violations);
    }

    [Fact]
    public async Task ValidateRequests_RejectMode_AllowHeaderListsServerScopedMethodsAcrossSpecs()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir.FullName, "write.yaml"), """
            openapi: 3.0.3
            info: { title: Write, version: '1.0' }
            servers:
              - url: https://api.contoso.com
            paths:
              /items:
                put:
                  responses: { '204': { description: ok } }
            """);
        await File.WriteAllTextAsync(Path.Combine(_dir.FullName, "items.yaml"), """
            openapi: 3.0.3
            info: { title: Items, version: '1.0' }
            servers:
              - url: https://api.contoso.com
            paths:
              /items:
                get:
                  responses: { '204': { description: ok } }
                post:
                  servers:
                    - url: https://write.contoso.com
                  responses: { '204': { description: ok } }
            """);
        var plugin = await CreateRejectingPluginAsync("items.yaml", "write.yaml");
        var exchange = TestExchange.Request("POST", "https://api.contoso.com/items");

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        var response = exchange.Session.Response!;
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal("GET, PUT", Assert.Single(response.Headers.GetAll("Allow")).Value);
    }

    private async Task<OpenApiValidationPlugin> CreateRejectingPluginAsync(params string[] specFiles)
    {
        var proxyConfig = new TestProxyConfiguration
        {
            ConfigFile = Path.Combine(_dir.FullName, "devproxyrc.json"),
        };
        var files = string.Join(", ", specFiles.Select(f => $"\"{f}\""));
        var plugin = new OpenApiValidationPlugin(
            TestDefaults.HttpClient,
            NullLogger<OpenApiValidationPlugin>.Instance,
            KestrelProxyHarness.BuildUrlsToWatch("api.contoso.com"),
            proxyConfig,
            PluginConfig.FromJson($$"""
                { "specFiles": [ {{files}} ], "validateRequests": true, "onInvalidRequest": "reject" }
                """));

        using var pluginHost = new PluginTestHost(proxyConfig);
        await plugin.InitializeAsync(pluginHost.CreateInitArgs(), CancellationToken.None);
        return plugin;
    }

    [Theory]
    [InlineData("iso-8859-1", "text/plain; charset=iso-8859-1")]
    [InlineData("windows-1252", "text/plain; charset=utf-8")]
    [InlineData("x-unknown", "text/plain; charset=utf-8")]
    public async Task ValidateRequests_RejectMode_EncodesDocumentedBodyWithDeclaredOrFallbackCharset(string charset, string expectedContentType)
    {
        var plugin = await CreateRequestValidationPluginAsync("reject", new RunRecorder(), spec: $$"""
            openapi: 3.0.3
            info: { title: Items, version: '1.0' }
            servers:
              - url: https://api.contoso.com
            paths:
              /items:
                get:
                  parameters:
                    - { name: q, in: query, required: true, schema: { type: string } }
                  responses:
                    '204': { description: ok }
                    '400':
                      description: invalid
                      content:
                        text/plain; charset={{charset}}:
                          example: Ungültig
            """);
        var exchange = TestExchange.Request("GET", "https://api.contoso.com/items");

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        var response = exchange.Session.Response!;
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expectedContentType, response.ContentType);
        var expectedEncoding = charset == "iso-8859-1" ? Encoding.Latin1 : Encoding.UTF8;
        Assert.Equal(expectedEncoding.GetBytes("Ungültig"), response.Body.ToArray());
    }

    [Theory]
    [InlineData("4XX")]
    [InlineData("default")]
    public async Task ValidateRequests_RejectMode_UsesRangeOrDefaultResponseBody(string responseKey)
    {
        var plugin = await CreateRequestValidationPluginAsync("reject", new RunRecorder(), spec: $$"""
            openapi: 3.0.3
            info: { title: Items, version: '1.0' }
            servers:
              - url: https://api.contoso.com
            paths:
              /items:
                get:
                  parameters:
                    - { name: q, in: query, required: true, schema: { type: string } }
                  responses:
                    '204': { description: ok }
                    '{{responseKey}}':
                      description: error
                      content:
                        application/json:
                          example: { error: bad }
            """);
        var exchange = TestExchange.Request("GET", "https://api.contoso.com/items");

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        var response = exchange.Session.Response!;
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/json", response.ContentType);
        using var body = JsonDocument.Parse(response.BodyString);
        Assert.Equal("bad", body.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ValidateRequests_RejectMode_GraphBatchMockKeepsRejection()
    {
        var plugin = await CreateRequestValidationPluginAsync("reject", new RunRecorder(), spec: """
            openapi: 3.0.3
            info: { title: Graph, version: '1.0' }
            servers:
              - url: https://graph.microsoft.com/v1.0
            paths:
              /$batch:
                post:
                  requestBody:
                    required: true
                    content:
                      application/json:
                        schema:
                          type: object
                          required: [ requests, atomic ]
                          properties:
                            requests:
                              type: array
                              items: { type: object }
                            atomic: { type: boolean }
                  responses:
                    '200': { description: ok }
            """, host: "graph.microsoft.com");
        var proxyConfig = new TestProxyConfiguration
        {
            ConfigFile = Path.Combine(_dir.FullName, "devproxyrc.json"),
        };
        var graphMock = new GraphMockResponsePlugin(
            TestDefaults.HttpClient,
            NullLogger<GraphMockResponsePlugin>.Instance,
            KestrelProxyHarness.BuildUrlsToWatch("graph.microsoft.com"),
            proxyConfig,
            PluginConfig.FromJson("""
                { "mocks": [ { "request": { "url": "https://graph.microsoft.com/v1.0/me" }, "response": { "statusCode": 200 } } ] }
                """));
        using (var pluginHost = new PluginTestHost(proxyConfig))
        {
            await graphMock.InitializeAsync(pluginHost.CreateInitArgs(), CancellationToken.None);
        }
        var exchange = TestExchange.Request("POST", "https://graph.microsoft.com/v1.0/$batch",
            headers: [("Content-Type", "application/json")],
            body: """{ "requests": [ { "id": "1", "method": "GET", "url": "/me" } ] }""");

        await plugin.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);
        await graphMock.BeforeRequestAsync(exchange.RequestArgs, CancellationToken.None);

        Assert.Equal(HttpStatusCode.BadRequest, exchange.Session.Response!.StatusCode);
    }

    private sealed class RequestLogger : ILogger<OpenApiValidationPlugin>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<RequestLog> _logs = new();

        public RequestLog[] Logs => [.. _logs];

        public RunRecorder? RunRecorder { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is RequestLog log)
            {
                _logs.Enqueue(log);
                RunRecorder?.RecordRequestLog(nameof(OpenApiValidationPlugin), log);
            }
        }

        // the pipeline calls AfterResponse after the response was sent to the client
        public async Task WaitForAsync(Func<RequestLog, bool> predicate)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!_logs.Any(predicate))
            {
                await Task.Delay(20, timeout.Token);
            }
        }
    }
}
