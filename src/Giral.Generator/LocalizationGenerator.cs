#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Giral.Localization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Giral.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class LocalizationGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor MissingTranslationKey = Rule(
        "GIRAL050",
        "Missing translation key",
        "{0}");

    private static readonly DiagnosticDescriptor InvalidLocalizationConfig = Rule(
        "GIRAL051",
        "Invalid localization configuration",
        "{0}");

    private static readonly DiagnosticDescriptor InvalidPoCatalog = Rule(
        "GIRAL052",
        "Invalid PO catalog",
        "{0}");

    private static readonly HashSet<string> ObjectMemberNames = new(StringComparer.Ordinal)
    {
        "Equals", "ReferenceEquals", "ToString", "GetHashCode", "GetType", "Finalize", "MemberwiseClone"
    };

    private static readonly HashSet<string> RootReservedMemberNames = new(StringComparer.Ordinal)
    {
        "Strings",
        "Domain",
        "Get",
        "Format",
        "Plural",
        "PluralFormat",
        "LookupSourceSingular",
        "LookupSourcePlural",
        "SelectSourcePluralIndex",
        "_giral_RegisterFallbackCatalog"
    };

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var relevantFiles = context.AdditionalTextsProvider
            .Where(static file =>
                file.Path.EndsWith(".po", StringComparison.OrdinalIgnoreCase) ||
                file.Path.EndsWith(".pot", StringComparison.OrdinalIgnoreCase) ||
                file.Path.EndsWith(".blp", StringComparison.OrdinalIgnoreCase) ||
                file.Path.EndsWith(".giral.xml", StringComparison.OrdinalIgnoreCase))
            .Collect();
        var input = context.CompilationProvider
            .Combine(relevantFiles)
            .Combine(context.AnalyzerConfigOptionsProvider);

        context.RegisterSourceOutput(input, static (spc, pair) =>
        {
            var compilation = pair.Left.Left;
            var additionalFiles = pair.Left.Right;
            var optionsProvider = pair.Right;
            var globalOptions = optionsProvider.GlobalOptions;
            var designTime = globalOptions.TryGetValue("build_property.DesignTimeBuild", out var dt) &&
                string.Equals(dt, "true", StringComparison.OrdinalIgnoreCase);

            Execute(spc, compilation, additionalFiles, optionsProvider, designTime);
        });
    }

    private static void Execute(
        SourceProductionContext context,
        Compilation compilation,
        ImmutableArray<AdditionalText> additionalFiles,
        AnalyzerConfigOptionsProvider optionsProvider,
        bool designTime)
    {
        var configErrors = new List<LocalizationConfigError>();
        var config = LocalizationConfigDiscovery.Discover(compilation, configErrors, context.CancellationToken);
        if (configErrors.Count > 0)
        {
            foreach (var err in configErrors)
                context.ReportDiagnostic(Diagnostic.Create(InvalidLocalizationConfig, err.Location, err.Message));
            return;
        }

        if (config is null)
            return;

        var sourcePoFile = FindSourcePoFile(additionalFiles, optionsProvider, config.SourcePoFile);
        if (sourcePoFile is null)
        {
            if (!designTime)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InvalidLocalizationConfig,
                    config.Location,
                    $"Source PO catalog '{config.SourcePoFile}' was not found."));
            }
            return;
        }

        var sourceText = sourcePoFile.GetText(context.CancellationToken)?.ToString();
        if (sourceText is null)
            return;

        var catalog = PoCatalog.Parse(sourceText, out var parseErrors);
        if (catalog is null || parseErrors.Count > 0)
        {
            foreach (var err in parseErrors)
            {
                var lineIndex = Math.Max(0, err.Line - 1);
                var loc = Location.Create(
                    sourcePoFile.Path,
                    default,
                    new LinePositionSpan(new LinePosition(lineIndex, 0), new LinePosition(lineIndex, 0)));
                context.ReportDiagnostic(Diagnostic.Create(InvalidPoCatalog, loc, err.Message));
            }
            return;
        }

        var entrySpecs = new List<EntrySpec>(catalog.Entries.Count);
        var invalidPo = false;
        foreach (var entry in catalog.Entries)
        {
            var lineIndex = Math.Max(0, entry.Line - 1);
            var entryLoc = Location.Create(
                sourcePoFile.Path,
                default,
                new LinePositionSpan(new LinePosition(lineIndex, 0), new LinePosition(lineIndex, 0)));

            if (!entry.IsPlural)
            {
                if (entry.Translation.Length == 0)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidPoCatalog,
                        entryLoc,
                        $"Source PO entry '{entry.Id}' must provide a non-empty 'msgstr'."));
                    invalidPo = true;
                    continue;
                }

                var analysis = PoCatalog.AnalyzePlaceholders(entry.Translation);
                if (!analysis.IsValid)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidPoCatalog,
                        entryLoc,
                        $"Source PO entry '{entry.Id}': {analysis.ErrorMessage}"));
                    invalidPo = true;
                    continue;
                }

                entrySpecs.Add(new EntrySpec(entry, analysis.Arity));
            }
            else
            {
                if (entry.PluralTranslations.Count == 0 || entry.PluralTranslations.Any(t => t.Length == 0))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InvalidPoCatalog,
                        entryLoc,
                        $"Plural source PO entry '{entry.Id}' must provide non-empty 'msgstr[N]' forms."));
                    invalidPo = true;
                    continue;
                }

                var maxArity = 0;
                var formError = false;
                foreach (var form in entry.PluralTranslations)
                {
                    var analysis = PoCatalog.AnalyzePlaceholders(form);
                    if (!analysis.IsValid)
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            InvalidPoCatalog,
                            entryLoc,
                            $"Plural source PO entry '{entry.Id}': {analysis.ErrorMessage}"));
                        invalidPo = true;
                        formError = true;
                        break;
                    }
                    if (analysis.Arity > maxArity)
                        maxArity = analysis.Arity;
                }
                if (formError)
                    continue;

                entrySpecs.Add(new EntrySpec(entry, maxArity));
            }
        }

        if (invalidPo)
            return;

        ValidateBlueprints(context, compilation, additionalFiles, optionsProvider, catalog, config.SourcePoFile);
        EmitStrings(context, config.Domain, catalog, entrySpecs);
    }

    private static AdditionalText? FindSourcePoFile(
        ImmutableArray<AdditionalText> additionalFiles,
        AnalyzerConfigOptionsProvider optionsProvider,
        string configuredSourcePoFile)
    {
        foreach (var file in additionalFiles)
        {
            var opts = optionsProvider.GetOptions(file);
            if (opts.TryGetValue("build_metadata.AdditionalFiles.GiralLocalizationSourcePo", out var flag) &&
                string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }

        var normalizedConfigured = BlueprintSourceLoader.NormalizePath(configuredSourcePoFile);
        foreach (var file in additionalFiles)
        {
            if (!file.Path.EndsWith(".po", StringComparison.OrdinalIgnoreCase) &&
                !file.Path.EndsWith(".pot", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var logical = BlueprintSourceLoader.ResolveLogicalPath(file, optionsProvider);
            if (string.Equals(logical, normalizedConfigured, StringComparison.Ordinal))
                return file;
        }

        if (optionsProvider.GlobalOptions.TryGetValue("build_property.MSBuildProjectDirectory", out var projectDir) &&
            !string.IsNullOrWhiteSpace(projectDir))
        {
            var fullConfigured = BlueprintSourceLoader.NormalizePath(Path.GetFullPath(Path.Combine(projectDir, configuredSourcePoFile)));
            var pathComparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var file in additionalFiles)
            {
                if (!file.Path.EndsWith(".po", StringComparison.OrdinalIgnoreCase) &&
                    !file.Path.EndsWith(".pot", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fullFile = BlueprintSourceLoader.NormalizePath(Path.GetFullPath(file.Path));
                if (string.Equals(fullFile, fullConfigured, pathComparison))
                    return file;
            }
        }

        foreach (var file in additionalFiles)
        {
            if (!file.Path.EndsWith(".po", StringComparison.OrdinalIgnoreCase) &&
                !file.Path.EndsWith(".pot", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var normalizedFile = NormalizePath(file.Path);
            if (string.Equals(normalizedFile, normalizedConfigured, StringComparison.Ordinal) ||
                normalizedFile.EndsWith("/" + normalizedConfigured, StringComparison.Ordinal))
            {
                return file;
            }
        }

        return null;
    }

    private static void ValidateBlueprints(
        SourceProductionContext context,
        Compilation compilation,
        ImmutableArray<AdditionalText> additionalFiles,
        AnalyzerConfigOptionsProvider optionsProvider,
        PoCatalog catalog,
        string sourcePoPath)
    {
        var documents = BlueprintSourceLoader.Load(
            compilation,
            additionalFiles,
            optionsProvider,
            NativeTypeCatalog.Empty,
            context.CancellationToken);

        foreach (var doc in documents)
        {
            var blpSource = doc.Source;
            foreach (var element in doc.Root.Descendants())
            {
                var translatable = (string?)element.Attribute("translatable");
                if (!string.Equals(translatable, "yes", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(translatable, "true", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var key = element.Value;
                var msgctxt = (string?)element.Attribute("context");
                if (catalog.TryGetEntry(msgctxt, key, out _))
                    continue;

                var location = CreateBlpLocation(blpSource, (string?)element.Attribute("giral-line"));
                var message = msgctxt is null
                    ? $"Translation key '{key}' referenced in '{blpSource}' was not found in source catalog '{sourcePoPath}'."
                    : $"Translation key '{key}' (context '{msgctxt}') referenced in '{blpSource}' was not found in source catalog '{sourcePoPath}'.";
                context.ReportDiagnostic(Diagnostic.Create(MissingTranslationKey, location, message));
            }
        }
    }

    private static Location CreateBlpLocation(string blpSource, string? lineText)
    {
        if (int.TryParse(lineText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var line) && line >= 1)
        {
            var zeroLine = line - 1;
            return Location.Create(blpSource, default, new LinePositionSpan(new LinePosition(zeroLine, 0), new LinePosition(zeroLine, 0)));
        }
        return Location.Create(blpSource, default, default);
    }

    private static void EmitStrings(
        SourceProductionContext context,
        string domain,
        PoCatalog catalog,
        List<EntrySpec> entries)
    {
        var root = new GroupNode("Strings", "", "");
        foreach (var spec in entries)
        {
            var entry = spec.Entry;
            var path = new List<string>();
            if (entry.Context is not null)
            {
                path.Add("Contexts");
                foreach (var seg in entry.Context.Split('.'))
                    path.Add(seg);
            }

            var idSegments = entry.Id.Split('.');
            for (var i = 0; i < idSegments.Length - 1; i++)
                path.Add(idSegments[i]);

            var current = root;
            for (var i = 0; i < path.Count; i++)
            {
                var rawSegment = path[i];
                var nextPrefix = current.KeyPrefix.Length == 0 ? rawSegment : current.KeyPrefix + "." + rawSegment;
                current = current.GetOrCreateChild(rawSegment, nextPrefix);
            }

            current.Leaves.Add(new LeafSpec(idSegments[idSegments.Length - 1], spec));
        }

        AssignNames(root, isRoot: true);

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Giral;");
        sb.AppendLine();
        sb.AppendLine("internal static partial class Strings");
        sb.AppendLine("{");
        sb.Append("    private const string Domain = ").Append(Literal(domain)).AppendLine(";");
        sb.AppendLine();
        sb.AppendLine("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("    internal static void _giral_RegisterFallbackCatalog()");
        sb.AppendLine("    {");
        sb.Append("        global::Giral.NativeLocalization.RegisterSourceCatalog(Domain, LookupSourceSingular, LookupSourcePlural, SelectSourcePluralIndex, ")
            .Append(entries.Count > 0 ? Literal(FormatLookupKey(entries[0].Entry.Context, entries[0].Entry.Id)) : "null")
            .AppendLine(");");
        sb.AppendLine("    }");
        sb.AppendLine();

        EmitRuntimeHelpers(sb, catalog);
        EmitLookupTables(sb, entries);
        EmitGroupBody(sb, root, "    ");

        sb.AppendLine("}");

        context.AddSource("Strings.Giral.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitRuntimeHelpers(StringBuilder sb, PoCatalog catalog)
    {
        sb.AppendLine("    private static string Get(string? context, string key, string fallback) =>");
        sb.AppendLine("        global::Giral.NativeLocalization.GetActive(Domain) is { } localization");
        sb.AppendLine("            ? localization.Gettext(key, fallback, context)");
        sb.AppendLine("            : fallback;");
        sb.AppendLine();

        sb.AppendLine("    private static string Format(string? context, string key, string fallback, object? arg0) =>");
        sb.AppendLine("        string.Format(global::System.Globalization.CultureInfo.CurrentCulture, Get(context, key, fallback), arg0);");
        sb.AppendLine();
        sb.AppendLine("    private static string Format(string? context, string key, string fallback, object? arg0, object? arg1) =>");
        sb.AppendLine("        string.Format(global::System.Globalization.CultureInfo.CurrentCulture, Get(context, key, fallback), arg0, arg1);");
        sb.AppendLine();
        sb.AppendLine("    private static string Format(string? context, string key, string fallback, object? arg0, object? arg1, object? arg2) =>");
        sb.AppendLine("        string.Format(global::System.Globalization.CultureInfo.CurrentCulture, Get(context, key, fallback), arg0, arg1, arg2);");
        sb.AppendLine();
        sb.AppendLine("    private static string Format(string? context, string key, string fallback, params object?[] args) =>");
        sb.AppendLine("        string.Format(global::System.Globalization.CultureInfo.CurrentCulture, Get(context, key, fallback), args);");
        sb.AppendLine();

        sb.AppendLine("    private static string Plural(string? context, string singularKey, string pluralKey, long count, string singularFallback, string pluralFallback)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (global::Giral.NativeLocalization.GetActive(Domain) is { } localization)");
        sb.AppendLine("            return localization.Plural(singularKey, pluralKey, count, singularFallback, pluralFallback, context);");
        sb.AppendLine("        global::System.ArgumentOutOfRangeException.ThrowIfNegative(count);");
        sb.AppendLine("        return SelectSourcePluralIndex(count) == 0 ? singularFallback : pluralFallback;");
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.AppendLine("    private static string Plural(string? context, string singularKey, string pluralKey, long count, global::System.Collections.Generic.IReadOnlyList<string> fallbackForms)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (global::Giral.NativeLocalization.GetActive(Domain) is { } localization)");
        sb.AppendLine("            return localization.Plural(singularKey, pluralKey, count, fallbackForms, context);");
        sb.AppendLine("        global::System.ArgumentOutOfRangeException.ThrowIfNegative(count);");
        sb.AppendLine("        var idx = SelectSourcePluralIndex(count);");
        sb.AppendLine("        if ((uint)idx >= (uint)fallbackForms.Count) idx = fallbackForms.Count - 1;");
        sb.AppendLine("        return fallbackForms[idx];");
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.Append("    private static int SelectSourcePluralIndex(long count) => ");
        var expr = (catalog.PluralExpression ?? "").Replace(" ", "");
        if (catalog.Nplurals <= 1)
            sb.AppendLine("0;");
        else if (catalog.Nplurals == 2 && (expr.Length == 0 || expr == "n!=1" || expr == "(n!=1)"))
            sb.AppendLine("count == 1 ? 0 : 1;");
        else
            sb.Append("global::Giral.NativeLocalization.EvaluatePluralIndex(")
                .Append(catalog.PluralExpression is null ? "null" : Literal(catalog.PluralExpression))
                .Append(", ")
                .Append(catalog.Nplurals.ToString(CultureInfo.InvariantCulture))
                .AppendLine(", count);");
        sb.AppendLine();
    }

    private static void EmitLookupTables(StringBuilder sb, List<EntrySpec> entries)
    {
        sb.AppendLine("    private static string? LookupSourceSingular(string? context, string key) => (context, key) switch");
        sb.AppendLine("    {");
        foreach (var spec in entries)
        {
            var e = spec.Entry;
            if (e.IsPlural)
                continue;
            sb.Append("        (")
                .Append(e.Context is null ? "null" : Literal(e.Context))
                .Append(", ")
                .Append(Literal(e.Id))
                .Append(") => ")
                .Append(Literal(e.Translation))
                .AppendLine(",");
        }
        sb.AppendLine("        _ => null");
        sb.AppendLine("    };");
        sb.AppendLine();

        sb.AppendLine("    private static global::System.Collections.Generic.IReadOnlyList<string>? LookupSourcePlural(string? context, string key) => (context, key) switch");
        sb.AppendLine("    {");
        foreach (var spec in entries)
        {
            var e = spec.Entry;
            if (!e.IsPlural)
                continue;
            sb.Append("        (")
                .Append(e.Context is null ? "null" : Literal(e.Context))
                .Append(", ")
                .Append(Literal(e.Id))
                .Append(") => new string[] { ");
            for (var i = 0; i < e.PluralTranslations.Count; i++)
            {
                if (i > 0)
                    sb.Append(", ");
                sb.Append(Literal(e.PluralTranslations[i]));
            }
            sb.AppendLine(" },");
        }
        sb.AppendLine("        _ => null");
        sb.AppendLine("    };");
        sb.AppendLine();
    }

    private static void AssignNames(GroupNode node, bool isRoot)
    {
        var used = isRoot
            ? new HashSet<string>(RootReservedMemberNames, StringComparer.Ordinal)
            : new HashSet<string>(new[] { node.MemberName.TrimStart('@') }, StringComparer.Ordinal);

        // Allocate nested group class names first so groups have predictable hierarchy.
        foreach (var child in node.Children)
        {
            var desired = SanitizeIdentifier(child.RawSegment);
            child.MemberName = ClaimUniqueName(desired, used);
        }

        // Allocate leaf member names. If a node has both children and leaves, leaves live directly inside this class
        // (or if raw segment was the node itself, leaf has rawSegment == "").
        foreach (var leaf in node.Leaves)
        {
            var baseName = string.IsNullOrEmpty(leaf.RawSegment) ? "Value" : SanitizeIdentifier(leaf.RawSegment);
            leaf.MemberName = ClaimUniqueName(baseName, used);
        }

        foreach (var child in node.Children)
            AssignNames(child, isRoot: false);
    }

    private static void EmitGroupBody(StringBuilder sb, GroupNode node, string indent)
    {
        foreach (var leaf in node.Leaves)
        {
            EmitLeafMember(sb, leaf, indent);
        }

        foreach (var child in node.Children)
        {
            var rawName = child.MemberName.TrimStart('@');
            var modifier = ObjectMemberNames.Contains(rawName) ? "new " : "";
            if (!string.IsNullOrEmpty(child.KeyPrefix))
            {
                sb.Append(indent).Append("/// <summary>Localized strings for <c>")
                    .Append(EscapeXml(child.KeyPrefix))
                    .AppendLine(".*</c>.</summary>");
            }
            sb.Append(indent).Append("public static ").Append(modifier).Append("partial class ").AppendLine(child.MemberName);
            sb.Append(indent).AppendLine("{");
            EmitGroupBody(sb, child, indent + "    ");
            sb.Append(indent).AppendLine("}");
            sb.AppendLine();
        }
    }

    private static void EmitLeafMember(StringBuilder sb, LeafSpec leaf, string indent)
    {
        var entry = leaf.Spec.Entry;
        var arity = leaf.Spec.Arity;
        var rawName = leaf.MemberName.TrimStart('@');
        var modifier = ObjectMemberNames.Contains(rawName) ? "new " : "";
        var ctxExpr = entry.Context is null ? "null" : Literal(entry.Context);
        var idExpr = Literal(entry.Id);

        if (!entry.IsPlural)
        {
            sb.Append(indent).Append("/// <summary>Source text: ")
                .Append(EscapeXml("\"" + entry.Translation + "\""));
            if (entry.Context is not null)
                sb.Append(" (context: <c>").Append(EscapeXml(entry.Context)).Append("</c>)");
            sb.AppendLine("</summary>");

            if (arity == 0)
            {
                sb.Append(indent).Append("public static ").Append(modifier).Append("string ")
                    .Append(leaf.MemberName)
                    .Append(" => Get(").Append(ctxExpr).Append(", ").Append(idExpr).Append(", ").Append(Literal(entry.Translation)).AppendLine(");");
            }
            else
            {
                sb.Append(indent).Append("public static ").Append(modifier).Append("string ")
                    .Append(leaf.MemberName).Append('(');
                for (var i = 0; i < arity; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append("object? arg").Append(i.ToString(CultureInfo.InvariantCulture));
                }
                sb.Append(") => Format(").Append(ctxExpr).Append(", ").Append(idExpr).Append(", ").Append(Literal(entry.Translation));
                for (var i = 0; i < arity; i++)
                    sb.Append(", arg").Append(i.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine(");");
            }
            sb.AppendLine();
            return;
        }

        // Plural entry
        sb.Append(indent).Append("/// <summary>Source text: ");
        for (var i = 0; i < entry.PluralTranslations.Count; i++)
        {
            if (i > 0) sb.Append("; ");
            sb.Append('[').Append(i.ToString(CultureInfo.InvariantCulture)).Append("] ")
                .Append(EscapeXml("\"" + entry.PluralTranslations[i] + "\""));
        }
        if (entry.Context is not null)
            sb.Append(" (context: <c>").Append(EscapeXml(entry.Context)).Append("</c>)");
        sb.AppendLine("</summary>");

        var pluralIdExpr = Literal(entry.PluralId!);
        sb.Append(indent).Append("public static ").Append(modifier).Append("string ")
            .Append(leaf.MemberName).Append("(long count");
        for (var i = 1; i < arity; i++)
            sb.Append(", object? arg").Append(i.ToString(CultureInfo.InvariantCulture));
        sb.Append(") => ");

        string pluralCall;
        if (entry.PluralTranslations.Count <= 2)
        {
            var s0 = entry.PluralTranslations[0];
            var s1 = entry.PluralTranslations.Count > 1 ? entry.PluralTranslations[1] : s0;
            pluralCall = $"Plural({ctxExpr}, {idExpr}, {pluralIdExpr}, count, {Literal(s0)}, {Literal(s1)})";
        }
        else
        {
            var forms = string.Join(", ", entry.PluralTranslations.Select(Literal));
            pluralCall = $"Plural({ctxExpr}, {idExpr}, {pluralIdExpr}, count, new string[] {{ {forms} }})";
        }

        if (arity == 0)
        {
            sb.Append(pluralCall).AppendLine(";");
        }
        else
        {
            sb.Append("string.Format(global::System.Globalization.CultureInfo.CurrentCulture, ")
                .Append(pluralCall)
                .Append(", count");
            for (var i = 1; i < arity; i++)
                sb.Append(", arg").Append(i.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(");");
        }
        sb.AppendLine();
    }

    private static string ClaimUniqueName(string desired, HashSet<string> used)
    {
        var raw = desired.TrimStart('@');
        if (used.Add(raw))
            return desired;

        var index = 2;
        while (true)
        {
            var candidateRaw = raw + index.ToString(CultureInfo.InvariantCulture);
            if (used.Add(candidateRaw))
                return EscapeKeyword(candidateRaw);
            index++;
        }
    }

    private static string SanitizeIdentifier(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
            return "_";

        var result = new StringBuilder(segment.Length);
        var upper = true;
        foreach (var c in segment)
        {
            if (!char.IsLetterOrDigit(c))
            {
                upper = true;
                continue;
            }
            result.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }

        if (result.Length == 0)
            return "_";

        if (char.IsDigit(result[0]))
            result.Insert(0, '_');

        var identifier = result.ToString();
        if (!SyntaxFacts.IsValidIdentifier(identifier))
        {
            var cleaned = new StringBuilder(identifier.Length);
            foreach (var ch in identifier)
                cleaned.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
            identifier = cleaned.ToString();
            if (identifier.Length == 0 || char.IsDigit(identifier[0]))
                identifier = "_" + identifier;
        }

        return EscapeKeyword(identifier);
    }

    private static string EscapeKeyword(string identifier) =>
        SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ||
        SyntaxFacts.GetContextualKeywordKind(identifier) != SyntaxKind.None
            ? "@" + identifier
            : identifier;

    private static string FormatLookupKey(string? context, string key) =>
        context is null ? key : context + "\u0004" + key;

    private static string NormalizePath(string path) =>
        string.Join("/", path.Replace('\\', '/').Split('/').Where(p => p.Length > 0 && p != "."));

    private static string Literal(string value) =>
        SymbolDisplay.FormatLiteral(value, true);

    private static string EscapeXml(string text) =>
        text.Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\r", " ")
            .Replace("\n", " ");

    private static DiagnosticDescriptor Rule(string id, string title, string message) =>
        new(id, title, message, "Giral", DiagnosticSeverity.Error, true);

    private sealed class EntrySpec
    {
        public EntrySpec(PoEntry entry, int arity)
        {
            Entry = entry;
            Arity = arity;
        }

        public PoEntry Entry { get; }
        public int Arity { get; }
    }

    private sealed class LeafSpec
    {
        public LeafSpec(string rawSegment, EntrySpec spec)
        {
            RawSegment = rawSegment;
            Spec = spec;
        }

        public string RawSegment { get; }
        public EntrySpec Spec { get; }
        public string MemberName { get; set; } = "";
    }

    private sealed class GroupNode
    {
        private readonly Dictionary<string, GroupNode> childMap = new(StringComparer.Ordinal);

        public GroupNode(string memberName, string rawSegment, string keyPrefix)
        {
            MemberName = memberName;
            RawSegment = rawSegment;
            KeyPrefix = keyPrefix;
        }

        public string MemberName { get; set; }
        public string RawSegment { get; }
        public string KeyPrefix { get; }
        public List<GroupNode> Children { get; } = new();
        public List<LeafSpec> Leaves { get; } = new();

        public GroupNode GetOrCreateChild(string rawSegment, string keyPrefix)
        {
            if (childMap.TryGetValue(rawSegment, out var existing))
                return existing;
            var created = new GroupNode(rawSegment, rawSegment, keyPrefix);
            childMap.Add(rawSegment, created);
            Children.Add(created);
            return created;
        }
    }
}
