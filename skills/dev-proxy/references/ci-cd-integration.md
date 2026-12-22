# CI/CD Integration

Dev Proxy runs headlessly in CI/CD pipelines to automate API testing — catching shadow APIs, verifying permissions, ensuring production-ready API versions, and validating resilience.

With Dev Proxy 3.3.1 or later, every management API request requires a bearer token. Dev Proxy never prints the token in its output or logs; retrieve it explicitly with `devproxy api token`. Keep shell tracing disabled around credentials. For multiple instances, add `--pid <PID>` and use the actual API URL from `devproxy status`.

When `CI` is set, or Dev Proxy is started without a terminal (stdin redirected), Dev Proxy doesn't register itself as the system proxy or install its root certificate, unless you set `asSystemProxy` or `installCert` in the config file or pass `--as-system-proxy` or `--install-cert`. Point your app at Dev Proxy with `HTTPS_PROXY`/`HTTP_PROXY` and trust the root certificate as shown below.

Use action versions that support the authenticated API. For integrations that have not yet added bearer authentication, use the CLI and authenticated HTTP examples below.

## Run a Command Through Dev Proxy (`devproxy run`)

The simplest way to test a command, such as a test suite, is `devproxy run`. It starts its own Dev Proxy instance on free ports, runs the command with its traffic routed through Dev Proxy, stops Dev Proxy when the command exits, and prints the run summary:

```bash
devproxy run -c .devproxy/devproxyrc.json -- npm test
```

