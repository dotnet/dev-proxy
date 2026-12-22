---
name: dev-proxy
metadata:
  version: 1.3.0
description: "Simulate API failures, mock responses, test rate limiting, and analyze API traffic using Dev Proxy's plugin-based proxy engine. WHEN: 'mock API responses', 'simulate API errors', 'test rate limiting', 'test error handling', 'mock OpenAI responses', 'test AI app', 'analyze API usage', 'configure Dev Proxy', 'install Dev Proxy', 'set up Dev Proxy', 'use Dev Proxy in CI/CD', 'chaos testing for APIs', 'run Dev Proxy in background', 'detached mode', 'run Dev Proxy detached', 'use Dev Proxy with an API emulator', 'share Dev Proxy setup', 'commit Dev Proxy config', 'portable Dev Proxy config', 'set up Dev Proxy for a coding agent', 'copilot-setup-steps', 'Codex setup script', 'Claude Code environment', 'Dev Proxy in a devcontainer'."
---

# Dev Proxy

Dev Proxy is a command-line API simulator and proxy for testing how applications handle API failures, rate limits, latency, and more. It uses a plugin-based architecture configured through JSON configuration files.

## Prerequisites

Before proceeding, verify that Dev Proxy is installed by running `devproxy --version`. If the command fails or Dev Proxy is not found:

STOP — Read [references/installation.md](references/installation.md) for platform-specific installation instructions (macOS, Windows, Linux), first-run certificate setup, and verification steps.

## Quick Start

Store all Dev Proxy files in `.devproxy/` in the workspace root. Start with:

```bash
devproxy --config-file .devproxy/devproxyrc.json --as-system-proxy false --install-cert false
```

These flags keep Dev Proxy from changing machine-wide settings. When started without a terminal (stdin redirected, as from a script or agent) or with `CI` set, Dev Proxy uses these defaults anyway. Point your app at Dev Proxy with `HTTPS_PROXY`/`HTTP_PROXY`. Only trust the root certificate (`devproxy cert ensure`) or register Dev Proxy as the system proxy when the user asks for it.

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
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.0.0/rc.schema.json",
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
    "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.0.0/pluginname.schema.json"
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
2. `LatencyPlugin` before mock/error plugins
3. `OAuthProviderMockPlugin` before `AuthPlugin`, `AuthPlugin` before mock plugins
4. Response-simulating plugins (mocks, errors)
5. Reporting plugins
6. Reporters last (`MarkdownReporter`, `JsonReporter`, `PlainTextReporter`)
