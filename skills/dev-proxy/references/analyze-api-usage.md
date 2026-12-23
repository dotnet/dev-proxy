# Analyze API Usage

Record API traffic, analyze usage patterns, and generate reports, specs, and governance insights using Dev Proxy's reporting and analysis plugins.

## Recording Workflow

Dev Proxy operates in two phases: intercepting (live) and reporting (after recording). To analyze API usage, record traffic first, then stop recording to trigger reporting plugins.

### Start and Stop Recording

1. Start Dev Proxy in a terminal: `devproxy --config-file .devproxy/devproxyrc.json --as-system-proxy false --install-cert false --port 0 --api-port 0`, and point the app at the proxy URL that Dev Proxy logs at startup
2. Press `R` to start recording
3. Exercise the application (run tests, use the UI, etc.)
4. Press `S` to stop recording — reporting plugins process the captured traffic
5. Reports appear in the current working directory

For CI/CD and agents, start Dev Proxy in the background and use its API instead of keyboard shortcuts. Take the PID and API URL from the startup output, because `--api-port 0` picks a free port:

```bash
started=$(devproxy --config-file .devproxy/devproxyrc.json --detach --output json \
  --as-system-proxy false --install-cert false --port 0 --api-port 0 | grep '"type":"result"')
pid=$(sed -E 's/.*"pid":([0-9]+).*/\1/' <<<"$started")
trap 'devproxy stop --pid "$pid"' EXIT
api_url=$(sed -E 's/.*"apiUrl":"([^"]+)".*/\1/' <<<"$started")
TOKEN=$(devproxy api token --pid "$pid")

# Start recording
curl --noproxy '*' --fail -X POST "$api_url/proxy" \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"recording": true}'

# Stop recording
curl --noproxy '*' --fail -X POST "$api_url/proxy" \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"recording": false}'
```

The `EXIT` trap stops this instance even if a later command fails.

Use `--record` to start recording automatically when Dev Proxy starts.

If the configuration reloads while recording is active, Dev Proxy writes the current reports using the old configuration and starts a fresh recording under the new configuration. This applies to `--record`, the hotkey, and the API. Stopping Dev Proxy writes the final reports without starting another recording.

These API examples require Dev Proxy 3.3.1 or later. Dev Proxy never prints the token in its output or logs; retrieve it explicitly with `api token`. Disable shell tracing around credentials. For an instance you didn't start, use `api token --pid <PID>` and the API URL reported by `devproxy status --output json`.

