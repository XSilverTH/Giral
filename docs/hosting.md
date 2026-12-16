# Run an application

The builder configures a Gio application, its services and its main window. Use `GtkApplication.CreateBuilder` for GTK or `AdwaitaApplication.CreateBuilder` from `Giral.Adwaita` for Libadwaita. Pass your reverse-DNS application ID and the original command-line arguments. Use a distinct ID for each independently running app.

## Window services and activation

This `Program.cs` assumes `MainWindow.blp` has a `Gtk.Window` root. Each window gets a different session ID, visible in its title:

```csharp
using Giral;
using Microsoft.Extensions.DependencyInjection;

var builder = GtkApplication.CreateBuilder("org.example.Editor", args)
    .UseMainWindow<MainWindow>()
    .ConfigureActions(static actions =>
        actions.Add("ping", static () => Console.WriteLine("app: ping"),
            shortcut: "<Control><Shift>p"));

builder.Services.AddScoped<EditorSession>();
return builder.Build().Run();

internal sealed class EditorSession
{
    public Guid Id { get; } = Guid.NewGuid();
}

[View]
internal sealed partial class MainWindow(EditorSession session) : Window<Gtk.Window>
{
    protected override void OnInitialized() => Root.SetTitle($"Editor {session.Id}");
}
```

A normal activation presents the active or last window, opening the main window when necessary. From a view, call `OpenWindow<MainWindow>(transient: false)` to open an independent window. The view helper defaults to `transient: true`, so `OpenWindow<SettingsWindow>()` associates a secondary window with its parent and closes it when the parent closes. Give that window its own `[View]` class and Blueprint file.

