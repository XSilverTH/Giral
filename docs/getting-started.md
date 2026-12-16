# Build a click counter

Start with the GTK template, then connect a Blueprint button to a C# method. You'll end up with a window that counts clicks. You don't need a view model, a command library or a separate UI loader for this example.

## Install the tools

Use a Linux x64 desktop with a D-Bus session and the stable .NET 10 SDK. Install GTK 4 and its development files and introspection data. Add Libadwaita 1 if you want to run the gallery or use the Adwaita template. Package names vary by distribution. Check that these tools are on `PATH`:

```sh
dotnet --list-sdks
blueprint-compiler --version
glib-compile-resources --version
g-ir-compiler --version
```

The Blueprint compiler translates `.blp` files into GtkBuilder UI. GLib packages the UI and assets. `g-ir-compiler` builds typelibs for projects that export native types. For translations, install GNU gettext (`msgfmt`) too. See [Build and tooling](build.md) for the reference versions and tool overrides.

## Create the app

Install the alpha templates from NuGet.org and create a GTK project outside the Giral checkout:

```sh
dotnet new install Giral.Templates@0.1.0-alpha.10
dotnet new giral-gtk -n ClickCounter --applicationId org.example.ClickCounter
cd ClickCounter
dotnet run
```

Close the starter window before editing the files.

## Give the label an ID and connect the button

Replace `MainWindow.blp` with:

```blp
using Gtk 4.0;

Gtk.Window main_window {
  title: "Click counter";
  child: Gtk.Box {
    orientation: vertical;
    spacing: 12;
    margin-top: 24;
    margin-bottom: 24;
    margin-start: 24;
    margin-end: 24;

    Gtk.Label count_label {
      label: "Clicks: 0";
    }

    Gtk.Button count_button {
      label: "Count a click";
      clicked => $OnCountClicked();
    }
  };
}
```

Replace `Program.cs` with:

```csharp
using Giral;

var builder = GtkApplication.CreateBuilder("org.example.ClickCounter", args)
    .UseMainWindow<MainWindow>();

return builder.Build().Run();

[View]
sealed partial class MainWindow : Window<Gtk.Window>
{
    private int clicks;

    private void OnCountClicked()
    {
        clicks++;
        CountLabel.SetLabel($"Clicks: {clicks}");
    }
}
```

Run `dotnet run`. Click **Count a click** twice. The label should read **Clicks: 2**. The count belongs to this window, so it starts at zero on the next run.

Three names connect the files. `MainWindow` selects `MainWindow.blp` by convention. `count_label` becomes the typed member `CountLabel`. The `clicked` signal names the instance method `OnCountClicked`. The generator supplies the other part of the `partial` class, so don't declare a second `CountLabel` field or subscribe to the click again.

## Choose a different starting point

- **Libadwaita:** use `dotnet new giral-adwaita -n Notes --applicationId org.example.Notes` instead of `giral-gtk`. Keep the template's `Giral.Adwaita` import, `AdwaitaApplication.CreateBuilder` call and `Window<Adw.ApplicationWindow>` base. Copy the counter field and method into that class. In the counter Blueprint add `using Adw 1;`, change `Gtk.Window` to `Adw.ApplicationWindow` and put the box in `content:`, not `child:`.
- **Existing .NET 10 executable:** run `dotnet add package Giral --version 0.1.0-alpha.10` or add the corresponding `Giral.Adwaita` package. Enable implicit usings and nullable reference types as in the templates. Add the two files above in place of your sample entry point and UI. Keep only one application entry point.
- **Another view:** run `dotnet new giral-view -n DetailsView` inside the app project. Creating the files doesn't display the view. [Mount it in a parent](views.md) or [navigate to it](hosting.md#navigation).

If restore can't find `Giral`, run `dotnet nuget list source` from the app directory and check that NuGet.org is enabled. If restore succeeds but the UI won't compile, start with the [build diagnostics](build.md#diagnose-a-build-failure).

[Back to Giral](../README.md)
