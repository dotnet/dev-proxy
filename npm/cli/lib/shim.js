// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

'use strict';

const { spawn } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

// Stable and prerelease builds name the executable differently.
const BINARY_NAMES = ['devproxy', 'devproxy-beta'];
const FORWARDED_SIGNALS = ['SIGINT', 'SIGTERM', 'SIGHUP'];

function getPlatformPackageName(platform = process.platform, arch = process.arch) {
  return `@devproxy/cli-${platform}-${arch}`;
}

function getSupportedPlatforms(wrapperPackageJson) {
  const prefix = '@devproxy/cli-';
  return Object.keys(wrapperPackageJson.optionalDependencies || {})
    .filter(name => name.startsWith(prefix))
    .map(name => name.slice(prefix.length));
}

function findBinary(packageDir, platform = process.platform) {
  const extension = platform === 'win32' ? '.exe' : '';
  for (const name of BINARY_NAMES) {
    const candidate = path.join(packageDir, name + extension);
    if (fs.existsSync(candidate)) {
      return candidate;
    }
  }
  return undefined;
}

// npm extracts tarballs with the file modes they were packed with. If the
// executable bit got lost along the way, restore it instead of failing with
// EACCES.
function ensureExecutable(binaryPath, platform = process.platform) {
  if (platform === 'win32') {
    return;
  }
  try {
    fs.accessSync(binaryPath, fs.constants.X_OK);
  } catch {
    try {
      fs.chmodSync(binaryPath, 0o755);
    } catch {
      // Spawning reports a clear error if the binary still isn't executable.
    }
  }
}

function resolveBinary({
  platform = process.platform,
  arch = process.arch,
  resolvePackageJson = name => require.resolve(`${name}/package.json`),
  wrapperPackageJson = require('../package.json'),
} = {}) {
  const packageName = getPlatformPackageName(platform, arch);
  const supported = getSupportedPlatforms(wrapperPackageJson);

  let packageDir;
  try {
    packageDir = path.dirname(resolvePackageJson(packageName));
  } catch {
    const lines = [];
    if (supported.length > 0 && !supported.includes(`${platform}-${arch}`)) {
      lines.push(`Dev Proxy isn't available on npm for ${platform}-${arch}.`);
      lines.push(`Supported platforms: ${supported.join(', ')}.`);
      lines.push('See https://aka.ms/devproxy for other ways to install Dev Proxy.');
    } else {
      lines.push(`The Dev Proxy package for your platform (${packageName}) isn't installed.`);
      lines.push('npm installs it as an optional dependency of @devproxy/cli. Make sure you');
      lines.push("didn't install with --omit=optional or --no-optional, and that your lockfile");
      lines.push('was created with optional dependencies for all platforms, then reinstall.');
    }
    return { error: lines.join(os.EOL) };
  }

  const binaryPath = findBinary(packageDir, platform);
  if (!binaryPath) {
    return { error: `The Dev Proxy executable is missing from ${packageDir}. Reinstall ${packageName}.` };
  }
  ensureExecutable(binaryPath, platform);
  return { binaryPath };
}

// Runs the binary with inherited stdio and mirrors its exit code or signal.
// Resolves with { code, signal } once the child exits.
function run(binaryPath, args, { spawnFn = spawn, platform = process.platform, proc = process } = {}) {
  return new Promise((resolve, reject) => {
    const child = spawnFn(binaryPath, args, { stdio: 'inherit', windowsHide: false });

    // Keep the shim alive until Dev Proxy exits, so it can clean up (e.g.
    // unregister the system proxy) and report its own exit code. On Windows,
    // the console delivers Ctrl+C to the child directly and child.kill() would
    // terminate it without a graceful shutdown, so don't forward there.
    const handlers = new Map();
    const signals = platform === 'win32' ? ['SIGINT', 'SIGBREAK'] : FORWARDED_SIGNALS;
    for (const signal of signals) {
      const handler = () => {
        if (platform !== 'win32' && child.exitCode === null && child.signalCode === null) {
          try {
            child.kill(signal);
          } catch {
            // The child exited in the meantime.
          }
        }
      };
      handlers.set(signal, handler);
      proc.on(signal, handler);
    }
    const removeHandlers = () => {
      for (const [signal, handler] of handlers) {
        proc.removeListener(signal, handler);
      }
    };

    child.on('error', error => {
      removeHandlers();
      reject(error);
    });
    child.on('exit', (code, signal) => {
      removeHandlers();
      resolve({ code, signal });
    });
  });
}

function exitLike({ code, signal }, proc = process) {
  if (signal) {
    // Re-raise the signal so the caller sees the same termination reason.
    try {
      proc.kill(proc.pid, signal);
      return;
    } catch {
      proc.exit(128 + (os.constants.signals[signal] || 1));
      return;
    }
  }
  proc.exit(code ?? 1);
}

module.exports = {
  exitLike,
  findBinary,
  getPlatformPackageName,
  getSupportedPlatforms,
  resolveBinary,
  run,
};
