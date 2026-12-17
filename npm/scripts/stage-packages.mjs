#!/usr/bin/env node
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// Stages the npm packages for a Dev Proxy release from the release zips:
// one package per platform with the single-file binary and app-folder content,
// and the @devproxy/cli wrapper that depends on all of them.
//
// Usage:
//   node npm/scripts/stage-packages.mjs --version <version> --artifacts <dir> --out <dir> [--only <rid>...]
//
// --only stages a subset of platforms (for local testing). Releases stage all
// platforms in platforms.json and fail if any release zip is missing.
//
// <dir> passed to --artifacts is searched recursively for
// dev-proxy-<rid>-v<version>.zip (or an extracted folder with that name).

import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';

const npmDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repoRoot = path.resolve(npmDir, '..');

const { values } = parseArgs({
  options: {
    version: { type: 'string' },
    artifacts: { type: 'string' },
    out: { type: 'string' },
    only: { type: 'string', multiple: true },
  },
});

for (const name of ['version', 'artifacts', 'out']) {
  if (!values[name]) {
    console.error(`Missing --${name}`);
    process.exit(2);
  }
}

const version = values.version.replace(/^v/, '');
if (!/^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$/.test(version)) {
  console.error(`Invalid version: ${values.version}`);
  process.exit(2);
}

const artifactsDir = path.resolve(values.artifacts);
const outDir = path.resolve(values.out);
const allPlatforms = JSON.parse(fs.readFileSync(path.join(npmDir, 'platforms.json'), 'utf8'));
const unknown = (values.only ?? []).filter(rid => !allPlatforms.some(p => p.rid === rid));
if (unknown.length > 0) {
  console.error(`Unknown platform: ${unknown.join(', ')}`);
  process.exit(2);
}
const platforms = values.only ? allPlatforms.filter(p => values.only.includes(p.rid)) : allPlatforms;
const wrapperTemplate = JSON.parse(fs.readFileSync(path.join(npmDir, 'cli', 'package.json'), 'utf8'));

function findArtifact(dir, name) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const fullPath = path.join(dir, entry.name);
    if (entry.name === `${name}.zip` && entry.isFile()) {
      return fullPath;
    }
    if (entry.isDirectory()) {
      if (entry.name === name) {
        return fullPath;
      }
      const nested = findArtifact(fullPath, name);
      if (nested) {
        return nested;
      }
    }
  }
  return undefined;
}

function extract(artifact, destination) {
  fs.mkdirSync(destination, { recursive: true });
  if (fs.statSync(artifact).isDirectory()) {
    fs.cpSync(artifact, destination, { recursive: true });
    return;
  }
  // bsdtar on Windows and macOS extracts zips; Linux runners have unzip.
  if (process.platform === 'linux') {
    execFileSync('unzip', ['-q', artifact, '-d', destination], { stdio: 'inherit' });
  } else {
    execFileSync('tar', ['-xf', artifact, '-C', destination], { stdio: 'inherit' });
  }
}

function markExecutable(packageDir, platform) {
  if (platform.os === 'win32') {
    return;
  }
  // Release zips are created on Windows and don't carry Unix file modes.
  for (const name of fs.readdirSync(packageDir)) {
    if (name === 'devproxy' || name === 'devproxy-beta' || name.endsWith('.sh')) {
      fs.chmodSync(path.join(packageDir, name), 0o755);
    }
  }
}

function writeJson(file, data) {
  fs.writeFileSync(file, JSON.stringify(data, null, 2) + '\n');
}

const commonFields = {
  homepage: wrapperTemplate.homepage,
  bugs: wrapperTemplate.bugs,
  license: wrapperTemplate.license,
};

fs.rmSync(outDir, { recursive: true, force: true });
fs.mkdirSync(outDir, { recursive: true });

const missing = [];
const optionalDependencies = {};
for (const platform of platforms) {
  const artifactName = `dev-proxy-${platform.rid}-v${version}`;
  const artifact = findArtifact(artifactsDir, artifactName);
  if (!artifact) {
    missing.push(artifactName);
    continue;
  }

  const packageName = `@devproxy/cli-${platform.os}-${platform.cpu}`;
  const packageDir = path.join(outDir, `cli-${platform.os}-${platform.cpu}`);
  extract(artifact, packageDir);

  const binary = ['devproxy', 'devproxy-beta']
    .map(name => name + (platform.os === 'win32' ? '.exe' : ''))
    .find(name => fs.existsSync(path.join(packageDir, name)));
  if (!binary) {
    console.error(`${artifact} doesn't contain the Dev Proxy executable`);
    process.exit(1);
  }
  markExecutable(packageDir, platform);

  writeJson(path.join(packageDir, 'package.json'), {
    name: packageName,
    version,
    description: `The ${platform.os}-${platform.cpu} binary for Dev Proxy (@devproxy/cli).`,
    ...commonFields,
    repository: { ...wrapperTemplate.repository, directory: 'npm' },
    os: [platform.os],
    cpu: [platform.cpu],
    // Yarn PnP must unpack the package so the binary can find its app folder.
    preferUnplugged: true,
  });
  fs.writeFileSync(
    path.join(packageDir, 'README.md'),
    `# ${packageName}\n\nThe ${platform.os}-${platform.cpu} build of [Dev Proxy](https://aka.ms/devproxy). ` +
    "Don't install this package directly. Install [`@devproxy/cli`](https://www.npmjs.com/package/@devproxy/cli) instead.\n");
  fs.copyFileSync(path.join(repoRoot, 'LICENSE'), path.join(packageDir, 'LICENSE'));

  optionalDependencies[packageName] = version;
  console.log(`Staged ${packageName}@${version} from ${path.basename(artifact)}`);
}

if (missing.length > 0) {
  console.error(`Missing release artifacts in ${artifactsDir}:\n  ${missing.join('\n  ')}`);
  process.exit(1);
}

const wrapperDir = path.join(outDir, 'cli');
fs.mkdirSync(wrapperDir);
for (const entry of wrapperTemplate.files) {
  fs.cpSync(path.join(npmDir, 'cli', entry), path.join(wrapperDir, entry), { recursive: true });
}
fs.chmodSync(path.join(wrapperDir, 'bin', 'devproxy.js'), 0o755);
fs.copyFileSync(path.join(npmDir, 'cli', 'README.md'), path.join(wrapperDir, 'README.md'));
fs.copyFileSync(path.join(repoRoot, 'LICENSE'), path.join(wrapperDir, 'LICENSE'));
const { scripts: _scripts, ...wrapperPackage } = wrapperTemplate;
writeJson(path.join(wrapperDir, 'package.json'), { ...wrapperPackage, version, optionalDependencies });
console.log(`Staged @devproxy/cli@${version}`);
