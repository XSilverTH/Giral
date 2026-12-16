#!/usr/bin/env bash
set -Eeuo pipefail

root=$(git rev-parse --show-toplevel)
if (( $# > 1 )); then
  echo "usage: bash tests/package-smoke.sh [PREPACKED_PACKAGE_DIRECTORY]" >&2
  exit 2
fi
for tool in dotnet dbus-run-session gtk4-broadwayd timeout; do
  command -v "$tool" >/dev/null || { echo "missing required command: $tool" >&2; exit 2; }
done

version=${GiralTestPackageVersion:-0.1.0-alpha.10}
work=$(mktemp -d "${TMPDIR:-/tmp}/giral package smoke.XXXXXX")
nuget_cache=$(mktemp -d "${TMPDIR:-/tmp}/giral-nuget-cache.XXXXXX")
chmod 700 "$work" "$nuget_cache"
cleanup() {
  local status=$?
  trap - EXIT INT TERM
  rm -rf -- "$work" "$nuget_cache"
  exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
feed="$work/feed"
mkdir -p -- "$feed"
if (( $# == 1 )); then
  packages=$(realpath -- "$1")
else
  packages=$feed
  dotnet pack "$root/src/Giral/Giral.csproj" -c Release -o "$feed" -p:PackageVersion="$version"
  dotnet pack "$root/src/Giral.Adwaita/Giral.Adwaita.csproj" -c Release -o "$feed" -p:PackageVersion="$version"
fi
if [[ $packages != "$feed" ]]; then
  cp -- "$packages"/*.nupkg "$feed/"
fi
for id in Giral Giral.Adwaita; do
  if [[ ! -f "$feed/$id.$version.nupkg" && ! -f "$feed/${id,,}.$version.nupkg" ]]; then
    echo "expected $id version $version in package feed: $feed" >&2
    exit 1
  fi
done

fixture="$root/tests/fixtures/package-consumer"
consumer="$work/external consumer"
mkdir -p -- "$consumer"
cp -R -- "$fixture"/. "$consumer/"
mkdir -p -- "$consumer/feed"
cp -- "$feed"/*.nupkg "$consumer/feed/"
# Each verification gets isolated intermediates, outputs, and a fresh NuGet cache.
# Note: ILCompiler's clang linker invocation does not quote spaces in NUGET_PACKAGES, while consumer paths keep spaces.
export NUGET_PACKAGES="$nuget_cache"
run_variant() {
  local name=$1 rid=$2
  local output="$work/$name"
  dotnet publish "$consumer/App/App.csproj" -c Release -r "$rid" --self-contained true \
    -o "$output" -p:GiralTestPackageVersion="$version" -p:PublishAot="$([[ $name == aot ]] && echo true || echo false)"
  run_consumer "$output/App"
}
run_consumer() {
  local app=$1 log="$work/runtime.log"
  dbus-run-session -- bash -Eeuo pipefail -c '
    work=$1 app=$2
    export XDG_RUNTIME_DIR="$work" GTK_A11Y=none GDK_BACKEND=broadway G_DEBUG=fatal-criticals BROADWAY_DISPLAY=:20
    app_pid= broadway_pid=
    cleanup_inner() {
      local status=$?
      trap - EXIT INT TERM
      if [[ -n ${app_pid:-} ]]; then kill -TERM "$app_pid" 2>/dev/null || true; wait "$app_pid" 2>/dev/null || true; fi
      if [[ -n ${broadway_pid:-} ]]; then kill "$broadway_pid" 2>/dev/null || true; wait "$broadway_pid" 2>/dev/null || true; fi
      if (( status )); then for f in "$work"/runtime.log "$work"/runtime.err "$work"/broadway.log; do [[ -f $f ]] && { echo "--- $f" >&2; cat "$f" >&2; }; done; fi
      exit "$status"
    }
    trap cleanup_inner EXIT
    trap "exit 130" INT
    trap "exit 143" TERM
    rm -f "$work/http.sock" "$work/broadway21.socket"
    gtk4-broadwayd -u "$work/http.sock" :20 >"$work/broadway.log" 2>&1 & broadway_pid=$!
    for _ in {1..100}; do
      [[ -S "$work/broadway21.socket" ]] && break
      kill -0 "$broadway_pid" || exit 1
      sleep .1
    done
    [[ -S "$work/broadway21.socket" ]] || { echo "Broadway socket did not start" >&2; exit 1; }
    timeout --signal=TERM --kill-after=2 15 "$app" --smoke >"$work/runtime.log" 2>"$work/runtime.err" & app_pid=$!
    wait "$app_pid"
    app_pid=
    grep -Fxq "package: ok" "$work/runtime.log" && exit 0
    echo "consumer did not report success" >&2
    exit 1
  ' _ "$work" "$app"
  grep -Fxq 'package: ok' "$log"
}
run_variant jit linux-x64
run_variant aot linux-x64
echo 'package: smoke ok'
