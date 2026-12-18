# Desktop integration

Use the core `Giral` package for resources, files, clipboard text, URI launching and window state. Add `Giral.Adwaita` and import its namespace for Adwaita dialogs, toasts and appearance. The fragments below assume you're on the GTK thread and have a parent `Gtk.Window` named `window` and its `ViewContext` named `context`. In a managed window use `Root` and `Context`.

## Bundle assets and load CSS

Put a stylesheet in `Assets/app.css`. With Blueprint enabled, files under `Assets/` are included by default. Configure the app before `Build()`:

```csharp
builder.UseMetadata("Notes")
    .UseCss("Assets/app.css")
    .UseIconPath("Assets/icons");
```

Omit `UseIconPath` if you don't ship icons. These are **resource paths**, not paths relative to the working directory. The default prefix is `/giral/<assembly-name>` in the main window's assembly, falling back to the entry assembly. Use `UseResources(prefix, assembly)` to select another resource bundle. CSS and icon registrations can also specify their own assembly and prefix.

To add a directory or exclude a file, edit the project file:

```xml
<ItemGroup>
  <GiralAsset Include="Styles/**/*" />
  <GiralAsset Remove="Assets/private.txt" />
</ItemGroup>
```

Set `GiralEnableDefaultAssets` to `false` to select all assets explicitly. `ApplicationResources.GetText`, `GetBytes` and `OpenRead` read bundled content. `GetBytes` copies the data; `OpenRead` provides a read-only memory stream. Use a non-root prefix and relative paths without empty, `.` or `..` segments. CSS providers registered through `AddCss` are removed when their owning lifetime ends.

## Pick a file

```csharp
var picker = new FilePicker(window, context);
var file = await picker.OpenAsync("Choose a file", context.Lifetime.CancellationToken);
if (file is not null)
    Console.WriteLine(file.GetBasename());
```

The result is a Gio file, not a guaranteed local filesystem path. Handle a dismissed picker before using the result. Pass a cancellation token so the operation can stop when its owner closes.

Use `OpenMultipleAsync` for a batch, `SaveAsync` to choose a destination or `SelectFolderAsync` for a directory. Choosing a save destination doesn't write the file. Options control the title, accept label, modality and initial location. Choose either a native initial object or its path equivalent, not both. File dialogs also support filters, a default filter and native `Gtk.FileDialog` configuration. Folder selection doesn't take file filters or an initial filename.

## Display an animated image

Attach `AnimatedImage` to a `Gtk.Picture` from Blueprint or C#. Create, load and dispose it on the GTK thread. Use one controller per picture.

```csharp
using Giral.Controls;

// picture is a Gtk.Picture in the view.
var animation = new AnimatedImage(picture);
context.Lifetime.OnRetire(animation.Dispose);
animation.PlaybackFailed += (_, error) => Console.Error.WriteLine(error.Message);
await animation.LoadAsync(localPath, context.Lifetime.CancellationToken);
```

Pass a local filesystem path. `LoadAsync` completes when the first frame is available, even before the picture is mapped. Handle load errors by awaiting it. A later decoding error raises `PlaybackFailed` on the GTK thread and leaves the last good frame in place. A new load replaces the old one. Disposing cancels any pending load, stops animation and removes the controller's frame.

Playback loops while the picture is mapped and GTK animations are enabled. When either changes, the current frame stays visible without an animation timer. The picture's `content-fit` still controls layout; the default `contain` preserves the aspect ratio.

GIF and WebP files can be up to 16 MiB with dimensions up to 2048 × 2048 pixels. Install Glycin 2 (`libglycin-2.so.0`) with its GIF/WebP loader and the sandbox backend required by your environment. If decoding is unavailable, `LoadAsync` fails. No network request is made.

## Copy text or open a link

```csharp
var clipboard = new TextClipboard(window, context);
clipboard.SetText("https://example.org/");
var text = await clipboard.ReadTextAsync();

var launcher = new UriLauncher(window, context);
await launcher.LaunchAsync(new Uri("https://example.org/"), context.Lifetime.CancellationToken);
```

`UriLauncher` requires an absolute URI and delegates to the desktop handler. Check user-provided schemes before launching. Both reads and launches accept cancellation tokens. Test actual portal selection and external launches on your target desktop: the repository's isolated GTK checks don't verify either interaction.

## Remember a window's size

Attach tracking before presenting the window. Supply a writable application-state path and a stable key for each window role:

```csharp
var store = new JsonWindowStateStore(path);
WindowStateTracking.Attach(window, context, store, "editor");
```

Giral tracks normal size, maximized state and fullscreen, not screen position. Use `WindowStateOptions.WithoutFullscreen` for a player that enters fullscreen temporarily. Implement `IWindowStateStore` to use a different persistence mechanism. The JSON store writes atomically. Malformed data loads as absent and the store refuses to overwrite corrupt data; preserve or repair that file before trying to save again.

## Ask for confirmation with Adwaita

Create the dialog service from the parent. This example distinguishes dismissing the dialog from explicitly selecting Cancel:

```csharp
var dialogs = window.CreateDialogs(context);
var result = await dialogs.ShowAsync<bool>(
    "Discard changes?",
    "Your unsaved edits will be lost.",
    [
        new DialogResponse<bool>("cancel", "Cancel", false),
        new DialogResponse<bool>("discard", "Discard", true)
    ],
    context.Lifetime.CancellationToken);

if (result is { HasResponse: true, Value: true })
    Console.WriteLine("Discard confirmed");
```

A dismissed alert has `HasResponse == false`. For a dialog with its own Blueprint content and injected services, see the [managed preferences controller](../samples/Giral.Gallery/GalleryDialogs.cs) and [template](../samples/Giral.Gallery/GalleryPreferencesDialog.blp). A managed dialog ticket represents the close/result lifecycle. Normal `Close()` respects native `CanClose`, so a request to close isn't proof that the dialog closed.

## Show a toast or follow the color scheme

Given an `Adw.ToastOverlay` named `overlay` and an application method `Undo`:

```csharp
var toasts = overlay.CreateToasts(context);
toasts.Show("Saved");
toasts.ShowAction("Moved to trash", "Undo", () => Undo());
```

`ToastOptions` defaults to normal priority, five seconds and markup enabled. Use a timeout of zero for a persistent toast. Disable markup or escape untrusted text. Action callbacks detach on dismissal or lifetime retirement. You can also supply a Gio action and target.

```csharp
var appearance = new Appearance(context);
using var watch = appearance.Watch(() => UpdateAppearance());
appearance.Scheme = Adw.ColorScheme.ForceDark;
```

`Scheme` changes the process-wide preference. Read `Dark` and `HighContrast` for the effective state in your `UpdateAppearance` method. Keep the watch alive while you need notifications; disposing it ends observation early. The context lifetime also removes it.

See [GalleryDesktop](../samples/Giral.Gallery/GalleryDesktop.cs) for a group of services sharing a child context. For translated labels and messages, see [Localization](localization.md).

[Back to Giral](../README.md)
