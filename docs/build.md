# Build, diagnose and publish a Giral app

Build from the directory containing your app's `.csproj`. A normal `dotnet build` processes Blueprint, resources, native type declarations and any configured gettext catalogs. You don't need to run a separate UI compiler before each build.

## Development environment

The preview targets Linux x64. The reference environment uses the stable .NET 10 SDK, Gir.Core GTK and Adwaita 0.8.1, GTK 4.24.2, Libadwaita 1.10.0, GLib 2.90.2 and Blueprint 0.22.2. The checkout starts at SDK 10.0.100 and rolls forward within .NET 10 feature bands. It pins Microsoft.Extensions.DependencyInjection 10.0.14 and Microsoft.CodeAnalysis.CSharp 4.14.0. These are reference versions, not a tested range of minimums or a compatibility claim for other platforms.

Install the native libraries and introspection data for every namespace imported by your Blueprint files. GTK-only apps needn't initialize Adwaita. Use a desktop D-Bus session for single-instance activation and command forwarding.

| Executable | Needed for | MSBuild override |
| --- | --- | --- |
| `blueprint-compiler` | Compile standard Blueprint | `GiralBlueprintCompiler` |
| `glib-compile-resources` | Bundle GtkBuilder UI and assets | `GiralResourceCompiler` |
| `g-ir-compiler` | Generate native typelibs | `GiralGirCompiler` |
| `msgfmt` | Compile gettext catalogs | `GiralMsgfmtCompiler` |

If an executable isn't on the build process's `PATH`, supply its location, for example `dotnet build -p:GiralBlueprintCompiler=/opt/blueprint/bin/blueprint-compiler`. An editor launched from the desktop may have a different environment from your shell.

## Project settings

Set properties inside a project `PropertyGroup`. The app templates already opt into normal processing through their package references.

| Setting | Behavior |
| --- | --- |
| `GiralBlueprint` | Enabled for consumer projects by default. Set `false` to opt out of Blueprint integration. |
| `GiralNativeModels` | Defaults on with Blueprint. Don't disable it if you need generated native types or projections. |
| `GiralNativeNamespace` | Supplies the default namespace for exported native types. |
| `GiralEnableDefaultAssets` | Includes `Assets/**/*` by default. Set `false` for explicit `GiralAsset` items only. |
| `GiralVersion` | Package-version property in generated app templates. Set it to the preview in your feed. It isn't a runtime version selector. |

Use a project reference for a separate [component library](views.md#define-a-native-component). A normal build gathers type maps and typelib directories from referenced Blueprint projects. Those files let the compiler understand the namespace. They don't provide the implementation of the widget at runtime.

## Editor behavior

The C# generator receives live `.blp` and `.po` files as Roslyn additional files. It can update members, bindings, diagnostics and `Giral.Strings` while you edit. Design-time builds avoid running the native toolchain. A full build remains authoritative for Blueprint syntax and installed native types.

After adding, renaming or removing a `[ProjectModel]`, `[TemplateFactory]` or composable view, build once to refresh the prerequisite native subclasses. If an external Blueprint language server can't find a project-defined namespace, run:

```sh
dotnet msbuild -t:GiralDescribeBlueprint
```

Use the reported source and resource mappings to identify the file being compiled. Add the reported typelib directories to the `GI_TYPELIB_PATH` seen by the language server. Giral doesn't bundle a Blueprint language server or hot reload. Editing a file doesn't change an already running window.

## Diagnose a build failure

Read the first tool or Giral diagnostic before fixing downstream missing-member errors. Generated files in `obj/` are outputs, not the place to fix declarations.

| Symptom | What to check |
| --- | --- |
| Package restore can't find the preview | Compare the generated project version with the local feed. Installing `Giral.Templates` doesn't configure restore. See [local setup](getting-started.md#create-a-local-package-feed). |
| `GIRAL002` or a Blueprint compiler error | Check the reported `.blp` path, syntax, namespace versions, native tools and imported typelibs. |
| Missing widget member | Match the view class to the file, give the object an ID, check Pascal-case collisions and use `Root` for the selected root itself. |
| `GIRAL006` | Check the signal owner ID, handler name, sender/peer order and return type. See [signals](views.md#connect-signals). |
| `GIRAL008` or `GIRAL009` | Compare projection and native declarations with the view model, namespace and Builder IDs. |
| `GIRAL020`–`GIRAL025` | Compare the component template name and parent with the subclass and check generated child and property names. |
| `GIRAL030`–`GIRAL034` | Keep selectors inline, use accessible types and check whether the selected properties support the requested direction. |
| `GIRAL040`–`GIRAL043` | Inspect action declarations, signatures and shortcuts. |
| `GIRAL050`–`GIRAL052` | Check [catalog keys, contexts and generated names](localization.md). |
| Selector throws `NotSupportedException` | Check that the generator runs in the calling project. Pass an inline selector or use a `BindingEndpoint<T>` for runtime wiring. |

## Publish for Linux x64

Install the [.NET NativeAOT prerequisites for Linux](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites). From the app directory:

```sh
dotnet publish -c Release -r linux-x64 -p:PublishAot=true
```

Run the executable in `bin/Release/net10.0/linux-x64/publish/` on a machine with the target native libraries and a graphical session. NativeAOT compiles the managed code. It doesn't bundle the GTK desktop stack. Ship any external [locale catalogs](localization.md#build-and-distribute-translations) and application data alongside the executable. Assets in the compiled GResource don't need a second loose copy.

Exercise startup, a second invocation, view creation, native callbacks and shutdown in the published app. Test any portal or desktop handler on the environment where you'll ship it. For commands that exercise Giral's own gallery, see [project verification](../STATUS.md).

[Back to Giral](../README.md)
