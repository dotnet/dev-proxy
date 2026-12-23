# Configuration & Plugin Architecture

Dev Proxy uses a plugin-based architecture configured through a JSON configuration file. This reference covers configuration structure, plugin types, URL matching, and proxy settings.

## Configuration File Structure

Store all Dev Proxy files in a `.devproxy` folder in the workspace. The configuration file is named `devproxyrc.json` (or `devproxyrc.jsonc` for comments).

A configuration file follows a specific property order: `$schema`, then `plugins` array, then `urlsToWatch`, then shared plugin config sections, then general settings.

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    {
      "name": "RetryAfterPlugin",
      "enabled": true
    },
    {
      "name": "GenericRandomErrorPlugin",
      "enabled": true,
      "config": {
        "errorsFile": "devproxy-errors.json",
        "rate": 50
      }
    }
  ],
  "urlsToWatch": [
    "https://jsonplaceholder.typicode.com/*"
  ],
  "logLevel": "information"
}
```

### Key Rules

- Store Dev Proxy files in a `.devproxy` folder in the workspace root.
- The schema version must match the installed Dev Proxy version. If the project already has Dev Proxy files, use the same version for compatibility.
- Include `$schema` in the root config. It validates inline plugin `config` for built-in plugins.
- Built-in plugins don't need `pluginPath`. Set `pluginPath` only for custom plugins.
- Put plugin settings inline in the plugin's `config` property. For multiple instances of the same plugin, add separate plugin references, each with its own `config`.
- Use a root-level section referenced with `configSection` only for settings that multiple plugins share (for example, one `mocksPlugin` section used by both `MockResponsePlugin` and `GraphMockResponsePlugin`). Include `$schema` in that section. Never set both `config` and `configSection` on one plugin.
- Inline `config` and optional `pluginPath` need Dev Proxy v4.2.0 or later. For older versions, set `"pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll"` and move settings to a root-level section referenced with `configSection`, with `$schema` URLs matching the installed version.
- File paths in Dev Proxy configuration files are relative to the file where they are defined, unless they start with `~/` (or `~\` on Windows), which expands to the user's home directory.
- Configuration hot-reloads on file save (v2.1.0+) — no restart needed. Works for both the main config and plugin-specific files.

## Composing Configs

To simulate several APIs in one project, keep a config per API and compose them in the root config with `include`:

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "include": [
    "./github/devproxyrc.json",
    "./stripe/devproxyrc.json"
  ],
  "logLevel": "information"
}
```

