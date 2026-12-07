#!/usr/bin/env bash
set -Eeuo pipefail

if (( $# < 1 || $# > 2 )); then
  echo "usage: bash tests/hosting-smoke.sh APPHOST [GTK_APPHOST]" >&2
  exit 2
fi
app=$(realpath -- "${1:?}")
gtk_app=
if (( $# == 2 )); then gtk_app=$(realpath -- "$2"); fi
for path in "$app" ${gtk_app:+"$gtk_app"}; do
  if [[ ! -x $path ]]; then
    echo "apphost is not executable: $path" >&2
    exit 2
  fi
done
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

if dbus-run-session -- bash -Eeuo pipefail -c '
  app=$1 gtk_app=$2 work=$3
  export XDG_RUNTIME_DIR=$work
  export GTK_A11Y=none GDK_BACKEND=broadway G_DEBUG=fatal-criticals
  export BROADWAY_DISPLAY=:20
  app_pid=
  broadway_pid=

  fail() {
    echo "hosting smoke: $*" >&2
    exit 1
  }
  cleanup_inner() {
    local status=$?
    trap - EXIT INT TERM
    if [[ -n ${app_pid:-} ]]; then
      kill -TERM "$app_pid" 2>/dev/null || true
      for _ in {1..30}; do
        kill -0 "$app_pid" 2>/dev/null || break
        sleep .1
      done
      kill -KILL "$app_pid" 2>/dev/null || true
      wait "$app_pid" 2>/dev/null || true
    fi
    if [[ -n ${broadway_pid:-} ]]; then
      kill "$broadway_pid" 2>/dev/null || true
      wait "$broadway_pid" 2>/dev/null || true
    fi
    if (( status != 0 )); then
      for f in "$work"/*.log "$work"/*.err "$work"/*.out; do
        [[ -f $f ]] && { echo "--- $f" >&2; cat "$f" >&2; }
      done
    fi
    exit "$status"
  }
  trap cleanup_inner EXIT
  trap "exit 130" INT
  trap "exit 143" TERM
  status_of() {
    local label=$1
    shift
    if timeout 20 "$@" >"$work/$label.out" 2>"$work/$label.err"; then
      status=0
    else
      status=$?
    fi
  }
  wait_log() {
    local expression=$1 file=$2 description=$3
    for _ in {1..100}; do
      grep -Eq "$expression" "$file" 2>/dev/null && return 0
      if [[ -n ${app_pid:-} ]] && ! kill -0 "$app_pid" 2>/dev/null; then
        fail "application exited before $description"
      fi
      sleep .1
    done
    fail "timed out waiting for $description"
  }
  count_windows() { grep -c "^window: opened$" "$work/app.log" || true; }

  gtk4-broadwayd -u "$work/http.sock" :20 >"$work/broadway.log" 2>&1 &
  broadway_pid=$!
  socket=$work/broadway21.socket
  ready=false
  for _ in {1..100}; do
    kill -0 "$broadway_pid" 2>/dev/null || fail "Broadway server exited"
    if [[ -S $socket ]]; then ready=true; break; fi
    sleep .1
  done
  [[ $ready == true ]] || fail "Broadway socket did not become ready: $socket"

  status_of cold-ping "$app" --ping
  [[ $status == 23 ]] || fail "cold --ping exit status was $status, expected 23"
  status_of cold-invalid "$app" --unknown-option
  [[ $status == 2 ]] || fail "cold invalid-argument exit status was $status, expected 2"
  status_of cold-smoke "$app" --smoke
  [[ $status == 0 ]] || fail "cold --smoke exit status was $status, expected 0"
  grep -Fxq "smoke: ui-dispatch" "$work/cold-smoke.out" || fail "cold --smoke missed ui-dispatch"
  grep -Fxq "signal: close-request" "$work/cold-smoke.out" || fail "cold --smoke skipped the returning GTK signal"
  grep -Fxq "smoke: async-disposed" "$work/cold-smoke.out" || fail "cold --smoke missed async-disposed"
  awk "/^gallery: startup ready\$/ { start=NR } /^window: opened\$/ { opened=NR } /^smoke: async-disposed\$/ { window_closed=NR } /^gallery: shutdown complete\$/ { stopped=NR } END { exit !(start && start < opened && opened < window_closed && window_closed < stopped) }" "$work/cold-smoke.out" ||
    fail "async application startup/window/shutdown ordering was incorrect"

  status_of quit-retiring "$app" --quit-while-retiring
  [[ $status == 0 ]] || fail "quit-while-retiring exit status was $status, expected 0"
  awk "/^retiring: started\$/ { started=NR } /^retiring: stop requested\$/ { stop_req=NR } /^retiring: resource used\$/ { used=NR } /^retiring: resource released\$/ { released=NR } /^smoke: async-disposed\$/ { window_closed=NR } /^gallery: shutdown complete\$/ { stopped=NR } END { exit !(started && started < stop_req && stop_req < used && used < released && released < window_closed && window_closed < stopped) }" "$work/quit-retiring.out" ||
    fail "application quit while views were retiring did not preserve supervised cleanup ordering"

  if [[ -n $gtk_app ]]; then
    status_of gtk-smoke "$gtk_app" --smoke
    [[ $status == 0 ]] || fail "GTK-only --smoke exit status was $status, expected 0"
    grep -Fxq "gtk: smoke ok" "$work/gtk-smoke.out" || fail "GTK-only --smoke missed gtk: smoke ok"
  fi

  timeout --signal=TERM --kill-after=2 60 "$app" >"$work/app.log" 2>&1 &
  app_pid=$!
  wait_log "^window: opened$" "$work/app.log" "initial window"

  status_of forward-default "$app"
  [[ $status == 0 ]] || fail "forwarded default exit status was $status, expected 0"
  [[ $(count_windows) == 1 ]] || fail "forwarded default opened an extra window"
  status_of forward-ping "$app" --ping
  [[ $status == 23 ]] || fail "forwarded --ping exit status was $status, expected 23"
  status_of forward-invalid "$app" --unknown-option
  [[ $status == 2 ]] || fail "forwarded invalid-argument exit status was $status, expected 2"
  status_of new-window "$app" --new-window
  [[ $status == 0 ]] || fail "forwarded --new-window exit status was $status, expected 0"
  for _ in {1..100}; do [[ $(count_windows) == 2 ]] && break; sleep .1; done
  [[ $(count_windows) == 2 ]] || fail "--new-window did not create exactly two windows"

  status_of quit "$app" --quit
  [[ $status == 0 ]] || fail "forwarded --quit exit status was $status, expected 0"
  if wait "$app_pid"; then status=0; else status=$?; fi
  app_pid=
  [[ $status == 0 ]] || fail "primary application exit status was $status, expected 0"
  [[ $(grep -cFx "smoke: async-disposed" "$work/app.log" || true) == 2 ]] ||
    fail "shutdown did not dispose both window scopes"
  [[ $(grep -cFx "gallery: startup ready" "$work/app.log" || true) == 1 ]] ||
    fail "a forwarded invocation initialized the primary host more than once"
  [[ $(grep -cFx "gallery: shutdown complete" "$work/app.log" || true) == 1 ]] ||
    fail "the primary host did not complete async shutdown exactly once"
  echo "hosting smoke: ok"
' _ "$app" "$gtk_app" "$work"; then
  :
else
  status=$?
  exit "$status"
fi