Register shared caches with `AddSingleton`, per-window state with `AddScoped` and services that should be constructed on each resolution with `AddTransient`. For a narrower boundary inside a window, use a [feature scope](views.md#share-state-within-one-feature). Don't assume later DI disposal callbacks run on the GTK thread. Release UI-affine resources through the view lifetime.

## Route a second invocation

With a D-Bus session, Gio can forward another invocation to the primary process. Add `.UseCommandLine(RouteCommand)` to the builder. This example defines the application's exit codes, not framework-wide constants:

```csharp
static int RouteCommand(RunningApplication app, string[] arguments)
{
    switch (arguments)
    {
        case ["--new-window"]: app.OpenWindow(); return 0;
        case ["--quit"]: app.RequestStop(); return 0;
        case ["--ping"]: return 23;
        default: return 2;
    }
}
```

The invoking process receives the returned status. Command forwarding requires GLib 2.80 or later. See the [gallery entry point](../samples/Giral.Gallery/Program.cs) for a complete router. If two invocations start independent processes, check the application IDs and whether both processes share a D-Bus session.

## Startup, errors and shutdown

Register async hooks before `Build()`. The following fragment assumes your application supplies `LoadIndexAsync` and `FlushIndexAsync`:

```csharp
builder.UseStartup(async (context, token) =>
{
    await LoadIndexAsync(token);
    token.ThrowIfCancellationRequested();
    context.Dispatcher.VerifyAccess();
})
.UseShutdown(async context =>
{
    await FlushIndexAsync();
});
```

Activation and command requests wait during startup. Honor startup cancellation so the user can close the app before loading finishes. `VerifyAccess()` checks thread affinity; it doesn't switch threads.

Awaited operations propagate exceptions to their callers. Synchronous setup failures throw directly. For failures that reach the host, including those crossing a native callback boundary, configure a reporter and decide whether the app can continue:

```csharp
builder.UseErrorHandling(errors => errors
    .OnError(report => Console.Error.WriteLine(report))
    .WithPolicy(report => report.Phase == ErrorPhase.Startup
        ? ErrorDisposition.StopApplication
        : ErrorDisposition.Continue));
```

`FailExitCodeOnError()` lets unhandled errors affect the process exit code. Startup failure and shutdown cleanup failure already fail the run. Returning `Continue` doesn't retry an operation or repair its state.

Closing the last window or calling `RequestStop()` initiates managed shutdown. The host stops startup work, drains windows and their scopes, runs the shutdown hook, disposes application services and releases the Gio hold. Don't call native `Quit()` to skip that sequence. Return `Build().Run()` from the entry point so the shell receives the exit status.

## Actions and shortcuts

A signal handler belongs to one widget. A Gio action gives an operation a name that several widgets and shortcuts can use. The builder's `ping` registration above is `app.ping`. Press Ctrl+Shift+P to print `app: ping` in the terminal. A view can declare a local action on a method:

```csharp
[Action("view.reset", Title = "Reset counter", Shortcut = "<Control>r")]
private void Reset()
{
    clicks = 0;
    CountLabel.SetLabel("Clicks: 0");
}
```

Add this method to the [counter](getting-started.md) and put this child inside its box:

```blp
Gtk.Button reset_button {
  label: "Reset";
  action-name: "view.reset";
}
```

Use the scope appropriate to the command: application, window, view, active view or bound item. A `bool` property can expose a toggle. An async action can return `Task` and accept a `CancellationToken`. `[Action("view.apply-preset", CanExecute = nameof(CanApplyPreset))]` on a method taking `string preset` lets you check the supplied preset. For existing `ICommand` implementations or dynamic registrations use an `ActionScope`; Giral also provides `ActionCommand`, `ActionCommand<T>` and `AsyncActionCommand`.

Gio exposes **one enabled state per action**, not one per argument. Use a separate global availability predicate when necessary. Giral checks the actual typed argument before execution. A missing or incompatible native variant isn't a valid command argument.

### Avoid stealing typing shortcuts

`Shortcuts.Set(key, trigger, detailedAction, options)` installs or replaces a named shortcut. The default is local scope, bubble propagation and no bare keys. `Auto` protects text editing from bare, Shift-only and playback keys. `IgnoreWhenEditing` blocks all shortcuts while editing. `AllowWhenEditing` still lets a focused editor consume a bubble-phase key first.

For a player that responds to either Space or K only while active, the [command example](../samples/Giral.Gallery/CommandCheckView.cs) uses:

```csharp
[Action("view.play-toggle", Title = "Play / Pause", Shortcut = "space|k",
    ActiveOnly = true, AllowBareKeys = true, ContextGroup = "player")]
public void TogglePlay() => PlayToggleCount++;
```

`SetPlayback` on a shortcut scope allows bare keys, uses capture phase and skips text editing. Use `ActivationShortcuts` for shortcuts that must disappear when leaving a page. After primary startup, `RunningApplication.Commands` exposes the command registry. Use `SetAccelerator`, `GetAccelerators` and `ClearAccelerator` on the running application for application accelerators on the UI thread.

### Build a menu from state

Menu entries refer to registered actions; adding an entry doesn't implement the action. This [media browser](../samples/Giral.Gallery/MediaBrowserView.cs) fragment rebuilds the menu as selection changes:

```csharp
BindMenu(MediaActionsButton)
    .From(vm => vm.SelectedItems)
    .Populate((menu, selected) =>
    {
        menu.Section("Selection", section => section
            .Item($"Select All ({selected.Count} selected)", "view.select-all")
            .Item("Clear Selection", "view.clear-selection"))
            .Toggle("Favorites Only", "view.favorites-only", accel: "<Alt>f");
    });
```

For a changing collection, use `ViewBindings.BindMenuItems(section, presets, (menu, preset) => menu.TargetItem(preset, "view.apply-preset", preset))`. The last argument supplies the action parameter.

## Navigation

Use a stack for a sequence of pages with Back history. Use a destination selector for peers such as Home and Library. Create the controller once for its host, not on every click.

### Push a detail page

The [gallery navigation example](../samples/Giral.Gallery/GalleryNavigation.cs) defines a route with a string input and a nullable string result. `DetailPanel` is a managed page whose constructor can receive the input, the navigation controller and DI services.

```csharp
private static readonly NavigationRoute<string, string?> DetailsRoute =
    NavigationRoute.For<DetailPanel, string, string?>(
        "Gallery details", NavigationCachePolicy.PerDestination);
```

With a `Gtk.Stack` named `stack` and its `ViewContext` named `context`, use this sequence in an async method:

```csharp
var controller = stack.CreateNavigation(context);
var ticket = await controller.PushAsync(DetailsRoute, "Track 17");
if (ticket is null) return;
var result = await ticket.Result;
if (result.HasResult) Console.WriteLine(result.Value);
```

`PushAsync` waits for the transition; `ticket.Result` waits for the eventual outcome. A leave guard (`INavigationParticipant.CanLeaveAsync`) can veto the transition, in which case there's no ticket. Completing with `CompleteAsync(value)` is different from going back without a result. Test `HasResult` rather than treating a nullable value as cancellation.

Use `BackAsync`, `PopToRootAsync` or `ReplaceRootAsync` to change history. `Retain` keeps a page instance, `Recreate` rebuilds it and `PerDestination` uses the destination cache (default limit 16). Transient pushes are recreated and replaced by the next normal push. Put visible-only work in the activation lifetime so retained pages don't keep refreshing off screen.

### Select a primary destination

For a view stack with a selector, register stable IDs before selecting a page. The following fragment assumes an application-defined `LibraryView` that takes a string parameter:

```csharp
var selector = viewStack.CreateSelector(context);
selector.Register<LibraryView, string>("library", "Library", "all");
await selector.SelectAsync("library");
```

Registration is lazy. Destinations are retained by default. `NavigationDestinationOptions` can supply an icon, badge, attention state and switcher visibility. Duplicate IDs are invalid. Selecting an unknown ID throws `KeyNotFoundException`; a rejected leave guard returns `false` and preserves the committed selection. See [navigation scenarios](../samples/Giral.Gallery/NavigationChecks.cs).

[Back to Giral](../README.md)
