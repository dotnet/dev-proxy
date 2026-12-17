# npm packages

Dev Proxy is published to npm as `@devproxy/cli`, so it runs with `npx @devproxy/cli` without a separate install.

- `cli/` is the wrapper package. Its `bin/devproxy.js` shim finds the platform package for the current OS and CPU and runs its binary, passing through arguments, exit codes and signals.
- Each platform package (`@devproxy/cli-<os>-<cpu>`) contains a release zip's content: the single-file binary, `plugins/`, `config-templates/` and the other app-folder files, so `~appFolder` resolves to the platform package. The wrapper lists them as `optionalDependencies` and npm installs only the one matching `os` and `cpu`. Nothing is downloaded in an install script.
- `platforms.json` maps release runtime identifiers to npm `os` and `cpu` values.

The release workflow (`.github/workflows/create-release.yml`) stages the packages from the release zips, smoke-tests them and publishes the platform packages before the wrapper. It publishes through [npm trusted publishing](https://docs.npmjs.com/trusted-publishers) (OIDC), so it needs no npm token. Each of the packages needs a trusted publisher on npmjs.com for this repository, the `create-release.yml` workflow and the `gh_releases` environment, allowed to run `npm publish`.

## Test locally

```bash
# Shim unit tests
npm --prefix npm/cli test

# Stage packages from release zips (dev-proxy-<rid>-v<version>.zip) and smoke-test them
node npm/scripts/stage-packages.mjs --version 4.2.0 --artifacts <folder with zips> --out npm-dist --only osx-arm64
node npm/scripts/smoke-test.mjs --packages npm-dist --version 4.2.0
```
