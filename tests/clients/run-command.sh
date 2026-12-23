#!/usr/bin/env bash
# Runs real HTTP clients with `devproxy run -- <client> <url>` and checks that each client
# gets its own mocked response, so its traffic went through Dev Proxy without extra setup.
# Also checks the no-traffic verdict (exit code 4) and that the command's exit code wins.
#
# Usage: tests/clients/run-command.sh [client...]
#        (default: curl node-fetch python-requests python-httpx go-net-http;
#        curl-system32, Windows' own curl, runs only when requested)
# Env:   DEVPROXY  path to the devproxy executable (default: devproxy on PATH)
#        PYTHON    Python interpreter with requirements.txt installed (default: python3)
#
# The harness doesn't set proxy or certificate variables for the clients: it removes
# inherited ones, so only `devproxy run` can route the clients through Dev Proxy.
# Dev Proxy runs with an isolated HOME/XDG_CONFIG_HOME and a private root certificate
# path, and never touches the OS trust store or the system proxy. No external network
# access is needed: api.contoso.com is answered by Dev Proxy's mocks, and unmocked
# requests are blocked.
#
# Runs on Linux, macOS and Windows (Git Bash), including macOS's bash 3.2. The leaf
# certificate cache is isolated too, because Dev Proxy purges it when it creates a new
# root certificate: on macOS it's resolved through CFFIXED_USER_HOME, and on Windows it
# lives next to the executable, so the tests run a private copy of Dev Proxy.
set -euo pipefail

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
dir="$here/run-command"
config="$dir/devproxyrc.json"
devproxy=$(command -v "${DEVPROXY:-devproxy}") || { echo "devproxy not found: ${DEVPROXY:-devproxy}" >&2; exit 1; }
python=${PYTHON:-python3}
clients=("$@")
[[ ${#clients[@]} -gt 0 ]] || clients=(curl node-fetch python-requests python-httpx go-net-http)

is_windows() { [[ $OSTYPE == msys* || $OSTYPE == cygwin* ]]; }

# Converts a path to the form that native Windows programs accept.
native_path() { if is_windows; then cygpath -m "$1"; else echo "$1"; fi; }

work=$(mktemp -d)
proxy_home="$work/home"
mkdir -p "$proxy_home/.config"
cert_path=$(native_path "$proxy_home/.config/dev-proxy/rootCert.pfx")
if is_windows; then
  # Skip certificates that other runs of the shared build created
  (cd "$(dirname "$devproxy")" && find . -type f ! -path './crts/*' ! -name rootCert.pfx) |
    while IFS= read -r file; do
      mkdir -p "$work/host/$(dirname "$file")"
      cp "$(dirname "$devproxy")/$file" "$work/host/$file"
    done
  devproxy="$work/host/$(basename "$devproxy")"
elif [[ $OSTYPE == darwin* ]]; then
  mkdir -p "$proxy_home/Library/Application Support"
fi

# Removes inherited proxy and certificate variables, so a client can only reach the mocks
# through the variables that `devproxy run` sets. DEV_PROXY_CERT_PATH is set explicitly so
# an inherited value can't point at a real root certificate, and DEV_PROXY_API_TOKEN is
# cleared so the instance generates a disposable token. CURL_HOME is removed unless a
# check sets user_curl_home to give the command its own curl config.
user_curl_home=""
devproxy_run() {
  local -a timeout_cmd=() extra_env=()
  command -v timeout >/dev/null && timeout_cmd=(timeout 120)
  if [[ -n $user_curl_home ]]; then
    extra_env=(CURL_HOME="$(native_path "$user_curl_home")")
  fi
  env -u HTTP_PROXY -u HTTPS_PROXY -u http_proxy -u https_proxy -u ALL_PROXY -u all_proxy \
    -u NO_PROXY -u no_proxy -u NODE_EXTRA_CA_CERTS -u NODE_USE_ENV_PROXY \
    -u SSL_CERT_FILE -u SSL_CERT_DIR -u REQUESTS_CA_BUNDLE -u CURL_CA_BUNDLE \
    -u DEV_PROXY_API_TOKEN -u CURL_HOME \
    HOME="$proxy_home" CFFIXED_USER_HOME="$proxy_home" XDG_CONFIG_HOME="$proxy_home/.config" \
    ${extra_env[@]+"${extra_env[@]}"} \
    DEV_PROXY_CERT_PATH="$cert_path" \
    ${timeout_cmd[@]+"${timeout_cmd[@]}"} "$devproxy" run -c "$(native_path "$config")" -- "$@"
}

# PIDs of processes started with this run's isolated config dir (Linux only).
isolated_pids() {
  [[ -d /proc/self ]] || return 0
  local environ pid
  for environ in /proc/[0-9]*/environ; do
    pid=${environ#/proc/}
    pid=${pid%/environ}
    # Silence stderr before the input redirect: other users' environ files are unreadable.
    # grep reads all input (no -q), so tr can't get SIGPIPE and fail the pipeline under pipefail.
    tr '\0' '\n' 2>/dev/null <"$environ" | grep -xF "XDG_CONFIG_HOME=$proxy_home/.config" >/dev/null && echo "$pid"
  done
  return 0
}

# Whether the process with this PID is running. On Windows, the PID is a Windows PID.
pid_alive() {
  if is_windows; then
    MSYS2_ARG_CONV_EXCL='*' tasklist /FI "PID eq $1" /NH 2>/dev/null | grep -wF -- "$1" >/dev/null
  else
    kill -0 "$1" 2>/dev/null
  fi
}

# The command's PID, from the line that `devproxy run` logs when it starts the command.
command_pid() {
  sed -n "s/^.*Running '.*' (PID \([0-9]*\)) through Dev Proxy.*$/\1/p" "$1" | head -n1
}

cleanup() {
  local code=$? leftover
  leftover=$(isolated_pids)
  if [[ -n $leftover ]]; then
    kill $leftover 2>/dev/null || true
    sleep 1
    leftover=$(isolated_pids)
    [[ -n $leftover ]] && kill -9 $leftover 2>/dev/null || true
  fi
  rm -rf "$work"
  exit "$code"
}
trap cleanup EXIT

set_client_command() {
  case $1 in
    # On Windows, curl in Git Bash is Git for Windows' curl
    curl) command=("$(native_path "$(command -v curl)")" -sS --fail --max-time 30) ;;
    curl-system32)
      is_windows || { echo "curl-system32 runs only on Windows" >&2; return 1; }
      command=("$(cygpath -m "${SYSTEMROOT:-C:\\Windows}")/System32/curl.exe" -sS --fail --max-time 30) ;;
    node-fetch) command=(node "$(native_path "$dir/node-fetch.mjs")") ;;
    python-requests) command=("$python" "$(native_path "$dir/python-requests.py")") ;;
    python-httpx) command=("$python" "$(native_path "$dir/python-httpx.py")") ;;
    go-net-http) command=("$(native_path "$work/go-net-http")") ;;
    *) echo "Unknown client: $1" >&2; return 1 ;;
  esac
}

