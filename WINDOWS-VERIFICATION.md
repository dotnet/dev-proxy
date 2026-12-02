# Windows verification checklist — Kestrel engine

Dev Proxy's HTTP(S) engine was migrated from Titanium/Unobtanium.Web.Proxy to a
Kestrel-based engine. Every Windows-specific code path is covered by unit tests, but the
**runtime behavior has never been live-verified on a real Windows host**. This checklist
walks through those paths end-to-end so we can sign off on a Windows release.

The three Windows-specific paths this checklist exists to prove are:

1. **System proxy on/off** via the WinINET registry + refresh (section 3).
2. **Root certificate trust** via the current-user Windows root store (section 2).
3. **Process filter** via `netstat` connection→PID resolution (section 5).

Everything else (build/tests, daemon lifecycle, interactive console, core proxy + plugin
smoke) is cross-platform but worth re-confirming on Windows.

Run native system-proxy and certificate trust steps only in a disposable, isolated
Windows 10/11 VM or equivalent environment. A clean shared host, worktree, private
certificate path, or isolated `HOME` alone is insufficient. Do not expose the host's
proxy settings, trust stores, credentials, or other users' traffic.
Tick each box; record the actual result
in the **Notes** column. Anything that fails or surprises you is a finding worth filing.
Mark essential steps that cannot run safely as **BLOCKED**, not passed.

- **Branch under test:** `waldekmastykarz-special-invention`
- **Tester:** _______________  **Date:** _______________  **Windows build:** _______________
- **.NET SDK:** `dotnet --version` → _______________ (expect .NET 11.x)

> Conventions used below:
> - `devproxy` means the built CLI. During verification you can run it from source with
>   `dotnet run --project DevProxy -- <args>` instead of installing.
> - PowerShell is assumed. Run an **elevated** prompt only where a step says so.

### Startup and safety controls

Use the repository's default launch for runtime steps:

```powershell
dotnet run --project DevProxy -- --detach --as-system-proxy false --port 0 --api-port 0
```

Also pass `--install-cert false`. Keep these settings unless they prevent the
required reproduction. Omit `--detach` only for foreground/TTY output or prompts.
Omit only the relevant port override for configured-port validation.
Sections 2 and 3, and steps 4.4–4.5, explicitly test native settings and require
the disposable environment. Section 3 and steps 4.4–4.5 include certificate trust
because the build can require it for system-proxy registration.

Use private state, logs, first-run state, and certificate paths; verify their
effective locations for the tested revision, including `DEV_PROXY_CERT_PATH`.
Use the same private environment for launch, status, and cleanup. Record owned
launcher/child PIDs, process start times, assigned ports, API URL, and log paths.
Scope `status` and `stop` to the recorded instance with `--pid <PID>`.

Before execution, extend the test matrix for each exception:

| Step | Changed default | Why it prevents reproduction | Execution environment | Safety controls | Cleanup verification |
|------|-----------------|------------------------------|-----------------------|-----------------|----------------------|
| <step> | <flag or setting> | <required behavior hidden by default> | <OS and isolation> | <deadline, capture, owned processes, native baseline> | <record actual cleanup, including after failure> |

For foreground steps, set a finite deadline and capture stdout/stderr separately
or PTY output as appropriate. Interactive cases require a terminal, not piped
stdin. Arrange cleanup before launch, including on failure or timeout. Verify
process, API, and proxy-request readiness when a running proxy is required.
Port-rejection cases instead assert the expected diagnostic and exit status;
they need not reach runtime readiness.

Record native proxy and trust-store baselines before changes.
Record the test certificate fingerprint when the certificate is created.
Restore and verify those baselines during cleanup, then dispose of the environment.
Remove only the test certificate and terminate only verified owned processes.
Respect higher-priority instructions and permission requirements. If a governing
instruction prevents a required exception, identify it and mark the step **BLOCKED**.

---

## 0. Prerequisites

| # | Step | Expected | Pass | Notes |
|---|------|----------|------|-------|
| 0.1 | Install .NET 11 SDK; `dotnet --version` | Prints 11.x | ☐ | |
| 0.2 | `git clone` the repo, `git checkout waldekmastykarz-special-invention` | Branch checked out | ☐ | |
| 0.3 | Verify the disposable environment has no other proxies/VPNs or shared native settings | Native tests cannot affect the host or other users | ☐ | |
| 0.4 | Record the complete native proxy baseline, including `ProxyEnable`, `ProxyServer`, and bypass settings; record the trust-store baseline | Baselines available for cleanup verification | ☐ | |

---

## 1. Build & automated tests

| # | Step | Expected | Pass | Notes |
|---|------|----------|------|-------|
| 1.1 | `dotnet build` at repo root | 0 errors (pre-existing CA2201 warning in `DevProxy.Proxy.Kestrel.Tests` is known/ignorable) | ☐ | |
| 1.2 | `dotnet test` | All projects green (~293 tests). Confirms `NetstatParser`, `RootTrustPolicy`, `SystemProxyAddress` unit tests pass **on Windows** | ☐ | |

