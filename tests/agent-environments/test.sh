#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

# Tests an agent environment recipe from
# skills/dev-proxy/references/agent-environments.md in a Linux container:
#
# 1. Runs the recipe's setup with network access.
# 2. Disconnects the container from the network, so the real API and the
#    package registry are unreachable, like an agent sandbox with restricted
#    network access.
# 3. Runs the docs' verification check, which sends a request through Dev Proxy to a mock.
# 4. Checks that nothing changed machine-wide (trust store, system proxy) and
#    that Dev Proxy stopped.
#
# Usage: test.sh <codex|claude-code|devcontainer>
#
# DEVPROXY_DIR (optional): a linux-x64 Dev Proxy build that replaces the
# installed one for step 3, to test a Dev Proxy version that isn't published.

set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
recipe=${1:?Usage: test.sh <codex|claude-code|devcontainer>}
container=""
recipes=$(mktemp -d)

cleanup() {
  if [[ -n "$container" ]]; then
    docker rm -f "$container" >/dev/null 2>&1 || true
  fi
  rm -rf "$recipes"
}
trap cleanup EXIT

"$here/extract-recipes.sh" "$recipes"

in_container() {
  docker exec -u "$user" -w "$workdir" "$container" bash -lc "$1"
}

case "$recipe" in
  codex)
    # Reference image for Codex cloud environments. Not identical to the hosted
    # image, but it has the same OS, runtimes and setup conventions.
    # The image's entrypoint configures the runtimes, then runs bash --login
    # with the container's arguments.
    container=$(docker run -d -e CODEX_ENV_NODE_VERSION=22 ghcr.io/openai/codex-universal:latest -c "touch /tmp/ready && sleep infinity")
    user=root
    for _ in $(seq 120); do
      docker exec "$container" test -f /tmp/ready 2>/dev/null && break
      sleep 1
    done
    docker exec "$container" test -f /tmp/ready
    ;;
  claude-code)
    # Claude Code cloud environments run Ubuntu 24.04 with Node.js preinstalled
    # and run the setup script as root.
    container=$(docker run -d ubuntu:24.04 sleep infinity)
    user=root
    docker exec "$container" bash -c "apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends ca-certificates curl nodejs npm >/dev/null"
    ;;
  devcontainer)
    # Builds the example dev container, including the published Dev Proxy Feature.
    up=$(npx -y @devcontainers/cli up --workspace-folder "$recipes/devcontainer" --remove-existing-container)
    container=$(jq -r .containerId <<<"$up")
    user=$(jq -r .remoteUser <<<"$up")
    ;;
  *)
    echo "Unknown recipe: $recipe" >&2
    exit 2
    ;;
esac

workdir=/tmp/agent-check
docker exec "$container" bash -c "mkdir -p $workdir"
docker cp "$recipes/.devproxy" "$container:$workdir/"
docker cp "$recipes/verify.sh" "$container:$workdir/"
docker exec "$container" bash -c "chown -R $user $workdir"

if [[ "$recipe" == devcontainer ]]; then
  # The Feature trusts its certificate when the container is created, before
  # the baseline below, so check that trustCertificate: false prevented it
  if docker exec "$container" test -e /usr/local/share/ca-certificates/devproxy-ca.crt; then
    echo "The Feature trusted the Dev Proxy certificate" >&2
    exit 1
  fi
fi

machine_state='sha256sum /etc/ssl/certs/ca-certificates.crt; ls /usr/local/share/ca-certificates; cat /etc/environment 2>/dev/null; ls /etc/profile.d'
baseline=$(docker exec "$container" bash -c "$machine_state")

if [[ "$recipe" != devcontainer ]]; then
  echo "::group::Setup ($recipe)"
  docker cp "$recipes/$recipe/setup.sh" "$container:/tmp/setup.sh"
  in_container "bash -e /tmp/setup.sh"
  echo "::endgroup::"
fi

in_container "devproxy --version"

for network in $(docker inspect -f '{{range $name, $_ := .NetworkSettings.Networks}}{{$name}} {{end}}' "$container"); do
  docker network disconnect "$network" "$container"
done
if in_container "curl -sS -m 5 -o /dev/null https://registry.npmjs.org/" 2>/dev/null; then
  echo "The container still has network access" >&2
  exit 1
fi

if [[ -n "${DEVPROXY_DIR:-}" ]]; then
  docker cp "$DEVPROXY_DIR" "$container:/opt/devproxy-under-test"
  docker exec "$container" bash -c "chmod -R a+rX /opt/devproxy-under-test"
  use_build='export PATH=/opt/devproxy-under-test:$PATH'
else
  use_build=':'
fi

echo "::group::Verify ($recipe)"
output=$(in_container "$use_build; bash verify.sh")
echo "$output"
echo "::endgroup::"
if [[ "$output" != *"Dev Proxy is ready"* ]]; then
  echo "Verification failed" >&2
  exit 1
fi

if [[ "$(docker exec "$container" bash -c "$machine_state")" != "$baseline" ]]; then
  echo "Machine-wide state changed" >&2
  exit 1
fi

# Unreadable or vanished /proc entries are skipped, so they can't end the scan
processes=$(docker exec "$container" bash -c 'for p in /proc/[0-9]*; do readlink "$p/exe" 2>/dev/null || true; done')
if [[ -z "$processes" ]]; then
  echo "Couldn't list the container's processes" >&2
  exit 1
fi
if [[ "$processes" == *devproxy* ]]; then
  echo "Dev Proxy is still running" >&2
  exit 1
fi

echo "$recipe: passed"
