# Giral

Giral is a .NET 10 application framework for GTK 4. It adds managed hosting, dependency injection, Blueprint-backed views, generated native components, and desktop services while keeping GTK and Gir.Core as the UI surface. Libadwaita integration is optional and lives in `Giral.Adwaita`.

## Preview

The preview targets Linux x64. The pinned development stack is .NET SDK 10, Gir.Core GTK/Adwaita 0.8.1, GTK 4.24.2, Libadwaita 1.10.0, GLib 2.90.2, and Blueprint 0.22.2. Managed package versions are `Microsoft.Extensions.DependencyInjection` 10.0.14 and `Microsoft.CodeAnalysis.CSharp` 4.14.0. These pins are not a compatibility promise for other versions or platforms. Install the GTK/Adwaita development libraries and typelibs as needed, plus `blueprint-compiler`, `glib-compile-resources`, `msgfmt` (GNU gettext, when using `.po`/`.mo` localization), and (for native model projection) `g-ir-compiler`. D-Bus session support is needed for single-instance activation and command forwarding.

Preview package IDs are `Giral`, `Giral.Adwaita`, and `Giral.Templates` at `0.1.0-alpha.4`; these are local packages, not published on NuGet. Pack the app packages into a local feed, then pack and install the templates:

```sh
mkdir -p artifacts/feed
dotnet pack src/Giral -o artifacts/feed
dotnet pack src/Giral.Adwaita -o artifacts/feed
dotnet pack templates/Giral.Templates.csproj -o artifacts/feed
dotnet new install "$PWD/artifacts/feed/Giral.Templates.0.1.0-alpha.4.nupkg"
```

Restore generated apps with that feed plus NuGet.org for ordinary dependencies. The template commands are:

```sh
dotnet new giral-gtk -n Example
dotnet new giral-adwaita -n Example
dotnet new giral-view -n Example
```

`giral-gtk` and `giral-adwaita` create starter apps; `giral-view` creates a view for an existing app. Set `-p:PackageVersion=...` consistently when building a different preview version. `tests/package-smoke.sh` verifies a fresh local-package app consumer.

## Startup

GTK-only startup uses `Giral` and a native `Gtk.Window`:

```csharp
using Giral;

return GtkApplication.CreateBuilder("org.example.MyApp", args)
    .UseMetadata("My App", version: "0.1.0")
    .UseMainWindow<MainWindow>()
    .Build()
    .Run();

[View]
sealed partial class MainWindow : Window<Gtk.Window>;
```

For an Adwaita app, reference `Giral.Adwaita`, register app resources/actions/localization on the builder, and choose an Adwaita window:

```csharp
using Giral;
using Giral.Adwaita;

return AdwaitaApplication.CreateBuilder("org.example.MyApp", args)
    .UseMetadata("My App", version: "0.1.0", iconId: "org.example.MyApp")
    .UseLocalization("Locales")
    .UseCss("Assets/app.css")
    .ConfigureActions(actions => actions.Add("quit", (_, app) => app.RequestStop(), shortcut: "<Control>q"))
    .UseMainWindow<MainWindow>()
    .Build()
    .Run();

[View]
sealed partial class MainWindow : Window<Adw.ApplicationWindow>;
```

Inside views, `OpenWindow<TWindow>(transient: true)` opens secondary DI-scoped and optional `IFeatureScope` windows cleanly. Register dependencies on `builder.Services`. Each managed window gets its own DI scope; singleton services are shared. Configure application-wide error handling with `builder.UseErrorHandler(report => ...)` or `builder.UseErrorHandling(errors => ...)` (supporting `ErrorDisposition` policies, `ErrorSubsystem`/`ErrorPhase` context, and optional `Microsoft.Extensions.Logging` `ILoggerFactory` resolution from `builder.Services` or `UseLogger(...)`). The managed view is a DI-owned controller, not a native GType subclass. Use `RunningApplication.RequestStop()` for managed shutdown and draining; calling native `Quit()` bypasses that path. GTK/Gir.Core own native object relationships, so do not dispose shared widget wrappers to close windows.

## Blueprint & API tiers

Giral separates consumer APIs into three tiers:

1. **Ordinary application development**: `<GiralBlueprint>true</GiralBlueprint>` is enabled automatically for consumer projects (disable with `<GiralBlueprint>false</GiralBlueprint>` if unwanted). Optional `<GiralNativeNamespace>` sets the default Blueprint namespace for views, `[Component]`, `[ProjectModel]`, and `[TemplateFactory]`. Convention attributes infer names from declarations: `[Component]` defaults to `{ClassName}.blp`, `[ComponentProperty]` defaults to kebab-case of the property name, `[ProjectModel]` can be placed directly on the model class, and `[TemplateFactory]` defaults to `{ViewType.Name}Factory`. Views expose `Bind(...)`, `BindItems(...)`, `BindMenu(...)`, `Actions`, `Async`, `Shortcuts`, `CreateNavigation` / `CreateSelector` / `CreateDialogs` / `CreateToasts`, `OpenWindow<T>()`, and contextual `ViewContext.With<T>()` DI resolution without manual lifetime or dispatcher plumbing.
2. **Advanced extension and customization**: Low-level primitives remain public for custom behavior—`Binding.Connect`, `BindingEndpoint<T>`, `AsyncBinding.Connect`, `ActionScope.ForApplication`/`ForWindow`/`ForWidget`, explicit `ActionParameter<T>`, `Shortcuts.SetPlayback`, `AsyncScope` policies and `ResultOwnership`, custom `INavigationHost` / explicit `NavigationRoute` factories, `ChildViewHost`, `FeatureScope.Create(...)`, and explicit `[Component]` / `[ProjectModel]` native overrides.
3. **Internal machinery**: Compile-time Roslyn source generators and interceptors (`Giral.Generator`—producing views, components, framework partial bodies, `BlueprintInventory`, `Giral.Strings`, and binding/action wiring directly in C# from live `.blp`, `.po`, and source/metadata inputs), Gir.Core's `GObject-2.0.Integration` source generator (handling all GObject subclass registration, construction, disposal, and reference management), MSBuild `blueprint-compiler` / `glib-compile-resources` / `msgfmt` / GIR/typelib / `NativeSubclasses.g.cs` build tooling (`Giral.Build`), `FeatureScopeRegistry`, and internal runtime coordination (`ManagedViewSlot`, `ItemFactoryController`). Stock C# IDEs (JetBrains Rider, VS Code, Visual Studio) update `.blp` views/widgets/menus/signals, `.po` `Giral.Strings.*`, `[Component]`s, and bindings live without plugins; newly added/renamed/removed `[ProjectModel]`, `[TemplateFactory]`, and `[View(Composable = true)]` types require an initial build so `NativeSubclasses.g.cs` is emitted for Gir.Core (and subsequent property/`ViewModel`/`Lazy`/`IFeatureScope` edits update live in Roslyn).

```csharp
[View]
public partial class MainWindow : Window<Adw.ApplicationWindow>
{
    protected override void OnInitialized() => StatusLabel.SetLabel("Ready");
}
```

For managed native model projection, set `<GiralNativeModels>true</GiralNativeModels>` and install `g-ir-compiler`, then annotate a model class with `[ProjectModel]` (with optional `NativeNamespace`/`NativeName` overrides). Native property bindings use Blueprint syntax; for example `text: bind model.query bidirectional;`. Native model declarations are ordinary CLR types, not runtime introspection libraries. See [architecture](docs/architecture.md) for the build pipeline, ownership boundaries, and supported scope.

### Managed bindings & async UI

For conversions, formatting, synchronous or asynchronous validation, nested property paths, multi-value expressions, typed selection/enum adapters, immutable view-model replacement, or async values, declare managed bindings inside `OnViewModelBound()` (or `OnInitialized()`):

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
            .Debounce(TimeSpan.FromMilliseconds(200))
            .TwoWay();

        Bind(ThumbnailPicture, p => p.Paintable)
            .From(vm => vm.CurrentTrack!.CoverUrl)
            .FromAsync(LoadCoverAsync)
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .LoadingTo(CoverSpinner, s => s.Spinning)
            .ErrorTo(StatusLabel, l => l.Label_);

        Bind(ThemeRow.AsEnum<AppTheme>())
            .From(vm => vm.Appearance.Theme)
            .TwoWay();

        Bind(InspectorCardHost)
            .From(vm => vm.SelectedItem);
    }
}
```

`Bind(widget, w => w.Prop).FromAsync(...)` supports `OperationPolicy` (`LatestWins`, `Exclusive`, `Sequential`, `Concurrent`), `Debounce`/`Throttle`, explicit `ResultOwnership` (`Owned` vs `Shared` so superseded/retired owned native objects such as `Gdk.Texture` are disposed while shared cache entries are left untouched), synchronous completion fast paths, and loading/error presentation targets (`LoadingTo`, `LoadingStyle`, `ErrorTo`, `ErrorStyle`, `ErrorVisible`, `OnStateChanged`, with self-targeting `ValidationStyle()`, `LoadingStyle()`, and `ErrorStyle()` helpers). `Bind(ViewHost)` (`IViewModelHost<TViewModel>`) binds reactive ViewModels directly into composed `View<TRoot, TViewModel>` child hosts, and `BindMenu(menuOrButton).From(...).Populate(...)` rebuilds dynamic menus declaratively. List-item templates can bind directly inside `OnItemInitialized(ItemContext)` or `OnViewModelBound()` with `ItemContext<T>` metadata and automatic recycling cleanup.

For imperative UI orchestration, `Async` (`ViewContext.Async`, `View.Async`, `View.ViewAsync`, `View.ActivationAsync`, and `ItemContext<T>.Async`) provides scoped `LatestWins`, `Exclusive`, `Sequential`, and `Concurrent` operations with observable `INotifyPropertyChanged` state, `Debounce`/`Throttle` coalescers, resettable `ScopedDelay` timers, repeating timers, idle/frame callbacks, and lifetime-guarded `Run`/`Post`/`InvokeAsync`.

The view supplies its own `ViewModel`, `IUiDispatcher`, and `BindingLifetime` (detached cleanly on `ReplaceViewModelAsync` and view recycling/deactivation), while `Giral.Generator` resolves Gir.Core `PropertyDefinition` fields and `INotifyPropertyChanged` dependency paths at compile time for full NativeAOT compatibility. For DI-provided primary ViewModels, pass the injected instance to the base constructor (`sealed partial class ChannelView(ChannelViewModel vm) : View<Gtk.Box, ChannelViewModel>(vm)`) so `OnViewModelBound()` and `Bindings` bind automatically; for parent- or template-provided ViewModels, use the parameterless base constructor and bind inside `OnViewModelBound()`; for secondary DI observable services, bind or observe via `ViewBindings` (view lifetime), `Bindings` (binding lifetime), or `ActivationBindings` (activation lifetime).

When reacting to state requires coordinated side effects or multi-widget updates that don't map cleanly to a single declarative `Bind(...)` property, use compile-time `Observe(...)` (`ViewBindings.Observe(service, s => s.Prop, OnChanged)`, `ViewBindings.For(vm).Observe(v => v.State, Render)`, `Bindings.Observe(vm => vm.State, Render)`, `Observe(vm => vm.State, Render)`, or `ActivationBindings.Observe(...)`—invoking immediately by default with `invokeImmediately: false` for changes-only). Prefer declarative `Bind(...)` for ordinary widget property synchronization, and trigger async reactions from `Observe` through scoped `Async` / `ViewAsync` / `ActivationAsync` operations rather than `async void` callbacks. Low-level `BindingEndpoint<T>` and `Binding.Connect` remain available when dynamic endpoints are needed.

### Collections & data templates

Present observable collections or immutable snapshots over virtualized GTK views (`Gtk.ListView`, `Gtk.GridView`, `Gtk.ColumnView`) or eager containers (`Gtk.Box`, `Gtk.ListBox`, `Gtk.FlowBox`, `Adw.PreferencesGroup`, `Adw.WrapBox`) with Blueprint-backed item views (`[View] class VideoCard : View<Gtk.Box, Video>`):

```csharp
BindItems(MediaGrid)
    .ItemsSource(vm => vm.Items)
    .Key(item => item.Id)
    .Filter(vm => vm.FilterCriteria, (item, f) => item.Matches(f))
    .Sort(vm => vm.SortOption, CompareMedia)
    .SelectedItems(vm => vm.SelectedItems)
    .IncrementalLoading(ViewModel.FetchPageAsync, pageSize: 60)
    .Action("favorite", item => ViewModel.ToggleFavorite(item))
    .PreserveScroll()
    .Template<MediaCardView>()
    .Connect();
