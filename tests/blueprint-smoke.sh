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
# Ordinary Gallery view resources are signal-free, while generator metadata keeps
# the original Blueprint signal declarations intact.
gallery_output=samples/Giral.Gallery/obj/Debug/net10.0/giral
gallery_resources=()
while IFS= read -r -d '' file; do gallery_resources+=("$file"); done \
  < <(find "$gallery_output" -type f -name 'Giral.gresource' -print0)
((${#gallery_resources[@]} == 1)) || { echo "expected one Gallery resource, found ${#gallery_resources[@]}" >&2; exit 1; }
gallery_resource=${gallery_resources[0]}
gallery_metadata=$(find "$gallery_output/metadata" -type f -name 'MainWindow.blp.giralbp' -print -quit)
[[ -n $gallery_metadata ]] || { echo 'no Gallery Blueprint metadata found' >&2; exit 1; }
gallery_ui=$(mktemp "$work/gallery-ui.XXXXXX")
gresource extract "$gallery_resource" /giral/Giral.Gallery/MainWindow.ui >"$gallery_ui"
if grep -Eq '<signal([[:space:]>])' "$gallery_ui"; then
  echo 'Gallery runtime resource retained a Builder signal' >&2
  exit 1
fi
# Metadata is retained separately from the signal-free ordinary runtime XML.
grep -Fq 'giral-source="MainWindow.blp"' "$gallery_metadata" || { echo 'Gallery metadata omitted its source name' >&2; exit 1; }
grep -Eq '<signal[^>]*handler="OnIncrement"' "$gallery_metadata" ||
  { echo 'Gallery metadata lost the clicked handler' >&2; exit 1; }
grep -Eiq '<signal[^>]*handler="OnIncrementAfter"[^>]*after="(true|yes|1)"|<signal[^>]*after="(true|yes|1)"[^>]*handler="OnIncrementAfter"' "$gallery_metadata" ||
  { echo 'Gallery metadata lost the after-handler flag' >&2; exit 1; }
if grep -Fq 'giral-managed=' "$gallery_ui"; then
  echo 'Native type mapping leaked into GtkBuilder XML' >&2
  exit 1
fi
grep -Fq 'giral-managed="Giral.Generated.GalleryModels.FormProjection"' "$gallery_metadata" ||
  { echo 'Gallery model is missing its managed type mapping' >&2; exit 1; }

native_outputs=samples/Giral.Gallery/obj/Debug/net10.0/giral-native
[[ -n $(find "$native_outputs" -name 'GalleryModels-1.0.typelib' -print -quit) ]] ||
  { echo 'Gallery tooling typelib is missing' >&2; exit 1; }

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
# Missing and incompatible signal handlers are diagnosed in a disposable GTK Hello fixture.
cat > samples/Giral.Hello/SignalFailure.blp <<'EOF'
using Gtk 4.0;
Gtk.Button {
  label: "Signal failure";
  clicked => $MissingSignalHandler();
}
EOF
cat > samples/Giral.Hello/SignalFailure.cs <<'EOF'
using Giral;

[View]
abstract partial class SignalFailure : View<Gtk.Button> { }
EOF
if dotnet build samples/Giral.Hello/Giral.Hello.csproj --no-restore >"$work/invalid-signal.log" 2>&1; then
  echo 'missing Blueprint signal handler unexpectedly built successfully' >&2
  cat "$work/invalid-signal.log" >&2
  exit 1
fi
if ! grep -Fq 'error GIRAL006:' "$work/invalid-signal.log"; then
  echo 'missing Blueprint signal handler did not produce GIRAL006' >&2
  cat "$work/invalid-signal.log" >&2
  exit 1
fi
if grep -Eq 'error CS[0-9]+' "$work/invalid-signal.log"; then
  echo 'invalid Blueprint signal handler caused an unrelated C# compiler failure' >&2
  cat "$work/invalid-signal.log" >&2
  exit 1
fi
rm samples/Giral.Hello/SignalFailure.blp samples/Giral.Hello/SignalFailure.cs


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

# A strict projection typelib must reject an unknown property before C# compilation.
cat > samples/Giral.Gallery/InvalidNativeBinding.blp <<'EOF'
using Gtk 4.0;
using GalleryModels 1.0;

GalleryModels.Form form {}
Label { label: bind form.not-a-property; }
EOF
if dotnet build samples/Giral.Gallery/Giral.Gallery.csproj --no-restore >"$work/invalid-projection.log" 2>&1 ||
   ! grep -F 'not-a-property' "$work/invalid-projection.log"; then
  echo 'strict Blueprint projection metadata did not reject an unknown property' >&2
  cat "$work/invalid-projection.log" >&2
  exit 1
fi
rm samples/Giral.Gallery/InvalidNativeBinding.blp

# Native components participate in strict Blueprint validation as well.
cat > samples/Giral.Gallery/InvalidComponent.blp <<'EOF'
using Gtk 4.0;
using GalleryControls 1.0;

GalleryControls.Badge { not-a-component-property: "invalid"; }
EOF
if dotnet build samples/Giral.Gallery/Giral.Gallery.csproj --no-restore >"$work/invalid-component.log" 2>&1 ||
   ! grep -Eq 'error.*not-a-component-property' "$work/invalid-component.log"; then
  echo 'strict Blueprint component metadata did not reject an unknown property' >&2
  cat "$work/invalid-component.log" >&2
  exit 1
fi
rm samples/Giral.Gallery/InvalidComponent.blp

cat > samples/Giral.Hello/InvalidClosure.blp <<'EOF'
using Gtk 4.0;
Gtk.Box {
  Gtk.Label source { label: "Text"; }
  Gtk.Label { label: bind $WrongType(source.label) as <string>; }
}
EOF
cat > samples/Giral.Hello/InvalidClosure.cs <<'EOF'
using Giral;
[View]
abstract partial class InvalidClosure : View<Gtk.Box>
{
    private static string WrongType(int value) => value.ToString();
}
EOF
if dotnet build samples/Giral.Hello/Giral.Hello.csproj --no-restore >"$work/invalid-closure.log" 2>&1 ||
   ! grep -Eq 'error GIRAL026:.*WrongType' "$work/invalid-closure.log"; then
  echo 'computed expression with a wrong C ABI did not produce the closure diagnostic' >&2
  cat "$work/invalid-closure.log" >&2
  exit 1
fi

cat > samples/Giral.Gallery/UnsupportedNativeContract.cs <<'EOF'
[assembly: Giral.ProjectModel(typeof(UnsupportedNativeContract), "GalleryModels", "Unsupported")]
internal sealed class UnsupportedNativeContract
{
    public decimal Amount { get; set; }
}
EOF
if dotnet build samples/Giral.Gallery/Giral.Gallery.csproj --no-restore >"$work/invalid-contract.log" 2>&1 ||
   ! grep -Eiq 'error.*Amount' "$work/invalid-contract.log"; then
  echo 'projection of an unsupported CLR property did not produce a useful diagnostic' >&2
  cat "$work/invalid-contract.log" >&2
  exit 1
fi
rm -f samples/Giral.Gallery/UnsupportedNativeContract.cs

cat > samples/Giral.Gallery/InvalidManagedBindings.cs <<'EOF'
using System;
using Giral;

internal sealed class InvalidManagedBindings
{
    public string ReadOnlyName => "fixed";

    internal static void Register(BindingScope scope, Gtk.Label label, InvalidManagedBindings model)
    {
        var scoped = scope.For(model);
        Func<InvalidManagedBindings, string> dynamicSelector = m => m.ReadOnlyName;
        scoped.Bind(label, l => l.Label_).From(dynamicSelector);
        scoped.Observe(dynamicSelector, _ => { });
        scoped.Bind(label, l => l.GetLabel()).From(m => m.ReadOnlyName);
        scoped.Bind(label, l => l.Label_).From(m => m.ReadOnlyName).TwoWay();
    }
}
EOF
if dotnet build samples/Giral.Gallery/Giral.Gallery.csproj --no-restore >"$work/invalid-managed-bindings.log" 2>&1 ||
   ! grep -Eq 'error GIRAL032:' "$work/invalid-managed-bindings.log" ||
   ! grep -Eq 'error GIRAL030:' "$work/invalid-managed-bindings.log" ||
   ! grep -Eq 'error GIRAL033:' "$work/invalid-managed-bindings.log"; then
  echo 'managed binding analyzer did not report GIRAL030/GIRAL032/GIRAL033 diagnostics' >&2
  cat "$work/invalid-managed-bindings.log" >&2
  exit 1
fi
rm -f samples/Giral.Gallery/InvalidManagedBindings.cs

cat > samples/Giral.Hello/InvalidComposableWindow.blp <<'EOF'
using Gtk 4.0;
Gtk.Window {
  title: "Invalid";
}
EOF
cat > samples/Giral.Hello/InvalidComposableWindow.cs <<'EOF'
using Giral;

[View(Composable = true)]
public partial class InvalidComposableWindow : Window<Gtk.Window>;
EOF
if dotnet build samples/Giral.Hello/Giral.Hello.csproj --no-restore >"$work/invalid-composable-window.log" 2>&1 ||
   ! grep -Eq 'error.*GIRAL00[12]:.*Window' "$work/invalid-composable-window.log"; then
  echo 'composable Window did not produce expected GIRAL diagnostic' >&2
  cat "$work/invalid-composable-window.log" >&2
  exit 1
fi
rm -f samples/Giral.Hello/InvalidComposableWindow.blp samples/Giral.Hello/InvalidComposableWindow.cs

echo 'blueprint: smoke ok'
