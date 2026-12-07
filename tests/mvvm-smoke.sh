#!/usr/bin/env bash
set -Eeuo pipefail

if (( $# != 1 )); then
  echo "usage: bash tests/mvvm-smoke.sh MVVM_TESTS_APPHOST" >&2
  exit 2
fi
app=$(realpath -- "${1:?}")
if [[ ! -x $app ]]; then
  echo "apphost is not executable: $app" >&2
  exit 2
fi
for tool in dbus-run-session gtk4-broadwayd timeout; do
  command -v "$tool" >/dev/null || { echo "missing required command: $tool" >&2; exit 2; }
done

work=$(mktemp -d)
chmod 700 "$work"
cleanup() {
  local status=$?
  trap - EXIT INT TERM
  rm -rf -- "$work"
  exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

dbus-run-session -- bash -Eeuo pipefail -c '
  app=$1 work=$2
  export XDG_RUNTIME_DIR=$work
  export GTK_A11Y=none GDK_BACKEND=broadway G_DEBUG=fatal-criticals
  export BROADWAY_DISPLAY=:22
  broadway_pid=

  fail() {
    echo "mvvm smoke: $*" >&2
    exit 1
  }
  cleanup_inner() {
    local status=$?
    trap - EXIT INT TERM
    if [[ -n ${broadway_pid:-} ]]; then
      kill "$broadway_pid" 2>/dev/null || true
      wait "$broadway_pid" 2>/dev/null || true
    fi
    if (( status != 0 )); then
      for f in "$work"/*.log "$work"/*.out "$work"/*.err; do
        [[ -f $f ]] && { echo "--- $f" >&2; cat "$f" >&2; }
      done
    fi
    exit "$status"
  }
  trap cleanup_inner EXIT

  gtk4-broadwayd -u "$work/http.sock" :22 >"$work/broadway.log" 2>&1 &
  broadway_pid=$!
  socket=$work/broadway23.socket
  ready=false
  for _ in {1..100}; do
    kill -0 "$broadway_pid" 2>/dev/null || fail "Broadway server exited"
    if [[ -S $socket ]]; then ready=true; break; fi
    sleep .1
  done
  [[ $ready == true ]] || fail "Broadway socket did not become ready: $socket"

  if timeout 20 "$app" --smoke >"$work/mvvm.out" 2>"$work/mvvm.err"; then
    status=0
  else
    status=$?
  fi
  [[ $status == 0 ]] || fail "mvvm --smoke exit status was $status, expected 0"
  grep -Fxq "mvvm: smoke ok" "$work/mvvm.out" || fail "mvvm --smoke missed mvvm: smoke ok"
  echo "mvvm smoke: ok"
' _ "$app" "$work"