- Each included config keeps its own `plugins`, `urlsToWatch`, and plugin config sections. Its plugins only watch the URLs from that file (or their own plugin-level `urlsToWatch`), so the same plugin can have different settings per API.
- Relative paths (plugin paths, mock and error files, and so on) resolve relative to the included file.
- Plugins from included configs run first, in include order, followed by the root config's plugins. `--urls-to-watch` replaces only the root config's URLs.
- Variables from the root config's `env` section (and `--env`) are available to placeholders in included configs and take precedence over their own `env` sections. An included config's own `env` section only resolves placeholders in that file: it isn't available to other included configs and isn't set for the Dev Proxy process. Put variables that several files or plugin data files need in the root config's `env` section.
- To decide which requests to intercept, Dev Proxy stacks the URLs from all files into one list: the root config's URLs first, then each included config's URLs in include order. Each file contributes its `urlsToWatch`, followed by the `urlsToWatch` of its enabled plugins. The first matching entry wins, so an exclusion (`!`) in one file also applies to URLs from files after it. To resolve a conflict, add the URL to the root config, which comes first. `devproxy config validate` shows the stacked list and warns about URLs that an exclusion from another file hides.
- If the same reporting plugin (for example `OpenApiValidationPlugin`) is used in more than one included config, or listed twice in one config, each instance keeps its own report. See [Reporter Plugins](analyze-api-usage.md#reporter-plugins) for how the report files are named.
- Global settings like `logLevel` or `port` merge from included configs. The root config overrides them. If two included configs set a global setting to different values, Dev Proxy reports a conflict naming both files; set the value in the root config to resolve it.
- The root config doesn't need its own `plugins`. Included configs can't include other configs.
- Dev Proxy watches included configs and reloads when they change. `devproxy config validate` validates each included config and reports the file an error comes from. It checks global settings once for the composed configuration, like Dev Proxy uses them, so values that the root config overrides aren't reported.

## Environment Variable Placeholders

Reference environment variables in config files and plugin data files (mocks, CRUD API definitions and data, error responses, OpenAPI specs used by MinimalPermissions plugins, and so on) with `${VAR_NAME}`. `${env:VAR_NAME}` works too and also accepts names with characters like `(`, `-`, or `.`, for example `${env:ProgramFiles(x86)}`. Dev Proxy resolves placeholders when it loads the file.

```json
{
  "entraAuthConfig": {
    "audience": "${ENTRA_APP_CLIENT_ID}",
    "issuer": "https://login.microsoftonline.com/${ENTRA_APP_TENANT_ID}/v2.0"
  }
}
```

- In the config file, variables resolve from `--env` values first, then the config `env` section, then the OS environment. Values in the `env` section can themselves reference OS environment variables or `--env` values.
- Plugin data files resolve from the process environment, which includes the `env` section and `--env` values.
- If a variable isn't set, Dev Proxy leaves the placeholder as-is and logs a warning, naming the config file (including included config files). `devproxy config validate` reports the same warnings.
- Use `$${VAR_NAME}` for a literal `${VAR_NAME}`.
- Placeholders resolve in string values only (not property names). Config values like ports can use a string placeholder (`"port": "${PORT}"`); data files need the value's expected type.
- Schema validation treats values with placeholders as valid, because their values are only known when Dev Proxy runs.
- `${...}` placeholders resolve once at load; `@`-tokens such as `@dynamic` and `@request.body.*` resolve per request.
- Exception: RewritePlugin rewrite rules, which belong in the rewrites file (`rewritesFile`), don't resolve placeholders at load because `${name}` in `out.url` refers to regex capture groups. Use `${env:VAR_NAME}`, which RewritePlugin resolves per request.
- Deprecated: `@VAR_NAME` in Azure API Center plugin settings and `{VAR_NAME}` in OpenAPI specs used by MinimalPermissions plugins still work but log a warning. Use `${VAR_NAME}` instead.

## Schemas

Dev Proxy validates config files, inline plugin `config`, plugin config sections and plugin data files against the schemas in their `$schema` property and the schemas those reference with `$ref`.

- Dev Proxy only downloads schemas, the schemas they reference, and redirects from trusted domains. Dev Proxy's own schemas (`https://raw.githubusercontent.com/dotnet/dev-proxy/...`) are always trusted. List other domains in `trustedSchemaDomains` in the root config: a host name (`contoso.com`), a wildcard that matches the domain and its subdomains (`*.contoso.com`), a URL prefix (`https://contoso.com/schemas/`, which only matches the scheme's default port unless it includes a port) or `*` for all domains. Included configs can add trusted domains if the root config doesn't set `trustedSchemaDomains`.
- `$schema` can also point to a local schema file, with a path relative to the file that contains it (`schemas/project.schema.json`), an absolute path or a `file:` URL. Local schemas are trusted, aren't cached and can reference other local schemas with relative paths. Downloaded schemas can't reference local files.
- Downloaded schemas must use HTTPS and their URLs can't contain credentials. Downloads use the system or `HTTPS_PROXY` proxy settings and don't send cookies or credentials.
- Validation against a schema that isn't trusted, or that references a schema that isn't trusted, is skipped with a warning. It isn't reported as valid. When an update of a cached schema redirects to or references a domain that isn't trusted, Dev Proxy uses the cached copy, if that copy is still trusted.
- Dev Proxy caches downloaded schemas in its data folder (`schemas`). When it starts or reloads, it validates against the cached copy right away and checks it for updates in the background, at most once an hour. `devproxy config validate` checks for updates first (with a 2-second timeout) and uses the cached copy when the check fails. An updated schema replaces the cached copy only after it and the schemas it references are loaded successfully. References to Dev Proxy's schemas for the installed version use the copy installed with Dev Proxy, so validation works offline.
- Dev Proxy warns when the version in a Dev Proxy schema URL (`.../v4.2.0/rc.schema.json`) doesn't match the installed version. It skips this check for schema URLs without a version, such as extended schemas.

### Schemas for custom plugins

To validate the inline `config` of custom plugins, publish a schema for each plugin's configuration and an extended config schema that adds your plugins to Dev Proxy's config schema with `allOf` and `$ref`:

