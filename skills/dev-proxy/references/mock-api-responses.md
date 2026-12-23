# Mock API Responses

Dev Proxy provides multiple plugins for mocking API responses — from simple predefined responses to full CRUD APIs with in-memory data stores, STDIO-based MCP server mocking, and authentication simulation.

## Choosing the Right Plugin

| Scenario | Plugin | When to use |
|----------|--------|-------------|
| Return predefined HTTP responses | `MockResponsePlugin` | Static mocks for any API |
| Full CRUD with data persistence | `CrudApiPlugin` | Frontend dev before backend exists |
| Microsoft Graph responses | `GraphMockResponsePlugin` | Graph-specific mocking with batch support |
| MCP server / STDIO responses | `MockStdioResponsePlugin` | Mock AI agent tools communicating via stdin/stdout |
| Simulate auth requirements | `AuthPlugin` | Test API key or OAuth2 flows |
| Simulate an OAuth 2.0 / OpenID Connect provider | `OAuthProviderMockPlugin` | Sign in and get tokens without a real identity provider |

## MockResponsePlugin

The most common mocking plugin. Returns predefined responses matched by URL, HTTP method, body content, and request count.

### Config

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    {
      "name": "MockResponsePlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "mocksPlugin"
    }
  ],
  "urlsToWatch": ["https://api.contoso.com/*"],
  "mocksPlugin": {
    "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/mockresponseplugin.schema.json",
    "mocksFile": "mocks.json",
    "blockUnmockedRequests": false
  }
}
```

Set `blockUnmockedRequests: true` to return 502 for any request without a matching mock.

CLI overrides: `--no-mocks` to disable, `--mocks-file <path>` to change mock file.

### Mock File Structure

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/mockresponseplugin.mocksfile.schema.json",
  "mocks": [
    {
      "request": {
        "url": "https://api.contoso.com/users",
        "method": "GET"
      },
      "response": {
        "statusCode": 200,
        "body": { "users": [] },
        "headers": [
          { "name": "content-type", "value": "application/json" }
        ]
      }
    }
  ]
}
```

### Matching Rules

- **URL wildcards**: `*` in URLs converts to `.*` regex. `https://api.contoso.com/users/*` matches any sub-path.
- **Ordering**: First matching mock wins. Place mocks with the longest (most specific) URLs first so a generic pattern like `/{id}` doesn't override a more specific one like `/category/{name}`.
- **Nth first**: Mocks with the `nth` property are more specific — define them before mocks without `nth` for the same URL.
- **Method**: Defaults to `GET` if omitted.
- **Body matching**: Use `bodyFragment` to match requests containing a specific string (non-GET only).
- **Nth request**: Use `nth: 2` to respond only on the 2nd call — useful for polling/long-running operations.

### Dynamic Responses

Mirror request data in responses using `@request.body.*` placeholders:

```json
{
  "request": { "url": "https://api.contoso.com/users", "method": "POST" },
  "response": {
    "statusCode": 201,
    "body": {
      "id": "abc-123",
      "name": "@request.body.name",
      "email": "@request.body.email"
    }
  }
}
```

Supports nested objects and arrays. `@request.body.tags` returns the full array. `@request.body.user.name` accesses nested properties.

### Binary Responses

Return files from disk using `@filename` syntax in the body:

```json
{
  "response": {
    "body": "@photo.jpg",
    "headers": [{ "name": "content-type", "value": "image/jpeg" }]
  }
}
```

File path is relative to the mocks file location.

### Polling / Long-Running Operations

Simulate a status endpoint that returns "inprogress" first, then "completed" on the second call:

```json
{
  "mocks": [
    {
      "request": {
        "url": "https://api.contoso.com/operations/op-123",
        "method": "GET",
        "nth": 2
      },
      "response": {
        "statusCode": 200,
        "body": { "id": "op-123", "status": "completed", "result": { "url": "https://api.contoso.com/items/1" } }
      }
    },
    {
      "request": {
        "url": "https://api.contoso.com/operations/op-123",
        "method": "GET"
      },
      "response": {
        "statusCode": 200,
        "body": { "id": "op-123", "status": "inprogress" },
        "headers": [{ "name": "retry-after", "value": "5" }]
      }
    }
  ]
}
```

Place the `nth` mock BEFORE the default mock — first match wins.

### Body Fragment Matching

Match POST requests containing a specific body fragment:

```json
{
  "request": {
    "url": "https://login.microsoftonline.com/*/oauth2/v2.0/token",
    "method": "POST",
    "bodyFragment": "scope=https%3A%2F%2Fapi.contoso.com%2FDocuments.Read"
  },
  "response": {
    "headers": [{ "name": "Content-Type", "value": "application/json; charset=utf-8" }],
    "body": {
      "token_type": "Bearer",
      "expires_in": 3599,
      "access_token": "eyJ0eXAiOiJKV1QiLCJhbGciOiJSU..."
    }
  }
}
```

## CrudApiPlugin

Creates a fully functional CRUD API backed by an in-memory JSON data store. Supports URL parameters and JSONPath queries.

### Config

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    {
      "name": "CrudApiPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "customersApi"
    }
  ],
  "customersApi": {
    "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/crudapiplugin.schema.json",
    "apiFile": "customers-api.json"
  }
}
```

### API Definition File

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/crudapiplugin.apifile.schema.json",
  "baseUrl": "https://api.contoso.com/v1/customers",
  "dataFile": "customers-data.json",
  "actions": [
    { "action": "getAll" },
    { "action": "getOne", "url": "/{customer-id}", "query": "$.[?(@.id == {customer-id})]" },
    { "action": "create" },
    { "action": "merge", "url": "/{customer-id}", "query": "$.[?(@.id == {customer-id})]" },
    { "action": "delete", "url": "/{customer-id}", "query": "$.[?(@.id == {customer-id})]" }
  ]
}
```

### Action Types

| Action | Default Method | Description |
|--------|---------------|-------------|
| `getAll` | GET | Return all items |
| `getOne` | GET | Return single item (fails if query matches multiple) |
| `getMany` | GET | Return multiple items |
| `create` | POST | Add item (validated only when `required` is set) |
| `merge` | PATCH | Merge with existing item |
| `update` | PUT | Replace existing item |
| `delete` | DELETE | Remove item |

### Key Rules

- URL parameters use `{curly-braces}` and are substituted in both URL and query.
- JSONPath uses Newtonsoft implementation — **single quotes only** in expressions.
- The data file must be a JSON array (can be empty: `[]`).
- Data persists in memory during the Dev Proxy session.

### Resource Rules

Optional properties at the root of the API definition file make the API behave like a real REST API. Without them, the plugin behaves as before.

```json
{
  "baseUrl": "https://api.github.com/repos",
  "dataFile": "issues-data.json",
  "generated": { "id": "@sequence", "number": "@sequence", "node_id": "@uuid", "created_at": "@now", "updated_at": "@now" },
  "defaults": { "state": "open", "closed_at": null },
  "required": ["title"],
  "validationErrorStatus": 422,
  "updateRules": [
    { "set": { "updated_at": "@now" } },
    { "when": { "state": "closed" }, "set": { "closed_at": "@now" } }
  ],
  "updateResponse": "resource",
  "errors": {
    "404": { "message": "Not Found" },
    "422": { "message": "Validation Failed", "errors": [{ "field": "{field}", "code": "missing_field" }] }
  },
  "locationHeader": true,
  "pagination": { "style": "link", "pageSize": 30, "pageParam": "page", "perPageParam": "per_page" },
  "actions": [
    { "action": "getMany", "url": "/{owner}/{repo}/issues", "query": "$[?(@.state == 'open')]" },
    { "action": "getOne", "url": "/{owner}/{repo}/issues/{number}", "query": "$[?(@.number == {number})]" },
    { "action": "create", "url": "/{owner}/{repo}/issues" },
    { "action": "merge", "url": "/{owner}/{repo}/issues/{number}", "query": "$[?(@.number == {number})]" }
  ]
}
```

| Property | Description |
|----------|-------------|
| `generated` | Server-owned values set on create: `@sequence` (highest existing number + 1), `@uuid`, `@now` (UTC ISO 8601). They override values sent by the client and are kept on `merge` and `update` |
| `defaults` | Values applied on create and `update` when the property is missing |
| `required` | Properties that `create` and `update` request bodies must contain (non-null). Missing properties return `validationErrorStatus` (default `422`) and the item isn't stored |
| `updateRules` | Values set on `merge` and `update`. A rule without `when` always applies; a rule with `when` applies only when the item starts matching it. Values can use `@now`, `@uuid` and `@sequence` |
| `updateResponse` | `noContent` (default, `204`) or `resource` (`200` with the updated item) |
| `errors` | Response bodies for `401`, `404` and `validationErrorStatus`, keyed by status code. String values can use `{message}` (the default error message); validation errors also `{field}` (first missing property) and `{fields}` (all, comma-separated) |
| `locationHeader` | Adds a `Location` header with the URL of the first `getOne` action to `create` responses |
| `pagination` | Pages `getAll` and `getMany` responses using the `page` and `per_page` query parameters and returns an RFC 8288 `Link` header with `first`, `prev`, `next` and `last` relations. Only the `link` style is supported |