results="$work/results.tsv"
: >"$results"
result() { printf '%s\t%s\t%s\n' "$1" "$2" "$3" >>"$results"; }

# Runs one check. Args: name, expected exit code, expected stdout (or empty to skip),
# expected stderr substring (or empty to skip), command...
check() {
  local name=$1 expected_code=$2 expected_stdout=$3 expected_stderr=$4 code stdout pid detail=""
  shift 4
  echo "::group::$name"
  set +e
  devproxy_run "$@" >"$work/$name.out" 2>"$work/$name.err"
  code=$?
  set -e
  cat "$work/$name.err"
  echo "::endgroup::"
  stdout=$(cat "$work/$name.out")
  pid=$(command_pid "$work/$name.err")
  if [[ $code -ne $expected_code ]]; then
    detail="exit code $code, expected $expected_code"
  elif [[ -n $expected_stdout && $stdout != "$expected_stdout" ]]; then
    detail="stdout '${stdout:0:200}', expected '$expected_stdout'"
  elif [[ -n $expected_stderr ]] && ! grep -qF "$expected_stderr" "$work/$name.err"; then
    detail="stderr doesn't contain '$expected_stderr'"
  elif [[ -z $pid ]]; then
    detail="stderr doesn't contain the command's PID"
  elif pid_alive "$pid"; then
    detail="the command (PID $pid) is still running"
  elif [[ -n $(isolated_pids) ]]; then
    detail="processes left running: $(isolated_pids | tr '\n' ' ')"
  fi
  if [[ -z $detail ]]; then
    result "$name" PASS ""
  else
    result "$name" FAIL "$detail"
  fi
}

if [[ " ${clients[*]} " == *" go-net-http "* ]]; then
  echo "Building the Go client..."
  go build -o "$work/go-net-http" "$dir/go-net-http.go"
fi

command=()
for client in "${clients[@]}"; do
  set_client_command "$client"
  if [[ $client == curl* ]]; then
    echo "$client: $("${command[0]}" --version | sed -n 1p)"
  fi
  check "$client" 0 "Mocked by Dev Proxy for $client" "" \
    "${command[@]}" "https://api.contoso.com/devproxy-run/$client"
  if [[ $client == curl* ]]; then
    # The command's own curl config is kept: curl gets the URL only from it.
    mkdir -p "$work/curl-home"
    printf 'url = "https://api.contoso.com/devproxy-run/%s-curlrc"\n' "$client" >"$work/curl-home/.curlrc"
    user_curl_home="$work/curl-home"
    check "$client-curlrc" 0 "Mocked by Dev Proxy for $client-curlrc" "" "${command[@]}"
    user_curl_home=""
  fi
done

check no-traffic 4 "" "Likely causes:" node -e ""
check command-exit-code 7 "" "" node -e "process.exit(7)"

summary="$work/summary.md"
{
  echo "## devproxy run client tests"
  echo
  echo "| Check | Result | Detail |"
  echo "|---|---|---|"
  awk -F'\t' '{gsub(/\|/, "\\|", $3); printf "| %s | %s | %s |\n", $1, ($2 == "PASS" ? "✅" : "❌"), $3}' "$results"
} >"$summary"

cat "$summary"
[[ -n ${GITHUB_STEP_SUMMARY:-} ]] && cat "$summary" >>"$GITHUB_STEP_SUMMARY"

if awk -F'\t' '$2=="FAIL"' "$results" | grep -q .; then
  echo "devproxy run client tests failed." >&2
  exit 1
fi
