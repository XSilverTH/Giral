# Translate Blueprint and C# with gettext

Giral uses semantic keys such as `home.title`. The source catalog supplies the visible text, so changing an English sentence doesn't require renaming a key in every view. The same catalog generates the `Giral.Strings` API and supplies GtkBuilder translations.

## Configure the catalog

Install GNU gettext so `msgfmt` is available. In `Program.cs`, before `Build()`, add:

```csharp
builder.UseLocalization("Locales", domain: "notes");
```

The first argument is the translations directory. `sourcePoFile` defaults to `en.po` inside it. Without an explicit `domain`, Giral uses the application ID. Keep the directory, source filename and domain consistent between build and runtime. `localeDirectory` overrides the inferred runtime location for external catalogs.

Create `Locales/en.po` in the app project:

```po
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

For another language, create a sibling file such as `Locales/de.po`. Keep the same keys, contexts and format placeholders. Set the language's plural rules in the header and translate the `msgstr` values. For example, this entry translates the window title:

```po
msgid "home.title"
msgstr "Willkommen"
```

## Use keys in the UI

In Blueprint use `_()` for an ordinary key and `C_()` for a context and key. This can replace the contents of a GTK window's `.blp` file if its controller doesn't depend on other widget IDs:

```blp
using Gtk 4.0;

Gtk.Window main_window {
  title: _("home.title");
  child: Gtk.Button {
    label: C_("toolbar", "action.save");
  };
}
```

In C#, import `Giral`. Dots become nested members. Formatted strings take arguments, plurals take a count and contextual entries live under `Strings.Contexts`. Given two labels, a user name and an item collection:

```csharp
TitleLabel.SetLabel(Strings.Home.Greeting(userName));
CountLabel.SetLabel(Strings.Items.Count(items.Count));
var saveLabel = Strings.Contexts.Toolbar.Action.Save;
```

With the English source above, `Strings.Items.Count(1)` produces `1 item` and `Strings.Items.Count(2)` produces `2 items`. Pass the number rather than selecting a singular or plural key yourself. Languages can have more than two forms.

## Build and distribute translations

Run `dotnet build`. Giral checks Blueprint key references against the source catalog, generates typed members with format-argument checks and compiles catalogs with `msgfmt`. For the German example, the output layout is `Locales/de/LC_MESSAGES/notes.mo`. Ship the locale tree with the app, preserving that layout.

For a distribution without separate catalog files, use `builder.UseLocalization("Locales", domain: "notes", embedTranslations: true)` instead. Giral embeds the catalogs and extracts them to the user's cache at runtime. Account for writable cache storage even when the app directory is read-only.

Missing, empty and fuzzy non-source entries fall back to source translations. Generated strings and `NativeLocalization` also provide source-language fallback under the `C` locale. If you see English instead of a translation, check the active locale, domain, catalog location and `fuzzy` flags before changing the key. For `GIRAL050`, check the exact key **and** context in the source catalog. See [build diagnostics](build.md#diagnose-a-build-failure).

[Back to Giral](../README.md)
