# Preview status and verification

Giral is an experimental Linux x64 preview. The [development stack](docs/build.md#development-environment) describes the versions used by the project. It isn't a support matrix. For instructions to build your own app, start with the [counter tutorial](docs/getting-started.md).

## Support boundaries

- **Native binding:** the gallery projects a managed model into Blueprint and binds an entry and a label. Nested native projections and cross-project typedef exports for native `bind` remain open. Use [managed bindings](docs/bindings.md) for nested paths, multiple inputs and asynchronous values.
- **Native callbacks:** generated signal wiring and component template handlers cover specific signatures. General GtkBuilder CScope callbacks for templates and computed expressions aren't implemented.
- **Ownership:** GTK owns the widget tree. Dispose managed scopes and tracked work without disposing borrowed wrappers. Don't assume late DI disposal callbacks run on the GTK thread.
- **NativeAOT:** test the published binary. The Gir.Core 0.8.1 template-loading path that relies on `Assembly.GetCallingAssembly()` has a reported NativeAOT failure. Don't infer that an arbitrary native loading path works from a successful Giral gallery run.
- **Desktop integration:** isolated checks cover picker configuration and cancellation, not live portal selection or external URI launches. Verify both on your target desktop.
- **Tooling:** generated typelibs describe types to tools, not runtime libraries. Giral doesn't ship Blueprint editor completion or hot reload.

## Choose a check

Run these commands from the repository root with the [build prerequisites](docs/build.md). The GTK smoke scripts use `dbus-run-session`, `gtk4-broadwayd` and `timeout`. Use the check that covers the behavior you changed. The descriptions below identify coverage, not the result of a run on your machine.

| Command | What it exercises |
| --- | --- |
| `bash tests/blueprint-smoke.sh` | Compiler diagnostics, paths with spaces, incremental rebuilds, file additions, renames and removal, clean and asset preservation |
| `bash tests/ide-smoke.sh` | Design-time input stability, live Blueprint, gettext and C# generation, parser parity and editor metadata |
| `bash tests/generator-interop-smoke.sh` | Coexistence with Tmds.DBus.Generator, XML input isolation and incremental builds |
| `bash tests/localization-smoke.sh` | Catalog compilation, source fallbacks, validation and NativeAOT localization |
| `bash tests/package-smoke.sh` | An isolated consumer of local packages, published with and without NativeAOT |

To check release packages, pack `src/Giral`, `src/Giral.Adwaita` and `templates/Giral.Templates.csproj` with `dotnet pack -c Release -o "$feed"` into the same empty directory. Run `bash tests/package-smoke.sh "$feed"` for the consumer and `bash tests/template-smoke.sh "$feed"` for `dotnet new`.

### Managed desktop scenarios

Build the executables before passing their paths to the scripts:

```sh
dotnet build samples/Giral.Gallery
dotnet build samples/Giral.Hello
bash tests/hosting-smoke.sh \
  samples/Giral.Gallery/bin/Debug/net10.0/Giral.Gallery \
  samples/Giral.Hello/bin/Debug/net10.0/Giral.Hello

dotnet build tests/Giral.ErrorTests
bash tests/error-smoke.sh tests/Giral.ErrorTests/bin/Debug/net10.0/Giral.ErrorTests

dotnet build tests/Giral.MvvmTests
bash tests/mvvm-smoke.sh tests/Giral.MvvmTests/bin/Debug/net10.0/Giral.MvvmTests
```

The hosting scenarios exercise GTK and Adwaita windows, activation, remote command status, window scopes, dispatch, cancellation and draining. The gallery is also a consumer of generated signals, native projection, model replacement, commands, navigation, composition, recycled rows and desktop services. Inspect the [gallery](samples/Giral.Gallery) for the scenario closest to your app.

The error suite covers startup and command failures, async callbacks, native boundaries, logging and continued teardown after errors. The MVVM suite covers operation policies, cancellation, timers, commands, menus, parameter checks and keyboard editing guards.

### Published Linux x64 scenarios

Use the same scripts with the published binaries to exercise runtime behavior after NativeAOT compilation:

```sh
dotnet publish samples/Giral.Gallery -c Release -r linux-x64 -p:PublishAot=true
bash tests/hosting-smoke.sh samples/Giral.Gallery/bin/Release/net10.0/linux-x64/publish/Giral.Gallery

dotnet publish tests/Giral.ErrorTests -c Release -r linux-x64 -p:PublishAot=true
bash tests/error-smoke.sh tests/Giral.ErrorTests/bin/Release/net10.0/linux-x64/publish/Giral.ErrorTests

dotnet publish tests/Giral.MvvmTests -c Release -r linux-x64 -p:PublishAot=true
bash tests/mvvm-smoke.sh tests/Giral.MvvmTests/bin/Release/net10.0/linux-x64/publish/Giral.MvvmTests
```

## Delivery checklist

This tracks project sign-off, not whether an API exists. A scenario can have coverage while the broader area remains open.

- [x] Repository and gallery baseline
- [x] Managed binding
- [x] Composition
- [x] Actions
- [x] Collections and collection surfaces
- [x] Contextual dependency injection
- [ ] Application lifecycle
- [ ] Build pipeline and build changes
- [ ] Views and signals
- [ ] Lifetimes and threading
- [ ] Native interop and projection
- [ ] Scoped operations
- [ ] Navigation
- [ ] Desktop integrations
- [ ] Developer experience
- [ ] Gallery scenarios
- [ ] Release checks

[Back to Giral](README.md)
