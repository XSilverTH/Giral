# Giral

Giral is a .NET application framework for GTK 4 and Libadwaita. Its goal is to make Blueprint, constructor injection, view ownership and native desktop integration work together while leaving the underlying Gir.Core widgets and APIs accessible. Giral does not provide its own widget toolkit or application loop.

## Run the gallery

The development target is Linux x64 with a .NET 10 SDK, GTK 4, Libadwaita and GLib 2.80 or later. For single-instance activation and command forwarding, use a desktop session with D-Bus. `Giral.Adwaita` is optional; see `samples/Giral.Hello` for a GTK-only example.

```sh
dotnet build Giral.slnx
dotnet run --project samples/Giral.Gallery
```

Start an Adwaita app with ordinary top-level statements:

```csharp
using Giral.Adwaita;

return AdwaitaApplication.CreateBuilder("org.example.MyApp", args)
    .UseMainWindow<MainWindow>()
    .Build()
    .Run();
```

`MainWindow` is managed, accepts normal constructor dependencies, and supplies a native window. Register services on `builder.Services`. Each window has its own DI scope, while singleton services are shared. Call `RunningApplication.RequestStop()` for managed shutdown; `NativeApplication.Quit()` bypasses the async drain. Do not dispose GTK widget wrappers to close windows.

Launches with no arguments activate the existing window or create the first one. Use `UseCommandLine` to route nonempty argument lists in the primary process. Configure application-wide error handling with `builder.UseErrorHandler(report => ...)` or `builder.UseErrorHandling(errors => ...)` (supporting `ErrorDisposition` policies, `ErrorSubsystem`/`ErrorPhase` context, and optional `Microsoft.Extensions.Logging` `ILoggerFactory` resolution from `builder.Services` or `UseLogger(...)`).

## Blueprint views

In this source tree, set `<GiralBlueprint>true</GiralBlueprint>` in a project that owns Blueprint files. Builds require the official `blueprint-compiler`, the native typelibs imported by the markup, and `glib-compile-resources`.

For a `MainWindow.blp` with an `Adw.ApplicationWindow` and a named `status_label`:

```csharp
[View]
public partial class MainWindow : Window<Adw.ApplicationWindow>
{
    protected override void OnInitialized()
    {
        StatusLabel.SetLabel("Ready");
    }
}
```

Use `[View("Ui/File.blp", Root = "id")]` to select an explicit file and root. `OnInitialized` runs after the generated typed members have been assigned. The controller may take ordinary constructor dependencies and does not act as a native GType subclass.

### Bind a form

Enable `<GiralNativeModels>true</GiralNativeModels>` and install `g-ir-compiler`. Declare `[assembly: ProjectModel(typeof(FormModel), "ExampleModels", "Form")]` and use `Window<Adw.ApplicationWindow, FormModel>` with normal constructor injection. The model remains a CLR class; implement `INotifyPropertyChanged` (directly or through an MVVM library) to drive changes from managed code.

```blp
using Gtk 4.0;
using ExampleModels 1.0;

ExampleModels.Form model {}
Entry {
    text: bind model.query bidirectional;
}
```

### Managed bindings

For conversions, formatting, validation, nested property paths, multi-value expressions, typed selection/enum adapters, immutable view-model replacement, or async values, declare managed bindings inside `OnViewModelBound()` (or `OnInitialized()`):

```csharp
[View]
internal sealed partial class PlayerView(PlayerState state) : View<Gtk.Box, PlayerState>(state)
{
    protected override void OnViewModelBound()
    {
        Bind(TitleLabel, l => l.Label_)
            .From(vm => vm.CurrentTrack!.Title)
            .Fallback("No track");

        Bind(SearchEntry, e => e.Text_)
            .From(vm => vm.Filter)
            .TwoWay();

        Bind(ThemeRow.AsEnum<AppTheme>())
            .From(vm => vm.Appearance.Theme)
            .TwoWay();
    }
}
```

The view supplies its own `ViewModel`, `IUiDispatcher`, and `BindingLifetime` (detached cleanly on `ReplaceViewModelAsync`), while `Giral.Generator` resolves Gir.Core `PropertyDefinition` fields and `INotifyPropertyChanged` dependency paths at compile time for full NativeAOT compatibility. Low-level `BindingEndpoint<T>` and `Binding.Connect` remain available when dynamic endpoints are needed.

## Verification

The smoke script uses a private D-Bus session and a disposable GTK Broadway display. It requires `dbus-run-session`, `gtk4-broadwayd` and `timeout`.

```sh
bash tests/blueprint-smoke.sh
bash tests/hosting-smoke.sh samples/Giral.Gallery/bin/Debug/net10.0/Giral.Gallery \
  samples/Giral.Hello/bin/Debug/net10.0/Giral.Hello
dotnet publish samples/Giral.Gallery -c Release -r linux-x64 -p:PublishAot=true
dotnet build tests/Giral.ErrorTests/Giral.ErrorTests.csproj
bash tests/error-smoke.sh tests/Giral.ErrorTests/bin/Debug/net10.0/Giral.ErrorTests
bash tests/hosting-smoke.sh samples/Giral.Gallery/bin/Release/net10.0/linux-x64/publish/Giral.Gallery
dotnet publish tests/Giral.ErrorTests -c Release -r linux-x64 -p:PublishAot=true
bash tests/error-smoke.sh tests/Giral.ErrorTests/bin/Release/net10.0/linux-x64/publish/Giral.ErrorTests
```

See [implementation status](STATUS.md) for architectural decisions, supported versions and work not yet verified.
