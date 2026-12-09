#!/usr/bin/env bash
set -euo pipefail

repo=$(cd "$(dirname "$0")/.." && pwd)
version=${GiralTestPackageVersion:-0.1.0-alpha.4}
prev_version=${GiralPreviousPackageVersion:-0.1.0-alpha.2}
prev_feed=${GiralPreviousFeed:-"$repo/artifacts/feed"}

work=$(mktemp -d "${TMPDIR:-/tmp}/giral-interop-smoke.XXXXXX")
nuget_cache=$(mktemp -d "${TMPDIR:-/tmp}/giral-interop-nuget.XXXXXX")
cleanup() { rm -rf "$work" "$nuget_cache"; }
trap cleanup EXIT

feed="$work/feed"
mkdir -p "$feed"

# Pack current Giral into temp feed at $version
dotnet pack "$repo/src/Giral/Giral.csproj" -c Release -p:PackageVersion="$version" -o "$feed" >/dev/null
# Also copy previous package if present so we can test upgrading without deleting obj/
has_prev=0
if [[ -f "$prev_feed/Giral.$prev_version.nupkg" ]]; then
  cp "$prev_feed/Giral.$prev_version.nupkg" "$feed/"
  has_prev=1
fi

cat >"$work/NuGet.Config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local-giral" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF

# Detect installed TFMs (always net10.0; add net11.0 when SDK 11 is installed)
tfms=("net10.0")
if dotnet --list-sdks | grep -q '^11\.'; then
  tfms+=("net11.0")
fi

run_case() {
  local name="$1"
  local tfm="$2"
  local include_dbus_xml="$3"
  local dir="$work/$name-$tfm"
  mkdir -p "$dir"

  cat >"$dir/MainWindow.blp" <<'EOF'
using Gtk 4.0;

Gtk.Window main_window {
  title: "Generator Interop";
  child: Gtk.Label status_label {
    label: "Ready";
  };
}
EOF

  if [[ "$include_dbus_xml" == "1" ]]; then
    cat >"$dir/org.example.Echo.xml" <<'EOF'
<!DOCTYPE node PUBLIC "-//freedesktop//DTD D-BUS Object Introspection 1.0//EN"
  "http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd">
<node>
  <interface name="org.example.Echo">
    <method name="Ping">
      <arg name="message" type="s" direction="in" />
      <arg name="reply" type="s" direction="out" />
    </method>
  </interface>
</node>
EOF
    cat >"$dir/Program.cs" <<'EOF'
using Giral;

// Verify BOTH Giral (MainWindow.StatusLabel) AND Tmds.DBus.Generator (EchoProxy) generated expected types!
_ = typeof(Example.DBus.Echo);
_ = typeof(MainWindow);
return 0;

[View]
internal sealed partial class MainWindow : Window<Gtk.Window>
{
    protected override void OnInitialized() => StatusLabel.SetLabel("Interop OK");
}
EOF
    dbus_item='<AdditionalFiles Include="org.example.Echo.xml" DBusGeneratorMode="Proxy" Namespace="Example.DBus" />'
  else
    cat >"$dir/Program.cs" <<'EOF'
using Giral;

// Verify Giral ViewGenerator emitted StatusLabel cleanly alongside Tmds.DBus.Generator with no D-Bus XML files.
_ = typeof(MainWindow);
return 0;

[View]
internal sealed partial class MainWindow : Window<Gtk.Window>
{
    protected override void OnInitialized() => StatusLabel.SetLabel("No-DBus-XML OK");
}
EOF
    dbus_item=""
  fi

  cat >"$dir/InteropApp.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>$tfm</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Giral" Version="$version" />
    <PackageReference Include="Tmds.DBus.Protocol" Version="0.95.2" />
    <PackageReference Include="Tmds.DBus.Generator" Version="0.95.3" PrivateAssets="all" />
    $dbus_item
  </ItemGroup>
</Project>
EOF

  # Clean build + incremental build
  (cd "$dir" && NUGET_PACKAGES="$nuget_cache" dotnet build -c Release --configfile "$work/NuGet.Config")
  (cd "$dir" && NUGET_PACKAGES="$nuget_cache" dotnet build -c Release --no-restore)

  # Verify .giralbp exists and zero .giral.xml exists
  test -f "$dir/obj/Release/$tfm/giral/metadata/MainWindow.blp.giralbp"
  ! find "$dir/obj/Release/$tfm/giral/metadata" -name '*.giral.xml' | grep -q .
  echo "interop case ok: $name ($tfm)"
}

