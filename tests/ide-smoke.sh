#!/usr/bin/env bash
set -Eeuo pipefail

root=$(git rev-parse --show-toplevel)
for tool in dotnet python3 grep mktemp diff; do
  command -v "$tool" >/dev/null || { echo "missing required command: $tool" >&2; exit 2; }
done

work=$(mktemp -d "${TMPDIR:-/tmp}/giral-ide-smoke.XXXXXX")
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

repo="$work/repo"
mkdir -p -- "$repo"
(
  cd "$root"
  tar --exclude='.git' --exclude='*/bin' --exclude='*/obj' --exclude='bin' --exclude='obj' -cf - .
) | (
  cd "$repo"
  tar -xf -
)

# Check DTB behavior before any full app build has ever run.
dotnet restore "$repo/Giral.slnx" >/dev/null
dotnet restore "$repo/tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj" >/dev/null
dotnet restore "$repo/tests/Giral.IdeTests/Giral.IdeTests.csproj" >/dev/null
dotnet build "$repo/src/Giral.Build/Giral.Build.csproj" --no-restore >/dev/null
dotnet build "$repo/src/Giral.Generator/Giral.Generator.csproj" --no-restore >/dev/null

inspect_dtb() {
  local proj=$1
  local snapshot=$2
  local json_out="$work/dtb-raw.json"
  dotnet msbuild "$proj" -nologo -t:CoreCompile \
    -p:DesignTimeBuild=true \
    -p:SkipCompilerExecution=true \
    -p:BuildProjectReferences=false \
    -p:GiralBlueprintCompiler=/nonexistent/blueprint-compiler \
    -p:GiralResourceCompiler=/nonexistent/glib-compile-resources \
    -p:GiralGirCompiler=/nonexistent/g-ir-compiler \
    -p:GiralMsgfmtCompiler=/nonexistent/msgfmt \
    -getItem:Compile \
    -getItem:AdditionalFiles \
    >"$json_out"

  python3 - "$json_out" "$snapshot" <<'PY'
import json
import sys

with open(sys.argv[1], 'r', encoding='utf-8') as f:
    raw = f.read()

start = raw.find('{')
if start < 0:
    raise SystemExit(f"Expected JSON output from dotnet msbuild -getItem, got:\n{raw}")

data = json.loads(raw[start:])
items = data.get("Items", {})

forbidden_fragments = (
    "/giral/",
    "/giral-native/",
    "\\giral\\",
    "\\giral-native\\",
    ".giral.xml",
    "Catalog.giral.po",
    "NativeModels.g.cs",
    "TemplateFactories.g.cs",
    "ViewHosts.g.cs",
    "BlueprintInventory.g.cs",
)

def normalize(path: str) -> str:
    return path.replace("\\", "/")

lines = []
for compile_item in items.get("Compile", []):
    fp = normalize(compile_item.get("FullPath", ""))
    ident = normalize(compile_item.get("Identity", ""))
    for bad in forbidden_fragments:
        if bad in fp or bad in ident:
            raise SystemExit(f"Forbidden obj artifact in design-time Compile: {fp} ({ident})")
    lines.append(f"Compile\t{ident}\t{fp}")

for add_item in items.get("AdditionalFiles", []):
    fp = normalize(add_item.get("FullPath", ""))
    ident = normalize(add_item.get("Identity", ""))
    kind = add_item.get("GiralSourceKind", "")
    logical = normalize(add_item.get("GiralLogicalPath", ""))
    link = normalize(add_item.get("Link", ""))
    for bad in forbidden_fragments:
        if bad in fp or bad in ident:
            raise SystemExit(f"Forbidden obj artifact in design-time AdditionalFiles: {fp} ({ident})")
    lines.append(f"AdditionalFiles\t{ident}\t{fp}\tkind={kind}\tlogical={logical}\tlink={link}")

lines.sort()
with open(sys.argv[2], 'w', encoding='utf-8') as out:
    out.write("\n".join(lines) + "\n")
PY
}

projects=(
  "samples/Giral.Hello/Giral.Hello.csproj"
  "samples/Giral.Controls/Giral.Controls.csproj"
  "samples/Giral.Gallery/Giral.Gallery.csproj"
  "tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj"
)

