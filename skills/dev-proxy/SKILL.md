---
name: dev-proxy
metadata:
  version: 1.4.0
description: "Test code that calls HTTP APIs when the real API is unreachable or must not be called: mock responses, simulate errors, rate limits and latency with Dev Proxy. WHEN: 'API blocked by firewall or sandbox', 'no API key or credentials', '401/403/429 from API in tests', 'verify API integration without calling the real service', 'integration tests skipped in CI or on fork PRs', 'test retry, backoff or throttling handling', 'simulate the GitHub, Microsoft Graph or OpenAI API', 'mock API responses', 'simulate API errors', 'test error handling or rate limiting', 'mock OpenAI responses', 'test AI app', 'analyze API usage', 'chaos testing for APIs', 'install, set up or configure Dev Proxy', 'Dev Proxy in CI/CD', 'Dev Proxy detached', 'Dev Proxy with an API emulator', 'share or commit portable Dev Proxy config', 'Dev Proxy for a coding agent', 'copilot-setup-steps', 'Codex setup script', 'Claude Code environment', 'Dev Proxy in a devcontainer'. NOT FOR: fixing expired production credentials, unit tests without HTTP."
---

# Dev Proxy

Dev Proxy is a command-line API simulator and proxy for testing how applications handle API failures, rate limits, latency, and more. It uses a plugin-based architecture configured through JSON configuration files.

## Can't Reach the API?

Use this guide when code calls an HTTP API that you can't call from here: the sandbox firewall blocks it, there's no API key, tests get `401`, `403` or `429`, or integration tests are skipped.

- **Use Dev Proxy to verify the app's real HTTP behavior** against the API's conventions, errors and limits, such as retries, `Retry-After`, throttling, error responses and request shapes. The app keeps its HTTP client and real API URLs, and Dev Proxy answers instead of the API. Don't hand-write mocks of the HTTP layer for this: they only encode your assumptions about the API.
- **Use an in-process test double** for pure unit tests of logic that doesn't depend on HTTP, such as parsing, mapping and business rules.
- **Don't use Dev Proxy to hide a real problem.** When a real API rejects a real credential, for example an expired token causes a `401` in production, fix the credential or the auth code. A mock only hides the symptom. Tell the user what you couldn't verify against the real API.

To verify, run the command that exercises the code, such as the test suite, through Dev Proxy:

1. Check the installed version with `devproxy --version`. If Dev Proxy isn't installed, see [Prerequisites](#prerequisites).
2. Create a config in `.devproxy/`. For GitHub, Microsoft Graph, OpenAI or Anthropic, start from a preset (`github-rate-limiting`, `microsoft-graph-rate-limiting`, `openai-throttling`, `anthropic-throttling`):
   - With v4.2.0 or later: `devproxy config get github-rate-limiting --dir .devproxy`
   - With earlier versions: `devproxy config get github-rate-limiting` saves the preset in `~dataFolder/configs/github-rate-limiting/`. Copy the files from its `.devproxy` folder to `.devproxy/` in the project.

   Otherwise, use the project's `.devproxy/devproxyrc.json` if it exists. To create it from the project root, run:

   ```bash
   mkdir -p .devproxy && devproxy config new .devproxy/devproxyrc.json
   ```

   Add plugins from [Scenario Selection](#scenario-selection) and the API's URLs to `urlsToWatch`.

   Presets only inject faults, such as throttling, and pass other requests to the real API. When the API isn't reachable, also add `MockResponsePlugin` after the preset's plugins, with mocks for the requests the app sends and `blockUnmockedRequests` set to `true`, so that no request reaches the real API. See [references/mock-api-responses.md](references/mock-api-responses.md).
3. With Dev Proxy v4.2.0 or later, run the command through Dev Proxy:

   ```bash
   devproxy run -c .devproxy/devproxyrc.json -- npm test
   ```

   `devproxy run` starts its own Dev Proxy instance on free ports, without registering it as the system proxy or trusting its certificate, sets the proxy and certificate variables only for the command, and stops Dev Proxy when the command exits.

   With v4.1, adapt the script in [Dev Proxy Versions Before v4.2.0](references/agent-environments.md#dev-proxy-versions-before-v420). Point `-c` at `.devproxy/devproxyrc.json` from step 2, replace the sample `curl | grep` pipeline with the application's test command, and use the proxy and certificate variables that its HTTP client honors. Assert that the app received the expected mocked responses or faults. The sample `curl` only checks the setup, and the fallback script doesn't produce a `devproxy run` verdict.
4. If you used `devproxy run`, read the verdict in the run summary that Dev Proxy prints to stderr, and its exit code:
   - `passed` (exit code `0`): Dev Proxy checked how the app behaved, for example that it waited for `Retry-After`, and every check passed.
   - `violations` (exit code `3`): the app broke the API's rules. The summary lists each violation with an example URL. Fix the app, not the config.
   - `no-traffic` (exit code `4`): no request reached Dev Proxy, so nothing was tested. Check `urlsToWatch` and that the app's HTTP client uses the proxy variables (see [`devproxy run`](references/ci-cd-integration.md#run-a-command-through-dev-proxy-devproxy-run)).
   - `not-verified`: requests went through Dev Proxy but no plugin checked them. Mocked responses alone don't verify the app's behavior. To check retries, add `RetryAfterPlugin` with a plugin that throttles. Add `--fail-on violations,no-traffic,not-verified` so that this verdict fails with exit code `5`.
   - When the command fails, `devproxy run` exits with the command's exit code.

   See [Run Verdict](references/configuration.md#run-verdict) for details.

Leave the setup behind: commit `.devproxy/` so the user, CI and other agents can rerun the same check. See [references/portable-setups.md](references/portable-setups.md).

## Prerequisites

Before proceeding, verify that Dev Proxy is installed by running `devproxy --version`. If the command fails or Dev Proxy is not found:

STOP — Read [references/installation.md](references/installation.md) for platform-specific installation instructions (macOS, Windows, Linux), first-run certificate setup, and verification steps.

## Quick Start

Store all Dev Proxy files in `.devproxy/` in the workspace root. To test a command, such as a test suite, use `devproxy run` as shown in [Can't Reach the API?](#cant-reach-the-api). To keep Dev Proxy running while you work, start it in the background:

```bash
devproxy --config-file .devproxy/devproxyrc.json --detach --output json --as-system-proxy false --install-cert false --port 0 --api-port 0
```

These flags keep Dev Proxy from changing machine-wide settings and from colliding with other instances on fixed ports. When started without a terminal (stdin redirected, as from a script or agent) or with `CI` set, Dev Proxy v4.2.0 and later don't register as the system proxy or install the certificate anyway, but keep the flags so that the command is safe with every version. The JSON output contains the instance's `pid` and `proxyUrl`. Point only the app's process at Dev Proxy: set `HTTPS_PROXY`/`HTTP_PROXY` to `proxyUrl`, export the root certificate with `devproxy cert export --file <path>` and pass it in the client's certificate variable, such as `NODE_EXTRA_CA_CERTS`, `SSL_CERT_FILE` or `CURL_CA_BUNDLE` ([example](references/agent-environments.md#dev-proxy-versions-before-v420)). Stop only your instance with `devproxy stop --pid <pid>`. Only trust the root certificate machine-wide (`devproxy cert ensure`) or register Dev Proxy as the system proxy when the user asks for it.

STOP — Before creating or modifying any Dev Proxy configuration, read [references/best-practices.md](references/best-practices.md) for critical rules on file structure, plugin ordering, URL matching, and configuration patterns.

## Scenario Selection

Identify the user's scenario and load the corresponding reference file for detailed instructions.

### Mock API Responses

Return predefined responses, simulate CRUD APIs, mock MCP servers, simulate authentication, or simulate an OAuth 2.0 / OpenID Connect provider.

**Plugins:** `MockResponsePlugin`, `CrudApiPlugin`, `GraphMockResponsePlugin`, `MockStdioResponsePlugin`, `AuthPlugin`, `OAuthProviderMockPlugin`

STOP — Read [references/mock-api-responses.md](references/mock-api-responses.md) for mock file structure, matching rules, dynamic responses, CRUD API definitions, STDIO mocks, and auth simulation.

### Test API Resilience

Simulate API failures, rate limits, throttling, and slow responses to verify error handling.

**Plugins:** `GenericRandomErrorPlugin`, `GraphRandomErrorPlugin`, `RateLimitingPlugin`, `RetryAfterPlugin`, `LatencyPlugin`

STOP — Read [references/test-api-resilience.md](references/test-api-resilience.md) for error injection configs, rate limiting setup, throttling simulation, latency testing, and adding faults in front of an API emulator (GitHub emulator, Azurite, LocalStack, WireMock).

### Test LLM Applications

Mock OpenAI/Azure OpenAI responses, simulate LLM failures, enforce token-based rate limits, and monitor usage.

**Plugins:** `OpenAIMockResponsePlugin`, `LanguageModelFailurePlugin`, `LanguageModelRateLimitingPlugin`, `OpenAITelemetryPlugin`, `OpenAIUsageDebuggingPlugin`, `MockStdioResponsePlugin`

STOP — Read [references/test-llm-apps.md](references/test-llm-apps.md) for LLM mocking with local models, failure simulation, token rate limiting, telemetry dashboards, and MCP server testing.

### Analyze API Usage

Record traffic and generate reports, specs, and governance insights.

**Plugins:** `OpenApiSpecGeneratorPlugin`, `TypeSpecGeneratorPlugin`, `HttpFileGeneratorPlugin`, `HarGeneratorPlugin`, `ExecutionSummaryPlugin`, `UrlDiscoveryPlugin`, `MockGeneratorPlugin`, `GraphMinimalPermissionsPlugin`, `GraphMinimalPermissionsGuidancePlugin`, `ApiCenterOnboardingPlugin`, `ApiCenterProductionVersionPlugin`

STOP — Read [references/analyze-api-usage.md](references/analyze-api-usage.md) for recording workflow, spec generation, permission analysis, shadow API detection, and reporting.

### CI/CD Integration

Automate API testing in GitHub Actions, Azure Pipelines, GitLab CI, or other CI systems. To test a single command, such as a test suite, use `devproxy run -- <command>`.

STOP — Read [references/ci-cd-integration.md](references/ci-cd-integration.md) for the one-step command, a fork-PR recipe without secrets, provider examples, and manual setup for multiple processes.

### Portable Setups

Commit Dev Proxy files so that teammates, CI and coding agents can use them after cloning, and check for settings that would break on other machines.

STOP — Read [references/portable-setups.md](references/portable-setups.md) for the project layout, path rules, version pinning and `devproxy config validate --portable`.

### Coding-Agent Environments

Install Dev Proxy in a coding agent's sandbox (GitHub Copilot cloud agent, OpenAI Codex, Claude Code, dev containers) so the agent can test code against simulated APIs without network access to them.

STOP — Read [references/agent-environments.md](references/agent-environments.md) for setup recipes, hosts to allow, the one-line verification check and limitations.

### Configuration & Plugin Reference

Set up Dev Proxy, understand plugin architecture, URL matching, proxy settings, and detached (background) mode.

STOP — Read [references/configuration.md](references/configuration.md) for config file structure, plugin types and ordering, URL matching rules, proxy settings, detached mode, and process filtering. For the full plugin catalog, read [references/plugin-catalog.md](references/plugin-catalog.md).

## Configuration File Structure

A quick reference. All configuration details are in [references/configuration.md](references/configuration.md).

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    {
      "name": "PluginName",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "pluginConfig"
    }
  ],
  "urlsToWatch": ["https://api.contoso.com/*"],
  "pluginConfig": {
    "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/pluginname.schema.json"
  }
}
```

### Critical Rules

- Property order: `$schema` → `plugins` → `urlsToWatch` → plugin config sections → general settings
- `pluginPath` is always `~appFolder/plugins/DevProxy.Plugins.dll`
- Schema version must match the installed Dev Proxy version
- Reporter plugins MUST be listed AFTER reporting plugins
- Plugin execution order follows the config array order
- File paths are relative to the config file where they are defined
- Configuration hot-reloads on file save (v2.1.0+)

### Plugin Ordering

1. `RetryAfterPlugin` first (when simulating throttling)
2. `LatencyPlugin` before other plugins
3. `OAuthProviderMockPlugin` before `AuthPlugin`, `AuthPlugin` before mock plugins
4. Response-simulating plugins (mocks, errors)
5. Reporting plugins
6. Reporters last (`MarkdownReporter`, `JsonReporter`, `PlainTextReporter`)
