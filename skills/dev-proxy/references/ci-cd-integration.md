# CI/CD Integration

Use `devproxy run` to run a test suite through Dev Proxy in one CI step. It waits for the proxy to listen on OS-assigned ports, routes the child process through it, and shuts it down when the child exits. Use the same command locally and in CI.

## Run a Command Through Dev Proxy (`devproxy run`)

Pin an exact version of `@devproxy/cli` that includes `run` (the [sample](../../../samples/ci-integration/) pins `4.2.0-beta.2`), and commit `package-lock.json`. Add the following to the project's `package.json` scripts:

```json
{
  "scripts": {
    "test:ci": "devproxy run -c .devproxy/devproxyrc.json -- npm test"
  }
}
```

With Node.js 24 or later, run from the project directory:

```sh
npm ci && npm run test:ci
```

`npm ci` installs the locked version and the native package for the runner. Don't omit optional dependencies: they include the binary. If Dev Proxy is already installed, run `devproxy run -c .devproxy/devproxyrc.json -- <command>` directly. Put the command and its arguments after `--`.

- `run` never registers a system proxy or installs a root certificate. It chooses the proxy and API ports for you and doesn't reload when configuration files change.
- Dev Proxy writes diagnostics and the verdict to stderr; stdout belongs to your command. If the proxy stops first, it stops the command and its descendants.
- A nonzero child exit code takes precedence. Otherwise `run` fails on violations (`3`) or no watched traffic (`4`) by default. Use `--fail-on` to replace the defaults. A command that can't start returns `127`.
- Windows resolves commands such as `npm` through `PATH` and `PATHEXT`. Batch files run through `cmd.exe`; their arguments can't contain `^ & | < > % !` or `"`. For shell syntax, explicitly choose a shell after `--`.

The `no-traffic` verdict means no request matching `urlsToWatch` reached Dev Proxy. The summary in versions that include the updated diagnostics lists likely causes: the URLs don't match, the HTTP client ignores the proxy environment variables, `NO_PROXY` excludes the hosts, or the tests mock HTTP in-process and don't send a network request. Some watched traffic proves that at least one request reached Dev Proxy, not that every client honored the proxy. To verify each client, assert that it gets a distinctive response only Dev Proxy serves.

### Proxy routing and certificate trust

| Environment variable for the child | Value |
|---|---|
| `HTTP_PROXY`, `HTTPS_PROXY`, `http_proxy`, `https_proxy` | Dev Proxy URL, replacing inherited values |
| `NO_PROXY`, `no_proxy` | Inherited exclusions plus `localhost,127.0.0.1,::1` |
| `NODE_EXTRA_CA_CERTS` | Public Dev Proxy root certificate |
| `NODE_USE_ENV_PROXY` | `1`, so Node.js 24+ `fetch` uses the proxy |
| `SSL_CERT_FILE`, `REQUESTS_CA_BUNDLE`, `CURL_CA_BUNDLE` | Trusted roots plus the Dev Proxy root. Uses an existing `SSL_CERT_FILE` if available, otherwise the system roots |
| `GIT_SSL_CAINFO`, `AWS_CA_BUNDLE` | A bundle with the Dev Proxy root for Git and the AWS CLI and SDKs. Starts from the file in the variable's existing value, otherwise it's the bundle above |
| `JAVA_TOOL_OPTIONS` | The existing value with `-Dhttp.proxyHost`, `-Dhttp.proxyPort`, `-Dhttps.proxyHost`, `-Dhttps.proxyPort`, `-Dhttp.nonProxyHosts` (from `NO_PROXY`; Java matches hosts without ports, so an entry with a port, such as `example.com:8080`, bypasses Dev Proxy for that host on all ports, and CIDR ranges are skipped) and a PKCS12 trust store (`-Djavax.net.ssl.trustStore`) with the roots of the bundle above appended. The appended options take precedence over the same options in the existing value. The JVM prints `Picked up JAVA_TOOL_OPTIONS` to stderr |

Node.js 24+ and OpenSSL-based Python clients can use these environment variables on Linux, macOS and Windows. Clients that don't honor them need their own configuration:

- **Browsers** may need an explicit proxy setting, such as `--proxy-server` for Chromium, and must trust the Dev Proxy certificate.
- **Java** ignores the proxy environment variables and uses its own trust store. `devproxy run` configures it through `JAVA_TOOL_OPTIONS`, but apps that set their own proxy or `SSLContext` in code, or replace these system properties, need their own configuration.
- **curl on Windows** uses Schannel, which ignores `CURL_CA_BUNDLE`, and the Dev Proxy certificates have no revocation endpoint. Trust the Dev Proxy root in the Windows certificate store, or pass the bundle and relax only the revocation check. Expand `CURL_CA_BUNDLE` in a shell that `devproxy run` starts, because it's set only for the command: `devproxy run -- bash -c 'curl --cacert "$CURL_CA_BUNDLE" --ssl-revoke-best-effort https://api.contoso.com'` (tracked in [#2324](https://github.com/dotnet/dev-proxy/issues/2324)).
- **Git on Windows** with the Schannel backend (`http.sslBackend=schannel`) uses the Windows certificate store instead of `GIT_SSL_CAINFO`.
- **.NET** can use `SSL_CERT_FILE` on Linux. On macOS and Windows, `HttpClient` normally uses the native store. The [.NET smoke client](../../../tests/ci-integration/smoke.cs) sets custom root trust on its own `SocketsHttpHandler`, keeping hostname and chain validation enabled without changing any trust store. This does not make an unmodified .NET client trust the proxy on those platforms.
- **Go** reads `SSL_CERT_FILE` on Linux and other Unix systems except macOS. On macOS and Windows, the default client relies on OS trust; configure the client with its own root pool to avoid changing the native store.

Don't disable TLS validation.

Dev Proxy itself keeps the proxy settings it started with and forwards traffic it doesn't mock through them. It uses `HTTP_PROXY` for HTTP, and `HTTPS_PROXY` for HTTPS, CONNECT tunnels and WebSockets. Both accept `http://` or `https://` proxy URLs. On case-sensitive platforms, lowercase variables take precedence. `NO_PROXY` (or `no_proxy`) lists destinations Dev Proxy connects to directly: comma-separated domains, IP addresses or CIDR ranges, or `*` for all. Write internationalized domain names in their ASCII form (Punycode), for example `xn--bcher-kva.example` for `bücher.example`. Changes require a full restart. The upstream proxy must allow CONNECT to the destination port for tunnels and WebSockets. Dev Proxy never falls back to a direct connection when the upstream proxy fails. If the upstream proxy rejects Dev Proxy's credentials, clients get `502 Bad Gateway`.

### Collect reports on failure

Enable `record` and add a reporting plugin (for example `ExecutionSummaryPlugin`) followed by a reporter (for example `JsonReporter`). With `"reportsFolder": "reports"` in `.devproxy/devproxyrc.json`, reports are written under `.devproxy/reports/` when recording stops. Upload that directory even when the test step fails. A run that stops before recording any traffic might not produce a report. Commit only sanitized fixtures, and review report contents before uploading reports from real traffic.

## GitHub Actions: fork pull requests without secrets

Use the [sample](../../../samples/ci-integration/) to run the same assertions against committed mocks on `pull_request` and a real test service on a trusted push to `main`. Don't use `pull_request_target` to run fork code, and don't pass the live service credentials to the mock job.

```yaml
name: Integration tests
on:
  pull_request:
  push:
    branches: [main]

permissions:
  contents: read

jobs:
  mocked:
    if: github.event_name == 'pull_request'
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          persist-credentials: false
      - uses: actions/setup-node@8fccf151e3ba8038c300f83b40c8fd1e94f9c5ce # v7.2.0
        with:
          node-version: 24.x
      - run: npm ci && npm run test:ci
      - uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9 # v7.0.2
        if: always()
        with:
          name: devproxy-reports
          path: .devproxy/reports/

  live:
    if: github.event_name == 'push' && github.ref == 'refs/heads/main'
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          persist-credentials: false
      - uses: actions/setup-node@8fccf151e3ba8038c300f83b40c8fd1e94f9c5ce # v7.2.0
        with:
          node-version: 24.x
      - run: npm ci
      - run: npm test
        env:
          INTEGRATION_MODE: live
          INTEGRATION_API_URL: ${{ vars.INTEGRATION_API_URL }}
          INTEGRATION_API_TOKEN: ${{ secrets.INTEGRATION_API_TOKEN }}
```

This workflow assumes your project files are at the repository root. To use it in this repository, set the steps' working directory to `samples/ci-integration` and prefix the artifact path accordingly. The live job needs an HTTPS staging service whose `/v1/profile` returns the test user's ID and role; configure those values to match your test account. The mock job uses a reserved `.invalid` hostname and needs no account or upstream service. For application tests with more routes, commit mocks, an OpenAPI spec or other fixtures covering the requests the suite makes.