- Put the command after `--`. Dev Proxy passes everything after `--` to the command unchanged
- Dev Proxy doesn't register itself as the system proxy or install its root certificate, and doesn't restart when the config file changes. `--port` and `--api-port` aren't available; Dev Proxy picks free ports
- Dev Proxy logs and the run summary go to stderr. stdout belongs to the command. For compact output, add `--summary` (and optionally `--log-file <path>`); see [Summary Mode](configuration.md#summary-mode)
- When Dev Proxy stops first, for example after Ctrl+C, a configured `timeoutSeconds` or `devproxy stop`, it kills the command and its child processes

Environment variables set for the command:

| Variable | Value |
|----------|-------|
| `HTTP_PROXY`, `HTTPS_PROXY`, `http_proxy`, `https_proxy` | The Dev Proxy URL. Existing values are replaced |
| `NO_PROXY`, `no_proxy` | The entries of both existing values with `localhost,127.0.0.1,::1` added |
| `NODE_EXTRA_CA_CERTS` | The Dev Proxy root certificate |
| `NODE_USE_ENV_PROXY` | `1`, so Node.js v24+ `fetch` uses the proxy variables |
| `SSL_CERT_FILE`, `REQUESTS_CA_BUNDLE`, `CURL_CA_BUNDLE` | A bundle with the trusted roots and the Dev Proxy root certificate. It starts from the file in an existing `SSL_CERT_FILE`, or from the system root store |
| `GIT_SSL_CAINFO`, `AWS_CA_BUNDLE` | A bundle with the Dev Proxy root certificate for Git and the AWS CLI and SDKs. It starts from the file in the variable's existing value, or is the bundle above |
| `JAVA_TOOL_OPTIONS` | The existing value with `-Dhttp.proxyHost`, `-Dhttp.proxyPort`, `-Dhttps.proxyHost`, `-Dhttps.proxyPort`, `-Dhttp.nonProxyHosts` (from `NO_PROXY`; Java matches hosts without ports, so an entry with a port, such as `example.com:8080`, bypasses Dev Proxy for that host on all ports, and CIDR ranges are skipped) and a PKCS12 trust store (`-Djavax.net.ssl.trustStore`) with the roots of the bundle above appended. The appended options take precedence over the same options in the existing value. The JVM prints `Picked up JAVA_TOOL_OPTIONS` to stderr |

Exit codes: when the command exits with a non-zero exit code, `devproxy run` exits with it. Otherwise it applies the run verdict. `devproxy run` uses `--fail-on violations,no-traffic` by default, so a run without traffic to `urlsToWatch` fails with `4`. Pass `--fail-on` to replace the default. When the command can't start, `devproxy run` exits with `127`.

The `no-traffic` verdict means that none of the command's requests to `urlsToWatch` reached Dev Proxy, so it catches a command that bypassed Dev Proxy completely. It doesn't prove the opposite: when one request reached Dev Proxy, another HTTP client in the same command could still have bypassed it. To confirm that a client goes through Dev Proxy, mock a response that only Dev Proxy returns and check that the client gets it. The summary lists the likely causes of `no-traffic`: `urlsToWatch` doesn't match the URLs the command calls, the command's HTTP client ignores the proxy environment variables, the hosts are in `NO_PROXY`, or the command mocks HTTP in-process.

On Windows, `devproxy run` resolves the command through `PATH` and `PATHEXT`, so `devproxy run -- npm test` runs `npm.cmd`. Batch files (`.cmd`, `.bat`) run through `cmd.exe`. Their arguments can't contain `^ & | < > % !` or `"`, because `cmd.exe` would interpret them; `devproxy run` exits with `2` instead. To use `cmd.exe` syntax, run it explicitly: `devproxy run -- cmd /d /c "npm test > out.txt"`.

Clients that ignore proxy environment variables, or that don't read these certificate variables, need their own configuration:

- **Browsers** ignore the proxy environment variables. Start them with a proxy flag, such as `--proxy-server` for Chromium-based browsers, and trust the Dev Proxy certificate in the browser.
- **Java** ignores the proxy environment variables and uses its own trust store. `devproxy run` configures it through `JAVA_TOOL_OPTIONS`, but apps that set their own proxy or `SSLContext` in code, or replace these system properties, need their own configuration.
- **Git on Windows** with the Schannel backend (`http.sslBackend=schannel`) uses the Windows certificate store instead of `GIT_SSL_CAINFO`.
- **.NET** on macOS and Windows validates certificates against the native certificate store, so `HttpClient` fails TLS validation unless you trust the Dev Proxy certificate there or configure the client to trust it.
- **Go** reads `SSL_CERT_FILE` only on Linux and other Unix systems except macOS. On macOS and Windows, it validates certificates with the OS, so trust the Dev Proxy certificate there.
- **Tests that mock HTTP in-process** don't send requests over the network, so Dev Proxy has nothing to intercept and the run ends with `no-traffic`.

## GitHub Actions (Recommended)

Use the official [Dev Proxy Actions](https://github.com/marketplace/actions/dev-proxy-actions) for the simplest integration.

### Basic Setup

```yaml
steps:
  - uses: dev-proxy-tools/actions/setup@v1

  - uses: dev-proxy-tools/actions/start@v1
    with:
      auto-record: true
      config-file: .devproxy/devproxyrc.json

  # Run your tests here
  - run: npm test

  - uses: dev-proxy-tools/actions/stop@v1

  - uses: actions/upload-artifact@v4
    with:
      name: dev-proxy-reports
      path: ./*Reporter*
```

### Action Reference

| Action | Purpose |
|--------|---------|
| `dev-proxy-tools/actions/setup@v1` | Install and optionally start Dev Proxy |
| `dev-proxy-tools/actions/start@v1` | Start Dev Proxy (after setup with `auto-start: false`) |
| `dev-proxy-tools/actions/stop@v1` | Stop Dev Proxy and trigger report generation |
| `dev-proxy-tools/actions/record-start@v1` | Start recording manually |
| `dev-proxy-tools/actions/record-stop@v1` | Stop recording manually |

### Setup Action Inputs

| Input | Default | Description |
|-------|---------|-------------|
| `version` | latest | Specific Dev Proxy version to install |
| `auto-start` | `true` | Start Dev Proxy after installation |
| `auto-stop` | `true` | Stop Dev Proxy when job completes |
| `auto-record` | `false` | Start recording immediately |
| `config-file` | `devproxyrc.json` | Path to configuration file |
| `log-file` | `devproxy.log` | Path to log file |

### Outputs

| Output | Description |
|--------|-------------|
| `proxy-url` | URL of the running Dev Proxy instance |
| `api-url` | URL of the Dev Proxy API |

Access via `${{ steps.<step-id>.outputs.proxy-url }}`.

### Pin Version

```yaml
- uses: dev-proxy-tools/actions/setup@v1
  with:
    version: 4.0.0
```

### Multiple Recording Sessions

```yaml
- uses: dev-proxy-tools/actions/start@v1
  with:
    auto-record: false

- uses: dev-proxy-tools/actions/record-start@v1
- run: npm run test:api-calls
- uses: dev-proxy-tools/actions/record-stop@v1

- uses: dev-proxy-tools/actions/record-start@v1
- run: npm run test:graph-calls
- uses: dev-proxy-tools/actions/record-stop@v1

- uses: dev-proxy-tools/actions/stop@v1
```

### Shadow API Detection Workflow

```yaml
name: Check Shadow APIs
on: [pull_request]

jobs:
  shadow-api-check:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4

      - name: Azure Login
        uses: azure/login@v2
        with:
          creds: ${{ secrets.AZURE_CREDENTIALS }}

      - uses: dev-proxy-tools/actions/setup@v1
        with:
          version: 4.0.0

      - id: start-proxy
        uses: dev-proxy-tools/actions/start@v1
        with:
          auto-record: true
          config-file: .devproxy/shadow-apis.json

      - run: npm test
        env:
          http_proxy: ${{ steps.start-proxy.outputs.proxy-url }}
          https_proxy: ${{ steps.start-proxy.outputs.proxy-url }}

      - uses: dev-proxy-tools/actions/stop@v1

      - uses: actions/upload-artifact@v4
        with:
          name: shadow-api-report
          path: ./*Reporter*
```

### Graph Permissions Check Workflow

```yaml
name: Check Graph Permissions
on: [pull_request]

jobs:
  permissions-check:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
      - uses: dev-proxy-tools/actions/setup@v1
      - uses: dev-proxy-tools/actions/start@v1
        with:
          auto-record: true
          config-file: .devproxy/graph-permissions.json
      - run: npm test
      - uses: dev-proxy-tools/actions/stop@v1
      - uses: actions/upload-artifact@v4
        with:
          name: graph-permissions-report
          path: ./*Reporter*
```

### LLM Usage Cost Tracking Workflow

```yaml
name: Track LLM Costs
on: [push]

jobs:
  llm-cost-tracking:
    runs-on: ubuntu-latest
    services:
      aspire-dashboard:
        image: mcr.microsoft.com/dotnet/aspire-dashboard:latest
        ports:
          - 18888:18888
          - 4318:18889
    steps:
      - uses: actions/checkout@v4
      - uses: dev-proxy-tools/actions/setup@v1
      - uses: dev-proxy-tools/actions/start@v1
        with:
          config-file: .devproxy/llm-telemetry.json
      - run: npm test
      - uses: dev-proxy-tools/actions/stop@v1
```

## Azure Pipelines

No dedicated actions — use script tasks with the Dev Proxy API.

### Install and Cache

```yaml
variables:
  - name: DEV_PROXY_VERSION
    value: v4.0.0

steps:
  - task: Cache@2
    inputs:
      key: '"dev-proxy-$(DEV_PROXY_VERSION)"'
      path: ./devproxy
      cacheHitVar: DEV_PROXY_CACHE_RESTORED
    displayName: Cache Dev Proxy

  - script: bash -c "$(curl -sL https://aka.ms/devproxy/setup.sh)" $DEV_PROXY_VERSION
    displayName: Install Dev Proxy
    condition: ne(variables.DEV_PROXY_CACHE_RESTORED, 'true')
```

### Start, Test, Stop

```yaml
  - script: bash ./start.sh
    displayName: Start Dev Proxy

  - script: npm test
    displayName: Run tests

  - script: ./devproxy/devproxy stop
    displayName: Stop Dev Proxy

  - script: |
      while true; do
        if grep -q -e "DONE" -e "No requests to process" devproxy.log; then break; fi
        sleep 1
      done
    displayName: Wait for reports

  - task: PublishPipelineArtifact@1
    inputs:
      targetPath: ./*Reporter*
      artifact: Reports
```

### Full Azure Pipelines Example

```yaml
trigger:
  - main

pool:
  vmImage: ubuntu-latest

variables:
  - name: DEV_PROXY_VERSION
    value: v4.0.0
  - name: LOG_FILE
    value: devproxy.log

steps:
  - task: Cache@2
    inputs:
      key: '"dev-proxy-$(DEV_PROXY_VERSION)"'
      path: ./devproxy
      cacheHitVar: DEV_PROXY_CACHE_RESTORED
    displayName: Cache Dev Proxy

  - script: bash -c "$(curl -sL https://aka.ms/devproxy/setup.sh)" $(DEV_PROXY_VERSION)
    displayName: Install Dev Proxy
    condition: ne(variables.DEV_PROXY_CACHE_RESTORED, 'true')

  - script: |
      mkdir -p ~/.config/dev-proxy
      CI=true ./devproxy/devproxy --config-file .devproxy/config.json > $(LOG_FILE) 2>&1 &
      echo "Waiting for Dev Proxy to start..."
      while true; do
        if grep -q "Dev Proxy listening on" $(LOG_FILE); then break; fi
        sleep 1
      done
      echo "Exporting root certificate"
      openssl pkcs12 -in ~/.config/dev-proxy/rootCert.pfx -clcerts -nokeys -out dev-proxy-ca.crt -passin pass:""
      sudo cp dev-proxy-ca.crt /usr/local/share/ca-certificates/
      sudo update-ca-certificates
    displayName: Start Dev Proxy

  - script: |
      TOKEN=$(./devproxy/devproxy api token)
      curl --noproxy '*' --fail -X POST http://127.0.0.1:8897/proxy -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -d '{"recording": true}'
    displayName: Start recording

  - script: npm test
    displayName: Run tests
    env:
      http_proxy: http://127.0.0.1:8000
      https_proxy: http://127.0.0.1:8000

  - script: |
      TOKEN=$(./devproxy/devproxy api token)
      curl --noproxy '*' --fail -X POST http://127.0.0.1:8897/proxy -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -d '{"recording": false}'
    displayName: Stop recording

  - script: ./devproxy/devproxy stop
    displayName: Stop Dev Proxy

  - script: |
      while true; do
        if grep -q -e "DONE" -e "No requests to process" -e "An error occurred in a plugin" $(LOG_FILE); then break; fi
        sleep 1
      done
    displayName: Wait for completion

  - task: PublishPipelineArtifact@1
    displayName: Upload reports
    inputs:
      targetPath: ./*Reporter*
      artifact: Reports
    condition: always()
```

## General CI/CD Pattern

For any CI system, follow these steps:

### 1. Install with Pinned Version

```bash
bash -c "$(curl -sL https://aka.ms/devproxy/setup.sh)" -- v4.0.0
```

### 2. Start in Background with Logging

```bash
mkdir -p ~/.config/dev-proxy
CI=true ./devproxy/devproxy > devproxy.log 2>&1 &
```

### 3. Wait for Startup

```bash
while true; do
  if grep -q "Dev Proxy listening on" devproxy.log; then break; fi
  sleep 1
done
```

### 4. Trust the Root Certificate

Dev Proxy versions later than v4.0.0 can write the public root certificate to a file without a running instance, an API token, or OpenSSL. `devproxy cert export` creates the root certificate if needed and prints the path of the written file (`--format pem|crt|der`, `--file <path>`):

```bash
./devproxy/devproxy cert export --format crt --file dev-proxy-ca.crt
```

`cert export` writes only the result to stdout and logs to stderr. Don't pass plugin options (such as `--mocks-file` or `--failure-rate`) with `cert export`. They don't affect the export, and when placed before the command, plugin startup logs can appear on stdout before the result.

With v4.0.0 and earlier, extract the certificate with OpenSSL:

```bash
openssl pkcs12 -in ~/.config/dev-proxy/rootCert.pfx -clcerts -nokeys -out dev-proxy-ca.crt -passin pass:""
```

Then add the certificate to the system trust store:

```bash
sudo cp dev-proxy-ca.crt /usr/local/share/ca-certificates/
sudo update-ca-certificates
```

### 5. Set Proxy Environment Variables

```bash
export http_proxy=http://127.0.0.1:8000
export https_proxy=http://127.0.0.1:8000
```

### 6. Control via API

```bash
TOKEN=$(./devproxy/devproxy api token)
# Start recording
curl --noproxy '*' --fail -X POST http://127.0.0.1:8897/proxy -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -d '{"recording": true}'
# Run tests
npm test
# Stop recording; responds after reports are written, e.g.
# {"recording":false,"reports":["/abs/path/ExecutionSummaryPlugin_JsonReporter.json"]}
curl --noproxy '*' --fail -X POST http://127.0.0.1:8897/proxy -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" -d '{"recording": false}'
# Stop proxy
./devproxy/devproxy stop
```

### 7. Wait for Completion

```bash
while true; do
  if grep -q -e "DONE" -e "No requests to process" -e "An error occurred in a plugin" devproxy.log; then break; fi
  sleep 1
done
```

## Dev Proxy API Reference

| Endpoint | Method | Description |
|----------|--------|-------------|
| `/proxy` | GET | Get proxy status (`recording`, `configFile`) |
| `/proxy` | POST | Start/stop recording: `{"recording": true/false}`. Stopping responds after plugins and reporters finish and returns the absolute paths of the written report files in `reports` |
| `/proxy/stopProxy` | POST | Graceful shutdown. Returns the run summary |
| `/proxy/summary` | GET | Get the run summary: `verdict`, `watchedRequests`, `faults`, `checks`, `violations`, per-plugin counts and `exitCode` |
| `/proxy/jwtToken` | POST | Generate JWT for testing |
| `/proxy/mockRequest` | POST | Trigger mock request (equivalent of pressing `w`) |
| `/proxy/rootCertificate` | GET | Download root cert in PEM format (optional `format`: `crt` (default) or `pem`) |

Run `devproxy api show` for endpoint information, or `devproxy api show --output json` for query parameters, request body schemas, and response codes per endpoint. All endpoints require `Authorization: Bearer <token>`; browser origins must also be explicitly allowed with `apiAllowedOrigins`. For token retrieval, `DEV_PROXY_API_TOKEN` and API binding, see [API Authentication and Binding](configuration.md#api-authentication-and-binding). For the recording workflow and the reporting plugins it triggers, see [Recording Workflow](analyze-api-usage.md#recording-workflow).

## Environment Variables for Azure API Center

Reference environment variables in config files with `${ENV_VAR}` (the older `@ENV_VAR` syntax is deprecated):

```json
{
  "apiCenterOnboardingPlugin": {
    "subscriptionId": "${AZURE_SUBSCRIPTION_ID}",
    "resourceGroupName": "${AZURE_RESOURCE_GROUP_NAME}",
    "serviceName": "${AZURE_APIC_INSTANCE_NAME}"
  }
}
```

## Start Script Template (start.sh)

```bash
#!/bin/bash
set -e

LOG_FILE=${LOG_FILE:-devproxy.log}
CONFIG_FILE=${CONFIG_FILE:-.devproxy/devproxyrc.json}

mkdir -p ~/.config/dev-proxy
CI=true ./devproxy/devproxy --config-file "$CONFIG_FILE" > "$LOG_FILE" 2>&1 &

while true; do
  if grep -q "Dev Proxy listening on" "$LOG_FILE"; then break; fi
  sleep 1
done

openssl pkcs12 -in ~/.config/dev-proxy/rootCert.pfx -clcerts -nokeys -out dev-proxy-ca.crt -passin pass:""
sudo cp dev-proxy-ca.crt /usr/local/share/ca-certificates/
sudo update-ca-certificates

export http_proxy=http://127.0.0.1:8000
export https_proxy=http://127.0.0.1:8000
echo "Dev Proxy is ready"
```

## Stop and Wait Script Template (stop.sh)

```bash
#!/bin/bash
set -e

LOG_FILE=${LOG_FILE:-devproxy.log}

./devproxy/devproxy stop

while true; do
  if grep -q -e "DONE" -e "No requests to process" -e "An error occurred in a plugin" "$LOG_FILE"; then break; fi
  sleep 1
done
echo "Dev Proxy stopped"
```
