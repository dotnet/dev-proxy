# Dev Proxy with an API emulator (GitHub)

This example tests an app against an API emulator that's already running, with Dev Proxy in front of it. The app calls `https://api.github.com`. Dev Proxy routes the requests to a local GitHub emulator ([emulate](https://www.npmjs.com/package/emulate)), simulates GitHub-style rate limits on the way, and checks that the app respects `Retry-After`.

It also runs in CI as part of the client smoke tests (`.github/workflows/client-smoke-tests.yml`).

## Who does what

| Concern | Owner | Here |
|---------|-------|------|
| API behavior and state (issues, repos, users) | Emulator | `emulate`, GitHub service |
| Seed data, reset between runs | Emulator, driven by the test harness | `test/emulator.mjs` |
| Emulator lifecycle and readiness | Test harness | `test/global-setup.mjs` starts it on a free port before Dev Proxy and stops it after |
| Routing the real API URL to the emulator | Dev Proxy | `RewritePlugin`, `.devproxy/rewrites.json` |
| Faults and checks (rate limits, throttling, `Retry-After`) | Dev Proxy | `RateLimitingPlugin`, `RetryAfterPlugin` |
| App code | App | `src/github-client.mjs` calls `https://api.github.com` and doesn't know about the emulator or Dev Proxy |

Dev Proxy doesn't start, stop, seed, or reset the emulator. Start the emulator first and pass its URL to Dev Proxy through an environment variable (`GITHUB_EMULATOR_URL`), so the rewrite rule doesn't hard-code a port.

## How it works

`.devproxy/devproxyrc.json` watches `https://api.github.com/*` and runs these plugins in order:

1. `RetryAfterPlugin` fails requests that arrive before a previous `Retry-After` period has passed, and logs the violation.
2. `RewritePlugin` rewrites `https://api.github.com/<path>` to `${env:GITHUB_EMULATOR_URL}/<path>` (`.devproxy/rewrites.json`).
3. `RateLimitingPlugin` counts requests and adds `X-RateLimit-*` headers to the emulator's responses, replacing the emulator's own headers. After 5 requests, it returns `429` with `Retry-After` until the window resets.

After `RewritePlugin` changes the URL, the following plugins still match the request against the original `https://api.github.com/*` URL, so you don't need to add the emulator URL to `urlsToWatch`. RewritePlugin's `matchOriginalUrl` option (default `true`) controls this. Set it to `false` to match the rewritten URL instead.

> [!IMPORTANT]
> Matching the original URL after a rewrite requires [dotnet/dev-proxy#2236](https://github.com/dotnet/dev-proxy/pull/2236). With earlier versions, `RateLimitingPlugin` and `RetryAfterPlugin` skip rewritten requests and the tests fail.

The tests in `test/github-issues.test.mjs`:

- Create and list issues through Dev Proxy and confirm the issue exists in the emulator, so nothing reached the real GitHub API.
- Check that responses carry Dev Proxy's simulated rate-limit headers.
- Exceed the rate limit, check the `429` and `Retry-After`, then retry immediately and check that `RetryAfterPlugin` flags the retry.

## Run it

Requires Node.js 24+ and a Dev Proxy build.

```bash
npm ci
DEVPROXY=/path/to/devproxy npm test
```

`DEVPROXY` defaults to `devproxy` on `PATH`. To use a local build, build `DevProxy` and `DevProxy.Plugins` and point `DEVPROXY` at `DevProxy/bin/<Configuration>/net11.0/devproxy`.

The harness (`test/dev-proxy.mjs`) runs Dev Proxy without changing system settings or your Dev Proxy setup: `--as-system-proxy false`, `--install-cert false`, random ports, a temp home folder for Dev Proxy's state, and a throwaway root certificate (`DEV_PROXY_CERT_PATH`). On Windows, Dev Proxy keeps its certificate cache next to the executable, so a run clears that cache and Dev Proxy recreates it as needed. The app process uses Dev Proxy through `HTTPS_PROXY` with `NODE_USE_ENV_PROXY=1`, and trusts its certificate through `NODE_EXTRA_CA_CERTS`. `NO_PROXY` keeps the tests' direct calls to the emulator off the proxy.

## Use another emulator

The same split works for other emulators, for example Azurite (Azure Storage), LocalStack (AWS), WireMock, or the Firebase emulators:

1. Start and seed the emulator with its own tooling (CLI, container, test fixture), and wait until it's ready.
2. Pass its URL to Dev Proxy in an environment variable.
3. Add a `RewritePlugin` rule from the real API URL to `${env:YOUR_EMULATOR_URL}`.
4. Keep `urlsToWatch` on the real API URL and add the fault and check plugins you need after `RewritePlugin`. Put `RetryAfterPlugin` first.
5. Point the app at Dev Proxy and trust its certificate.

If the app already calls the emulator URL directly (for example through a configurable endpoint or an SDK's emulator mode), you don't need `RewritePlugin`: watch the emulator URL in `urlsToWatch` instead. Check that the app's HTTP client sends `localhost` traffic through the proxy; many clients bypass proxies for local addresses.
