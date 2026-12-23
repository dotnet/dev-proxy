# Set Up Dev Proxy in Coding-Agent Environments

Coding agents run in ephemeral sandboxes that often restrict network access. Install Dev Proxy during the environment's setup phase, so it's available when the agent needs to test code that calls an API. When Dev Proxy simulates an API, the sandbox doesn't need access to the API's host. Only the hosts that install Dev Proxy need to be allowed.

Each recipe below:

- Installs Dev Proxy from npm (`@devproxy/cli`). The package contains the native binary, so the only host to allow is `registry.npmjs.org`.
- Doesn't change machine-wide state: Dev Proxy isn't registered as the system proxy and its root certificate isn't added to the trust store.
- Routes the app with `devproxy run -- <command>`, which sets the proxy and certificate variables only for the command. The app keeps its original API URL.
- Verifies the setup with a mocked request.

## Verification Check

Add a check config to the repository, so the agent (and you) can confirm that requests reach Dev Proxy's mocks. Both files go in `.devproxy/agent-check/`.

`.devproxy/agent-check/devproxyrc.json`:

<!-- test-file: .devproxy/agent-check/devproxyrc.json -->
```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/rc.schema.json",
  "plugins": [
    {
      "name": "MockResponsePlugin",
      "enabled": true,
      "pluginPath": "~appFolder/plugins/DevProxy.Plugins.dll",
      "configSection": "mockResponsePlugin"
    }
  ],
  "urlsToWatch": [
    "https://api.contoso.com/*"
  ],
  "mockResponsePlugin": {
    "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/mockresponseplugin.schema.json",
    "mocksFile": "mocks.json",
    "blockUnmockedRequests": true
  },
  "newVersionNotification": "none"
}
```

`.devproxy/agent-check/mocks.json`:

<!-- test-file: .devproxy/agent-check/mocks.json -->
```json
{
  "$schema": "https://raw.githubusercontent.com/dotnet/dev-proxy/main/schemas/v4.2.0/mockresponseplugin.mocksfile.schema.json",
  "mocks": [
    {
      "request": {
        "url": "https://api.contoso.com/dev-proxy-check"
      },
      "response": {
        "statusCode": 200,
        "body": {
          "devProxy": "mocked"
        }
      }
    }
  ]
}
```

Run the check from the repository root:

<!-- test-file: verify.sh -->
```bash
devproxy run -c .devproxy/agent-check/devproxyrc.json -- curl -sS https://api.contoso.com/dev-proxy-check | grep -q '"devProxy": "mocked"' && echo "Dev Proxy is ready"
```

It prints `Dev Proxy is ready` only when the response came from the mock. `api.contoso.com` doesn't need to be reachable. Dev Proxy starts on free ports, stops when `curl` exits and leaves nothing running.

Match the `$schema` version to the installed Dev Proxy version. Dev Proxy validates the config with the schemas it ships with, so validation works without network access.

## GitHub Copilot Cloud Agent

Add `.github/workflows/copilot-setup-steps.yml` to the repository's default branch. The job must be named `copilot-setup-steps`:

<!-- test-file: copilot/copilot-setup-steps.yml -->
```yaml
name: Copilot Setup Steps

on:
  workflow_dispatch:
  push:
    paths: [.github/workflows/copilot-setup-steps.yml]
  pull_request:
    paths: [.github/workflows/copilot-setup-steps.yml]

jobs:
  copilot-setup-steps:
    runs-on: ubuntu-latest
    permissions:
      contents: read
    steps:
      - uses: actions/checkout@v7
      - uses: actions/setup-node@v7
        with:
          node-version: 24
      - name: Install Dev Proxy
        run: npm install -g @devproxy/cli
      - name: Verify Dev Proxy
        run: |
          devproxy run -c .devproxy/agent-check/devproxyrc.json -- curl -sS https://api.contoso.com/dev-proxy-check | grep -q '"devProxy": "mocked"' && echo "Dev Proxy is ready"
```

- **Network:** setup steps run before the agent's firewall is enabled, so installation needs no allowlist changes. `registry.npmjs.org` is also in the firewall's recommended allowlist.
- **Test the setup:** run the workflow from the repository's **Actions** tab, or change the file in a pull request.

## OpenAI Codex Cloud Environments

In the environment's settings, add this to the setup script:

<!-- test-file: codex/setup.sh -->
```bash
npm install -g @devproxy/cli
devproxy --version
```

