# Views, composition and native widgets

Start with a managed view. Add a host if another Blueprint file needs to embed that view. Create a native component only when callers need a GObject type with its own native contract.

## Pair a controller with Blueprint

Save this as `StatusPanel.blp`:

```blp
using Gtk 4.0;

Gtk.Box status_panel {
  spacing: 8;
  Gtk.Label status_label {}
  Gtk.Button reset_button {
    label: "Reset";
    clicked => $OnReset();
  }
}
```

In `StatusPanel.cs`:

```csharp
using Giral;

[View]
internal sealed partial class StatusPanel : View<Gtk.Box>
{
    protected override void OnInitialized() => StatusLabel.SetLabel("Ready");
    private void OnReset() => StatusLabel.SetLabel("Reset");
}
```

Use a top-level, non-generic partial class. The type argument names the native root, not the type of its parent. Use `Window<TRoot>` for a managed window and `View<TRoot, TViewModel>` for a [model-backed view](bindings.md). Constructor injection is available before widget setup. Wait for `OnInitialized` to access generated members.

By convention the class and Blueprint file have the same name. `DetailsView` can also match `Details.blp`. When names are ambiguous, specify the path and root explicitly, for example `[View("Panels/Status.blp", Root = "status_panel")]`. Give the root an ID and select one compatible top-level object. Give IDs to children you need from C#. `status_label` becomes `StatusLabel`; don't use two IDs that generate the same member.

## Connect signals

Give the emitting widget an ID. For a simple signal such as `clicked`, use `$MethodName()` and an instance `void` handler taking no arguments or the native sender. The generator needs one compatible Gir.Core signal descriptor and one matching handler. Avoid static, generic, overloaded or by-reference handlers.

The [gallery window](../samples/Giral.Gallery/MainWindow.blp) uses these additional forms on the appropriate button, label and window:

```blp
clicked => $OnIncrementAsync(gallery_status) not-swapped;
clicked => $OnIncrementAfter(gallery_status) after;
notify::label => $OnStatusChanged();
close-request => $OnCloseRequest();
```

For a signal without a return value, the view handler can return `Task` or `ValueTask` and accept a final `CancellationToken`. The first example calls `OnIncrementAsync(Gtk.Button sender, Gtk.Label status, CancellationToken cancellationToken)`. The object ID supplies a second widget. By default it comes **before** the sender, as in `OnIncrementAfter(Gtk.Label status, Gtk.Button sender)`. `not-swapped` reverses that order. `after` changes when the handler runs, not its argument order.

Use `notify::label` to listen only to changes of the label property. For a signal with a result, return its exact type synchronously: `private bool OnCloseRequest() => false;` allows the close. See the [matching handlers](../samples/Giral.Gallery/Program.cs). Component template callbacks have a narrower contract: use a `void` instance method with no parameters or just the sender. Neither path provides a general GtkBuilder CScope for arbitrary native callbacks.

