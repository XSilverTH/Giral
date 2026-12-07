using Giral;
using Giral.Localization;

if (args is ["--unit"])
{
    RunUnitChecks();
    Console.WriteLine("localization-unit: ok");
    return 0;
}

var builder = GtkApplication.CreateBuilder("org.giral.LocalizationTests", args)
    .UseMainWindow<LocalizationWindow>()
    .UseLocalization("giral-l10n-tests", "Locales/en.po", "Locales")
    .UseErrorHandler(static report => Console.Error.WriteLine($"l10n-tests: {report}"))
    .UseCommandLine((application, commandArgs) =>
    {
        if (commandArgs is ["--smoke", var mode])
        {
            var window = application.OpenWindow<LocalizationWindow>();
            try
            {
                VerifyRuntimeWindow(window, mode);
                Console.WriteLine($"localization-smoke-{mode}: ok");
                return 0;
            }
            finally
            {
                window.Root.Close();
            }
        }
        return 2;
    });

return builder.Build().Run();

static void RunUnitChecks()
{
    // 1. Pre-startup Strings fallback (no NativeLocalization active yet)
    Require(Strings.About == "About Giral", "Pre-startup top-level Strings fallback failed.");
    Require(Strings.App.Title == "Localization Test Window", "Pre-startup nested Strings fallback failed.");
    Require(Strings.App.Window.Subtitle == "Semantic keys active", "Pre-startup multi-level Strings fallback failed.");
    Require(Strings.App.Class.Default == "Keyword Path", "Keyword-named nested path failed.");
    Require(Strings.User._2faCode == "Two-Factor Code", "Digit-prefixed identifier escaping failed.");
    Require(Strings.Menu.Equals == "Equals Label", "System.Object.Equals name hiding failed.");
    Require(Strings.Menu.ToString == "ToString Label", "System.Object.ToString name hiding failed.");
    Require(Strings.App.App2 == "Enclosing Name Collision", "Enclosing class name collision failed.");
    Require(Strings.Group2 == "Group Leaf" && Strings.Group.Item == "Group Child", "Leaf vs group collision failed.");
    Require(Strings.Collision.SaveFile == "Save Hyphen" && Strings.Collision.SaveFile2 == "Save Underscore", "Sibling collision failed.");
    Require(Strings.Home.Greeting("Ada") == "Hello, Ada!", "1-arg format method failed.");
    Require(Strings.Home.Range(1, 5, 10) == "Showing 1 to 5 of 10", "3-arg format method failed.");
    Require(Strings.Home.EscapedBraces == "Use {{0}} literally", "Escaped braces arity-0 property failed.");
    Require(Strings.Items.Count(0) == "0 items", "Plural count=0 fallback failed.");
    Require(Strings.Items.Count(1) == "1 item", "Plural count=1 fallback failed.");
    Require(Strings.Items.Count(4) == "4 items", "Plural count=4 fallback failed.");
    Require(Strings.Items.Selected(1, "Inbox") == "1 item selected in Inbox", "Plural+arg count=1 failed.");
    Require(Strings.Items.Selected(3, "Inbox") == "3 items selected in Inbox", "Plural+arg count=3 failed.");
    Require(Strings.Items.Badge(1) == "Item" && Strings.Items.Badge(2) == "Items", "Arity-0 plural failed.");
    Require(Strings.Contexts.Menu.File.Open == "Open File", "Single-segment context nesting failed.");
    Require(Strings.Contexts.Nav.Menu.Items.Count(2) == "2 nav items", "Multi-segment context plural failed.");

    // 2. PoCatalog parsing tests
    var samplePo = """
        # Translator comment
        #. Extracted comment
        #: Main.blp:10
        msgid ""
        msgstr ""
        "Content-Type: text/plain; charset=UTF-8\n"
        "Plural-Forms: nplurals=3; plural=(n%10==1 && n%100!=11 ? 0 : n%10>=2 && n%10<=4 && (n%100<10 || n%100>=20) ? 1 : 2);\n"

        #| msgid "old.key"
        msgid "multiline.key"
        msgstr ""
        "Line 1\n"
        "Line 2\t\"quoted\" \\slash \x41 \102"

        #, fuzzy
        msgid "fuzzy.key"
        msgstr "Old translation"

        #~ msgid "obsolete.key"
        #~ msgstr "Ignored obsolete"

        msgctxt "dialog"
        msgid "ok"
        msgstr "Confirm"
        """;

    var parsed = PoCatalog.Parse(samplePo, out var parseErrors);
    Require(parsed is not null && parseErrors.Count == 0, "Valid PO catalog failed to parse.");
    Require(parsed!.Nplurals == 3, $"Expected nplurals=3, got {parsed.Nplurals}.");
    Require(parsed.Entries.Count == 3, $"Expected 3 active entries (ignoring #~), got {parsed.Entries.Count}.");
    Require(parsed.TryGetEntry(null, "multiline.key", out var multiline) &&
            multiline.Translation == "Line 1\nLine 2\t\"quoted\" \\slash A B",
            $"Unexpected multiline/escape value: '{multiline?.Translation}'.");
    Require(parsed.TryGetEntry(null, "fuzzy.key", out var fuzzy) && fuzzy.IsFuzzy && !fuzzy.IsTranslated,
            "Fuzzy entry was not marked untranslated.");
    Require(parsed.TryGetEntry("dialog", "ok", out var ctxOk) && ctxOk.Translation == "Confirm",
            "Contextual PO entry failed.");

    // Duplicate & syntax errors
    var dupPo = """
        msgid "dup.key"
        msgstr "First"

        msgid "dup.key"
        msgstr "Second"
        """;
    Require(PoCatalog.Parse(dupPo, out var dupErrors) is null && dupErrors.Count == 1 && dupErrors[0].Line == 4,
            "Duplicate PO entry did not report expected line error.");

    var badSyntaxPo = """
        msgid "broken"
        msgstr "unterminated
        """;
    Require(PoCatalog.Parse(badSyntaxPo, out var syntaxErrors) is null && syntaxErrors.Count > 0,
            "Unterminated PO string did not produce parse error.");

    // Placeholder analysis
    Require(PoCatalog.AnalyzePlaceholders("No args").Arity == 0, "Plain text arity != 0.");
    Require(PoCatalog.AnalyzePlaceholders("Hi {0} and {2:N0}").Arity == 3, "Sparse placeholder arity != 3.");
    Require(PoCatalog.AnalyzePlaceholders("{{0}}").Arity == 0, "Escaped braces arity != 0.");
    Require(!PoCatalog.AnalyzePlaceholders("Hi {0} and {bad}").IsValid, "Invalid placeholder with {0} should fail.");
    Require(PoCatalog.AnalyzePlaceholders("Literal {json}").IsValid && PoCatalog.AnalyzePlaceholders("Literal {json}").Arity == 0,
            "Plain non-format braces should stay arity 0.");

    // Plural evaluator (Slavic 3-form expression)
    Require(PoCatalog.EvaluatePluralIndex(parsed.PluralExpression, parsed.Nplurals, 1) == 0, "Plural n=1 != 0");
    Require(PoCatalog.EvaluatePluralIndex(parsed.PluralExpression, parsed.Nplurals, 2) == 1, "Plural n=2 != 1");
    Require(PoCatalog.EvaluatePluralIndex(parsed.PluralExpression, parsed.Nplurals, 5) == 2, "Plural n=5 != 2");
    Require(PoCatalog.EvaluatePluralIndex(parsed.PluralExpression, parsed.Nplurals, 11) == 2, "Plural n=11 != 2");
    Require(PoCatalog.EvaluatePluralIndex(parsed.PluralExpression, parsed.Nplurals, 21) == 0, "Plural n=21 != 0");

    // MergeWithSource (target nplurals=1, fuzzy, untranslated, missing)
    var sourceCat = PoCatalog.Parse("""
        msgid ""
        msgstr ""
        "Content-Type: text/plain; charset=UTF-8\n"
        "Plural-Forms: nplurals=2; plural=(n != 1);\n"

        msgid "a"
        msgstr "A"

        msgid "b"
        msgstr "B"

        msgid "c"
        msgid_plural "c.plural"
        msgstr[0] "{0} thing"
        msgstr[1] "{0} things"
        """, out _)!;
    var targetCat = PoCatalog.Parse("""
        msgid ""
        msgstr ""
        "Content-Type: text/plain; charset=UTF-8\n"
        "Plural-Forms: nplurals=1; plural=0;\n"

        msgid "a"
        msgstr "JA-A"

        #, fuzzy
        msgid "b"
        msgstr "Old"
        """, out _)!;
    var mergedText = PoCatalog.MergeWithSource(targetCat, sourceCat);
    var mergedCat = PoCatalog.Parse(mergedText, out var mergedErrs);
    Require(mergedCat is not null && mergedErrs.Count == 0, "Merged PO failed to parse.");
    Require(mergedCat!.TryGetEntry(null, "a", out var mA) && mA.Translation == "JA-A", "Translated entry was overwritten.");
    Require(mergedCat.TryGetEntry(null, "b", out var mB) && mB.IsTranslated && mB.Translation == "B", "Fuzzy entry did not fall back to source.");
    Require(mergedCat.TryGetEntry(null, "c", out var mC) && mC.IsTranslated && mC.PluralTranslations.Count == 1 && mC.PluralTranslations[0] == "{0} things",
            "Missing plural entry was not adjusted to target nplurals=1.");

    // 3. Standalone NativeLocalization in C locale reading compiled source .mo from disk (no Strings registration for this separate domain!)
    var previousLcAll = Environment.GetEnvironmentVariable("LC_ALL");
    try
    {
        Environment.SetEnvironmentVariable("LC_ALL", "C");
        var localesDir = Path.Combine(AppContext.BaseDirectory, "Locales");
        // Verify NativeLocalization with giral-l10n-tests under C locale
        using (var loc = new NativeLocalization("giral-l10n-tests", localesDir, "en"))
        {
            Require(loc.Gettext("app.title") == "Localization Test Window",
                $"1-arg Gettext in C locale leaked raw key or wrong text: '{loc.Gettext("app.title")}'.");
            Require(loc.Gettext("ui.context_button", fallback: null, context: "toolbar") == "Toolbar Context Action",
                "Context Gettext in C locale failed.");
            Require(loc.Plural("items.count", "items.count.plural", 1) == "{0} item",
                $"3-arg Plural(1) in C locale failed: '{loc.Plural("items.count", "items.count.plural", 1)}'.");
            Require(loc.Plural("items.count", "items.count.plural", 5) == "{0} items",
                $"3-arg Plural(5) in C locale failed: '{loc.Plural("items.count", "items.count.plural", 5)}'.");
        }

        // Verify standalone NativeLocalization with unknown domain name using explicit fallback in C locale
        using (var standalone = new NativeLocalization("nonexistent-domain"))
        {
            Require(standalone.Gettext("raw.key", "Source Fallback") == "Source Fallback",
                "Explicit fallback Gettext in C locale failed.");
            Require(standalone.Plural("raw.singular", "raw.plural", 1, "One", "Many") == "One",
                "Explicit fallback Plural(1) in C locale failed.");
            Require(standalone.Plural("raw.singular", "raw.plural", 2, "One", "Many") == "Many",
                "Explicit fallback Plural(2) in C locale failed.");
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable("LC_ALL", previousLcAll);
    }
}

static void VerifyRuntimeWindow(LocalizationWindow window, string mode)
{
    var loc = NativeLocalization.GetActive("giral-l10n-tests")
        ?? throw new InvalidOperationException("Active NativeLocalization was not registered.");

    switch (mode)
    {
        case "en":
        case "c":
        case "c-utf8":
            Require(window.Root.Title == "Localization Test Window", $"Expected English title in mode '{mode}', got '{window.Root.Title}'.");
            Require(window.TranslatedLabelText == "Translated In English", $"Unexpected translated label in '{mode}': '{window.TranslatedLabelText}'.");
            Require(window.UntranslatedLabelText == "Untranslated Fallback", $"Unexpected untranslated label in '{mode}': '{window.UntranslatedLabelText}'.");
            Require(window.MissingLabelText == "Missing In Japanese", $"Unexpected missing label in '{mode}': '{window.MissingLabelText}'.");
            Require(window.FuzzyLabelText == "Fuzzy Fallback", $"Unexpected fuzzy label in '{mode}': '{window.FuzzyLabelText}'.");
            Require(window.ContextButtonText == "Toolbar Context Action", $"Unexpected context button in '{mode}': '{window.ContextButtonText}'.");

            Require(Strings.App.Title == "Localization Test Window", $"Strings.App.Title failed in '{mode}'.");
            Require(Strings.Home.Greeting("Ada") == "Hello, Ada!", $"Strings.Home.Greeting failed in '{mode}'.");
            Require(Strings.Items.Count(1) == "1 item" && Strings.Items.Count(3) == "3 items", $"Strings.Items.Count failed in '{mode}'.");
            Require(loc.Gettext("app.title") == "Localization Test Window", $"1-arg NativeLocalization.Gettext failed in '{mode}'.");
            Require(loc.Plural("items.count", "items.count.plural", 1) == "{0} item", $"3-arg NativeLocalization.Plural(1) failed in '{mode}'.");
            Require(loc.Plural("items.count", "items.count.plural", 3) == "{0} items", $"3-arg NativeLocalization.Plural(3) failed in '{mode}'.");
            break;

        case "ja":
            Require(window.Root.Title == "ローカライズテストウィンドウ", $"Expected Japanese title, got '{window.Root.Title}'.");
            Require(window.TranslatedLabelText == "日本語に翻訳済み", $"Expected Japanese label, got '{window.TranslatedLabelText}'.");
            Require(window.UntranslatedLabelText == "Untranslated Fallback", $"Untranslated entry in ja.po leaked raw key or wrong text: '{window.UntranslatedLabelText}'.");
            Require(window.MissingLabelText == "Missing In Japanese", $"Missing entry in ja.po leaked raw key or wrong text: '{window.MissingLabelText}'.");
            Require(window.FuzzyLabelText == "Fuzzy Fallback", $"Fuzzy entry in ja.po leaked raw key or wrong text: '{window.FuzzyLabelText}'.");
            Require(window.ContextButtonText == "ツールバーアクション", $"Expected Japanese context button, got '{window.ContextButtonText}'.");

            Require(Strings.App.Title == "ローカライズテストウィンドウ", $"Strings.App.Title in ja failed: '{Strings.App.Title}'.");
            Require(Strings.App.Window.Subtitle == "Semantic keys active", $"Strings untranslated fallback in ja failed: '{Strings.App.Window.Subtitle}'.");
            Require(Strings.Home.Greeting("Ada") == "こんにちは、Adaさん！", $"Strings format in ja failed: '{Strings.Home.Greeting("Ada")}'.");
            Require(Strings.Items.Count(1) == "1 個のアイテム" && Strings.Items.Count(5) == "5 個のアイテム",
                $"Strings plural in ja failed: '{Strings.Items.Count(1)}' / '{Strings.Items.Count(5)}'.");
            break;

        default:
            throw new InvalidOperationException($"Unknown test mode '{mode}'.");
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

[View]
internal sealed partial class LocalizationWindow : Window<Gtk.Window>
{
    public string TranslatedLabelText => TranslatedLabel.GetLabel();
    public string UntranslatedLabelText => UntranslatedLabel.GetLabel();
    public string MissingLabelText => MissingLabel.GetLabel();
    public string FuzzyLabelText => FuzzyLabel.GetLabel();
    public string ContextButtonText => ContextButton.GetLabel() ?? "";
}
