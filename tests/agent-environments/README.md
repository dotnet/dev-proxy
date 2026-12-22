# Coding-agent environment tests

Tests the setup recipes in [agent-environments.md](../../skills/dev-proxy/references/agent-environments.md). The docs are the single source of the recipes: [`extract-recipes.sh`](extract-recipes.sh) writes each code block that follows a `<!-- test-file: <path> -->` comment to a file, so the tests run exactly what users copy.

Each test installs Dev Proxy the way the environment's setup phase would, then runs the docs' check without network access:

```bash
devproxy run -c .devproxy/agent-check/devproxyrc.json -- curl -sS https://api.contoso.com/dev-proxy-check | grep -q '"devProxy": "mocked"' && echo "Dev Proxy is ready"
```

The check passes only when the response comes from Dev Proxy's mock, because the API host isn't reachable.

| Recipe | Test environment |
|---|---|
| `copilot-setup-steps.yml` for GitHub Copilot cloud agent | GitHub Actions `ubuntu-latest`. The check runs in a network namespace without network access |
| Setup script for OpenAI Codex | `ghcr.io/openai/codex-universal` container |
| Setup script for Claude Code on the web | `ubuntu:24.04` container with Node.js |
| `devcontainer.json` with the Dev Proxy Feature | Dev container started with the Dev Containers CLI |

The tests also check that:

- the CA bundle didn't change, and for containers, `/usr/local/share/ca-certificates`, `/etc/environment` and `/etc/profile.d` didn't change
- no Dev Proxy process is left running

The tests run the recipes in environments that mirror each coding agent's environment, not in the hosted agent environments themselves. Their network proxies, allowlists and caching can differ.

## Run the tests

The [Agent environment tests](../../.github/workflows/agent-environment-tests.yml) workflow builds Dev Proxy from source and runs every recipe on Linux. It runs on changes to the recipes or this folder and can be run manually.

To run a container test locally, you need Docker, and for the dev container test, Node.js and `jq`:

```bash
./test.sh codex|claude-code|devcontainer
```

The recipes install the published `@devproxy/cli` package or Feature. To run the check with another build, set `DEVPROXY_DIR` to a self-contained linux-x64 build of Dev Proxy.
