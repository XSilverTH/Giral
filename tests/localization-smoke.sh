#!/usr/bin/env bash
set -Eeuo pipefail

root=$(git rev-parse --show-toplevel)
for tool in dotnet tar dbus-run-session gtk4-broadwayd timeout grep; do
  command -v "$tool" >/dev/null || { echo "missing required command: $tool" >&2; exit 2; }
done

work=$(mktemp -d "${TMPDIR:-/tmp}/giral-localization-smoke.XXXXXX")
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

# 1. Build and run unit + GTK smoke checks on Debug JIT
dotnet build "$root/tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj"
debug_app="$root/tests/Giral.LocalizationTests/bin/Debug/net10.0/Giral.LocalizationTests"
[[ -x $debug_app ]] || { echo "missing executable: $debug_app" >&2; exit 1; }

debug_out=$(dirname "$debug_app")
[[ -f "$debug_out/Locales/en/LC_MESSAGES/giral-l10n-tests.mo" ]] || { echo "missing debug en .mo" >&2; exit 1; }
[[ -f "$debug_out/Locales/ja/LC_MESSAGES/giral-l10n-tests.mo" ]] || { echo "missing debug ja .mo" >&2; exit 1; }
[[ -f "$debug_out/Giral.LocalizationTests.xml" ]] || { echo "missing XML documentation file" >&2; exit 1; }
grep -Fq 'Source text: "Localization Test Window"' "$debug_out/Giral.LocalizationTests.xml" || {
  echo "generated Strings XML doc comment missing" >&2
  exit 1
}