For the full scripted sequence (start in the background, wait for startup, record, wait for reports, shut down), see [General CI/CD Pattern](ci-cd-integration.md#general-cicd-pattern). For all endpoints, see [Dev Proxy API Reference](ci-cd-integration.md#dev-proxy-api-reference).

## Plugin Architecture for Analysis

Reporting plugins process captured traffic AFTER recording stops. Reporter plugins format and write reports to files. **Reporter plugins must always come AFTER reporting plugins** in the plugins array.

## Generate OpenAPI Specs from Traffic

Use `OpenApiSpecGeneratorPlugin` to reverse-engineer OpenAPI specs from intercepted API traffic.

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    {
      "name": "OpenApiSpecGeneratorPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "openApiSpecGeneratorPlugin"
    },
    {
      "name": "PlainTextReporter",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll"
    }
  ],
  "urlsToWatch": ["https://api.contoso.com/*"],
  "openApiSpecGeneratorPlugin": {
    "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/openapispecgeneratorplugin.schema.json",
    "specVersion": "v3_0",
    "specFormat": "Json",
    "includeOptionsRequests": false,
    "includeParameters": ["api-version"]
  }
}
```

| Property | Description | Default |
|----------|-------------|---------|
| `specVersion` | `v2_0` or `v3_0` | `v3_0` |
| `specFormat` | `Json` or `Yaml` | `Json` |
| `includeOptionsRequests` | Include OPTIONS requests | `false` |
| `ignoreResponseTypes` | Skip response type generation | `false` |
| `includeParameters` | Query string parameters to include | `[]` |

For better operation IDs and descriptions, enable a local language model (see below).

## Generate TypeSpec from Traffic

Use `TypeSpecGeneratorPlugin` to generate TypeSpec definitions:

```json
{
  "plugins": [
    {
      "name": "TypeSpecGeneratorPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "typeSpecGeneratorPlugin"
    }
  ],
  "typeSpecGeneratorPlugin": {
    "ignoreResponseTypes": false
  }
}
```

## Generate HTTP Files

Use `HttpFileGeneratorPlugin` to create `.http` files from captured requests. The plugin extracts authorization info and replaces them with variables.

```json
{
  "plugins": [
    {
      "name": "HttpFileGeneratorPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "httpFileGeneratorPlugin"
    }
  ],
  "httpFileGeneratorPlugin": {
    "includeOptionsRequests": false
  }
}
```

## Export HAR Files

Use `HarGeneratorPlugin` to export HTTP Archive (HAR) files:

```json
{
  "plugins": [
    {
      "name": "HarGeneratorPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "harGeneratorPlugin"
    }
  ],
  "harGeneratorPlugin": {
    "includeSensitiveInformation": false,
    "includeResponse": true
  }
}
```

Set `includeSensitiveInformation` to `false` (default) to automatically redact authorization headers, cookies, API keys, and session tokens.

## Execution Summaries

Use `ExecutionSummaryPlugin` to create a summary of all intercepted requests:

```json
{
  "plugins": [
    {
      "name": "ExecutionSummaryPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "executionSummaryPlugin"
    }
  ],
  "executionSummaryPlugin": {
    "groupBy": "url"
  }
}
```

Group by `url` or `messageType`. CLI override: `--summary-group-by`.

## Discover URLs

Use `UrlDiscoveryPlugin` to list all URLs an app calls (useful as a first step before configuring `urlsToWatch`):

```json
{
  "plugins": [
    {
      "name": "UrlDiscoveryPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll"
    },
    {
      "name": "PlainTextReporter",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll"
    }
  ],
  "urlsToWatch": ["https://*/*"]
}
```

## Generate Mocks from Traffic

Use `MockGeneratorPlugin` to auto-generate mock files from real API traffic. After recording, the plugin writes mocks to `mocks-yyyyMMddHHmmss.json`:

```json
{
  "plugins": [
    {
      "name": "MockGeneratorPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll"
    }
  ]
}
```

## Microsoft Graph Permissions Analysis

### Detect Minimal Permissions

Use `GraphMinimalPermissionsPlugin` to find the minimum permissions needed for recorded Graph API calls:

```json
{
  "plugins": [
    {
      "name": "GraphMinimalPermissionsPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "graphMinimalPermissionsPlugin"
    },
    {
      "name": "MarkdownReporter",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll"
    }
  ],
  "urlsToWatch": [
    "https://graph.microsoft.com/v1.0/*",
    "https://graph.microsoft.com/beta/*"
  ],
  "graphMinimalPermissionsPlugin": {
    "type": "delegated"
  }
}
```

Set `type` to `delegated` or `application` depending on the auth flow.

### Detect Excessive Permissions

Use `GraphMinimalPermissionsGuidancePlugin` to compare JWT token permissions against the minimum required:

```json
{
  "plugins": [
    {
      "name": "GraphMinimalPermissionsGuidancePlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "graphMinimalPermissionsGuidancePlugin"
    }
  ],
  "graphMinimalPermissionsGuidancePlugin": {
    "permissionsToExclude": ["profile", "openid", "offline_access", "email"]
  }
}
```

## Azure API Center Governance

### Find Shadow APIs

Use `ApiCenterOnboardingPlugin` to check whether the APIs an app uses are registered in Azure API Center:

```json
{
  "plugins": [
    {
      "name": "ApiCenterOnboardingPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "apiCenterOnboardingPlugin"
    }
  ],
  "apiCenterOnboardingPlugin": {
    "subscriptionId": "aaaa0a0a-bb1b-cc2c-dd3d-eeeeee4e4e4e",
    "resourceGroupName": "resource-group-name",
    "serviceName": "apic-instance",
    "workspace": "default",
    "createApicEntryForNewApis": true
  }
}
```

For CI/CD, reference environment variables with `${VAR_NAME}` (the older `@VAR_NAME` syntax is deprecated):

```json
{
  "apiCenterOnboardingPlugin": {
    "subscriptionId": "${AZURE_SUBSCRIPTION_ID}",
    "resourceGroupName": "${AZURE_RESOURCE_GROUP_NAME}",
    "serviceName": "${AZURE_APIC_INSTANCE_NAME}",
    "workspace": "${AZURE_APIC_WORKSPACE_NAME}",
    "createApicEntryForNewApis": false
  }
}
```

The plugin uses Azure credential chain: Environment → Workload Identity → Managed Identity → VS → VS Code → Azure CLI → Azure PowerShell → Azure Developer CLI.

### Check Production API Versions

Use `ApiCenterProductionVersionPlugin` to verify that apps use production-ready API versions:

```json
{
  "plugins": [
    {
      "name": "ApiCenterProductionVersionPlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "apiCenterProductionVersionPlugin"
    }
  ],
  "apiCenterProductionVersionPlugin": {
    "subscriptionId": "aaaa0a0a-bb1b-cc2c-dd3d-eeeeee4e4e4e",
    "resourceGroupName": "resource-group-name",
    "serviceName": "apic-instance",
    "workspace": "default"
  }
}
```

## Improving Results with a Local Language Model

`OpenApiSpecGeneratorPlugin` and `TypeSpecGeneratorPlugin` produce better output when a local language model is available:

```json
{
  "languageModel": {
    "enabled": true,
    "client": "OpenAI",
    "model": "llama3.2",
    "url": "http://localhost:11434/v1/"
  }
}
```

Start Ollama before starting Dev Proxy.

## Reporter Plugins

Reporter plugins format report output. Always place them AFTER reporting plugins.

| Reporter | Output |
|----------|--------|
| `PlainTextReporter` | Plain text files |
| `MarkdownReporter` | Markdown files |
| `JsonReporter` | JSON files |

Reporters write one file per report, named `<plugin>_<reporter>`, for example `ExecutionSummaryPlugin_JsonReporter.json`. If the same reporting plugin is used more than once, each instance gets its own report, named after the plugin and its `configSection`, for example `OpenApiValidationPlugin-petstore_JsonReporter.json`. If the instances don't have distinct config sections that consist of letters, digits, `-` and `.`, for example because included configs use the same section name, they're numbered in the order in which they run instead, for example `OpenApiValidationPlugin-2_JsonReporter.json`.

## Complete Analysis Recipes

### Full API Audit with Graph Permissions

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    { "name": "ExecutionSummaryPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "executionSummaryPlugin" },
    { "name": "GraphMinimalPermissionsPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "graphMinimalPermissionsPlugin" },
    { "name": "GraphMinimalPermissionsGuidancePlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll" },
    { "name": "OpenApiSpecGeneratorPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "openApiSpecGeneratorPlugin" },
    { "name": "MockGeneratorPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll" },
    { "name": "MarkdownReporter", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll" }
  ],
  "urlsToWatch": ["https://graph.microsoft.com/v1.0/*", "https://graph.microsoft.com/beta/*"],
  "executionSummaryPlugin": { "groupBy": "url" },
  "graphMinimalPermissionsPlugin": { "type": "delegated" },
  "openApiSpecGeneratorPlugin": { "specVersion": "v3_0", "specFormat": "Json" }
}
```