for tfm in "${tfms[@]}"; do
  run_case "no-dbus-xml" "$tfm" 0
  run_case "with-dbus-xml" "$tfm" 1
done

# Upgrade test: build first with previous 0.1.0-alpha.2 (which emits .giral.xml in obj/),
# then upgrade to $version WITHOUT deleting obj/ and add Tmds.DBus.Generator + genuine D-Bus XML!
if [[ "$has_prev" == "1" ]]; then
  for tfm in "${tfms[@]}"; do
    dir="$work/upgrade-$tfm"
    mkdir -p "$dir"
    cat >"$dir/MainWindow.blp" <<'EOF'
using Gtk 4.0;
Gtk.Window main_window {
  child: Gtk.Label status_label { label: "Upgrade"; };
}
EOF
    cat >"$dir/org.example.Echo.xml" <<'EOF'
<!DOCTYPE node PUBLIC "-//freedesktop//DTD D-BUS Object Introspection 1.0//EN"
  "http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd">
<node>
  <interface name="org.example.Echo">
    <method name="Ping">
      <arg name="message" type="s" direction="in" />
      <arg name="reply" type="s" direction="out" />
    </method>
  </interface>
</node>
EOF
    cat >"$dir/Program.cs" <<'EOF'
using Giral;
_ = typeof(MainWindow);
return 0;
[View]
internal sealed partial class MainWindow : Window<Gtk.Window>
{
    protected override void OnInitialized() => StatusLabel.SetLabel("Upgraded");
}
EOF
    cat >"$dir/UpgradeApp.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>$tfm</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Giral" Version="$prev_version" />
  </ItemGroup>
</Project>
EOF
    # Build on alpha.2 -> produces stale .giral.xml in obj/
    (cd "$dir" && NUGET_PACKAGES="$nuget_cache" dotnet build -c Release --configfile "$work/NuGet.Config")
    test -f "$dir/obj/Release/$tfm/giral/metadata/MainWindow.blp.giral.xml"

    # Upgrade to new version + add Tmds.DBus.Generator WITHOUT deleting obj/
    cat >"$dir/Program.cs" <<'EOF'
using Giral;
_ = typeof(Example.DBus.Echo);
_ = typeof(MainWindow);
return 0;
[View]
internal sealed partial class MainWindow : Window<Gtk.Window>
{
    protected override void OnInitialized() => StatusLabel.SetLabel("Upgraded + DBus");
}
EOF
    cat >"$dir/UpgradeApp.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>$tfm</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Giral" Version="$version" />
    <PackageReference Include="Tmds.DBus.Protocol" Version="0.95.2" />
    <PackageReference Include="Tmds.DBus.Generator" Version="0.95.3" PrivateAssets="all" />
    <AdditionalFiles Include="org.example.Echo.xml" DBusGeneratorMode="Proxy" Namespace="Example.DBus" />
  </ItemGroup>
</Project>
EOF
    (cd "$dir" && NUGET_PACKAGES="$nuget_cache" dotnet build -c Release --configfile "$work/NuGet.Config")
    test -f "$dir/obj/Release/$tfm/giral/metadata/MainWindow.blp.giralbp"
    ! find "$dir/obj/Release/$tfm/giral/metadata" -name '*.giral.xml' | grep -q .
    echo "upgrade interop ok: $prev_version -> $version ($tfm)"
  done
fi

echo "generator-interop: smoke ok"