The same Dev Proxy step works with `macos-latest` and `windows-latest`. The [repository workflow](../../../.github/workflows/one-step-ci-tests.yml) exercises Linux, macOS and Windows and asserts that a deliberately early retry returns exit code `3` even though its child succeeds.

### Legacy Dev Proxy Actions

Use the one-step CLI for new workflows and migrate existing single-suite workflows to it. Treat [dev-proxy-tools/actions](https://github.com/dev-proxy-tools/actions) as legacy: the Linux-only actions aren't needed for this recipe. This recommendation does not remove or archive the separate Actions repository. Workflows that need to orchestrate multiple independent processes can use the manual pattern below.

## Azure Pipelines

Use the same script. `PublishPipelineArtifact@1` is for Azure DevOps Services; for Azure DevOps Server, use its build artifact task instead.

```yaml
pool:
  vmImage: ubuntu-latest

steps:
  - task: UseNode@1
    inputs:
      version: '24.x'
  - script: npm ci && npm run test:ci
    displayName: Run integration tests through Dev Proxy
  - task: PublishPipelineArtifact@1
    condition: succeededOrFailed()
    inputs:
      targetPath: .devproxy/reports
      artifact: devproxy-reports
```

## GitLab CI

```yaml
integration:
  image: node:24
  script:
    - npm ci && npm run test:ci
  artifacts:
    when: always
    paths:
      - .devproxy/reports/
```

On a GitLab shell runner, omit `image` and install Node.js 24 or later on the runner. Use a shell that supports `&&`.

## Appendix: manual setup for multiple processes

### General CI/CD Pattern

If a single child command doesn't fit, [install a pinned CLI version](installation.md) and start a detached instance with recording enabled. `--detach` reports the PID and bound URLs when the instance is ready, so there's no need to poll its log.

```sh
devproxy --detach --as-system-proxy false --install-cert false --port 0 --api-port 0 \
  --record --config-file .devproxy/devproxyrc.json
```

1. Capture the PID, proxy URL and API URL from startup (`--output json` is available for scripts). Scope `HTTP_PROXY`/`HTTPS_PROXY` and the appropriate certificate variable to each client process. Export the public root with `devproxy cert export --format pem --file devproxy-ca.pem` from the same Dev Proxy environment. Don't install it machine-wide.
2. Run your tests. If you need to stop recording before shutdown, `POST /proxy` with `{"recording":false}` waits for reporters and returns their file paths. Use the actual API URL and the bearer token from `devproxy api token --pid <PID>`. Disable shell tracing when retrieving or using the token.
3. Use `devproxy stop --pid <PID>` even when tests fail. Upload the reports and preserve the original test exit code. Use a finite job timeout to bound failures.

## Dev Proxy API Reference

| Endpoint | Method | Description |
|---|---|---|
| `/proxy` | GET | Get proxy status (`recording`, `configFile`) |
| `/proxy` | POST | Start/stop recording: `{"recording":true/false}`. Stopping returns the report file paths in `reports` |
| `/proxy/stopProxy` | POST | Request graceful shutdown and return the current run summary |
| `/proxy/summary` | GET | Get the run summary: `verdict`, `watchedRequests`, `faults`, `checks`, `violations`, per-plugin counts and `exitCode` |
| `/proxy/jwtToken` | POST | Generate a JWT for testing |
| `/proxy/mockRequest` | POST | Trigger a mock request (equivalent to pressing `w`) |
| `/proxy/rootCertificate` | GET | Download the public root certificate (optional `format`: `crt` or `pem`) |

Run `devproxy api show` (or `devproxy api show --output json`) for endpoint details. Since Dev Proxy 3.3.1, all management requests require `Authorization: Bearer <token>`; browser origins must also be allowed via `apiAllowedOrigins`. See [API Authentication and Binding](configuration.md#api-authentication-and-binding) and [Recording Workflow](analyze-api-usage.md#recording-workflow).

## Environment Variables for Azure API Center

Reference environment variables in configuration files with `${ENV_VAR}`:

```json
{
  "apiCenterOnboardingPlugin": {
    "subscriptionId": "${AZURE_SUBSCRIPTION_ID}",
    "resourceGroupName": "${AZURE_RESOURCE_GROUP_NAME}",
    "serviceName": "${AZURE_APIC_INSTANCE_NAME}"
  }
}
```
