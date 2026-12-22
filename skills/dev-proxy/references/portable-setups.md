# Portable Dev Proxy Setups

Commit Dev Proxy files with the project so that teammates, CI runners and coding agents can use them unchanged after cloning the repository, in any folder and on any operating system.

## Project Layout

```text
<project root>/
├── .devproxy/
│   ├── devproxyrc.json    # Dev Proxy configuration
│   ├── mocks/             # mock responses, CRUD API definitions and data
│   ├── specs/             # OpenAPI specs that only Dev Proxy uses
│   ├── recordings/        # recorded traffic to replay or turn into mocks
│   └── README.md          # how to start Dev Proxy for this project
└── package.json           # optional: pins @devproxy/cli in JS/TS projects
```

Rules:

- Reference files with paths relative to the config file, for example `mocks/mocks.json`, or `../openapi.json` for a spec the app also uses. Use `/` as the separator. Dev Proxy accepts it on every operating system, but treats `\` as a separator only on Windows.
- Keep every referenced file in the project. Don't reference absolute paths, paths in the home folder (`~/`) or the Dev Proxy data folder (`~dataFolder`).
- Use `~appFolder` only for files that ship with Dev Proxy, such as `~appFolder/plugins/DevProxy.Plugins.dll`.
- Use the `$schema` URL for the newest Dev Proxy configuration feature that the project uses. Dev Proxy accepts an installed version when it has the same major and minor version as the schema and its major.minor.patch version is equal to or newer than the schema. A prerelease uses the schema for its stable version. Other version differences produce a warning. Some settings might not work with a different version.
- The `requiredVersion` setting is not used. If an existing config has this setting, it does not restrict the installed Dev Proxy version.
- In JavaScript and TypeScript projects, pin `@devproxy/cli` as a dev dependency and run Dev Proxy with `npx devproxy` (see [installation.md](installation.md)).
- Don't commit settings that only apply to one machine: `watchPids` (use `watchProcessNames`) or `preferredBrowserPath` (DevToolsPlugin).
- Avoid fixed `port`, `apiPort` and `ipAddress` values unless the app needs them. Other machines might already use the port.
- Describe in `.devproxy/README.md` how to start Dev Proxy and point the app at it.

## Check a Setup

Run before committing changes to Dev Proxy files and in CI:

```bash
devproxy config validate -c .devproxy/devproxyrc.json --portable
```

`config validate` (and `devproxy validate`) always reports settings that would break on other machines as warnings. With `--portable`, it reports them as errors and exits with code 2:

| Setting | Reported when |
|---------|---------------|
| Plugin file and folder settings (`mocksFile`, `specFile`, `specFiles`, `apiFile`, `errorsFile`, ...), `reportsFolder`, `plugins[].pluginPath` | The path is absolute, in the home or Dev Proxy data folder, outside the project, uses `\` as a separator, contains invalid characters, contains a name that Windows doesn't allow (the characters `< > : " \| ? *` or control characters, reserved names like `CON` or `NUL` also with an extension, or a name ending in a dot or a space), goes through a symbolic link to a target outside the project or to a missing target, through a symbolic link in the project whose target depends on a file or folder outside the project or whose relative target goes above the project folder (even when the chain or the target comes back into the project, for example `../<project folder name>/data/mocks.json`), or through a symbolic link in the project with an absolute target, or the file or folder doesn't exist. Values are used as-is, so surrounding spaces are part of the path |
| Default plugin input files (`mocks.json`, `stdio-mocks.json`, `websocket-mocks.json`, `mock-request.json`, `api.json`, `errors.json`, `rewrites.json`, `rate-limit-response.json`, `token-limit-response.json`) | The plugin is enabled, reads the file (for example, mocks aren't turned off, or `whenLimitExceeded` is `Custom`), and either the setting is omitted and the default file doesn't exist next to the config file, or the setting is blank |
| `include` entries | Same as file settings, except that `\` isn't reported because Dev Proxy treats it as a separator in includes on every OS |
| `watchPids` | Set |
| `preferredBrowserPath` | Set |

The project is the nearest folder above the config file that contains `.git`. Without one, it's the folder that contains `.devproxy`, or else the config file's folder.

With `include`, global settings (`watchPids`, `port`, `apiPort`, `ipAddress`, `apiIpAddress`, `reportsFolder`) are checked once for the composed configuration, like Dev Proxy uses them: a value in the root config wins, so an included config's value that the root overrides isn't reported. A value that only an included config sets is reported with that file as its source. Plugins, their config sections and `$schema` are checked per file.

Symbolic link checks also cover files and subfolders inside `apiSpecsFolderPath` and `specsFolder`. The folder path is relative to the config file that sets it. Findings identify the affected entry under the folder setting and report the included file as the source when applicable.

These are always warnings, also with `--portable`:

- `port`, `apiPort`, `ipAddress` and `apiIpAddress` set to values other than the defaults.
- A root or plugin `$schema` with a different major or minor version, or a newer patch than the installed version. For example, Dev Proxy 4.2.0-beta.1 accepts the 4.2.0 schema but warns about the 4.2.1 schema.

When the project's `package.json` pins `@devproxy/cli` to a version range that the running Dev Proxy doesn't satisfy, `config validate` reports an error with the commands to run the project's version instead: `npm install`, then `npx devproxy`.

Paths inside referenced files, such as `@file` responses in mock files or `dataFile` in CRUD API definitions, aren't checked.