### Auth for CRUD APIs

CRUD APIs support two built-in authentication modes: API Key and Entra. Set the `auth` property in the API definition file to `"apiKey"` or `"entra"`.

#### API Key Auth

Set `"auth": "apiKey"` and provide `apiKeyAuthConfig`:

```json
{
  "baseUrl": "https://api.contoso.com/v1/customers",
  "dataFile": "customers-data.json",
  "auth": "apiKey",
  "apiKeyAuthConfig": {
    "apiKey": "my-secret-key",
    "headerName": "X-API-Key",
    "queryParameterName": "code"
  },
  "actions": [
    { "action": "getAll" },
    { "action": "create" }
  ]
}
```

Dev Proxy checks the header first, then the query parameter. If either matches, the request is authorized.

| Property | Required | Default | Description |
|----------|----------|---------|-------------|
| `apiKey` | Yes | — | The valid API key that must be present in the request |
| `headerName` | No | — | HTTP header name to read the API key from |
| `queryParameterName` | No | — | Query parameter name to read the API key from |

At least one of `headerName` or `queryParameterName` must be specified — omitting both means no request can be authorized. API Key auth applies to all actions and cannot be configured per-action.

#### Entra Auth

Set `"auth": "entra"` and provide `entraAuthConfig`:

```json
{
  "baseUrl": "https://api.contoso.com/v1/customers",
  "dataFile": "customers-data.json",
  "auth": "entra",
  "entraAuthConfig": {
    "audience": "https://api.contoso.com",
    "issuer": "https://login.microsoftonline.com/contoso.com",
    "scopes": ["api://contoso.com/user_impersonation"]
  },
  "actions": [
    { "action": "getAll" },
    { "action": "create" }
  ]
}
```

Per-action scopes are supported by adding `auth` and `entraAuthConfig` to individual actions.

| Property | Required | Default | Description |
|----------|----------|---------|-------------|
| `audience` | No | — | Valid audience for the token |
| `issuer` | No | — | Valid token issuer |
| `scopes` | No | — | Valid scopes (any match passes) |
| `roles` | No | — | Valid roles (any match passes) |
| `validateLifetime` | No | `false` | Validate token expiration |
| `validateSigningKey` | No | `false` | Validate token signature |

## MockStdioResponsePlugin

Mocks STDIO communication for MCP servers and STDIO-based apps. Use with `devproxy stdio <command>`.

### Config

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    {
      "name": "MockStdioResponsePlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "mockStdioResponsePlugin"
    }
  ],
  "mockStdioResponsePlugin": {
    "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/mockstdioresponseplugin.schema.json",
    "mocksFile": "stdio-mocks.json",
    "blockUnmockedRequests": false
  }
}
```

### STDIO Mock File

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/mockstdioresponseplugin.mocksfile.schema.json",
  "mocks": [
    {
      "request": { "bodyFragment": "initialize" },
      "response": {
        "stdout": "{\"jsonrpc\":\"2.0\",\"id\":@stdin.body.id,\"result\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{\"tools\":{}},\"serverInfo\":{\"name\":\"Mock MCP\",\"version\":\"1.0.0\"}}}\n"
      }
    },
    {
      "request": { "bodyFragment": "tools/list" },
      "response": {
        "stdout": "{\"jsonrpc\":\"2.0\",\"id\":@stdin.body.id,\"result\":{\"tools\":[]}}\n"
      }
    },
    {
      "request": { "bodyFragment": "tools/call" },
      "response": {
        "stdout": "{\"jsonrpc\":\"2.0\",\"id\":@stdin.body.id,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"Result\"}]}}\n"
      }
    }
  ]
}
```

- `bodyFragment` (required): string to match in stdin.
- `stdout` / `stderr`: response content. Use `@filename` to load from file.
- `@stdin.body.*` placeholders: `@stdin.body.id`, `@stdin.body.method`, `@stdin.body.params.name`.
- `nth`: respond only on nth occurrence.
- `blockUnmockedRequests: true`: consume unmatched stdin without forwarding.

Run: `devproxy stdio npx -y @modelcontextprotocol/server-filesystem`

## AuthPlugin

