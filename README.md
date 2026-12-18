# Giral

Giral is a C# framework for building native GTK 4 applications with .NET 10. You describe widgets in standard [Blueprint](https://gnome.pages.gitlab.gnome.org/blueprint-compiler/), then use them from a partial C# class. Giral runs the official Blueprint compiler and generates typed members and signal connections. The widgets are ordinary [Gir.Core](https://gircore.github.io/) objects. Libadwaita is optional.

**[Build your first window](https://github.com/XSilverTH/Giral/blob/main/docs/getting-started.md)** · [Browse the gallery](https://github.com/XSilverTH/Giral/tree/main/samples/Giral.Gallery) · [Preview status](https://github.com/XSilverTH/Giral/blob/main/STATUS.md)

This is an experimental Linux x64 alpha. APIs may change. Install the [native prerequisites](https://github.com/XSilverTH/Giral/blob/main/docs/build.md#development-environment) first, then create a GTK app:

```sh
dotnet new install Giral.Templates@0.1.0-alpha.11
dotnet new giral-gtk -n Hello
dotnet run --project Hello
```

For Libadwaita, use `giral-adwaita` instead. Existing apps can reference [Giral](https://www.nuget.org/packages/Giral) or [Giral.Adwaita](https://www.nuget.org/packages/Giral.Adwaita) directly.

## From a button to a C# method

In `MainWindow.blp`, give the button an ID and name its click handler:

```blp
using Gtk 4.0;

Gtk.Window main_window {
  title: "Giral";
  child: Gtk.Button greeting_button {
    label: "Say hello";
    clicked => $OnGreet();
  };
}
```

In `Program.cs`, use the generated `GreetingButton` member directly:

```csharp
using Giral;

var builder = GtkApplication.CreateBuilder("org.example.Greeting", args)
    .UseMainWindow<MainWindow>();
return builder.Build().Run();

[View]
sealed partial class MainWindow : Window<Gtk.Window>
{
    private void OnGreet() => GreetingButton.SetLabel("Hello!");
}
```

The window is a managed controller over a `Gtk.Window`. You can start with event handlers like this one, inject services through the constructor, or bind widgets to a notifying model. You don't need an MVVM library.

## User guide

| I want to… | Read |
| --- | --- |
| Install the tools, create a project and run it | [Build a click counter](https://github.com/XSilverTH/Giral/blob/main/docs/getting-started.md) |
| Connect signals, embed views or define a native widget | [Views and composition](https://github.com/XSilverTH/Giral/blob/main/docs/views.md) |
| Open windows, route commands, add shortcuts or navigate between pages | [Application hosting](https://github.com/XSilverTH/Giral/blob/main/docs/hosting.md) |
| Edit a model, validate input or load results asynchronously | [Bindings and observation](https://github.com/XSilverTH/Giral/blob/main/docs/bindings.md) |
| Display a list, grid or table with selection and paging | [Collections and item templates](https://github.com/XSilverTH/Giral/blob/main/docs/collections.md) |
| Load CSS, pick files, show dialogs or remember window size | [Desktop integration](https://github.com/XSilverTH/Giral/blob/main/docs/desktop.md) |
| Translate Blueprint and C# strings | [Gettext localization](https://github.com/XSilverTH/Giral/blob/main/docs/localization.md) |
| Fix build errors, configure an editor or publish with NativeAOT | [Build and deployment](https://github.com/XSilverTH/Giral/blob/main/docs/build.md) |
| Understand generated code, ownership and cancellation | [Architecture and lifetimes](https://github.com/XSilverTH/Giral/blob/main/docs/architecture.md) |

## Run the examples

From a checkout with the [native prerequisites](https://github.com/XSilverTH/Giral/blob/main/docs/build.md#development-environment) installed, run one of these commands in a graphical session:

```sh
dotnet run --project samples/Giral.Hello
dotnet run --project samples/Giral.Gallery
```

Start with Hello for a small GTK app. Open the Adwaita gallery to explore how the same pieces work together in a larger application. The gallery uses project references, so you can run it without installing the templates or configuring a local package feed.
