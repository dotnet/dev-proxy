# Dev Proxy Plugin Catalog

Complete reference of all Dev Proxy plugins organized by category with configuration properties.

To list the plugins available in the installed Dev Proxy version, run `devproxy plugin list` (add `--output json` for machine-readable output, or `--plugin-path <path>` to inspect a custom plugin assembly). JSON output uses a JSON Lines result envelope whose `data` array contains each plugin's `name`, `pluginPath`, and `isConfigurable`. This command doesn't require a config file.

## Intercepting Plugins

### MockResponsePlugin

Returns predefined mock HTTP responses for any API.

| Property | Default | Description |
|----------|---------|-------------|
| `mocksFile` | `mocks.json` | Path to mock responses file |
| `blockUnmockedRequests` | `false` | Return 502 for unmocked requests |

CLI: `-n, --no-mocks` to disable, `--mocks-file` to override path.

### CrudApiPlugin

Simulates a full CRUD API with in-memory data store.

| Property | Description |
|----------|-------------|
| `apiFile` | Path to the API definition file |

### GenericRandomErrorPlugin

Randomly fails requests with errors from a configured file.

| Property | Default | Description |
|----------|---------|-------------|
| `errorsFile` | — | Path to error responses file (required) |
| `rate` | `50` | Failure percentage (0-100) |
| `retryAfterInSeconds` | `5` | Retry-After header value |

CLI: `-f, --failure-rate`

### GraphRandomErrorPlugin

Randomly fails Microsoft Graph requests with Graph-specific error responses.

| Property | Default | Description |
|----------|---------|-------------|
| `allowedErrors` | `[429, 500, 502, 503, 504, 507]` | Error codes to simulate |
| `rate` | `50` | Failure percentage |
| `retryAfterInSeconds` | `5` | Retry-After header value |

CLI: `-a, --allowed-errors`, `-f, --failure-rate`

### LatencyPlugin

Adds random delay to responses (HTTP and STDIO).

| Property | Default | Description |
|----------|---------|-------------|
| `minMs` | `0` | Minimum delay in milliseconds |
| `maxMs` | `5000` | Maximum delay in milliseconds |

### RateLimitingPlugin

Simulates API rate limiting with configurable headers and thresholds.

| Property | Default | Description |
|----------|---------|-------------|
| `headerLimit` | `RateLimit-Limit` | Limit header name |
| `headerRemaining` | `RateLimit-Remaining` | Remaining header name |
| `headerReset` | `RateLimit-Reset` | Reset header name |
| `headerRetryAfter` | `Retry-After` | Retry-After header name |
| `costPerRequest` | `2` | Resources consumed per request |
| `resetTimeWindowSeconds` | `60` | Time window for reset |
| `warningThresholdPercent` | `80` | Warning threshold percentage |
| `rateLimit` | `120` | Total resources per window |
| `whenLimitExceeded` | `Throttle` | `Throttle` or `Custom` |
| `resetFormat` | `SecondsLeft` | `SecondsLeft` or `UtcEpochSeconds` |
| `customResponseFile` | `rate-limit-response.json` | Custom response when limit exceeded |

### RetryAfterPlugin

Simulates Retry-After header behavior. Warns when requests arrive before retry period elapses. **Must be listed BEFORE error plugins.** No configuration properties.

### AuthPlugin

Simulates API key or OAuth2 authentication/authorization.

| Property | Description |
|----------|-------------|
| `type` | `apiKey` or `oauth2` |
| `apiKey` | API key config: `parameters[]` (in: header/query/cookie, name), `allowedKeys[]` |
| `oauth2` | OAuth2 config: `metadataUrl`, `allowedApplications[]`, `allowedAudiences[]`, `issuer`, `roles[]`, `scopes[]`, `validateLifetime`, `validateSigningKey` |

### OAuthProviderMockPlugin

Simulates an OAuth 2.0 / OpenID Connect provider: discovery, JWKS, authorize (auto sign-in), token (client credentials, authorization code with PKCE, refresh token), userinfo and revocation. Issues RS256 JWTs. Place before `AuthPlugin` to validate the issued tokens.