```

`BindItems(...)` handles keyed reconciliation, duplicate occurrences with distinct native `CollectionRow` identities, typed single (`SelectedItem`) and multiple (`SelectedItems`) selection, column-specific templates/display columns (`.Column(...)` / `.TextColumn(...)`) and sorting on `Gtk.ColumnView`, live `ItemContext` metadata (`DisplayIndex`, `Count`, `IsSelected`, per-item `Actions(...)`, `SetDragHandle(...)`, and `OnItemInitialized`), programmatic and drag-and-drop reordering (`Move`, `ReorderByDisplayPosition`, `AllowReorder(ReorderOptions)` with drag handles, native `Gtk.WidgetPaintable` previews, before/after drop indicators, and filtered/sorted transform handling), both offset-based (`PagedItems<T, TKey>`) and cursor/continuation-token-based (`CursorPagedItems<T, TKey, TCursor>`, `.IncrementalLoading<T, TCursor>(...)`) incremental loading with variable page sizes, empty intermediate pages, refresh-during-load cancellation, and keyed reconciliation, and automatic recycling (retiring `BindingLifetime` and cancelling prior `FromAsync`/`Async` work while preserving the pooled view's permanent `Lifetime` and `ViewBindings`). For declarative Blueprint `factory:` markup, annotate a `View<TRoot, TItem>` with `[TemplateFactory]`. Low-level `CollectionModel<T, TKey>`, `ItemSelection<T>`, `MultiItemSelection<T>`, `ItemFactories`, `CollectionTransforms`, `PagedItems`, and `CursorPagedItems` remain accessible.

### Navigation, actions, menus & shortcuts

Ordinary navigation hosts create controllers from the widget (`NavStack.CreateNavigation(Context)`, `ViewStack.CreateSelector(Context)`), expose observable `INotifyPropertyChanged` state (`Current`, `CurrentTitle`, `PreviousTitle`, `Depth`, `CanGoBack`, `SelectedId`, `SelectedTitle`), support `Adw.ViewStack` page icons/badges/visibility (`NavigationPage.IconName`, `VisibleInSwitcher`, `BadgeNumber`, `NeedsAttention`), and provide `PushAsync`, `PushTransientAsync`, `PopToRootAsync`, `ReplaceRootAsync`, and `ClearCacheAsync` with bounded LRU destination caching and rebindable `NavigationTicket<TResult>` injection. Managed Libadwaita dialogs (`Adw.Dialog` and `Adw.PreferencesDialog`) are hosted via `window.PresentDialog<TDialog>(Context)` and `window.ShowDialogAsync<TDialog, TResult>(Context)` with DI scopes, `IFeatureScope`, close-veto (`CanClose`) awareness, and `DialogTicket<TResult>` completion.

Desktop services include configurable `FilePicker` (`FileOpenOptions`, `FileSaveOptions`, `FolderPickerOptions`, `FileFilterSpec`, `OpenMultipleAsync`), configurable `WindowStateTracking` (`WindowStateOptions.WithoutFullscreen` to exclude transient fullscreen state while protecting normal geometry), and declarative `Toasts` (`ToastOptions`, `ShowAction`, native `Action<Adw.Toast>` configure hook with automatic callback detachment on scope retirement). Default `Assets/**/*` discovery (`<GiralEnableDefaultAssets>true</GiralEnableDefaultAssets>`) runs in `.props` so explicit `<GiralAsset>` includes, removals, and updates compose cleanly alongside default assets.

Ordinary .NET commands and code-behind actions integrate directly with standard Blueprint `action-name`, `action-target`, and `menu` declarations without manual `ActionScope` or lifetime boilerplate:

```csharp
[View]
internal sealed partial class MediaBrowserView(MediaBrowserViewModel vm)
    : View<Gtk.Box, MediaBrowserViewModel>(vm)
{
    [Action("view.refresh", Shortcut = "<Control>r")]
    private async Task RefreshAsync(CancellationToken ct)
    {
        await ViewModel.ReloadAsync(ct);
    }
}
```

```blp
menu browser_menu {
  section {
    item ("Refresh", "view.refresh")
    item ("Favorites Only", "view.favorites-only")
  }
  section dynamic_categories {}
}