mkdir -p "$work/snapshots"
for i in "${!projects[@]}"; do
  proj="$repo/${projects[$i]}"
  snap="$work/snapshots/before_$i.txt"
  inspect_dtb "$proj" "$snap"
  grep -q $'^AdditionalFiles\t.*\.blp\t.*\tkind=Blueprint\t' "$snap" || {
    echo "Expected live .blp in AdditionalFiles before build for ${projects[$i]}" >&2
    cat "$snap" >&2
    exit 1
  }
done

grep -q $'^AdditionalFiles\tLocales/en\.po\t.*\tkind=Localization\t' "$work/snapshots/before_2.txt"
grep -q $'^AdditionalFiles\tLocales/ja\.po\t.*\tkind=Localization\t' "$work/snapshots/before_2.txt"
grep -q $'^AdditionalFiles\tLocales/en\.po\t.*\tkind=Localization\t' "$work/snapshots/before_3.txt"

# Full build should not change DTB items compared to pre-build state.
dotnet build "$repo/Giral.slnx" --no-restore >/dev/null
dotnet build "$repo/tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj" --no-restore >/dev/null

for i in "${!projects[@]}"; do
  proj="$repo/${projects[$i]}"
  before="$work/snapshots/before_$i.txt"
  after_build="$work/snapshots/after_build_$i.txt"
  inspect_dtb "$proj" "$after_build"
  diff -u "$before" "$after_build"
done

# Verify GiralDescribeBlueprint tooling output on built Giral.Gallery.
describe_out="$work/describe.txt"
dotnet msbuild "$repo/samples/Giral.Gallery/Giral.Gallery.csproj" -nologo -t:GiralDescribeBlueprint >"$describe_out"
grep -q "Blueprint project: " "$describe_out"
grep -q "Resource prefix: /giral/Giral.Gallery" "$describe_out"
grep -q "Blueprint source: " "$describe_out"
grep -q "Localization source: " "$describe_out"
grep -q "Generated Blueprint file: " "$describe_out"
grep -q "Typelib file: " "$describe_out"
grep -q "Add to GI_TYPELIB_PATH for Blueprint language-server lookup: " "$describe_out"
dups=$(grep "Add to GI_TYPELIB_PATH" "$describe_out" | sort | uniq -d || true)
if [[ -n "$dups" ]]; then
  echo "Duplicate GI_TYPELIB_PATH lines in GiralDescribeBlueprint:" >&2
  echo "$dups" >&2
  exit 1
fi
if grep -qE "BlueprintInventory\.g\.cs|Catalog\.giral\.po|NativeModels\.g\.cs|TemplateFactories\.g\.cs|ViewHosts\.g\.cs" "$describe_out"; then
  echo "Stale obj generated file reported in GiralDescribeBlueprint:" >&2
  cat "$describe_out" >&2
  exit 1
fi

# Run Roslyn in-memory design-time + incremental + parser-vs-blueprint-compiler parity suite.
dotnet build "$repo/tests/Giral.IdeTests/Giral.IdeTests.csproj" --no-restore >/dev/null
dotnet run --no-build --project "$repo/tests/Giral.IdeTests/Giral.IdeTests.csproj" -- \
  --parity \
  "$repo/samples/Giral.Controls/obj/Debug/net10.0/giral/metadata" \
  "$repo/samples/Giral.Gallery/obj/Debug/net10.0/giral/metadata"

# Clean should not change DTB items compared to pre-build or post-build state.
dotnet clean "$repo/Giral.slnx" >/dev/null
dotnet clean "$repo/tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj" >/dev/null

for i in "${!projects[@]}"; do
  proj="$repo/${projects[$i]}"
  before="$work/snapshots/before_$i.txt"
  after_clean="$work/snapshots/after_clean_$i.txt"
  inspect_dtb "$proj" "$after_clean"
  diff -u "$before" "$after_clean"
done

# Adding new .blp and .po files without building must show up immediately in DTB AdditionalFiles.
cat >"$repo/samples/Giral.Gallery/LiveAddedView.blp" <<'BLP'
using Gtk 4.0;
Gtk.Box {
  Gtk.Label added_label {
    label: _("gallery.status.ready");
  }
}
BLP
cat >"$repo/samples/Giral.Gallery/Locales/fr.po" <<'PO'
msgid ""
msgstr ""
"Content-Type: text/plain; charset=UTF-8\n"

