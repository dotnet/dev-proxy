#!/usr/bin/env node
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// Smoke-tests staged npm packages the way users get them: packs them,
// installs the tarballs into a clean project with install scripts disabled,
// and runs Dev Proxy through the npm shim for the current platform.
//
// Usage:
//   node npm/scripts/smoke-test.mjs --packages <dir> --version <version>

import { execFileSync, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { parseArgs } from 'node:util';

const { values } = parseArgs({
  options: {
    packages: { type: 'string' },
    version: { type: 'string' },
  },
});
if (!values.packages || !values.version) {
  console.error('Usage: smoke-test.mjs --packages <dir> --version <version>');
  process.exit(2);
}

const packagesDir = path.resolve(values.packages);
const version = values.version.replace(/^v/, '');
const isWindows = process.platform === 'win32';
const npm = isWindows ? 'npm.cmd' : 'npm';
const workDir = fs.mkdtempSync(path.join(os.tmpdir(), 'devproxy-npm-smoke-'));
const tarballsDir = path.join(workDir, 'tarballs');
const projectDir = path.join(workDir, 'project');
fs.mkdirSync(tarballsDir);
fs.mkdirSync(projectDir);

// .cmd files can only be started through a shell on Windows, which doesn't
// quote arguments, so quote them for paths that contain spaces.
const quote = (arg) => (isWindows ? `"${arg}"` : arg);

function npmExec(args, cwd) {
  return execFileSync(quote(npm), args.map(quote), { cwd, encoding: 'utf8', shell: isWindows, stdio: ['ignore', 'pipe', 'inherit'] });
}

function pack(dir) {
  const [{ filename }] = JSON.parse(npmExec(['pack', dir, '--json', '--pack-destination', tarballsDir], workDir));
  return path.join(tarballsDir, filename);
}

const platformPackage = `cli-${process.platform}-${process.arch}`;
if (!fs.existsSync(path.join(packagesDir, platformPackage))) {
  console.error(`No staged package for ${process.platform}-${process.arch} in ${packagesDir}`);
  process.exit(1);
}

// Point every platform package at its local tarball, so npm doesn't look them
// up in the registry before they're published.
const overrides = {};
for (const entry of fs.readdirSync(packagesDir)) {
  if (entry.startsWith('cli-')) {
    overrides[`@devproxy/${entry}`] = `file:${pack(path.join(packagesDir, entry))}`;
  }
}
const wrapperTarball = pack(path.join(packagesDir, 'cli'));

fs.writeFileSync(path.join(projectDir, 'package.json'), JSON.stringify({
  name: 'devproxy-npm-smoke-test',
  private: true,
  devDependencies: { '@devproxy/cli': `file:${wrapperTarball}` },
  overrides,
}, null, 2));
npmExec(['install', '--ignore-scripts', '--no-audit', '--no-fund'], projectDir);

const shim = path.join(projectDir, 'node_modules', '.bin', isWindows ? 'devproxy.cmd' : 'devproxy');
let failed = false;

function devproxy(args, { expectExitCode = 0 } = {}) {
  console.log(`> devproxy ${args.join(' ')}`);
  const result = spawnSync(quote(shim), args.map(quote), { cwd: projectDir, encoding: 'utf8', shell: isWindows, timeout: 120_000 });
  // Return stdout alone: stderr can carry unrelated text, such as the
  // announcement, that would break parsing JSON output.
  const output = result.stdout ?? '';
  console.log(output.trim());
  if (result.stderr) {
    console.error(result.stderr.trim());
  }
  if (result.status !== expectExitCode) {
    console.error(`Expected exit code ${expectExitCode}, got ${result.status} (${result.error?.message ?? result.signal ?? 'no error'})`);
    failed = true;
  }
  return output;
}

try {
  const versionOutput = devproxy(['--version']);
  if (!versionOutput.includes(version)) {
    console.error(`Expected version ${version}`);
    failed = true;
  }

  // Needs config-templates/ from the platform package.
  fs.mkdirSync(path.join(projectDir, 'generated'));
  devproxy(['config', 'new', path.join('generated', 'devproxyrc.json')]);
  if (!fs.existsSync(path.join(projectDir, 'generated', 'devproxyrc.json'))) {
    console.error("'config new' didn't create a config file");
    failed = true;
  }

  // Loads the bundled plugins through ~appFolder, which must resolve to the
  // platform package.
  const validateOutput = devproxy(['validate', '--config-file', '~appFolder/devproxyrc.json', '--output', 'json']);
  try {
    const { data: result } = JSON.parse(validateOutput);
    if (!result.valid || !(result.plugins?.length > 0)) {
      console.error('Expected the bundled config to be valid and load plugins');
      failed = true;
    }
  } catch {
    console.error('Expected JSON output from validate');
    failed = true;
  }

  // Dev Proxy's non-zero exit codes must propagate through the shim.
  devproxy(['validate', '--config-file', 'does-not-exist.json'], { expectExitCode: 2 });
} finally {
  fs.rmSync(workDir, { recursive: true, force: true });
}

if (failed) {
  process.exit(1);
}
console.log(`Smoke test passed for @devproxy/${platformPackage}@${version}`);