Gtk.Button {
  label: "Refresh";
  action-name: "view.refresh";
}
```

- **Declarative & convention mapping:** `[Action]`, `[Shortcut]`, `[ActionIgnore]`, ordinary `ICommand` / `ActionCommand` / `AsyncActionCommand` properties, and optional CommunityToolkit.Mvvm `[RelayCommand]` methods are discovered from source declarations at compile time without relying on peer-generator ordering. View-level actions bind to `Lifetime`, ViewModel commands bind to `BindingLifetime` (replaced cleanly on `ReplaceViewModelAsync`), and item-view commands bind to `ItemContext` (`item.*`, retired on row recycling).
- **Honest parameterized `CanExecute`:** Because Gio `GSimpleAction` has a single global `Enabled` state, Giral never evaluates `CanExecute(default(T))` for parameterized commands. Global availability defaults to `true` (or an explicit `globalCanExecute` / exclusive-running gate), Blueprint `Gtk.Actionable` controls with `action-target` receive automatic target-specific `Sensitive` bindings (preserved across GTK parenting/muxer updates via `BindActionableSensitivity` / `BindSensitivity`), and `ActionScope` / `ActionParameter<T>` validate incoming `GLib.Variant` types and `CanExecute(actualArg)` before execution.
- **Menus, shortcuts & command registry:** Static Blueprint `menu` / `section` / `submenu` declarations with IDs generate typed `Gio.Menu` members; `NativeMenu` / `MenuBuilder` (`Item(..., bool/int/TEnum)` / `TargetItem(...)`), `BindMenu`, and `BindMenuItems` drive dynamic native menus and automatically synchronize effective `"accel"` attributes without leaking view-local shortcuts to `Gtk.Application.SetAccelsForAction`. `Actions.Add(..., shortcut: "<Control>n")` / `[Action(..., Title = ..., Category = ..., Shortcut = "space|k", AllowBareKeys = true)]` registers into the singleton `CommandRegistry` (`View.Commands`, `RunningApplication.Commands`), supporting multi-alternative GTK triggers with per-alternative validation and editing-focus guards, deduplicated command definitions, scope-aware conflict detection (`FindConflicts`), runtime remapping (`TrySetShortcut`, `ResetShortcut`, `ClearShortcut`, `JsonShortcutOverrideStore`), and native `Adw.ShortcutsDialog` presentation via `Giral.Adwaita.AdwaitaShortcuts.Present(window, Commands)`.

### Composable views & feature scopes

Annotate a managed view with `[View(Composable = true)]` (with optional `Lazy`, `NativeNamespace`, and `NativeName` overrides) to generate a lightweight native `ViewHost` (`Gtk.Widget` with `Gtk.BinLayout`) and Blueprint/GIR metadata exported across project references:

```blp
using Gtk 4.0;
using Example 1.0;