### Shadow API Detection + Production Version Check

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    { "name": "ApiCenterOnboardingPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "apiCenterOnboardingPlugin" },
    { "name": "ApiCenterProductionVersionPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "apiCenterProductionVersionPlugin" },
    { "name": "MarkdownReporter", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll" }
  ],
  "urlsToWatch": ["https://api.contoso.com/*", "https://*.example.com/*"],
  "apiCenterOnboardingPlugin": { "subscriptionId": "@AZURE_SUBSCRIPTION_ID", "resourceGroupName": "@AZURE_RESOURCE_GROUP_NAME", "serviceName": "@AZURE_APIC_INSTANCE_NAME", "workspace": "default", "createApicEntryForNewApis": false },
  "apiCenterProductionVersionPlugin": { "subscriptionId": "@AZURE_SUBSCRIPTION_ID", "resourceGroupName": "@AZURE_RESOURCE_GROUP_NAME", "serviceName": "@AZURE_APIC_INSTANCE_NAME", "workspace": "default" }
}
```

### URL Discovery + Spec Generation (New App Onboarding)

```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    { "name": "UrlDiscoveryPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll" },
    { "name": "OpenApiSpecGeneratorPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "openApiSpecGeneratorPlugin" },
    { "name": "HttpFileGeneratorPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll" },
    { "name": "HarGeneratorPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll", "configSection": "harGeneratorPlugin" },
    { "name": "MockGeneratorPlugin", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll" },
    { "name": "PlainTextReporter", "enabled": true, "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll" }
  ],
  "urlsToWatch": ["https://*/*"],
  "openApiSpecGeneratorPlugin": { "specVersion": "v3_0", "specFormat": "Yaml" },
  "harGeneratorPlugin": { "includeSensitiveInformation": false, "includeResponse": true },
  "languageModel": { "enabled": true, "model": "llama3.2", "url": "http://localhost:11434/v1/" }
}
```