- **Network:** the setup script has internet access. When you limit the agent's internet access, the "Common dependencies" preset includes `registry.npmjs.org`. The agent itself doesn't need access to install hosts after setup.
- **Caching:** Codex caches the container after setup, so Dev Proxy stays installed until the cache is invalidated, for example when you change the setup script.

## Claude Code Cloud Environments

In the environment's settings, add this to the setup script. It runs as root on Ubuntu 24.04, which has Node.js preinstalled:

<!-- test-file: claude-code/setup.sh -->
```bash
npm install -g @devproxy/cli
devproxy --version
```

- **Network:** the default access level (Limited, with package managers allowed) includes `registry.npmjs.org`.
- **Caching:** the environment is snapshotted after the setup script, so Dev Proxy stays installed in new sessions.

## Dev Containers and GitHub Codespaces

Add the Dev Proxy Feature to `devcontainer.json`, with `trustCertificate` set to `false`:

<!-- test-file: devcontainer/.devcontainer/devcontainer.json -->
```json
{
  "image": "mcr.microsoft.com/devcontainers/javascript-node:24",
  "features": {
    "ghcr.io/dotnet/dev-proxy/dev-proxy:1": {
      "trustCertificate": false
    }
  }
}
```

By default, the Feature trusts a Dev Proxy root certificate system-wide after the container is created. An agent doesn't need that, because `devproxy run` trusts the certificate only for the command it runs. Disable it in `devcontainer.json`, because runtime flags can't undo a trust change made when the container was created.

- **Network:** building the container needs `ghcr.io`, `github.com` and `release-assets.githubusercontent.com` (or `objects.githubusercontent.com`) to install the Feature and download Dev Proxy.

## Install From a Release Instead of npm

If Node.js isn't available, download a release. Run the setup script from the home folder, because it creates a `devproxy` folder in the current folder:

```bash
cd ~ && bash -c "$(curl -sL https://aka.ms/devproxy/setup.sh)"
export PATH="$PATH:$HOME/devproxy"
```

The setup script adds `~/devproxy` to `PATH` in your shell profile. Installation needs `aka.ms`, `raw.githubusercontent.com`, `api.github.com`, `github.com` and `release-assets.githubusercontent.com`.

## Dev Proxy Versions Before v4.2.0

`devproxy run` is available from Dev Proxy v4.2.0. With v4.1, use a script that starts Dev Proxy in the background on a free port, exports its certificate without trusting it, sets the variables for the command and stops only the instance it started:

```bash
#!/usr/bin/env bash
set -euo pipefail

devproxy cert export --file /tmp/dev-proxy-ca.pem
started=$(devproxy -c .devproxy/agent-check/devproxyrc.json --detach --output json \
  --as-system-proxy false --install-cert false --port 0 --api-port 0 | grep '"type":"result"')
pid=$(sed -E 's/.*"pid":([0-9]+).*/\1/' <<<"$started")
proxy_url=$(sed -E 's/.*"proxyUrl":"([^"]+)".*/\1/' <<<"$started")
trap 'devproxy stop --pid "$pid"' EXIT

HTTPS_PROXY=$proxy_url https_proxy=$proxy_url CURL_CA_BUNDLE=/tmp/dev-proxy-ca.pem \
  curl -sS https://api.contoso.com/dev-proxy-check | grep -q '"devProxy": "mocked"' && echo "Dev Proxy is ready"
```

If Dev Proxy doesn't start, the script exits before it sets the trap.

For Node.js apps, set `NODE_EXTRA_CA_CERTS` to the exported certificate and `NODE_USE_ENV_PROXY=1` (Node.js 24 or later) instead of `CURL_CA_BUNDLE`.

## Limitations

- **Unmocked requests:** Dev Proxy connects to upstream hosts directly and doesn't use the sandbox's `HTTPS_PROXY`. In sandboxes that send all outbound traffic through their own proxy, requests that Dev Proxy doesn't mock fail under `devproxy run`. Mock every API the command calls, or run commands that need the network outside `devproxy run`, so they keep the sandbox's proxy settings. Adding a host to `NO_PROXY` before `devproxy run` only helps when the sandbox allows direct connections to it, because the command then bypasses both Dev Proxy and the sandbox's proxy. Support for chaining to an upstream proxy is tracked in [#2268](https://github.com/dotnet/dev-proxy/issues/2268).
- **Clients that ignore proxy variables:** see [`devproxy run`](ci-cd-integration.md#run-a-command-through-dev-proxy-devproxy-run) for the variables it sets and the clients that need their own configuration.