If 1.2 fails, capture the failing test names before continuing — a parser that fails to
build on Windows invalidates later manual steps.

---

## 2. Root certificate trust (Windows root store)

Code: `DevProxy/Proxy/RootCertificateTrust.cs` → installs the **public** cert into
`X509Store(StoreName.Root, StoreLocation.CurrentUser)`. `cert remove`/`Untrust` removes it.

| # | Step | Expected | Pass | Notes |
|---|------|----------|------|-------|
| 2.1 | Open `certmgr.msc` → **Trusted Root Certification Authorities → Certificates**. Search for a Dev Proxy cert | None present (clean machine) | ☐ | |
| 2.2 | In the disposable environment, use the default launch with `--install-cert true`; omit `--detach` only if testing a prompt | CLI reports the cert was trusted; record the certificate fingerprint | ☐ | |
| 2.3 | Refresh `certmgr.msc` | A Dev Proxy root cert now appears under current-user Trusted Root | ☐ | |
| 2.4 | With proxy running + watching a host, `curl.exe --proxy http://127.0.0.1:<boundPort> https://<watched-host>/` **without** `-k` (or explicitly configure Edge/Chrome to use the proxy) | Succeeds, no cert warning → MITM is trusted | ☐ | |
| 2.5 | Stop the owned proxy with `devproxy stop --pid <PID>`. Run `devproxy cert remove` with the same private certificate path in the disposable environment | CLI reports removal | ☐ | |
| 2.6 | Refresh `certmgr.msc` | Dev Proxy root cert is gone | ☐ | |
| 2.7 | Repeat the step 2.2 launch; confirm a **new** root is minted + trusted and HTTPS still works | Regenerate-on-trust works; record the new fingerprint for cleanup | ☐ | |

---

## 3. System proxy on/off (WinINET registry)

Code: `DevProxy/Proxy/SystemProxyManager.cs` → sets HKCU `…\Internet Settings` `ProxyServer`
= `host:port` and `ProxyEnable` = `1` on start, `ProxyEnable` = `0` on stop, then calls
`InternetSetOption` so WinINET apps re-read without restart.

| # | Step | Expected | Pass | Notes |
|---|------|----------|------|-------|
| 3.1 | In the disposable environment: `dotnet run --project DevProxy -- --detach --as-system-proxy true --port 0 --api-port 0 --install-cert true` | Engine logs the bound port | ☐ | |
| 3.2 | `reg query "HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings" /v ProxyServer` | Shows `127.0.0.1:<boundPort>` | ☐ | |
| 3.3 | Same query for `/v ProxyEnable` | `0x1` | ☐ | |
| 3.4 | **Settings → Network & Internet → Proxy** | "Use a proxy server" ON, pointing at `127.0.0.1:<boundPort>` | ☐ | |
| 3.5 | In a **new** browser/app session, browse a watched URL | Request is intercepted + logged (proves WinINET refresh took effect without restart) | ☐ | |
| 3.6 | Stop the owned proxy with `devproxy stop --pid <PID>` | Engine exits | ☐ | |
| 3.7 | Re-query `ProxyEnable` | Back to `0x0` | ☐ | |
| 3.8 | Settings → Proxy UI | Proxy toggled OFF | ☐ | |

---

## 4. Detached daemon lifecycle (`--detach`, `status`, `stop`)

Regression-sensitive: the cut-over once orphaned the daemon on Windows-like flows. Confirm
the host writes daemon state and `status`/`stop` find it.

| # | Step | Expected | Pass | Notes |
|---|------|----------|------|-------|
| 4.1 | `dotnet run --project DevProxy -- --detach --as-system-proxy false --port 0 --api-port 0 --install-cert false` | Parent returns; daemon keeps running | ☐ | |
| 4.2 | `devproxy status --pid <PID>` | Shows running state with PID + bound port (fully populated); also verify runtime readiness | ☐ | |
| 4.3 | `devproxy stop --pid <PID>` | Daemon stops cleanly; owned process and listeners are gone | ☐ | |
| 4.4 | In the disposable environment, repeat the step 3.1 launch; then `devproxy stop --pid <PID>` | System proxy is turned back OFF on stop (re-check reg `ProxyEnable` = `0x0`) | ☐ | |
| 4.5 | In the disposable environment, repeat the step 3.1 launch; verify the owned PID/start time, end only that process, then run `devproxy stop --pid <PID> --force` | State self-heals; no orphaned proxy left in the registry/Settings | ☐ | |

---

## 5. Process filter (`netstat`-based)

Code: `DevProxy.Proxy.Kestrel/Internal/ProcessFilter.cs` →
`ConnectionProcessResolver.ResolveProcessId` runs `netstat -ano -p tcp` and feeds
`NetstatParser.ParsePid` to map a client source port → owning PID → process name.
Options: `--watch-pids`, `--watch-process-names`.