| Property | Description |
|----------|-------------|
| `preset` | `generic` (default), `auth0`, `okta`, `google`, `github` |
| `issuer` | Issuer URL (required unless the preset defines it) |
| `authorizationEndpoint`, `tokenEndpoint`, `userinfoEndpoint`, `jwksUri`, `revocationEndpoint` | Endpoint overrides, relative to the issuer or absolute |
| `audience` | Access token `aud` claim |
| `claims` | Extra access token claims |
| `clients[]` | `clientId`, `clientSecret`, `redirectUris[]`. When not set, any client is accepted |
| `users[]` | Claims per user (each with `sub`) |
| `accessTokenLifetimeSeconds` | Default `3600` |
| `signingKeyFile` | PEM RSA key file, created if missing. When not set, a new key is generated on each start |
| `issueExpiredTokens` | Issue already expired access tokens |
| `rejectRefreshTokens` | Fail refresh with `invalid_grant` |

### OpenAIMockResponsePlugin

Simulates OpenAI/Azure OpenAI responses using a local language model. Requires `languageModel` configuration. No plugin-specific config properties.

### LanguageModelFailurePlugin

Simulates LLM failure scenarios (hallucinations, bias, etc.).

| Property | Default | Description |
|----------|---------|-------------|
| `failures` | all types | Array of failure type names to simulate |

15 built-in types: `Hallucination`, `PlausibleIncorrect`, `BiasStereotyping`, `CircularReasoning`, `ContradictoryInformation`, `AmbiguityVagueness`, `FailureDisclaimHedge`, `FailureFollowInstructions`, `IncorrectFormatStyle`, `Misinterpretation`, `OutdatedInformation`, `OverSpecification`, `OverconfidenceUncertainty`, `Overgeneralization`, `OverreliancePriorConversation`.

### LanguageModelRateLimitingPlugin

Simulates token-based rate limiting for LLM APIs.

| Property | Default | Description |
|----------|---------|-------------|
| `promptTokenLimit` | `5000` | Max prompt tokens per window |
| `completionTokenLimit` | `5000` | Max completion tokens per window |
| `resetTimeWindowSeconds` | `60` | Reset window in seconds |
| `whenLimitExceeded` | `Throttle` | `Throttle` or `Custom` |
| `headerRetryAfter` | `retry-after` | Retry-After header name |
| `customResponseFile` | `token-limit-response.json` | Custom response file |

### RewritePlugin

Rewrites request URLs using regex capture groups and sets request header values. Each rule matches on `in.url`; `out.url` (optional) rewrites the URL, and `out.headers` (optional, `[{ "name", "value" }]`) replaces the header value or adds the header if it's missing. `out.url` and header values can reference environment variables with `${env:VAR_NAME}` (values are inserted as-is, so in `out.url` they can reference capture groups); if a referenced variable isn't set, Dev Proxy logs an error and skips the rule.

A rewritten URL only changes where Dev Proxy sends the request. By default, plugins after RewritePlugin (including response-phase and reporting plugins) still match `urlsToWatch` against, and report, the URL the client requested, so you can route a real API host to a local emulator and keep plugins like RateLimitingPlugin targeting the real host. Set `matchOriginalUrl` to `false` to match and report the rewritten URL instead.

| Property | Default | Description |
|----------|---------|-------------|
| `matchOriginalUrl` | `true` | Match `urlsToWatch` and report by the URL the client requested; `false` uses the rewritten URL |
| `rewritesFile` | `rewrites.json` | Path to rewrite rules file |

### MockRequestPlugin

Issues outbound web requests from Dev Proxy (e.g., webhook simulation). Triggered by pressing `w`.

| Property | Default | Description |
|----------|---------|-------------|
| `mockFile` | `mock-request.json` | Path to mock request file |

### DevToolsPlugin

Exposes Dev Proxy activity in Chrome DevTools (HTTP and STDIO).

