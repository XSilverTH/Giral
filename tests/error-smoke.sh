#!/usr/bin/env bash
set -Eeuo pipefail

if (( $# != 1 )); then
  echo "usage: bash tests/error-smoke.sh ERROR_TESTS_APPHOST" >&2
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
  export BROADWAY_DISPLAY=:20
  app_pid=
  broadway_pid=

  fail() {
    echo "error smoke: $*" >&2
    exit 1
  }
  cleanup_inner() {
    local status=$?
    trap - EXIT INT TERM
    if [[ -n ${app_pid:-} ]]; then
      kill -TERM "$app_pid" 2>/dev/null || true
      wait "$app_pid" 2>/dev/null || true
    fi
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

  gtk4-broadwayd -u "$work/http.sock" :20 >"$work/broadway.log" 2>&1 &
  broadway_pid=$!
  for _ in {1..100}; do
    kill -0 "$broadway_pid" 2>/dev/null || fail "Broadway exited"
    [[ -S "$work/broadway21.socket" ]] && break
    sleep .1
  done
  [[ -S "$work/broadway21.socket" ]] || fail "Broadway socket not ready"

  run_case() {
    local mode=$1
    shift
    timeout 20 "$app" "$mode" "$@" >"$work/$mode.out" 2>"$work/$mode.err" ||
      fail "$mode exited with non-zero status"
    grep -Fxq "$mode: ok" "$work/$mode.out" || fail "$mode missed ok marker"
  }

  status_of() {
    local label=$1
    shift
    if timeout 20 "$@" >"$work/$label.out" 2>"$work/$label.err"; then
      cmd_status=0
    else
      cmd_status=$?
    fi
  }

  run_case no-app-fallback
  run_case startup-sync
  run_case startup-async
  run_case startup-di
  run_case startup-cancel
  run_case command-local --boom
  run_case runtime-callbacks --run
  run_case teardown-errors --run

  # Remote command error with Continue policy: remote gets 1, primary stays alive!
  timeout 20 "$app" command-remote-continue --open >"$work/remote-cont.out" 2>"$work/remote-cont.err" &
  app_pid=$!
  for _ in {1..100}; do
    grep -Fxq "remote-host: ready" "$work/remote-cont.out" 2>/dev/null && break
    kill -0 "$app_pid" 2>/dev/null || fail "remote-cont primary exited early"
    sleep .1
  done
  grep -Fxq "remote-host: ready" "$work/remote-cont.out" || fail "remote-cont primary never became ready"

  status_of remote-boom "$app" command-remote-continue --boom
  [[ $cmd_status == 1 ]] || fail "remote --boom exited with $cmd_status, expected 1"
  status_of remote-alive "$app" command-remote-continue --alive
  [[ $cmd_status == 42 ]] || fail "primary did not stay alive after remote command failure (exit $cmd_status)"
  status_of remote-quit "$app" command-remote-continue --quit
  [[ $cmd_status == 0 ]] || fail "remote --quit exited with $cmd_status"
  wait "$app_pid" || fail "remote-cont primary exited with non-zero status"
  app_pid=
  grep -Fxq "remote-host: done" "$work/remote-cont.out" || fail "remote-cont primary missed done marker"

  # Remote command error with StopOnUnhandledErrors policy: remote gets 1, primary stops!
  timeout 20 "$app" command-remote-stop --open >"$work/remote-stop.out" 2>"$work/remote-stop.err" &
  app_pid=$!
  for _ in {1..100}; do
    grep -Fxq "remote-host: ready" "$work/remote-stop.out" 2>/dev/null && break
    kill -0 "$app_pid" 2>/dev/null || fail "remote-stop primary exited early"
    sleep .1
  done
  status_of remote-stop-boom "$app" command-remote-stop --boom
  [[ $cmd_status == 1 ]] || fail "remote-stop --boom exited with $cmd_status, expected 1"
  if wait "$app_pid"; then primary_status=0; else primary_status=$?; fi
  app_pid=
  [[ $primary_status == 1 ]] || fail "remote-stop primary exited with $primary_status, expected 1"
  grep -Fxq "remote-host: done" "$work/remote-stop.out" || fail "remote-stop primary missed done marker"

  echo "error smoke: ok"
' _ "$app" "$work"