```json
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "$id": "https://contoso.com/devproxy/rc.schema.json",
  "allOf": [
    { "$ref": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json" },
    {
      "properties": {
        "plugins": {
          "items": {
            "if": { "properties": { "name": { "const": "ContosoPlugin" } }, "required": ["name"] },
            "then": { "properties": { "config": { "$ref": "https://contoso.com/devproxy/contosoplugin.schema.json" } } }
          }
        }
      }
    }
  ]
}
```

Point the config's `$schema` to the extended schema and trust its domain:

```json
{
  "$schema": "https://contoso.com/devproxy/rc.schema.json",
  "trustedSchemaDomains": ["contoso.com"],
  "plugins": [
    { "name": "ContosoPlugin", "pluginPath": "./plugins/Contoso.DevProxy.dll", "config": { "mode": "strict" } }
  ]
}
```

To combine plugins from several authors, create a local schema in the project with one `allOf` entry per author's extended schema, point `$schema` to it with a relative path, and trust each author's domain:

```json
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "allOf": [
    { "$ref": "https://contoso.com/devproxy/rc.schema.json" },
    { "$ref": "https://fabrikam.com/devproxy/rc.schema.json" }
  ]
}
```

```json
{
  "$schema": "./schemas/project.schema.json",
  "trustedSchemaDomains": ["contoso.com", "fabrikam.com"]
}
```

Update the Dev Proxy schema version in the extended schemas when you upgrade Dev Proxy.

### Schema validation results

`devproxy config validate --output json` lists each validation in `schemas`:

```json
"schemas": [
  { "path": "$schema", "url": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json", "status": "validated", "copy": "installed", "date": "2026-12-22T14:15:45Z" },
  { "path": "plugins[0].config", "url": "https://fabrikam.com/plugin.schema.json", "status": "untrusted", "reason": "Domain fabrikam.com of schema ... isn't trusted ..." }
]
```

- `status`: `validated`, `skipped` (the schema couldn't be retrieved) or `untrusted` (the schema, or a schema it references, isn't on a trusted domain). Only `validated` means that the configuration was checked.
- `copy`: the copy of the schema that was used: `downloaded`, `cached`, `installed`, or `local` for a local schema file. `date` is when the copy was last confirmed to match the published schema, for an installed copy, when it was installed, and for a local schema, when the file was last changed.
- `source`: the included config file, for validations in included configs.

## Plugin Architecture

Dev Proxy has four plugin types:

### 1. Intercepting Plugins

Intercept HTTP requests/responses. Subscribe to `BeforeRequest`, `BeforeResponse`, `AfterResponse` events. **Order matters** — processed in the sequence listed in the config.

### 2. STDIO Plugins

Intercept stdin/stdout/stderr when using `devproxy stdio`. Used for MCP server testing. Supported: `MockStdioResponsePlugin`, `DevToolsPlugin`, `LatencyPlugin`.

### 3. Reporting Plugins

Run after recording stops via `AfterRecordingStop`. Analyze recorded data and generate report objects stored in memory.

### 4. Reporters

Convert report objects into files (Markdown, JSON, plain text). Available: `MarkdownReporter`, `JsonReporter`, `PlainTextReporter`.

> **CRITICAL: Reporters MUST be listed AFTER reporting plugins in the config.**

## Plugin Ordering

1. `RetryAfterPlugin` first (when simulating throttling)
2. `LatencyPlugin` before other plugins
3. `OAuthProviderMockPlugin` before `AuthPlugin`, `AuthPlugin` before mock plugins
4. Response-simulating plugins (mocks, errors)
5. Reporting plugins
6. Reporters last

Example:

```json
{
  "plugins": [
    { "name": "RetryAfterPlugin", "enabled": true },
    { "name": "GraphRandomErrorPlugin", "enabled": true },
    { "name": "ExecutionSummaryPlugin", "enabled": true },
    { "name": "MarkdownReporter", "enabled": true }
  ]
}
```

## URL Matching

The `urlsToWatch` array determines which requests Dev Proxy intercepts. Use `*` as a wildcard (converted to `.*` regex at runtime).

```json
"urlsToWatch": [
  "https://api.contoso.com/v2/*",
  "https://api.contoso.com/*",
  "https://graph.microsoft.com/v1.0/*",
  "https://graph.microsoft.com/beta/*"
]
```

### URL Matching Rules

- **Order matters:** most specific URLs first.
- **Exclude URLs:** prepend with `!` (e.g., `"!https://api.contoso.com/health"`).
- Plugins inherit global `urlsToWatch`. Only define plugin-specific `urlsToWatch` to override.
- If a plugin has no `urlsToWatch`, the global `urlsToWatch` must have at least one entry.

