#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

# Writes the recipe files from the code blocks in
# skills/dev-proxy/references/agent-environments.md to a folder, so the tests
# run exactly what the docs tell users to copy. A code block is extracted when
# the line before it is <!-- test-file: <relative path> -->.
#
# Usage: extract-recipes.sh <output folder>

set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
docs="$here/../../skills/dev-proxy/references/agent-environments.md"
out=${1:?Usage: extract-recipes.sh <output folder>}

mkdir -p "$out"
awk -v out="$out" '
  match($0, /^<!-- test-file: [^ ]+ -->$/) {
    file = out "/" substr($0, 17, length($0) - 20)
    expect_fence = 1
    next
  }
  expect_fence {
    if ($0 !~ /^```/) {
      print "test-file comment must be followed by a code block: " file > "/dev/stderr"
      exit 1
    }
    expect_fence = 0
    in_block = 1
    dir = file
    sub(/\/[^\/]*$/, "", dir)
    system("mkdir -p \"" dir "\"")
    printf "" > file
    count++
    next
  }
  in_block && /^```$/ {
    close(file)
    in_block = 0
    next
  }
  in_block { print > file }
  END {
    if (in_block || expect_fence) {
      print "Unterminated code block: " file > "/dev/stderr"
      exit 1
    }
    if (count == 0) {
      print "No test-file code blocks found" > "/dev/stderr"
      exit 1
    }
  }
' "$docs"

for required in \
  .devproxy/agent-check/devproxyrc.json \
  .devproxy/agent-check/mocks.json \
  verify.sh \
  copilot/copilot-setup-steps.yml \
  codex/setup.sh \
  claude-code/setup.sh \
  devcontainer/.devcontainer/devcontainer.json; do
  if [[ ! -s "$out/$required" ]]; then
    echo "Missing recipe file: $required" >&2
    exit 1
  fi
done
