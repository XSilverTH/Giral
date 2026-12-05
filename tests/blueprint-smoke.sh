#!/usr/bin/env bash
set -Eeuo pipefail

root=$(git rev-parse --show-toplevel)
for tool in dotnet tar gresource find grep; do
  command -v "$tool" >/dev/null || { echo "missing required command: $tool" >&2; exit 2; }
done

work=$(mktemp -d "${TMPDIR:-/tmp}/giral blueprint smoke.XXXXXX")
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

repo="$work/repo copy"
mkdir -p -- "$repo"
tar -C "$root" --exclude='./.git' --exclude='*/.git' \
  --exclude='./bin' --exclude='*/bin' --exclude='./obj' --exclude='*/obj' \
  -cf - . | tar -C "$repo" -xf -

cd "$repo"
mkdir -p -- 'samples/Giral.Hello/Assets'
printf 'disposable asset bytes\n' > 'samples/Giral.Hello/Assets/smoke payload.txt'
cp -- 'samples/Giral.Hello/Assets/smoke payload.txt' "$work/asset.expected"

dotnet build Giral.slnx

app=samples/Giral.Hello/bin/Debug/net10.0/Giral.Hello
[[ -x $app ]] || { echo "expected executable apphost: $app" >&2; exit 1; }

intermediate=samples/Giral.Hello/obj/Debug/net10.0/giral
resource_files=()
while IFS= read -r -d '' file; do resource_files+=("$file"); done \
  < <(find "$intermediate" -type f -name 'Giral.gresource' -print0)
((${#resource_files[@]} > 0)) || { echo 'no generated Giral.gresource found' >&2; exit 1; }
(( ${#resource_files[@]} == 1 )) || { echo "expected one generated resource file, found ${#resource_files[@]}" >&2; exit 1; }
resource=${resource_files[0]}
resource_list="$work/resources.list"
gresource list "$resource" >"$resource_list"
expect_resource() {
  grep -Fxq -- "$1" "$resource_list" || { echo "resource missing from $resource: $1" >&2; exit 1; }
}
expect_absent() {
  if grep -Fxq -- "$1" "$resource_list"; then
    echo "unexpected resource in $resource: $1" >&2
    exit 1
  fi
}
expect_resource /giral/Giral.Hello/HelloWindow.ui
expect_resource '/giral/Giral.Hello/Assets/smoke payload.txt'


# An unchanged second build must leave the Blueprint intermediate outputs untouched.
intermediate_times() {
  find "$intermediate" -type f -printf '%p %T@\n' | LC_ALL=C sort
}
intermediate_times >"$work/mtime-before"
dotnet build Giral.slnx --no-restore
intermediate_times >"$work/mtime-after"
cmp -s "$work/mtime-before" "$work/mtime-after" || {
  echo 'unchanged build rewrote Blueprint intermediates' >&2
  diff -u "$work/mtime-before" "$work/mtime-after" >&2 || true
  exit 1
}

# Design-time evaluation must not invoke the Blueprint compiler or native tools.
dotnet msbuild samples/Giral.Hello/Giral.Hello.csproj \
  -p:DesignTimeBuild=true -p:BuildProjectReferences=false \
  -p:SkipCompilerExecution=true -p:GiralBlueprintCompiler="$work/no-such-blueprint-compiler" \
  -p:GiralResourceCompiler="$work/no-such-resource-compiler" \
  -t:Compile -getItem:AdditionalFiles >"$work/design-time.json"
grep -Fq 'HelloWindow.blp' "$work/design-time.json" || {
  echo 'design-time query omitted the Blueprint AdditionalFile' >&2
  exit 1
}

# New, unreferenced sources still become resources; renames and removals retire old paths.
cat > samples/Giral.Hello/Unreferenced.blp <<'EOF'
using Gtk 4.0;

Gtk.Box {
  orientation: vertical;
}
EOF
dotnet build Giral.slnx --no-restore
gresource list "$resource" >"$resource_list"
expect_resource /giral/Giral.Hello/Unreferenced.ui
mv samples/Giral.Hello/Unreferenced.blp samples/Giral.Hello/Renamed.blp
dotnet build Giral.slnx --no-restore
gresource list "$resource" >"$resource_list"
expect_absent /giral/Giral.Hello/Unreferenced.ui
expect_resource /giral/Giral.Hello/Renamed.ui
rm samples/Giral.Hello/Renamed.blp
dotnet build Giral.slnx --no-restore
gresource list "$resource" >"$resource_list"
expect_absent /giral/Giral.Hello/Renamed.ui
dotnet clean Giral.slnx
[[ -f 'samples/Giral.Hello/Assets/smoke payload.txt' ]] || {
  echo 'dotnet clean removed a source asset' >&2
  exit 1
}
cmp -s "$work/asset.expected" 'samples/Giral.Hello/Assets/smoke payload.txt' || {
  echo 'dotnet clean changed a source asset' >&2
  exit 1
}


cat > samples/Giral.Hello/Invalid.blp <<'EOF'
this is not valid Blueprint syntax
EOF
if dotnet build samples/Giral.Hello/Giral.Hello.csproj --no-restore >"$work/invalid-blueprint.log" 2>&1; then
  echo 'invalid Blueprint source unexpectedly built successfully' >&2
  cat "$work/invalid-blueprint.log" >&2
  exit 1
fi
if grep -Eq 'error CS[0-9]+' "$work/invalid-blueprint.log"; then
  echo 'invalid Blueprint source caused an unrelated C# compiler failure' >&2
  cat "$work/invalid-blueprint.log" >&2
  exit 1
fi
rm samples/Giral.Hello/Invalid.blp

# A bad View path is a generator diagnostic, not a C# compilation failure.
cat > samples/Giral.Hello/InvalidView.cs <<'EOF'
using Giral;

[View("Missing.blp")]
abstract partial class InvalidView : View<Gtk.Label> { }
EOF
if dotnet build samples/Giral.Hello/Giral.Hello.csproj --no-restore >"$work/invalid-view.log" 2>&1; then
  echo 'invalid [View] path unexpectedly built successfully' >&2
  cat "$work/invalid-view.log" >&2
  exit 1
fi
if ! grep -Fq 'error GIRAL002:' "$work/invalid-view.log"; then
  echo 'invalid [View] path did not produce the missing Blueprint diagnostic' >&2
  cat "$work/invalid-view.log" >&2
  exit 1
fi
if grep -Eq 'error CS[0-9]+' "$work/invalid-view.log"; then
  echo 'invalid [View] path caused an unrelated C# compiler failure' >&2
  cat "$work/invalid-view.log" >&2
  exit 1
fi

echo 'blueprint: smoke ok'