| Property | Default | Description |
|----------|---------|-------------|
| `preferredBrowser` | `Edge` | `Edge`, `EdgeDev`, `EdgeBeta`, or `Chrome` |
| `preferredBrowserPath` | empty | Path to the browser executable; overrides `preferredBrowser` |
| `port` | `0` | Port for DevTools connections; `0` picks a random port. Set a fixed port to publish it from a container |
| `launchBrowser` | `true` | When `false`, logs the DevTools URL to open in Edge or Chrome instead of launching the browser |

### MockStdioResponsePlugin

Mocks STDIO responses for MCP servers and STDIO-based apps.

| Property | Default | Description |
|----------|---------|-------------|
| `mocksFile` | `stdio-mocks.json` | Path to STDIO mocks file |
| `blockUnmockedRequests` | `false` | Block unmatched stdin |

CLI: `--no-stdio-mocks`, `--stdio-mocks-file`

### OpenAITelemetryPlugin

Logs OpenAI telemetry data to OpenTelemetry-compatible dashboards.

| Property | Default | Description |
|----------|---------|-------------|
| `application` | `default` | Application name for grouping |
| `currency` | `USD` | Currency for cost display |
| `environment` | `development` | Environment name |
| `exporterEndpoint` | `http://localhost:4318` | OpenTelemetry endpoint |
| `includeCompletion` | `true` | Log completion text |
| `includeCosts` | `false` | Log cost metrics |
| `includePrompt` | `true` | Log prompt text |
| `pricesFile` | `null` | Path to model prices file |

### OpenAIUsageDebuggingPlugin

Logs OpenAI API usage metrics to CSV. No configuration properties.

## Reporting Plugins

