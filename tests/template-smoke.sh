#!/usr/bin/env bash
set -Eeuo pipefail


if (( $# != 1 )); then
  echo "usage: bash tests/template-smoke.sh PREPACKED_PACKAGE_DIRECTORY" >&2
  exit 2
fi
command -v dotnet >/dev/null || { echo "missing required command: dotnet" >&2; exit 2; }
packages=$(realpath -- "$1")
version=0.1.0-alpha.10
for id in Giral.Templates Giral Giral.Adwaita; do
  [[ -f "$packages/$id.$version.nupkg" ]] || { echo "missing $id.$version.nupkg in $packages" >&2; exit 1; }
done
work=$(mktemp -d "${TMPDIR:-/tmp}/giral template smoke.XXXXXX")
cache=$(mktemp -d "${TMPDIR:-/tmp}/giral-template-cache.XXXXXX")
chmod 700 "$work" "$cache"
cleanup() { local status=$?; trap - EXIT; rm -rf -- "$work" "$cache"; exit "$status"; }
trap cleanup EXIT
export NUGET_PACKAGES="$cache/packages" DOTNET_CLI_HOME="$cache/dotnet"
mkdir -p "$cache/packages" "$cache/dotnet"
dotnet new install "$packages/Giral.Templates.$version.nupkg"
for kind in giral-gtk giral-adwaita; do
  app="$work/$kind"
  dotnet new "$kind" -n SmokeApp -o "$app" --applicationId org.giral.Smoke
  dotnet new giral-view --name SmokeView --output "$app" --force
  [[ -s "$app/SmokeView.blp" && -s "$app/SmokeView.cs" ]]
  dotnet restore "$app/SmokeApp.csproj" --source "$packages" --source https://api.nuget.org/v3/index.json
  dotnet build "$app/SmokeApp.csproj" -c Release --no-restore
done

echo 'templates: smoke ok'