Overlay {
  child: Example.PlayerSurface {};

  [overlay]
  Example.PlayerControls {};

  [overlay]
  Example.PlayerInspector {
    lazy: true;
  }
}
```

Composed children support ordinary Microsoft DI constructor injection, inherit their parent's `ViewContext` without creating per-view DI scopes by default, and activate/deactivate/retire automatically with their owner (including anonymous hosts, nested views, cross-assembly views, and hosts embedded inside native `[Component]` templates). Implement `IFeatureScope` (`static void ConfigureServices(IServiceCollection services)`) on a view or call `ViewContext.CreateFeature(...)` to introduce an isolated feature-level DI scope layered over the window/root provider—sharing feature-scoped services across the owning view and its descendants while keeping sibling feature instances isolated and disposing feature-owned services only after children drain. `ViewHost.LoadAsync()`, `ViewHost.ShowAsync<T>()`, `ViewHost.ClearAsync()`, and `ChildViewHost` remain available for lazy loading, dynamic replacement, and imperative `Gtk.Box` hosting.

Run `dotnet msbuild -t:GiralDescribeBlueprint` from a Blueprint project to inspect resource/namespace configuration, live `.blp`/`.po` sources, compiled metadata and `.mo`/resource files after building, structured `GiralTooling*` MSBuild items, and deduplicated directories to add to `GI_TYPELIB_PATH` for external Blueprint language-server lookup.

### Semantic-key localization (GNU Gettext)

Opt in explicitly via `ApplicationBuilder.UseLocalization(translationsDirectory, ...)` (defaulting `sourcePoFile` to `"en.po"` inside `translationsDirectory` and `domain` to `ApplicationId`) to enable the full compile-time and runtime localization pipeline over GNU Gettext (`.po` / `.mo`) with semantic keys:

```po
# Locales/en.po
msgid ""
msgstr ""
"Content-Type: text/plain; charset=UTF-8\n"
"Plural-Forms: nplurals=2; plural=(n != 1);\n"