Reporting plugins run when recording stops. To record from a script or CI, see [Recording Workflow](analyze-api-usage.md#recording-workflow) and [General CI/CD Pattern](ci-cd-integration.md#general-cicd-pattern).

### ExecutionSummaryPlugin

| Property | Default | Description |
|----------|---------|-------------|
| `groupBy` | `url` | `url` or `messageType` |

CLI: `--summary-group-by`

### OpenApiSpecGeneratorPlugin

| Property | Default | Description |
|----------|---------|-------------|
| `includeOptionsRequests` | `false` | Include OPTIONS requests |
| `ignoreResponseTypes` | `false` | Ignore response types |
| `specVersion` | `v3_0` | `v2_0` or `v3_0` |
| `specFormat` | `Json` | `Json` or `Yaml` |
| `includeParameters` | `[]` | Query string params to include |

### TypeSpecGeneratorPlugin

| Property | Default | Description |
|----------|---------|-------------|
| `ignoreResponseTypes` | `false` | Ignore response types |

### HttpFileGeneratorPlugin

| Property | Default | Description |
|----------|---------|-------------|
| `includeOptionsRequests` | `false` | Include OPTIONS requests |

### HarGeneratorPlugin

| Property | Default | Description |
|----------|---------|-------------|
| `includeSensitiveInformation` | `false` | Include auth headers |
| `includeResponse` | `false` | Include response bodies |

### GraphMinimalPermissionsPlugin

| Property | Default | Description |
|----------|---------|-------------|
| `type` | `delegated` | `delegated` or `application` |

### GraphMinimalPermissionsGuidancePlugin

| Property | Default | Description |
|----------|---------|-------------|
| `permissionsToExclude` | `["profile", "openid", "offline_access", "email"]` | Scopes to ignore |

### UrlDiscoveryPlugin

No configuration properties.

### MockGeneratorPlugin

Generates a self-contained `mocks-<timestamp>/` folder in the current directory with `mocks.json`, binary response bodies (`response-N.bin`), and a `devproxyrc.json` that replays the recording with `MockResponsePlugin` (`blockUnmockedRequests: true`). All paths are relative, so you can move or commit the folder.

| Property | Default | Description |
|----------|---------|-------------|
| `includeSensitiveInformation` | `false` | Keep secrets instead of redacting them |
| `matchRequestBody` | `false` | Match write requests to the same URL by `bodyFragment` |
| `redactJsonPaths` | `[]` | Extra JSONPath expressions (for example `$..email`) to redact in JSON bodies |

**Record then replay:**

1. Add `MockGeneratorPlugin` (and optionally `OpenApiSpecGeneratorPlugin`) to your config, start Dev Proxy, press `r` to record, exercise the API, press `s` to stop.
2. Review the generated folder, then replay it offline with `devproxy run -c mocks-<timestamp>/devproxyrc.json -- <command>`, or with `devproxy --config-file mocks-<timestamp>/devproxyrc.json --as-system-proxy false --install-cert false --port 0 --api-port 0`.

- The replay config watches the same `urlsToWatch` as the recording (in order, including `!` exclusions, with sensitive query parameter values redacted to `*`). A redacted exclusion that would also match recorded requests is dropped with a warning, so those requests stay mocked. Requests to watched URLs that weren't recorded return `502` instead of reaching the live API. Requests to URLs that the recording didn't watch, or excluded, pass through.
- Mocks use the URL the client requested (the rewritten URL if RewritePlugin sets `matchOriginalUrl` to `false`), so a recording made while RewritePlugin routes requests to an emulator or another host replays without RewritePlugin.
- Repeated requests to the same URL replay in recorded order using `nth`. Repeats with identical responses (status, headers other than per-response ones like `Date`, and body) collapse into one mock. When a request was recorded with different responses, a request beyond the recorded count returns `502` instead of reaching the API. Requests recorded once, and repeats collapsed into one mock, replay any number of times. `200` responses without a body are skipped, unless the same request also got other responses, so that the sequence keeps its order.
- By default, sensitive headers (`Authorization`, cookies, API keys) become `REDACTED` (`Set-Cookie` keeps its name and attributes), sensitive query parameter values become `*` (still matching on replay), sensitive parameters in `Location` and `Content-Location` URLs (query and fragment) and in `Link` header targets become `REDACTED`, and token, secret and password properties in JSON bodies (matched case-insensitively) are redacted while keeping the JSON shape.
- Redaction doesn't cover secrets in URL path segments or in non-JSON bodies. Review the folder before committing it.
- With `matchRequestBody`, `bodyFragment` comes from the request body after request plugins ran. Record without plugins that change request bodies (such as LanguageModelFailurePlugin), or the mocks match the changed bodies and replay returns `502` for the original ones.

### ApiCenterOnboardingPlugin

| Property | Default | Description |
|----------|---------|-------------|
| `subscriptionId` | — | Azure subscription ID |
| `resourceGroupName` | — | Resource group name |
| `serviceName` | — | API Center instance name |
| `workspaceName` | `default` | API Center workspace |
| `createApicEntryForNewApis` | `true` | Auto-register shadow APIs |

Supports `@ENV_VAR` syntax.

### ApiCenterProductionVersionPlugin

| Property | Default | Description |
|----------|---------|-------------|
| `subscriptionId` | — | Azure subscription ID |
| `resourceGroupName` | — | Resource group name |
| `serviceName` | — | API Center instance name |
| `workspaceName` | `default` | API Center workspace |

Supports `@ENV_VAR` syntax.

### ApiCenterMinimalPermissionsPlugin

Same Azure config properties as above.

## Microsoft Graph Guidance Plugins

| Plugin | Description |
|--------|-------------|
| `GraphBetaSupportGuidancePlugin` | Warns when beta endpoints are used |
| `GraphClientRequestIdGuidancePlugin` | Recommends client-request-id header |
| `GraphMissingPermissionsGuidancePlugin` | Explains which permissions are missing when Graph returns 403 Forbidden |
| `GraphConnectorGuidancePlugin` | Graph connector guidance |
| `GraphSdkGuidancePlugin` | Recommends official SDKs |
| `GraphSelectGuidancePlugin` | Warns when $select is missing |
| `GraphMockResponsePlugin` | Mocks Graph responses including batch |
| `ODSPSearchGuidancePlugin` | Warns about deprecated ODSP search APIs |
| `ODataPagingGuidancePlugin` | OData paging guidance |
| `CachingGuidancePlugin` | Warns about repeated identical requests |

None of these have configuration properties.

## Reporters

All reporters must be listed AFTER reporting plugins. No configuration properties.

| Reporter | Output Format |
|----------|--------------|
| `JsonReporter` | JSON |
| `MarkdownReporter` | Markdown |
| `PlainTextReporter` | Plain text |