Use a [named action](hosting.md#actions-and-shortcuts) when a menu, keyboard shortcut and button should share the operation.

## Choose a lifecycle hook

| Override | Put this work here |
| --- | --- |
| `OnInitialized()` | Configure native widgets and add subscriptions that last for the view. |
| `OnItemInitialized(ItemContext context)` | Configure a reusable list slot, such as its drag handle. |
| `OnViewModelBound()` | Bind to the current model. This can run again when the model changes. |
| `OnActivated()` | Start work that should run only during an active period. |
| `OnDeactivated()` | React to leaving the active period without assuming the view is destroyed. |

These hooks are synchronous. Use scoped operations for asynchronous work, not `async void` lifecycle overrides. See [ownership and retirement](architecture.md).

## Mount a child view

For a slot created in C#, pass its `Gtk.Box` and the parent context to `ChildViewHost`. In an async method on a parent with a box named `panel_slot`:

```csharp
await using var host = new ChildViewHost(PanelSlot, Context);
var panel = await host.ShowAsync<StatusPanel>();
await host.ClearAsync();
```

This demonstrates the whole lifetime, including immediate removal. To leave the panel visible, retain the host for as long as the slot is needed and dispose it asynchronously when finished. Showing a replacement retires the previous child first. Await one transition before requesting the next if order matters.

### Declare the slot in Blueprint

Set `[View(Composable = true)]` on a non-window child to export a native host. Build once to produce the native type information. The [gallery workspace](../samples/Giral.Gallery/PlayerWorkspaceView.blp) embeds one child immediately and defers the inspector:

```blp
using Gtk 4.0;
using GiralGallery 1.0;

Gtk.Box workspace_root {
  orientation: vertical;
  GiralGallery.WorkspaceSurfaceView surface_host {};
  GiralGallery.WorkspaceInspectorView lazy_inspector {
    lazy: true;
  }
}
```

Use your own exported namespace and type names. `NativeNamespace`, `NativeName` and `Lazy` on `[View]` configure a composable host. The host receives the parent's context. Its generated member refers to the host, not the child controller.

- `await LazyInspector.LoadAsync()` mounts the default child, or returns it if already mounted. A host without a default type can't load one.
- `await LazyInspector.ShowAsync<AlternateInspectorView>()` replaces the child with a new controller.
- `await LazyInspector.ClearAsync()` removes the current child and retires its work.

Call these methods on the GTK thread after attachment. Child activation follows the parent. If the user needs Back history rather than a replaceable slot, use [navigation](hosting.md#navigation).

### Share state within one feature

A window-wide service is too broad when two workspaces in one window need independent sessions. Implement `IFeatureScope` on the workspace and register the session there. This fragment assumes an application-defined `WorkspaceSession` and imports `Microsoft.Extensions.DependencyInjection`:

```csharp
[View(Composable = true)]
internal sealed partial class WorkspaceView : View<Gtk.Box>, IFeatureScope
{
    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<WorkspaceSession>();
    }
}
```

The workspace and its descendants can inject the same session. A sibling workspace receives another session. Parent services remain available. Giral disposes feature services after child views and tracked work drain. For an explicit context use `FeatureScope.Create(parent, configureServices)`. See the [workspace controllers](../samples/Giral.Gallery/WorkspaceFeature.cs).

## Expose a model to Blueprint

Use projection when GTK itself should bind native properties. For example, a search entry can write to a managed `Query` and a label can read its derived `Summary`. Mark the notifying model with `[Giral.ProjectModel("GalleryModels", "Form")]`. In the `Query` setter notify for **both** `Query` and `Summary`. See [GalleryForm.cs](../samples/Giral.Gallery/GalleryForm.cs).

```blp
using Gtk 4.0;
using GalleryModels 1.0;

GalleryModels.Form model {}

Gtk.Box search_panel {
  Gtk.Entry query_entry {
    text: bind model.query bidirectional;
  }
  Gtk.Label summary_label {
    label: bind model.summary;
  }
}
```

Use a `View<Gtk.Box, GalleryForm>` controller with the matching model. The projected Builder object is separate from the widget root and needs an ID. When there are multiple matching projections, name exactly one `model` so Giral knows which to attach. The native preparation step needs `g-ir-compiler`. The generated projection attaches the managed instance for the binding lifetime.

Don't rely on nested native projections, cross-project typedef exports or arbitrary computed Blueprint expressions. Use [managed bindings](bindings.md) for nested paths, conversions, validation, asynchronous results and expressions involving multiple values.

## Define a native component

A composite template describes the internals of a native widget. This example uses the names from the gallery's separate [controls library](../samples/Giral.Controls). Put the component and its template in the library, not in the consuming window's project. In `Badge.cs`:

```csharp
using Giral;

[GObject.Subclass<Gtk.Box>("GiralGalleryControlsBadge")]
[Component(NativeNamespace = "GalleryControls")]
[ComponentSignal("toggled")]
public partial class Badge : Gtk.Box
{
    [ComponentProperty(Construct = true)]
    public partial string CaptionText { get; set; }

    private void OnToggleClicked() => EmitToggled();
}
```

In `Badge.blp`:

```blp
using Gtk 4.0;

template $GiralGalleryControlsBadge : Gtk.Box {
  Gtk.Button toggle {
    label: bind template.caption-text;
    clicked => $OnToggleClicked();
  }
}
```

The class must be top-level, concrete, non-generic and partial. Declare one matching template. Public partial properties need public `get` and `set`, not `init`. Supported types are `string`, `bool`, `int`, `uint` and `double`. `CaptionText` exports `caption-text`; `Construct = true` allows construction-time assignment. Component signals currently have no payload and return `void`.

The GObject name combines `Giral`, the namespace and the component name. Use that full name in both the subclass attribute and the template, with the same parent type. Blueprint consumers use the shorter **namespace and class** instead.

Reference the controls project from the app and build the library. Add `using GalleryControls 1.0;` at the top of the consuming Blueprint file. Put this child in the window's layout and define an instance method `private void OnBadgeToggled()` in its controller:

```blp
GalleryControls.Badge badge {
  caption-text: "Toggle";
  toggled => $OnBadgeToggled();
}
```

The [gallery window](../samples/Giral.Gallery/MainWindow.blp) also uses a derived badge. A project reference lets the build discover the library's exported type information. The tooling typelib doesn't replace the runtime assembly.

[Back to Giral](../README.md)