msgid "gallery.status.ready"
msgstr "Prêt"
PO

live_add_snap="$work/snapshots/live_add.txt"
inspect_dtb "$repo/samples/Giral.Gallery/Giral.Gallery.csproj" "$live_add_snap"
grep -q $'^AdditionalFiles\tLiveAddedView\.blp\t.*\tkind=Blueprint\t' "$live_add_snap"
grep -q $'^AdditionalFiles\tLocales/fr\.po\t.*\tkind=Localization\t' "$live_add_snap"
rm -f -- "$repo/samples/Giral.Gallery/LiveAddedView.blp" "$repo/samples/Giral.Gallery/Locales/fr.po"

# Explicit GiralBlueprintFile and GiralLocalizationFile with Link metadata must override globs cleanly in DTB.
custom_proj_dir="$work/repo/samples/Giral.CustomMetaCheck"
mkdir -p "$custom_proj_dir/External"
cat >"$custom_proj_dir/External/ExtView.blp" <<'BLP'
using Gtk 4.0;
Gtk.Box {}
BLP
cat >"$custom_proj_dir/Ignored.blp" <<'BLP'
using Gtk 4.0;
Gtk.Box {}
BLP
cat >"$custom_proj_dir/External/source.po" <<'PO'
msgid ""
msgstr ""
"Content-Type: text/plain; charset=UTF-8\n"
PO
cat >"$custom_proj_dir/Giral.CustomMetaCheck.csproj" <<'CSPROJ'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../../src/Giral/Giral.csproj" />
    <GiralBlueprintFile Include="External/ExtView.blp" Link="UI/ExtView.blp" />
    <GiralLocalizationFile Include="External/source.po" Link="Strings/en.po" />
  </ItemGroup>
</Project>
CSPROJ

dotnet restore "$custom_proj_dir/Giral.CustomMetaCheck.csproj" >/dev/null
custom_snap="$work/snapshots/custom_meta.txt"
inspect_dtb "$custom_proj_dir/Giral.CustomMetaCheck.csproj" "$custom_snap"
grep -q $'^AdditionalFiles\tExternal/ExtView\.blp\t.*\tkind=Blueprint\tlogical=\tlink=UI/ExtView\.blp$' "$custom_snap"
grep -q $'^AdditionalFiles\tExternal/source\.po\t.*\tkind=Localization\tlogical=\tlink=Strings/en\.po$' "$custom_snap"
if grep -q "Ignored\.blp" "$custom_snap"; then
  echo "Default glob unexpectedly included Ignored.blp when explicit GiralBlueprintFile was specified" >&2
  cat "$custom_snap" >&2
  exit 1
fi

# External NuGet package consumer DTB before any build.
version=${GiralTestPackageVersion:-0.1.0-alpha.1}
feed="$work/feed"
mkdir -p "$feed"
dotnet pack "$repo/src/Giral/Giral.csproj" -c Release -o "$feed" -p:PackageVersion="$version" >/dev/null
dotnet pack "$repo/src/Giral.Adwaita/Giral.Adwaita.csproj" -c Release -o "$feed" -p:PackageVersion="$version" >/dev/null

consumer="$work/external consumer"
mkdir -p "$consumer/feed"
cp -R "$repo/tests/fixtures/package-consumer"/. "$consumer/"
cp "$feed"/*.nupkg "$consumer/feed/"

export NUGET_PACKAGES="$work/nuget"
dotnet restore "$consumer/App/App.csproj" -p:GiralTestPackageVersion="$version" >/dev/null

pkg_controls_snap="$work/snapshots/pkg_controls.txt"
pkg_app_snap="$work/snapshots/pkg_app.txt"
inspect_dtb "$consumer/Controls/Controls.csproj" "$pkg_controls_snap"
inspect_dtb "$consumer/App/App.csproj" "$pkg_app_snap"

grep -q $'^AdditionalFiles\tPackageBadge\.blp\t.*\tkind=Blueprint\t' "$pkg_controls_snap"
grep -q $'^AdditionalFiles\tPackageWindow\.blp\t.*\tkind=Blueprint\t' "$pkg_app_snap"

echo "ide: smoke ok"
