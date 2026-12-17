# Dev Proxy

[Dev Proxy](https://aka.ms/devproxy) is an API simulator that helps you effortlessly test your app beyond the happy path. Simulate API errors, rate limits and latency, mock API responses, and get guidance on how your app uses APIs, without changing your app's code.

This package runs Dev Proxy without a separate install. It includes the native Dev Proxy binary for your platform, so you don't need .NET.

## Run it once

```bash
npx @devproxy/cli
```

## Pin it in your project

```bash
npm i -D @devproxy/cli
npx devproxy
```

Run `npx devproxy` only in a project that has `@devproxy/cli` installed. Elsewhere, npx downloads the unrelated `devproxy` package from npm, so use `npx @devproxy/cli` instead.

Pinning Dev Proxy as a dev dependency keeps its version in your `package.json` and lockfile, so everyone on the project, your CI pipeline and your coding agents use the same version.

## Supported platforms

- macOS: arm64, x64
- Linux: x64, arm64 (glibc)
- Windows: x64, arm64

npm installs only the package for your platform, through optional dependencies. Don't install with `--omit=optional`.

## Machine-wide changes

Dev Proxy stores its certificate and state in your user profile, not in `node_modules`. Depending on its configuration, Dev Proxy can trust its root certificate and register itself as the system proxy. To run it without changing machine-wide settings, pass:

```bash
npx @devproxy/cli --as-system-proxy false --install-cert false
```

## Learn more

- [Documentation](https://aka.ms/devproxy)
- [Source code and issues](https://github.com/dotnet/dev-proxy)
