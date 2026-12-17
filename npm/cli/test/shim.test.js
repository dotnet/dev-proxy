// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

'use strict';

const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { findBinary, resolveBinary, run } = require('../lib/shim');

const wrapperPackageJson = {
  optionalDependencies: {
    '@devproxy/cli-darwin-arm64': '1.0.0',
    '@devproxy/cli-win32-arm64': '1.0.0',
  },
};

function tempDir() {
  return fs.mkdtempSync(path.join(os.tmpdir(), 'devproxy-shim-'));
}

test('resolves the binary from the platform package', () => {
  const dir = tempDir();
  fs.writeFileSync(path.join(dir, 'devproxy.exe'), '');
  const requested = [];
  const result = resolveBinary({
    platform: 'win32',
    arch: 'arm64',
    wrapperPackageJson,
    resolvePackageJson: name => {
      requested.push(name);
      return path.join(dir, 'package.json');
    },
  });
  assert.deepEqual(requested, ['@devproxy/cli-win32-arm64']);
  assert.equal(result.binaryPath, path.join(dir, 'devproxy.exe'));
});

test('finds the prerelease binary', () => {
  const dir = tempDir();
  fs.writeFileSync(path.join(dir, 'devproxy-beta'), '');
  assert.equal(findBinary(dir, 'linux'), path.join(dir, 'devproxy-beta'));
});

test('restores the executable bit', { skip: process.platform === 'win32' }, () => {
  const dir = tempDir();
  const binary = path.join(dir, 'devproxy');
  fs.writeFileSync(binary, '');
  fs.chmodSync(binary, 0o644);
  resolveBinary({
    platform: process.platform,
    arch: process.arch,
    wrapperPackageJson,
    resolvePackageJson: () => path.join(dir, 'package.json'),
  });
  assert.doesNotThrow(() => fs.accessSync(binary, fs.constants.X_OK));
});

test('explains unsupported platforms', () => {
  const result = resolveBinary({
    platform: 'freebsd',
    arch: 'x64',
    wrapperPackageJson,
    resolvePackageJson: () => { throw new Error('not found'); },
  });
  assert.match(result.error, /isn't available on npm for freebsd-x64/);
  assert.match(result.error, /darwin-arm64, win32-arm64/);
});

test('explains a missing optional dependency on supported platforms', () => {
  const result = resolveBinary({
    platform: 'darwin',
    arch: 'arm64',
    wrapperPackageJson,
    resolvePackageJson: () => { throw new Error('not found'); },
  });
  assert.match(result.error, /@devproxy\/cli-darwin-arm64\) isn't installed/);
  assert.match(result.error, /--omit=optional/);
});

test('passes arguments through and propagates the exit code', async () => {
  const script = path.join(tempDir(), 'child.js');
  fs.writeFileSync(script, 'process.exit(JSON.stringify(process.argv.slice(2)) === \'["--a","b c"]\' ? 42 : 1)');
  const result = await run(process.execPath, [script, '--a', 'b c']);
  assert.deepEqual(result, { code: 42, signal: null });
});

test('rejects when the binary can\'t be started', async () => {
  await assert.rejects(run(path.join(tempDir(), 'missing'), []), { code: 'ENOENT' });
});

test('forwards termination signals to the child and lets it exit gracefully',
  { skip: process.platform === 'win32' }, async () => {
    const shim = path.join(__dirname, '..', 'lib', 'shim.js');
    // The child handles SIGTERM itself, like Dev Proxy does to clean up.
    const child = 'process.on("SIGTERM", () => process.exit(7)); console.log("ready"); setInterval(() => {}, 1000);';
    const host = `require(${JSON.stringify(shim)}).run(process.execPath, ["-e", ${JSON.stringify(child)}])` +
      '.then(r => require(' + JSON.stringify(shim) + ').exitLike(r));';
    const proc = spawn(process.execPath, ['-e', host], { stdio: ['ignore', 'pipe', 'inherit'] });
    await new Promise(resolve => proc.stdout.once('data', resolve));
    proc.kill('SIGTERM');
    const code = await new Promise(resolve => proc.on('exit', resolve));
    assert.equal(code, 7);
  });

test('re-raises the signal that terminated the child', { skip: process.platform === 'win32' }, async () => {
  const shim = path.join(__dirname, '..', 'lib', 'shim.js');
  const host = `require(${JSON.stringify(shim)}).run(process.execPath, ["-e", "process.kill(process.pid, 'SIGTERM')"])` +
    '.then(r => require(' + JSON.stringify(shim) + ').exitLike(r));';
  const proc = spawn(process.execPath, ['-e', host], { stdio: 'inherit' });
  const signal = await new Promise(resolve => proc.on('exit', (_code, sig) => resolve(sig)));
  assert.equal(signal, 'SIGTERM');
});
