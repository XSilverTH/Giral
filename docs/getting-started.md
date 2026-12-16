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

## Create a local package feed

These instructions use the preview packages built from a checkout of Giral. Run the commands in one shell so the absolute feed path remains available after you change directories.

```sh
git clone https://github.com/XSilverTH/Giral.git
cd Giral
feed="$PWD/artifacts/feed"
version=0.1.0-alpha.9
mkdir -p "$feed"
dotnet pack src/Giral -o "$feed" -p:PackageVersion="$version"
dotnet pack src/Giral.Adwaita -o "$feed" -p:PackageVersion="$version"
dotnet pack templates/Giral.Templates.csproj -o "$feed" -p:PackageVersion="$version"
dotnet new install "$feed/Giral.Templates.$version.nupkg"
```

Installing the templates teaches `dotnet new` how to create files. It doesn't register the feed for package restore. Create the application **outside the Giral checkout** so it doesn't inherit the repository's build settings:

```sh
cd ..
dotnet new giral-gtk -n ClickCounter --applicationId org.example.ClickCounter
cd ClickCounter
```

Open `ClickCounter.csproj`. Set the `GiralVersion` property to the version you packed, even if the template supplied an older default. The relevant lines should read:

```xml
<GiralVersion Condition="'$(GiralVersion)' == ''">0.1.0-alpha.9</GiralVersion>
```

Create a project-local NuGet configuration. The standard configuration includes NuGet.org for Gir.Core and other dependencies; add the directory containing the Giral packages alongside it.

```sh
dotnet new nugetconfig
dotnet nuget add source "$feed" --name GiralLocal --configfile nuget.config
dotnet restore
```

The feed path is local to your machine. If you share this project, give other developers a way to populate the feed rather than committing your absolute path.

Replace the starter files below **before the first build**. Blueprint 0.22.2 rejects the GTK template's closing `};` after the anonymous label. The counter uses named widgets and standard child declarations instead.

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

- **Libadwaita:** use `dotnet new giral-adwaita -n Notes --applicationId org.example.Notes` instead of `giral-gtk`. Repeat the version and feed setup in `Notes`. Keep the template's `Giral.Adwaita` import, `AdwaitaApplication.CreateBuilder` call and `Window<Adw.ApplicationWindow>` base. Copy the counter field and method into that class. In the counter Blueprint add `using Adw 1;`, change `Gtk.Window` to `Adw.ApplicationWindow` and put the box in `content:`, not `child:`.
- **Existing .NET 10 executable:** configure the feed and add `dotnet add package Giral --version 0.1.0-alpha.9` or the corresponding `Giral.Adwaita` package. Enable implicit usings and nullable reference types as in the templates. Add the two files above in place of your sample entry point and UI. Keep only one application entry point.
- **Another view:** run `dotnet new giral-view -n DetailsView` inside the app project. Creating the files doesn't display the view. [Mount it in a parent](views.md) or [navigate to it](hosting.md#navigation).

If restore can't find `Giral`, compare the version in the generated project with the filenames in the feed and run `dotnet nuget list source` from the app directory. If restore succeeds but the UI won't compile, start with the [build diagnostics](build.md#diagnose-a-build-failure).

[Back to Giral](../README.md)