| # | Step | Expected | Pass | Notes |
|---|------|----------|------|-------|
| 5.1 | Find a target process PID (e.g. a specific browser): Task Manager → Details | Note the PID | ☐ | |
| 5.2 | Start: `dotnet run --project DevProxy -- --detach --as-system-proxy false --port 0 --api-port 0 --install-cert false --watch-pids <PID>` | Engine starts | ☐ | |
| 5.3 | Configure that process (or use its proxy settings) to send traffic through `127.0.0.1:<boundPort>` and browse a watched URL | Requests from the watched PID are intercepted + logged | ☐ | |
| 5.4 | Send traffic from a **different** process through the same proxy port | Those requests are **not** acted on (filtered out) | ☐ | |
| 5.5 | Restart with `--watch-process-names <name>` (e.g. `msedge`) instead of PID | Only that process's traffic is watched | ☐ | |

> If 5.3/5.4 misbehave, capture raw `netstat -ano -p tcp` output for the relevant port —
> it's the input to `NetstatParser` and pinpoints parser vs. resolution issues.

---

## 6. Interactive console (restored regression)

Code: `DevProxy/Proxy/InteractiveConsoleService.cs` + `ConsoleHotkeyHandler.cs`. Requires a
**real terminal** (not a redirected/piped stdin). Run directly, not detached.

| # | Step | Expected | Pass | Notes |
|---|------|----------|------|-------|
| 6.1 | `dotnet run --project DevProxy -- --as-system-proxy false --port 0 --api-port 0 --install-cert false` in a captured interactive terminal with a finite deadline | After the "listening" log, the **hotkeys banner** prints | ☐ | |
| 6.2 | Press `r` | Recording starts (`◉ Recording...` indicator) | ☐ | |
| 6.3 | Make a request through the proxy, then press `s` | Recording stops; recorded requests are processed/output | ☐ | |
| 6.4 | Press `c` | Console clears and the banner reprints | ☐ | |
| 6.5 | Press `w` | Mock-request flow triggers | ☐ | |
| 6.6 | Ctrl+C | Proxy shuts down cleanly | ☐ | |
| 6.7 | Restart with `--record` | Recording is **already on** at launch (no keypress needed) | ☐ | |
| 6.8 | Restart with `--output json` (redirected/JSON mode) | API-instructions banner prints instead of hotkeys; key loop inactive | ☐ | |

---

## 7. Core proxy + plugin smoke

Confirm the engine itself behaves on Windows across protocols.

| # | Step | Expected | Pass | Notes |
|---|------|----------|------|-------|
| 7.1 | Plain HTTP through the proxy to an `http://` site | 200, logged | ☐ | |
| 7.2 | HTTPS MITM to a **watched** host (no `-k`) | Decrypted + logged; cert trusted (from §2) | ☐ | |
| 7.3 | HTTPS to a **non-watched** host | Passes through (blind tunnel), still works, not decrypted | ☐ | |
| 7.4 | An HTTP/2 / gRPC endpoint | Works (downgrade+MITM if watched, else tunneled) | ☐ | |
| 7.5 | A WebSocket (`wss://`) endpoint | Connects and relays frames | ☐ | |
| 7.6 | Run with a config using `MockResponsePlugin` + a mocks file | Mocked response returned; origin not contacted | ☐ | |
| 7.7 | Run with `GenericRandomErrorPlugin` (or RateLimiting) | Simulated failures/limits observed | ☐ | |

---

## 8. Cleanup

| # | Step | Expected | Pass | Notes |
|---|------|----------|------|-------|
| 8.1 | Stop each owned instance with `devproxy stop --pid <PID>`; on failure, verify PID/start time and terminate only owned launchers/children | Owned processes and listeners are gone, including after failure or timeout | ☐ | |
| 8.2 | Restore and verify the recorded native proxy baseline in the disposable environment | Proxy settings match the baseline | ☐ | |
| 8.3 | With the same private certificate path, run `devproxy cert remove` in the disposable environment; verify the test fingerprint is absent and restore the trust-store baseline | No test certificate left trusted; baseline preserved | ☐ | |
| 8.4 | After collecting sanitized evidence, remove only this run's logs, state, certificates, and fixtures; dispose of the environment | Cleanup verified and recorded; pre-existing files preserved | ☐ | |

---

## Sign-off

- [ ] All sections passed → **Windows runtime parity confirmed** (system proxy, root-store
      trust, and process filter all work live on Windows).
- [ ] Failures found (list below) → file findings against the migration branch.
- [ ] Essential steps **BLOCKED** or cleanup unverified → no runtime parity sign-off.

**Findings / notes:**

```
(record any failures, surprises, raw netstat/registry output, or environment quirks here)
```
