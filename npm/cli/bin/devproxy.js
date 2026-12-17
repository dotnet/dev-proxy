#!/usr/bin/env node
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

'use strict';

const { exitLike, resolveBinary, run } = require('../lib/shim');

const { binaryPath, error } = resolveBinary();
if (error) {
  console.error(error);
  process.exit(1);
}

run(binaryPath, process.argv.slice(2))
  .then(result => exitLike(result))
  .catch(err => {
    console.error(`Failed to start Dev Proxy (${binaryPath}): ${err.message}`);
    process.exit(1);
  });