run_gtk_suite() {
  local app=$1
  local label=$2
  "$app" --unit >"$work/$label-unit.out" 2>"$work/$label-unit.err"
  grep -Fxq "localization-unit: ok" "$work/$label-unit.out" || {
    echo "$label --unit failed" >&2
    cat "$work/$label-unit.err" >&2
    exit 1
  }

  local suite_work="$work/$label"
  mkdir -p -- "$suite_work"
  dbus-run-session -- bash -Eeuo pipefail -c '
    app=$1 work=$2 label=$3
    export XDG_RUNTIME_DIR=$work
    export GTK_A11Y=none GDK_BACKEND=broadway G_DEBUG=fatal-criticals
    export BROADWAY_DISPLAY=:23
    broadway_pid=

    fail() {
      echo "localization smoke ($label): $*" >&2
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

    gtk4-broadwayd -u "$work/http.sock" :23 >"$work/broadway.log" 2>&1 &
    broadway_pid=$!
    socket=$work/broadway24.socket
    ready=false
    for _ in {1..100}; do
      kill -0 "$broadway_pid" 2>/dev/null || fail "Broadway server exited"
      if [[ -S $socket ]]; then ready=true; break; fi
      sleep .1
    done
    [[ $ready == true ]] || fail "Broadway socket did not become ready"

    run_mode() {
      local lc=$1 mode=$2
      if env LC_ALL="$lc" timeout 20 "$app" --smoke "$mode" >"$work/$label-$mode.out" 2>"$work/$label-$mode.err"; then
        :
      else
        fail "mode $mode ($lc) exited non-zero"
      fi
      grep -Fxq "localization-smoke-$mode: ok" "$work/$label-$mode.out" || fail "mode $mode missed ok marker"
    }

    run_mode en_US.utf8 en
    run_mode ja_JP.utf8 ja
    run_mode C c
    run_mode C.utf8 c-utf8
  ' _ "$app" "$suite_work" "$label"
}

run_gtk_suite "$debug_app" "debug"

# 2. NativeAOT publish + .mo presence + runtime checks
dotnet publish "$root/tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj" -c Release -r linux-x64 -p:PublishAot=true
aot_dir="$root/tests/Giral.LocalizationTests/bin/Release/net10.0/linux-x64/publish"
aot_app="$aot_dir/Giral.LocalizationTests"
[[ -x $aot_app ]] || { echo "missing AOT executable: $aot_app" >&2; exit 1; }
[[ -f "$aot_dir/Locales/en/LC_MESSAGES/giral-l10n-tests.mo" ]] || { echo "missing publish en .mo" >&2; exit 1; }
[[ -f "$aot_dir/Locales/ja/LC_MESSAGES/giral-l10n-tests.mo" ]] || { echo "missing publish ja .mo" >&2; exit 1; }

run_gtk_suite "$aot_app" "aot"

# 3. Compile-time diagnostic & arity checks in isolated copy
repo="$work/repo"
mkdir -p -- "$repo"
tar -C "$root" --exclude='./.git' --exclude='*/.git' \
  --exclude='./bin' --exclude='*/bin' --exclude='./obj' --exclude='*/obj' \
  -cf - . | tar -C "$repo" -xf -

cd "$repo"
dotnet build tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj

# Verify unchanged build does not rewrite localization intermediates
l10n_interm="tests/Giral.LocalizationTests/obj/Debug/net10.0/giral/localization"
find "$l10n_interm" -type f -printf '%p %T@\n' | LC_ALL=C sort >"$work/l10n-before"
dotnet build tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj --no-restore
find "$l10n_interm" -type f -printf '%p %T@\n' | LC_ALL=C sort >"$work/l10n-after"
cmp -s "$work/l10n-before" "$work/l10n-after" || {
  echo "unchanged build rewrote localization intermediates" >&2
  diff -u "$work/l10n-before" "$work/l10n-after" >&2
  exit 1
}

# 3a. Missing BLP key diagnostic (GIRAL050)
cp tests/Giral.LocalizationTests/LocalizationWindow.blp "$work/LocalizationWindow.blp.bak"
cat >> tests/Giral.LocalizationTests/LocalizationWindow.blp <<'EOF'
// append check inside separate file
EOF
cat > tests/Giral.LocalizationTests/MissingKey.blp <<'EOF'
using Gtk 4.0;
Gtk.Box {
  Gtk.Label {
    label: _("nonexistent.blp.key");
  }
  Gtk.Button {
    label: C_("wrongctx", "app.title");
  }
}
EOF
if dotnet build tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj --no-restore >"$work/missing-key.log" 2>&1; then
  echo "missing BLP key unexpectedly built successfully" >&2
  exit 1
fi
grep -Fq "error GIRAL050:" "$work/missing-key.log" || {
  echo "missing BLP key did not emit GIRAL050" >&2
  cat "$work/missing-key.log" >&2
  exit 1
}
grep -Fq "MissingKey.blp(4," "$work/missing-key.log" || {
  echo "GIRAL050 did not report MissingKey.blp line number" >&2
  cat "$work/missing-key.log" >&2
  exit 1
}
grep -Fq "wrongctx" "$work/missing-key.log" || {
  echo "GIRAL050 did not report missing context key" >&2
  cat "$work/missing-key.log" >&2
  exit 1
}
rm -f tests/Giral.LocalizationTests/MissingKey.blp

# 3b. Compile-time arity checking on Strings methods
cat > tests/Giral.LocalizationTests/ArityFailure.cs <<'EOF'
using Giral;
internal static class ArityFailure
{
    public static string Bad1() => Strings.Home.Greeting();
    public static string Bad2() => Strings.Items.Selected(1);
}
EOF
if dotnet build tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj --no-restore >"$work/arity.log" 2>&1; then
  echo "wrong Strings arity unexpectedly compiled" >&2
  exit 1
fi
grep -Eq "error CS(7036|1501):" "$work/arity.log" || {
  echo "wrong Strings arity did not produce CS7036/CS1501" >&2
  cat "$work/arity.log" >&2
  exit 1
}
rm -f tests/Giral.LocalizationTests/ArityFailure.cs

# 3c. Invalid UseLocalization config diagnostic (GIRAL051)
cp tests/Giral.LocalizationTests/Program.cs "$work/Program.cs.bak"
sed -i 's|"Locales", domain: "giral-l10n-tests"|"Locales", sourcePoFile: "does-not-exist.po", domain: "giral-l10n-tests"|' tests/Giral.LocalizationTests/Program.cs
if dotnet build tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj --no-restore >"$work/bad-config.log" 2>&1; then
  echo "missing source PO unexpectedly built" >&2
  exit 1
fi
grep -Fq "error GIRAL051:" "$work/bad-config.log" || {
  echo "missing source PO did not emit GIRAL051" >&2
  cat "$work/bad-config.log" >&2
  exit 1
}
cp "$work/Program.cs.bak" tests/Giral.LocalizationTests/Program.cs

# 3d. Duplicate/invalid PO diagnostic (GIRAL052)
cp tests/Giral.LocalizationTests/Locales/en.po "$work/en.po.bak"
cat >> tests/Giral.LocalizationTests/Locales/en.po <<'EOF'

msgid "app.title"
msgstr "Duplicate"
EOF
if dotnet build tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj --no-restore >"$work/bad-po.log" 2>&1; then
  echo "duplicate PO key unexpectedly built" >&2
  exit 1
fi
grep -Fq "error GIRAL052:" "$work/bad-po.log" || {
  echo "duplicate PO key did not emit GIRAL052" >&2
  cat "$work/bad-po.log" >&2
  exit 1
}
cp "$work/en.po.bak" tests/Giral.LocalizationTests/Locales/en.po

# 4. Embedded translations mode (single self-contained binary, no Locales/ folder)
sed -i 's|.UseLocalization("Locales", domain: "giral-l10n-tests")|.UseLocalization("Locales", domain: "giral-l10n-tests", embedTranslations: true)|' tests/Giral.LocalizationTests/Program.cs
embedded_pub="$work/embedded-pub"
dotnet publish tests/Giral.LocalizationTests/Giral.LocalizationTests.csproj -c Release -r linux-x64 -p:PublishAot=true -o "$embedded_pub"
[[ ! -d "$embedded_pub/Locales" ]] || {
  echo "embedded mode unexpectedly copied Locales/ to publish output" >&2
  exit 1
}
XDG_CACHE_HOME="$work/xdg-cache" run_gtk_suite "$embedded_pub/Giral.LocalizationTests" "embedded-aot"

echo "localization smoke: ok"