Plugin-specific override:

```json
{
  "name": "GenericRandomErrorPlugin",
  "enabled": true,
  "config": {
    "errorsFile": "errors-contoso.json"
  },
  "urlsToWatch": ["https://api.contoso.com/*"]
}
```

## Key Proxy Settings

| Setting | Default | CLI flag | Description |
|---------|---------|----------|-------------|
| `port` | `8000` | `-p` | Proxy listening port |
| `apiPort` | `8897` | `--api-port` | API port; `0` lets the OS assign an available port |
| `apiIpAddress` | `127.0.0.1` | `--api-ip-address` | API bind address, independent of `ipAddress`; use `::1` for IPv6 loopback |
| `apiAllowedOrigins` | `[]` | - | Exact HTTP/HTTPS browser origins allowed to call the API; bearer authentication is still required |
| `rate` | `50` | `-f` | Failure rate (0-100) |
| `logLevel` | `information` | `--log-level` | Log verbosity |
| `record` | off | `--record` | Start in recording mode |
| `watchPids` | — | `--watch-pids` | Only intercept from these PIDs |
| `watchProcessNames` | — | `--watch-process-names` | Only intercept from these processes |
| `watchProcessTree` | — | `--watch-process-tree` | Also intercept descendants of watched processes |
| `asSystemProxy` | `true` (`false` when `CI` is set or started without a terminal) | `--as-system-proxy` | Register as system proxy |
| `installCert` | `true` (`false` when `CI` is set or started without a terminal) | `--install-cert` | Install and trust the root certificate |
| — | off | `--detach` | Run in detached (background) mode |
| — | `text` | `--output` | Output format: `text` or `json` |
| `summary` | `false` | `--summary` | Summary mode: compact console output, full log in a file. See [Summary Mode](#summary-mode) |
| — | new file in the Dev Proxy `logs` folder | `--log-file` | File for the full log in summary mode |
| — | — | `--fail-on` | Exit with a non-zero code for these run verdicts: `violations`, `no-traffic`, `not-verified`. Repeat or comma-separate values |

## Run Verdict

When Dev Proxy stops, it prints a run summary. The summary separates what Dev Proxy did from what it found:

- **Watched requests**: requests that matched `urlsToWatch`
- **Injected faults**: errors, throttling and latency that plugins like `GenericRandomErrorPlugin`, `RateLimitingPlugin` and `LatencyPlugin` simulated. Faults are expected and don't fail the run
- **Checks**: times a plugin like `RetryAfterPlugin` verified how your app behaved. A `Retry-After` period that hadn't ended when Dev Proxy stopped or reloaded its configuration isn't counted as a check
- **Violations**: checks your app failed, for example retrying before the `Retry-After` period ended. Requests your app sent before it received the throttling response don't count. Throttling announced inside a Microsoft Graph `$batch` response isn't checked. Logged with the `violation` message type

The verdict is the first that applies:

| Verdict | When | Exit code with `--fail-on` |
|---------|------|----------------------------|
| `violations` | At least one check failed | `3` (`--fail-on violations`) |
| `no-traffic` | No request matched `urlsToWatch` | `4` (`--fail-on no-traffic`) |
| `not-verified` | Requests were watched but no plugin checked them | `5` (`--fail-on not-verified`) |
| `passed` | At least one check passed and none failed | `0` |

Without `--fail-on`, the verdict doesn't change the exit code. In a pipeline, use `--fail-on violations,no-traffic,not-verified` so that a run that didn't verify anything doesn't pass silently. `devproxy run` uses `--fail-on violations,no-traffic` by default (see [ci-cd-integration.md](ci-cd-integration.md#run-a-command-through-dev-proxy-devproxy-run)).

With `--output json`, the summary is a JSONL record:

```json
{"type":"summary","data":{"verdict":"violations","watchedRequests":4,"faults":1,"checks":2,"violations":2,"plugins":{"RateLimitingPlugin":{"faults":1,"checks":0,"violations":0},"RetryAfterPlugin":{"faults":0,"checks":2,"violations":2}},"findings":[{"type":"fault","plugin":"RateLimitingPlugin","finding":"rate limit exceeded","count":1,"exampleUrl":"https://api.contoso.com/items"},{"type":"violation","plugin":"RetryAfterPlugin","finding":"retried before the Retry-After period","count":2,"exampleUrl":"https://api.contoso.com/items"}],"exitCode":3},"timestamp":"2026-03-05T14:22:42.0000000Z"}
```

`findings` lists each distinct fault and violation, in the order they first occurred, with how many times it happened and the first URL (without its query string) as an example. `exampleUrl` is missing for findings that aren't about an HTTP request.

`devproxy stop` includes the summary of each instance it stops in its output and exits with the summary's exit code. `GET /proxy/summary` returns the summary while Dev Proxy runs.

Put `RetryAfterPlugin` first in the plugins list. It checks for early retries when a request arrives, so a plugin before it, such as `LatencyPlugin`, can delay a request that the client then cancels, or fail it, before `RetryAfterPlugin` sees it. The early retry goes unnoticed and the verdict can report a false pass.

Dev Proxy also can't check an early retry when your app cancels it while sending the request body. Dev Proxy drops the request before any plugin sees it, so the verdict can report a pass.

The same applies to an early retry whose request body takes more than 5 minutes after the `Retry-After` period ends to upload. By the time plugins check the request, `RetryAfterPlugin` no longer tracks that period, so the verdict can report a pass.

Dev Proxy starts tracking a `Retry-After` period only after it has written the whole throttled response. If your app reads `Retry-After` from the headers of a large injected `429` response, stops the download and retries right away, Dev Proxy counts the retry as another fault, not a violation, so the verdict can report a pass.

`devproxy config validate` and startup warn about plugin orders that keep plugins from checking, rejecting or reporting:

- `RetryAfterPlugin` that isn't the first enabled plugin
- a reporter before a plugin that produces a report
- `OpenApiValidationPlugin` that rejects invalid requests after a mocking plugin
- `OAuthProviderMockPlugin` after `AuthPlugin`
- `AuthPlugin` after a mocking plugin other than `OAuthProviderMockPlugin`
- `LatencyPlugin` after `MockStdioResponsePlugin`

With `include`, both check the plugins of all files in the order in which they run: plugins from included files run first, in include order, followed by plugins from the root config. For example, you'll get a warning if an included config declares `AuthPlugin` and the root config declares `OAuthProviderMockPlugin`.

## Summary Mode

By default, Dev Proxy logs every request to the console. For long runs, CI logs and coding agents, use `--summary` (or `"summary": true` in the config file) to keep the console short:

- One startup line on stdout with the PID, proxy URL, API URL, config file and log file
- Warnings and errors on stderr, except those about a single request. Each kind of message is shown once: messages that differ only in values like the URL count as repeats, and the first one is shown in full
- When Dev Proxy stops, one line per distinct fault and violation, then the run summary

```text
Dev Proxy started (PID 4242). Proxy: http://127.0.0.1:8000, API: http://127.0.0.1:8897, config: /work/.devproxy/devproxyrc.json, full log: /home/me/.config/dev-proxy/logs/devproxy-4242-20260305-142201.log
fault GenericRandomErrorPlugin: 429 TooManyRequests (12x), e.g. https://api.contoso.com/items
violation RetryAfterPlugin: retried before the Retry-After period (2x), e.g. https://api.contoso.com/items
3 repeated warning(s) and error(s) not shown. See the full log in /home/me/.config/dev-proxy/logs/devproxy-4242-20260305-142201.log
```

The run summary follows these lines. The full log, with every request, is written to a new file in the Dev Proxy `logs` folder, in the same format as the console in normal mode and with full timestamps. Dev Proxy keeps the 10 newest log files from the last 7 days. Use `--log-file <path>` to write it to a file of your choice; `--log-file` works only in summary mode. `devproxy status` shows the log file and `devproxy logs` reads it.

Summary mode works with both output formats. With `--output json`, every line is a JSONL record in the same envelope as normal JSON output, and the log file contains the full JSONL log. Summary mode adds a `startup` record:

```json
{"type":"startup","data":{"pid":4242,"proxyUrl":"http://127.0.0.1:8000","apiUrl":"http://127.0.0.1:8897","configFile":"/work/.devproxy/devproxyrc.json","logFile":"/home/me/.config/dev-proxy/logs/devproxy-4242-20260305-142201.log"},"timestamp":"2026-03-05T14:22:01.0000000Z"}
```

Findings are in the `findings` array of the `summary` record. Summary mode doesn't apply to `--detach`, which already writes the log to a file and prints only the startup details.

## API Authentication and Binding

Every API request requires `Authorization: Bearer <token>`. Dev Proxy never prints the per-process token in startup output, `devproxy status` or logs, so it doesn't leak into CI logs or coding agent transcripts. Startup prints a `devproxy api token --pid <PID>` hint instead. Tokens survive configuration reloads but change on process restart.

To use a known token, for example when an orchestrator starts Dev Proxy and calls its API, set the `DEV_PROXY_API_TOKEN` environment variable before starting the proxy, or pass it with `--env` or the config `env` section. The value must be at least 32 characters, not counting trailing `=` padding, and use only ASCII letters, digits, `-`, `.`, `_`, `~`, `+`, `/`, and trailing `=`; surrounding whitespace is trimmed. Invalid values stop startup with an error. The token is still saved for `devproxy status`, `devproxy api token`, and `devproxy stop`.

Retrieve the token explicitly:

```bash
TOKEN=$(devproxy api token)
curl --noproxy '*' --fail http://127.0.0.1:8897/proxy -H "Authorization: Bearer $TOKEN"
```

For multiple instances, select one with `devproxy api token --pid <PID>`. Use `devproxy status --output json` to discover its actual API URL, especially with `--api-port 0`. Status emits one JSONL `result` per instance, with `pid`, `apiUrl`, `apiStatus` and instance details; `apiStatus` distinguishes `available`, `unauthorized`, `invalidCredentials`, and `unavailable`. An empty result has `running: false`.

For the API endpoints and a scripted recording sequence, see [Dev Proxy API Reference](ci-cd-integration.md#dev-proxy-api-reference) and [General CI/CD Pattern](ci-cd-integration.md#general-cicd-pattern).

Status exits with `0` when a matching running instance is found, even if its API cannot be queried, and `1` when none is found. Check the diagnostic or `apiStatus` field for API availability and authentication failures.

Browser access is disabled by default. Set `apiAllowedOrigins` to exact origins such as `http://127.0.0.1:3000`, without paths, wildcards, or trailing slashes. Origins do not replace authentication.

The API uses one listener on `apiIpAddress`, defaulting to `127.0.0.1`. Set `::1` for IPv6 loopback or a specific interface address for network access. `status` and `stop` use that instance's recorded API address; wildcard bindings (`0.0.0.0` or `::`) are mapped to the corresponding loopback address for local commands. Off-loopback startup logs a warning: HTTP sends bearer tokens without encryption, so use a trusted network or a secure tunnel.

### Containers

The shipped images use `--api-ip-address 0.0.0.0`. Publish the API on the host loopback, for example `-p 127.0.0.1:8897:8897`, unless remote access is intentional. Retrieve the running container's token from the host:

```bash
docker exec <container> devproxy api token
```

For the beta image, use `devproxy-beta` instead of `devproxy`. Add `--pid <PID>` when the container has multiple instances.

## Local Language Model

Enable a local LLM (e.g., Ollama) or a hosted model to improve AI-powered plugins:

```json
{
  "languageModel": {
    "enabled": true,
    "model": "llama3.2",
    "url": "http://localhost:11434/v1/",
    "client": "OpenAI",
    "cacheResponses": true
  }
}
```

To use a hosted model, set `url` and `apiKey`. Use `@env:VAR_NAME` to keep the key out of the config file. `OpenAI` works with any OpenAI-compatible endpoint (OpenAI, GitHub Models, OpenRouter) and sends the key as a Bearer token. `AzureOpenAI` sends it in the `api-key` header and expects the v1 endpoint, with `model` set to the deployment name:

```json
{
  "languageModel": {
    "enabled": true,
    "client": "AzureOpenAI",
    "model": "gpt-4.1-mini",
    "url": "https://<resource>.openai.azure.com/openai/v1/",
    "apiKey": "@env:AZURE_OPENAI_API_KEY"
  }
}
```

Used by: `OpenAIMockResponsePlugin`, `OpenApiSpecGeneratorPlugin`, `TypeSpecGeneratorPlugin`.

## Detached Mode

Detached mode runs Dev Proxy in the background as a separate process. Use it for long-running testing, CI/CD pipelines, or when you want the proxy to keep running after closing the terminal.

### Starting in Detached Mode

```bash
devproxy --detach --as-system-proxy false --install-cert false --port 0 --api-port 0
```

Output includes PID, proxy URL, API URL, and log file path. Use `devproxy api token --pid <PID>` to get the API token:

```text
Dev Proxy started in background.

  PID:       6456
  Proxy URL: http://127.0.0.1:8000
  API URL:   http://127.0.0.1:8897
  Log file:  /Users/user/.local/dev-proxy/logs/devproxy-6456-2026-03-05.log
```

For machine-readable output (useful in CI/CD), combine with `--output json`:

```bash
devproxy --detach --output json --as-system-proxy false --install-cert false --port 0 --api-port 0
```

```json
{"type":"result","data":{"pid":6456,"proxyUrl":"http://127.0.0.1:8000","apiUrl":"http://127.0.0.1:8897","logFile":"/Users/user/.local/dev-proxy/logs/devproxy-6456-2026-03-05.log"},"timestamp":"2026-03-05T14:22:42.0000000Z"}
```

### Common Detached Mode Patterns

Run detached without modifying system proxy settings or trusting the certificate, and with OS-assigned ports:

```bash
devproxy --detach --as-system-proxy false --install-cert false --port 0 --api-port 0
```

Run detached with a specific config:

```bash
devproxy --detach --config-file .devproxy/devproxyrc.json --as-system-proxy false --install-cert false --port 0 --api-port 0
```

### Managing Detached Instances

| Command | Description |
|---------|-------------|
| `devproxy status` | Show all running instances |
| `devproxy status --pid 6456` | Show status of a specific instance |
| `devproxy stop` | Stop all running instances |
| `devproxy stop --pid 6456` | Stop a specific instance and print its run summary |
| `devproxy stop --force` | Forcefully terminate all instances |

### Log Files

Detached instances write logs to: `~/.local/dev-proxy/logs/devproxy-{PID}-{DATE}.log`

### Multiple Instances

You can run multiple detached instances simultaneously when using `--as-system-proxy false`. Use `devproxy status` to list them and `devproxy stop --pid <PID>` to control individual instances.

## Common Commands

Add `--as-system-proxy false --install-cert false --port 0 --api-port 0` to every command that starts Dev Proxy, unless the user asks to register it as the system proxy or trust its certificate. The table omits them for brevity.

| Command | Description |
|---------|-------------|
| `devproxy` | Start with default/local config |
| `devproxy --detach` | Start in detached (background) mode |
| `devproxy --config-file path.json` | Start with specific config |
| `devproxy config new` | Create new config file |
| `devproxy config new myconfig` | Create named config file |
| `devproxy config get <id>` | Download preset from gallery |
| `devproxy config get <id> --dir .devproxy` | Download preset from gallery into the project (versions later than v4.2.0) |
| `devproxy cert ensure` | Ensure SSL cert exists and is trusted |
| `devproxy cert export` | Write the root certificate to a file (PEM, CRT, or DER; versions later than v4.0.0) |
| `devproxy jwt create` | Create a JWT for testing |
| `devproxy stdio <command>` | Proxy STDIO communication |
| `devproxy status` | Show running detached instances |
| `devproxy stop` | Stop running detached instances |

## Process Filtering

Limit interception to specific processes:

```bash
devproxy --watch-process-names msedge node --as-system-proxy false --install-cert false --port 0 --api-port 0
devproxy --watch-pids 1234 5678 --as-system-proxy false --install-cert false --port 0 --api-port 0
devproxy --watch-process-names code --watch-process-tree --as-system-proxy false --install-cert false --port 0 --api-port 0
```

Or filter by request headers:

```json
"filterByHeaders": [{ "name": "x-custom-header", "value": "" }]
```

## Microsoft Graph Guidance Plugins

| Plugin | Description |
|--------|-------------|
| `GraphBetaSupportGuidancePlugin` | Warns when beta endpoints are used |
| `GraphClientRequestIdGuidancePlugin` | Recommends client-request-id header |
| `GraphMissingPermissionsGuidancePlugin` | Explains which permissions are missing when Graph returns 403 Forbidden |
| `GraphConnectorGuidancePlugin` | Graph connector guidance |
| `GraphSdkGuidancePlugin` | Recommends official SDKs |
| `GraphSelectGuidancePlugin` | Warns when $select is missing |
| `ODSPSearchGuidancePlugin` | Warns about deprecated ODSP search APIs |
| `ODataPagingGuidancePlugin` | OData paging guidance |
| `CachingGuidancePlugin` | Warns about repeated identical requests |

None of these have configuration properties.

## Other Utility Plugins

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