msgid "home.title"
msgstr "Welcome"

msgid "home.greeting"
msgstr "Hello, {0}!"

msgid "items.count"
msgid_plural "items.count.plural"
msgstr[0] "{0} item"
msgstr[1] "{0} items"

msgctxt "toolbar"
msgid "action.save"
msgstr "Save"
```

```blp
Gtk.Window {
  title: _("home.title");
  child: Gtk.Button {
    label: C_("toolbar", "action.save");
  };
}
```

```csharp
// Generated strongly-typed Giral.Strings API (with XML docs, arity checking, plurals, and baked-in source fallbacks)
TitleLabel.SetLabel(Strings.Home.Greeting(userName));
CountLabel.SetLabel(Strings.Items.Count(items.Count));
var saveLabel = Strings.Contexts.Toolbar.Action.Save;
```

During editing in stock IDEs and during build/publish (`dotnet build` / `dotnet publish`), `.po` and `.blp` files are supplied directly as `AdditionalFiles` so `Giral.Generator` validates `_("...")` and `C_("...", "...")` keys (`GIRAL050`) and updates `Giral.Strings` incrementally as files change—without waiting for a full build or reloading the project. On build/publish, `Giral.Build` compiles every `*.po` file in `translationsDirectory` to `<translationsDirectory>/<lang>/LC_MESSAGES/<domain>.mo` via `msgfmt` (or embeds them into the assembly when `embedTranslations: true` is passed to `UseLocalization` for single-binary distribution, extracting to `$XDG_CACHE_HOME` at runtime), filling missing, `msgstr ""`, and `#, fuzzy` entries in non-source `.po` files from `sourcePoFile` so `Gtk.Builder` never displays raw semantic keys. `Giral.Strings` provides dot-separated nesting, keyword/identifier sanitization, XML documentation comments, compile-time format-argument arity checking, typed pluralization, and NativeAOT-compatible source-language fallbacks in both `Strings` and `NativeLocalization` (including under the `C` locale).

## Verification

The targeted scripts are:

```sh
bash tests/ide-smoke.sh
bash tests/blueprint-smoke.sh
bash tests/localization-smoke.sh
bash tests/hosting-smoke.sh samples/Giral.Gallery/bin/Debug/net10.0/Giral.Gallery \
  samples/Giral.Hello/bin/Debug/net10.0/Giral.Hello
dotnet build tests/Giral.ErrorTests/Giral.ErrorTests.csproj
bash tests/error-smoke.sh tests/Giral.ErrorTests/bin/Debug/net10.0/Giral.ErrorTests
bash tests/package-smoke.sh
dotnet publish samples/Giral.Gallery -c Release -r linux-x64 -p:PublishAot=true
bash tests/hosting-smoke.sh samples/Giral.Gallery/bin/Release/net10.0/linux-x64/publish/Giral.Gallery
dotnet publish tests/Giral.ErrorTests -c Release -r linux-x64 -p:PublishAot=true
bash tests/error-smoke.sh tests/Giral.ErrorTests/bin/Release/net10.0/linux-x64/publish/Giral.ErrorTests
dotnet build tests/Giral.MvvmTests/Giral.MvvmTests.csproj
bash tests/mvvm-smoke.sh tests/Giral.MvvmTests/bin/Debug/net10.0/Giral.MvvmTests
dotnet publish tests/Giral.MvvmTests -c Release -r linux-x64 -p:PublishAot=true
bash tests/mvvm-smoke.sh tests/Giral.MvvmTests/bin/Release/net10.0/linux-x64/publish/Giral.MvvmTests
```

GTK smoke runs require `dbus-run-session`, `gtk4-broadwayd`, and `timeout`. Live portal file selection and external URI launch have not been verified. Stock IDE C# design-time generation (live `.blp`, `.po`, `[Component]`, and binding generation from clean checkout, plus hybrid Gir.Core-backed `[ProjectModel]`/`[TemplateFactory]`/`[View(Composable = true)]` updates after an initial build) is covered by `tests/ide-smoke.sh`; bundled `.blp` editor LSP completion and hot reload are not provided (use `GiralDescribeBlueprint` to configure external `GI_TYPELIB_PATH`).
