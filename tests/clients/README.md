# Client smoke tests

Runs real HTTP clients through a running Dev Proxy against a local HTTPS server and reports a client × scenario table. The point is to catch proxy behavior that only shows up with real client stacks, for example HTTP/1.1 framing, streaming, CONNECT/TLS and WebSocket upgrades. Unit tests with a hand-rolled client can miss these.

## Run

Linux only, because Dev Proxy is isolated by pointing `HOME`/`XDG_CONFIG_HOME` at a temp dir. Requirements: .NET 10 SDK, Node.js 24+, Python 3.11+, curl and openssl.

```bash
dotnet build DevProxy/DevProxy.csproj -c Release
dotnet build DevProxy.Plugins/DevProxy.Plugins.csproj -c Release
python3 -m pip install -r tests/clients/python/requirements.txt

DEVPROXY=$PWD/DevProxy/bin/Release/net10.0/devproxy tests/clients/run.sh            # all clients
DEVPROXY=$PWD/DevProxy/bin/Release/net10.0/devproxy tests/clients/run.sh node dotnet  # a subset
```

`run.sh` exits non-zero if any scenario fails. In GitHub Actions it also writes the table to the job summary (see `.github/workflows/client-smoke-tests.yml`).

The suite doesn't touch your profile, the OS trust store or the system proxy, and needs no external network access:

- Dev Proxy runs detached on random ports, with `--as-system-proxy false` and `--install-cert false`, under an isolated `HOME`/`XDG_CONFIG_HOME`.
- Each client trusts the exported Dev Proxy root certificate explicitly.
- Dev Proxy trusts the target server's throwaway CA through `SSL_CERT_FILE`.

## Layout

| Path | Purpose |
|---|---|
| `run.sh` | Orchestrator. It creates certificates, starts the server and Dev Proxy, runs the clients, and prints the table. |
| `server/server.mjs` | Zero-dependency HTTPS target server. |
| `devproxy/` | Dev Proxy config and mocks. The target port is injected with `${SMOKE_TARGET_PORT}`. |
| `curl/`, `node/`, `python/`, `dotnet/` | One script per client. |
| `system-state.ps1` | Prints the macOS or Windows trust stores and system proxy settings, so CI can compare them before and after the `devproxy run` tests. |
| `run-command.sh`, `run-command/` | [`devproxy run` tests](#devproxy-run-tests): orchestrator, Dev Proxy config and mocks, and one client per runtime. |

## Scenarios

| Scenario | What it checks |
|---|---|
| `mock` | MockResponsePlugin answers `/mocked` (status, header, body). |
| `passthrough` | An unmocked request reaches the server and the server's status, header and body come back unchanged. |
| `upload` | A streamed 5 MiB request body arrives intact (byte count and SHA-256). |
| `sse` | Server-sent events arrive incrementally rather than buffered: 3 events sent 1 s apart must span at least 1.5 s at the client. |
| `websocket` | Text, binary and large messages echo, followed by a clean close handshake. |

The Python WebSocket scenario uses `websockets.asyncio` to avoid a [threaded-client TLS 1.3 handshake race on loopback](https://github.com/python-websockets/websockets/issues/1779). It still opens the connection through Dev Proxy and checks the same echoes and close handshake.

## Client contract

Each client reads these environment variables:

- `SMOKE_PROXY_URL`
- `SMOKE_TARGET_URL`
- `SMOKE_CA_FILE`: Dev Proxy root certificate in PEM format.
- `SMOKE_SSE_MIN_SPAN_MS`

For each scenario, a client prints one line to stdout:

```text
RESULT<TAB><scenario><TAB><PASS|FAIL|SKIP><TAB><detail>
```

A scenario with no `RESULT` line counts as a failure. A nonzero client exit also fails the run (shown as a `process` row), even when every scenario reported. To add a client, add a folder with a script that follows this contract and add a case for it in `run_client` in `run.sh`.

## `devproxy run` tests

`run-command.sh` checks that `devproxy run -- <command>` routes real clients through Dev Proxy without extra setup. The harness removes inherited proxy and certificate variables, so only the variables that `devproxy run` sets can route a client. Each client requests its own URL on `api.contoso.com`, and passes only if it prints the response that Dev Proxy mocks for that client. That host isn't reachable, and Dev Proxy blocks unmocked requests, so a client that bypasses Dev Proxy fails.

```bash
DEVPROXY=$PWD/DevProxy/bin/Release/net11.0/devproxy tests/clients/run-command.sh               # all clients
DEVPROXY=$PWD/DevProxy/bin/Release/net11.0/devproxy tests/clients/run-command.sh curl node-fetch  # a subset
```

Requirements: curl, Node.js 24+, Python 3.11+ with `python/requirements.txt` installed, and Go. The tests run on Linux, macOS and Windows (Git Bash). CI runs every client on Linux. On macOS and Windows it runs only the clients that need no extra setup there, because Go validates certificates with the OS on macOS and Windows. On Windows, it also runs `curl-system32`, Windows' own curl, next to Git Bash's curl.

On macOS and Windows, CI also records the OS trust stores and system proxy settings with `system-state.ps1` before and after the tests, and fails if they changed.

| Check | What it checks |
|---|---|
| `curl`, `curl-system32` (Windows only), `node-fetch`, `python-requests`, `python-httpx`, `go-net-http` | The client gets its mocked response, and `devproxy run` exits with `0` |
| `curl-curlrc`, `curl-system32-curlrc` | curl gets its mocked response from a URL in its own curl config file (`CURL_HOME`), so `devproxy run` keeps the user's curl config |
| `no-traffic` | A command that sends no requests exits with `4`, and the summary names the likely causes |
| `command-exit-code` | The command's non-zero exit code wins over the run verdict |

Every check also fails if a process started by the test is still running afterwards. Like `run.sh`, the tests run Dev Proxy with an isolated `HOME`/`XDG_CONFIG_HOME` and don't change the OS trust store or the system proxy.