Simulates API authentication. Place **before** `MockResponsePlugin` or `CrudApiPlugin` in the plugin array.

### API Key Auth

```json
{
  "plugins": [
    {
      "name": "AuthPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "auth"
    },
    {
      "name": "MockResponsePlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "mocks"
    }
  ],
  "auth": {
    "type": "apiKey",
    "apiKey": {
      "parameters": [
        { "in": "header", "name": "x-api-key" },
        { "in": "query", "name": "code" }
      ],
      "allowedKeys": ["my-secret-key"]
    }
  }
}
```

Parameter locations: `header`, `query`, `cookie`. Multiple parameters checked — any match passes.

### OAuth2 Auth

```json
{
  "auth": {
    "type": "oauth2",
    "oauth2": {
      "metadataUrl": "https://login.microsoftonline.com/organizations/v2.0/.well-known/openid-configuration",
      "allowedApplications": ["00000000-0000-0000-0000-000000000000"],
      "allowedAudiences": ["00000000-0000-0000-0000-000000000000"],
      "issuer": "https://login.microsoftonline.com/tenant-id/v2.0",
      "scopes": ["Posts.Read"],
      "roles": ["admin"],
      "validateLifetime": true,
      "validateSigningKey": true
    }
  }
}
```

Leave properties empty to skip validation for that claim.

## OAuthProviderMockPlugin

Simulates an OAuth 2.0 / OpenID Connect provider so apps can sign in and get tokens without a real tenant, network access, or secrets. Serves discovery (`/.well-known/openid-configuration`), JWKS, authorize, token, userinfo and revocation endpoints. Supports the client credentials, authorization code with PKCE (`S256` and `plain`) and refresh token grants. The authorize endpoint signs in immediately and redirects back with a code (no login UI).

Tokens are JWTs signed with an RSA key (RS256). Only the public key is published in JWKS, so standard client libraries validate tokens with signature validation on. Without `signingKeyFile`, Dev Proxy generates a new key on each start.

Add all provider endpoints to `urlsToWatch`; the plugin warns about endpoints it can't intercept.

### Generic provider

```json
{
  "plugins": [
    {
      "name": "OAuthProviderMockPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "oauthProvider"
    }
  ],
  "urlsToWatch": ["https://login.contoso.com/*"],
  "oauthProvider": {
    "issuer": "https://login.contoso.com",
    "audience": "api://contoso-api",
    "claims": { "roles": "admin" },
    "users": [
      { "sub": "alice", "name": "Alice", "email": "alice@contoso.com" },
      { "sub": "bob", "name": "Bob", "email": "bob@contoso.com" }
    ]
  }
}
```

Point your app's authority / issuer at `https://login.contoso.com`. Endpoints: `/authorize`, `/token`, `/userinfo`, `/.well-known/jwks.json`, `/revoke`. The first user signs in unless the authorization request has a `login_hint` matching a user's `sub`, `email` or `preferred_username`. Without `users`, Dev Proxy signs in a default `dev-proxy-user`.

### Presets

`preset` sets endpoint paths and provider quirks on top of one implementation. Override any endpoint with `authorizationEndpoint`, `tokenEndpoint`, `userinfoEndpoint`, `jwksUri` or `revocationEndpoint` (relative to the issuer, or absolute).

| Preset | Issuer | Endpoints |
|--------|--------|-----------|
| `generic` (default) | required | `/authorize`, `/token`, `/userinfo`, `/.well-known/jwks.json`, `/revoke` |
| `auth0` | required, e.g. `https://contoso.auth0.com` | `/authorize`, `/oauth/token`, `/userinfo`, `/.well-known/jwks.json`, `/oauth/revoke` |
| `okta` | required, e.g. `https://contoso.okta.com/oauth2/default` | `/v1/authorize`, `/v1/token`, `/v1/userinfo`, `/v1/keys`, `/v1/revoke` |
| `google` | `https://accounts.google.com` | Google's real endpoint URLs on `accounts.google.com`, `oauth2.googleapis.com`, `openidconnect.googleapis.com` and `www.googleapis.com` |
| `github` | `https://github.com` | `https://github.com/login/oauth/authorize`, `https://github.com/login/oauth/access_token`, `https://api.github.com/user`. Token responses are form-encoded unless the request has `Accept: application/json`; `/user` includes GitHub's numeric `id` and `login` |

Example with the Auth0 preset:

```json
{
  "urlsToWatch": ["https://contoso.auth0.com/*"],
  "oauthProvider": {
    "preset": "auth0",
    "issuer": "https://contoso.auth0.com/",
    "audience": "https://api.contoso.com",
    "clients": [
      { "clientId": "spa-client", "redirectUris": ["http://localhost:3000/callback"] },
      { "clientId": "daemon", "clientSecret": "daemon-secret" }
    ]
  }
}
```

Without `clients`, any client ID and secret is accepted. With `clients`, unknown clients and wrong secrets get `invalid_client`, and unregistered redirect URIs are rejected.

### Config

| Property | Default | Description |
|----------|---------|-------------|
| `preset` | `generic` | `generic`, `auth0`, `okta`, `google` or `github` |
| `issuer` | from preset | Issuer URL. Required for `generic`, `auth0` and `okta` |
| `audience` | request `audience`/`resource` or client ID | `aud` claim of access tokens |
| `claims` | — | Extra access token claims |
| `clients` | — (accept any) | `clientId`, `clientSecret` (omit for public clients), `redirectUris` |
| `users` | `dev-proxy-user` | Claims for each user; each must have `sub` |
| `accessTokenLifetimeSeconds` | `3600` | Access token lifetime |
| `signingKeyFile` | — (new key each start) | PEM RSA private key, created if missing. Relative to the config file. Don't commit it |
| `issueExpiredTokens` | `false` | Issue access tokens that are already expired |
| `rejectRefreshTokens` | `false` | Fail every refresh with `invalid_grant` |

### Validate the tokens with AuthPlugin

Place `OAuthProviderMockPlugin` **before** `AuthPlugin` and set `metadataUrl` to the simulated discovery URL. AuthPlugin uses the simulated provider's keys directly, without fetching metadata over the network:

```json
{
  "plugins": [
    { "name": "OAuthProviderMockPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "oauthProvider" },
    { "name": "AuthPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "auth" },
    { "name": "MockResponsePlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "mocks" }
  ],
  "urlsToWatch": ["https://login.contoso.com/*", "https://api.contoso.com/*"],
  "oauthProvider": { "issuer": "https://login.contoso.com", "audience": "api://contoso-api" },
  "auth": {
    "type": "oauth2",
    "oauth2": {
      "metadataUrl": "https://login.contoso.com/.well-known/openid-configuration",
      "issuer": "https://login.contoso.com",
      "allowedAudiences": ["api://contoso-api"],
      "validateLifetime": true
    }
  }
}
```

Because `OAuthProviderMockPlugin` answers provider requests first, AuthPlugin doesn't require tokens on the provider's endpoints.

### Failure modes

- **Expired tokens:** `"issueExpiredTokens": true`
- **Refresh failures:** `"rejectRefreshTokens": true` returns `invalid_grant`
- **Slow token endpoint:** add `LatencyPlugin` before `OAuthProviderMockPlugin`, with plugin-level `urlsToWatch` limited to the token endpoint
- **Provider outage:** add `GenericRandomErrorPlugin` before `OAuthProviderMockPlugin`, with plugin-level `urlsToWatch` limited to the provider's endpoints

## GraphMockResponsePlugin

Same config as `MockResponsePlugin` but adds Microsoft Graph batch request support. Batch requests (POST to `/$batch`) are decomposed and each sub-request is matched individually against mocks.

```json
{
  "plugins": [
    {
      "name": "GraphMockResponsePlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "graphMocks"
    }
  ],
  "urlsToWatch": ["https://graph.microsoft.com/v1.0/*", "https://graph.microsoft.com/beta/*"],
  "graphMocks": { "mocksFile": "graph-mocks.json" }
}
```

## Combining Mocking with Other Plugins

### Mocks + Latency

```json
{
  "plugins": [
    { "name": "LatencyPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "latency" },
    { "name": "MockResponsePlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "mocks" }
  ],
  "latency": { "minMs": 200, "maxMs": 2000 }
}
```

### Mocks + Auth

Place `AuthPlugin` before `MockResponsePlugin`:

```json
{
  "plugins": [
    { "name": "AuthPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "auth" },
    { "name": "MockResponsePlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "mocks" }
  ]
}
```

### STDIO Mocks + Latency + DevTools

```json
{
  "plugins": [
    { "name": "LatencyPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "latency" },
    { "name": "DevToolsPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll" },
    { "name": "MockStdioResponsePlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "stdioMocks" }
  ],
  "latency": { "minMs": 100, "maxMs": 500 },
  "stdioMocks": { "mocksFile": "stdio-mocks.json" }
}
```

Run: `devproxy stdio npx -y @modelcontextprotocol/server-filesystem`
