using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Giral.Generator;

[Generator(LanguageNames.CSharp)]
public sealed partial class ViewGenerator : IIncrementalGenerator
{
    private const string AttributeName = "Giral.ViewAttribute";
    private static readonly DiagnosticDescriptor InvalidView = Rule("GIRAL001", "Invalid view declaration", "{0}");
    private static readonly DiagnosticDescriptor MissingUi = Rule("GIRAL002", "View UI was not found", "No compiled Blueprint metadata matches view '{0}' (requested path: '{1}')");
    private static readonly DiagnosticDescriptor RootError = Rule("GIRAL003", "Invalid view root", "{0}");
    private static readonly DiagnosticDescriptor UnsupportedType = Rule("GIRAL004", "Unsupported Builder object type", "Builder object '{0}' has unsupported or unresolved native type '{1}'");
    private static readonly DiagnosticDescriptor NameCollision = Rule("GIRAL005", "Generated member name collision", "Builder objects '{0}' and '{1}' both generate member '{2}'");
    private static readonly DiagnosticDescriptor UnsupportedCallback = Rule("GIRAL006", "Unsupported Builder callback", "View '{0}' uses unsupported '{1}' declaration on object '{2}'");
    private static readonly DiagnosticDescriptor InvalidMetadata = Rule("GIRAL007", "Invalid Blueprint metadata", "Could not read compiled Blueprint metadata '{0}': {1}");
    private static readonly string[] NativeNamespaces = { "Gtk", "Adw", "Gio", "Gdk", "Gsk", "Pango", "GObject", "GLib", "GdkPixbuf", "Graphene", "Atk", "Soup", "Cairo" };

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var views = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => (INamedTypeSymbol)ctx.TargetSymbol);
        var blueprintFiles = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(".giral.xml", StringComparison.OrdinalIgnoreCase) ||
                                  file.Path.EndsWith(".blp", StringComparison.OrdinalIgnoreCase))
            .Collect();
        var input = context.CompilationProvider.Combine(blueprintFiles)
            .Combine(context.AnalyzerConfigOptionsProvider);
        context.RegisterSourceOutput(views.Combine(input), static (spc, pair) =>
        {
            var optionsProvider = pair.Right.Right;
            var options = optionsProvider.GlobalOptions;
            var designTime = options.TryGetValue("build_property.DesignTimeBuild", out var value) &&
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            Generate(spc, pair.Left, pair.Right.Left.Left, pair.Right.Left.Right, optionsProvider, designTime);
        });
    }

    internal readonly struct ResolvedObjectType
    {
        public ResolvedObjectType(string typeFullName, ITypeSymbol? symbol, NativeTypeEntry? nativeEntry)
        {
            TypeFullName = typeFullName;
            Symbol = symbol;
            NativeEntry = nativeEntry;
        }

        public string TypeFullName { get; }
        public ITypeSymbol? Symbol { get; }
        public NativeTypeEntry? NativeEntry { get; }
        public ITypeSymbol? EffectiveSymbol => Symbol ?? NativeEntry?.EffectiveBaseSymbol;
    }

    private static void Generate(SourceProductionContext context, INamedTypeSymbol view, Compilation compilation, ImmutableArray<AdditionalText> files, Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider optionsProvider, bool designTime)
    {
        var location = view.Locations.FirstOrDefault() ?? Location.None;
        if (view.TypeKind != TypeKind.Class || view.Arity != 0 || view.ContainingType != null || !IsPartial(view))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidView, location, $"'{view.ToDisplayString()}' must be a non-generic, top-level partial class."));
            return;
        }

        if (!TryGetRootType(view, out var rootType, out var isWindow, out var viewModelType))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidView, location, $"'{view.ToDisplayString()}' must derive from Giral.View<T> or Giral.Window<T>."));
            return;
        }

        var attribute = view.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == AttributeName);
        var requestedPath = attribute?.ConstructorArguments.FirstOrDefault().Value as string;
        var explicitRoot = attribute?.NamedArguments.FirstOrDefault(p => p.Key == "Root").Value.Value as string;
        var composableArg = attribute?.NamedArguments.FirstOrDefault(p => p.Key == "Composable").Value.Value as bool?;
        var lazyArg = attribute?.NamedArguments.FirstOrDefault(p => p.Key == "Lazy").Value.Value as bool?;
        var nativeNamespaceArg = attribute?.NamedArguments.FirstOrDefault(p => p.Key == "NativeNamespace").Value.Value as string;
        var nativeNameArg = attribute?.NamedArguments.FirstOrDefault(p => p.Key == "NativeName").Value.Value as string;
        if (composableArg is false && (lazyArg is true || nativeNamespaceArg is not null || nativeNameArg is not null))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidView, location, $"'{view.ToDisplayString()}' cannot set Composable = false together with Lazy, NativeNamespace, or NativeName."));
            return;
        }
        var isComposable = composableArg is true || (composableArg is null && (lazyArg is true || nativeNamespaceArg is not null || nativeNameArg is not null));
        if (isComposable && isWindow)
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidView, location, $"'{view.ToDisplayString()}' derives from Window and cannot be marked Composable."));
            return;
        }
        if (isComposable && (view.IsAbstract || view.IsStatic))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidView, location, $"'{view.ToDisplayString()}' with Composable = true must be a non-abstract, non-static partial class."));
            return;
        }
        var nativeCatalog = NativeTypeCatalog.Create(compilation, optionsProvider);
        var loadErrors = new List<BlueprintLoadError>();
        var metadata = BlueprintSourceLoader.Load(compilation, files, optionsProvider, nativeCatalog, context.CancellationToken, loadErrors);
        foreach (var err in loadErrors)
            context.ReportDiagnostic(Diagnostic.Create(InvalidMetadata, Location.None, err.Path, err.Message));

        if (metadata.Count == 0)
        {
            if (!designTime)
                context.ReportDiagnostic(Diagnostic.Create(MissingUi, location, view.Name, requestedPath ?? "(conventional name)"));
            return;
        }

        var selected = SelectMetadata(metadata, requestedPath, view, context, location, designTime);
        if (selected == null)
            return;
        var objects = selected.Root.Elements().Where(e => e.Name.LocalName == "object").ToArray();
        var topLevel = objects.Where(e => e.Parent == selected.Root).ToArray();
        if (topLevel.Length == 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(RootError, location, $"'{selected.Source}' contains no top-level Builder objects."));
            return;
        }

        var rootCandidates = new List<XElement>();
        if (!string.IsNullOrEmpty(explicitRoot))
        {
            rootCandidates.AddRange(topLevel.Where(e => (string?)e.Attribute("id") == explicitRoot));
            if (rootCandidates.Count != 1)
            {
                context.ReportDiagnostic(Diagnostic.Create(RootError, location, $"Explicit root '{explicitRoot}' was not found as exactly one top-level object in '{selected.Source}'."));
                return;
            }
        }
        else
        {
            foreach (var element in topLevel)
                if (TryResolveObjectType(element, compilation, nativeCatalog, out var resolved) &&
                    IsRootTypeCompatible(resolved, rootType))
                    rootCandidates.Add(element);
            if (rootCandidates.Count != 1)
            {
                context.ReportDiagnostic(Diagnostic.Create(RootError, location, rootCandidates.Count == 0
                    ? $"No top-level object in '{selected.Source}' has a type compatible with '{rootType.ToDisplayString()}'. Specify Root explicitly if appropriate."
                    : $"'{selected.Source}' has {rootCandidates.Count} compatible top-level roots; specify Root explicitly."));
                return;
            }
        }

        var root = rootCandidates[0];
        var rootId = (string?)root.Attribute("id");
        if (rootId is null || rootId.Length == 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(RootError, location, $"The selected root in '{selected.Source}' must have a native ID."));
            return;
        }
        if (!TryResolveObjectType(root, compilation, nativeCatalog, out var nativeRoot) ||
            !IsRootTypeCompatible(nativeRoot, rootType))
        {
            context.ReportDiagnostic(Diagnostic.Create(RootError, location, $"Root '{rootId}' has type '{(string?)root.Attribute("class")}', which is not compatible with '{rootType.ToDisplayString()}'."));
            return;
        }

        var members = new List<(string Id, string Name, string TypeFullName, ITypeSymbol? Type, NativeTypeEntry? NativeEntry)>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in view.GetMembers())
            names[member.Name.TrimStart('@')] = member.Name;
        foreach (var reserved in new[] { view.Name, "Blueprint", "BindBlueprint", "RegisterBlueprintTypes", "RegisterGeneratedActions", "RegisterGeneratedActivationShortcuts", "BindActions", "BindActivationShortcuts", "BindViewModel", "OnViewModelBound", "ClearBlueprint", "GetObject", "Root", "Lifetime", "BindingLifetime", "ActivationLifetime", "Bindings", "ViewBindings", "Async", "ViewAsync", "ActivationAsync", "Commands", "Actions", "ActionsFor", "DefaultActionPrefix", "ViewShortcuts", "ActivationShortcuts", "BindMenu", "BindMenuItems", "SyncMenuAccelerators", "BindSensitivity", "BindActionableSensitivity", "Navigation", "Destinations", "CreateNavigation", "CreateSelector", "IsInitialized", "IsRetired", "ReplaceViewModelAsync", "ReplaceBindingLifetimeAsync", "RetireBindingLifetime", "ViewModel", "HasViewModel", "TryGetViewModel", "BindItem", "UnbindItem", "ItemContext", "ItemActions", "CreateWidget", "CreateWindow", "OnInitialized", "OnActivated", "OnDeactivated", "Activate", "Deactivate", "DeactivateAsync", "Retire", "DisposeAsync", "ReleaseViewState", "_giral_RegisterFeatureScope", "_giral_RegisterCommandDefinitions" })
            names[reserved] = reserved;
        names["Context"] = "Context";
        names["AttachContext"] = "AttachContext";
        var failed = false;
        foreach (var element in selected.Root.DescendantsAndSelf().Where(e => e.Name.LocalName == "object"))
        {
            var id = (string?)element.Attribute("id");
            if (id is null || id.Length == 0 || id.StartsWith("__giral_", StringComparison.Ordinal) || ReferenceEquals(element, root))
                continue;
            if (!TryResolveObjectType(element, compilation, nativeCatalog, out var resolvedObject))
            {
                if (element.Attribute("giral-managed") != null &&
                    compilation.GetTypeByMetadataName("GObject.Object") is { } fallbackObj)
                {
                    resolvedObject = new ResolvedObjectType("global::GObject.Object", fallbackObj, null);
                }
                else
                {
                    context.ReportDiagnostic(Diagnostic.Create(UnsupportedType, location, id, (string?)element.Attribute("class") ?? "(missing class)"));
                    failed = true;
                    continue;
                }
            }
            var memberName = ToPascalCase(id);
            if (names.TryGetValue(memberName, out var other))
            {
                context.ReportDiagnostic(Diagnostic.Create(NameCollision, location, other, id, memberName));
                failed = true;
            }
            else
            {
                names.Add(memberName, id);
                members.Add((id, memberName, resolvedObject.TypeFullName, resolvedObject.EffectiveSymbol, resolvedObject.NativeEntry));
            }
        }
        var topLevelMenuMembers = new List<string>();
        var gioMenuType = compilation.GetTypeByMetadataName("Gio.Menu");
        if (gioMenuType is not null)
        {
            foreach (var element in selected.Root.Descendants().Where(e => e.Name.LocalName is "menu" or "section" or "submenu"))
            {
                var id = (string?)element.Attribute("id");
                if (id is null || id.Length == 0 || id.StartsWith("__giral_", StringComparison.Ordinal))
                    continue;
                var memberName = ToPascalCase(id);
                if (names.TryGetValue(memberName, out var other))
                {
                    context.ReportDiagnostic(Diagnostic.Create(NameCollision, location, other, id, memberName));
                    failed = true;
                }
                else
                {
                    names.Add(memberName, id);
                    members.Add((id, memberName, gioMenuType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), gioMenuType, null));
                    if (element.Name.LocalName == "menu")
                        topLevelMenuMembers.Add(memberName);
                }
            }
        }
        var projectionsValid = ProjectionGeneration.TryCreate(context, view, compilation, nativeCatalog, selected.Root, members, out var projections);
        var signals = new List<string>();
        if (!GenerateSignals(context, view, compilation, nativeCatalog, selected.Root, signals))
            failed = true;
        var closuresValid = ComputedClosures.TryCreate(context, view, selected.Root,
            element => TryResolveObjectType(element, compilation, nativeCatalog, out var resolved)
                ? (resolved.EffectiveSymbol, resolved.NativeEntry)
                : (null, null),
            out var closures);
        var actionsValid = ActionGeneration.TryCreate(context, view, compilation, nativeCatalog, selected.Root, isWindow, viewModelType, members, out var actionPlan);
        if (!projectionsValid || failed || !closuresValid || !actionsValid)
            return;

        var components = selected.Root.Descendants("object")
            .Select(element => ResolveNativeTypeNameForRegistration(element, compilation, nativeCatalog))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var contextFactories = selected.Root.Descendants("object")
            .Select(element => (
                Id: (string?)element.Attribute("id"),
                Managed: ResolveContextFactoryTypeName(element, compilation, nativeCatalog)))
            .Where(pair => !string.IsNullOrEmpty(pair.Id) && !string.IsNullOrEmpty(pair.Managed))
            .Select(pair => (Id: pair.Id!, Managed: pair.Managed!))
            .ToArray();
        var implementsFeatureScope = !view.IsAbstract && !view.IsStatic && IsFeatureScope(view, compilation);
        Emit(context, view, selected.Resource, rootId, members, topLevelMenuMembers, signals, projections, components, contextFactories, closures, actionPlan, implementsFeatureScope);
    }

    private static BlueprintDocument? SelectMetadata(List<BlueprintDocument> files, string? requestedPath, INamedTypeSymbol view, SourceProductionContext context, Location location, bool designTime)
    {
        List<BlueprintDocument> matches;
        if (!string.IsNullOrWhiteSpace(requestedPath))
        {
            var wanted = Normalize(requestedPath!);
            matches = files.Where(f => string.Equals(f.Source, wanted, StringComparison.Ordinal)).ToList();
            if (matches.Count == 0)
            {
                if (!designTime)
                    context.ReportDiagnostic(Diagnostic.Create(MissingUi, location, view.Name, requestedPath));
                return null;
            }
        }
        else
        {
            matches = ConventionalMatches(files, view.Name + ".blp");
            if (matches.Count == 0 && view.Name.EndsWith("View", StringComparison.Ordinal))
                matches = ConventionalMatches(files, view.Name.Substring(0, view.Name.Length - 4) + ".blp");
            if (matches.Count > 1)
            {
                var sameSubpath = FindSubpathMatches(matches, view);
                if (sameSubpath.Count == 1)
                    matches = sameSubpath;
            }
            if (matches.Count == 0)
            {
                if (!designTime)
                    context.ReportDiagnostic(Diagnostic.Create(MissingUi, location, view.Name, "(conventional name)"));
                return null;
            }
        }
        if (matches.Count != 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidView, location, $"View '{view.Name}' matches multiple compiled Blueprint files: {string.Join(", ", matches.Select(m => m.Source))}. Specify a path explicitly."));
            return null;
        }
        return matches[0];
    }

    private static List<BlueprintDocument> ConventionalMatches(List<BlueprintDocument> files, string name)
    {
        var conventional = Normalize(name);
        return files.Where(f => string.Equals(Path.GetFileName(f.Source), conventional, StringComparison.Ordinal)).ToList();
    }


    private static bool TryGetRootType(INamedTypeSymbol view, out ITypeSymbol root, out bool isWindow, out ITypeSymbol? viewModelType)
    {
        for (var type = view.BaseType; type != null; type = type.BaseType)
        {
            var definition = type.OriginalDefinition;
            if (definition.ContainingNamespace.ToDisplayString() == "Giral" &&
                (definition.Name == "View" || definition.Name == "Window") &&
                definition.TypeParameters.Length is 1 or 2)
            {
                root = type.TypeArguments[0];
                viewModelType = definition.TypeParameters.Length == 2 ? type.TypeArguments[1] : null;
                isWindow = definition.Name == "Window";
                return true;
            }
        }
        root = null!;
        viewModelType = null;
        isWindow = false;
        return false;
    }

    private static string Accessibility(INamedTypeSymbol type) => type.DeclaredAccessibility switch
    {
        Microsoft.CodeAnalysis.Accessibility.Public => "public ",
        Microsoft.CodeAnalysis.Accessibility.Internal => "internal ",
        _ => ""
    };

    private static string Normalize(string path)
    {
        var components = path.Replace('\\', '/').Split('/');
        var normalized = new List<string>();
        foreach (var component in components)
        {
            if (component.Length == 0 || component == ".")
                continue;
            if (component == "..")
            {
                if (normalized.Count > 0)
                    normalized.RemoveAt(normalized.Count - 1);
                continue;
            }
            normalized.Add(component);
        }
        return string.Join("/", normalized);
    }

    private static bool EndsWithPath(string path, string suffix) =>
        path.Equals(suffix, StringComparison.Ordinal) ||
        path.EndsWith("/" + suffix, StringComparison.Ordinal);

    private static string ViewDirectory(INamedTypeSymbol view)
    {
        var path = view.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath ?? "";
        return Normalize(Path.GetDirectoryName(path) ?? "");
    }

    private static List<BlueprintDocument> FindSubpathMatches(List<BlueprintDocument> metadata, INamedTypeSymbol view)
    {
        var sourceDirectory = ViewDirectory(view);
        if (sourceDirectory.Length == 0)
            return new List<BlueprintDocument>();
        var parts = sourceDirectory.Split('/');
        for (var length = Math.Min(3, parts.Length); length > 0; length--)
        {
            var suffix = string.Join("/", parts.Skip(parts.Length - length));
            var matches = metadata.Where(f => EndsWithPath(Normalize(Path.GetDirectoryName(f.Source) ?? ""), suffix)).ToList();
            if (matches.Count > 0)
                return matches;
        }
        return new List<BlueprintDocument>();
    }

    private static bool IsPartial(INamedTypeSymbol type) => type.DeclaringSyntaxReferences.Length > 0 && type.DeclaringSyntaxReferences.All(r => r.GetSyntax() is ClassDeclarationSyntax c && c.Modifiers.Any(SyntaxKind.PartialKeyword));

    private static void Emit(SourceProductionContext context, INamedTypeSymbol view, string resource, string rootId, List<(string Id, string Name, string TypeFullName, ITypeSymbol? Type, NativeTypeEntry? NativeEntry)> members, List<string> topLevelMenuMembers, List<string> signals, List<ProjectionGeneration.Binding> projections, string[] components, (string Id, string Managed)[] contextFactories, List<ComputedClosures.Callback> closures, ActionGeneration.Plan actionPlan, bool implementsFeatureScope)
    {
        var builder = new StringBuilder();
        builder.AppendLine("// <auto-generated />");
        builder.AppendLine("#nullable enable");
        if (!view.ContainingNamespace.IsGlobalNamespace)
        {
            builder.Append("namespace ").Append(view.ContainingNamespace.ToDisplayString()).AppendLine(";");
        }
        builder.Append(Accessibility(view)).Append("partial class ").Append(Escape(view.Name)).AppendLine();
        builder.AppendLine("{");
        builder.Append("    protected override global::Giral.ViewBlueprint Blueprint => new(typeof(").Append(view.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).Append(").Assembly, ").Append(Literal(resource)).Append(", ").Append(Literal(rootId)).AppendLine(");");
        builder.AppendLine("    protected override void RegisterBlueprintTypes()");
        builder.AppendLine("    {");
        foreach (var component in components)
            builder.Append("        global::").Append(component).AppendLine(".GetGType();");
        foreach (var factoryType in contextFactories.Select(f => f.Managed).Distinct(StringComparer.Ordinal))
            builder.Append("        global::").Append(factoryType).AppendLine(".GetGType();");
        foreach (var projection in projections)
            builder.Append("        global::").Append(projection.AdapterName).AppendLine(".GetGType();");
        builder.AppendLine("    }");
        if (closures.Count != 0)
        {
            builder.AppendLine("    protected override unsafe void ConfigureBuilder(global::Gtk.Builder builder)");
            builder.AppendLine("    {");
            builder.AppendLine("        using var scope = global::Gtk.BuilderCScope.New();");
            ComputedClosures.AppendRegistrations(builder, closures, "scope", "        ");
            builder.AppendLine("        builder.SetScope(scope);");
            builder.AppendLine("    }");
        }
        builder.AppendLine("    protected override void BindBlueprint(global::Gtk.Builder builder)");
        builder.AppendLine("    {");
        foreach (var member in members)
            builder.Append("        _giral_").Append(member.Name).Append(" = GetObject<").Append(member.TypeFullName).Append(">(builder, ").Append(Literal(member.Id)).AppendLine(");");
        foreach (var extra in actionPlan.ExtraFields)
            builder.Append("        ").Append(extra.FieldName).Append(" = GetObject<").Append(extra.TypeName).Append(">(builder, ").Append(Literal(extra.Id)).AppendLine(");");
        foreach (var factory in contextFactories)
            builder.Append("        GetObject<global::").Append(factory.Managed).Append(">(builder, ").Append(Literal(factory.Id)).AppendLine(").AttachContext(Context);");
        foreach (var signal in signals)
            builder.Append("        ").AppendLine(signal);
        builder.AppendLine("    }");
        builder.AppendLine("    protected override void ClearBlueprint()");
        builder.AppendLine("    {");
        foreach (var member in members)
            builder.Append("        _giral_").Append(member.Name).AppendLine(" = null!;");
        foreach (var extra in actionPlan.ExtraFields)
            builder.Append("        ").Append(extra.FieldName).AppendLine(" = null!;");
        builder.AppendLine("    }");
        if (actionPlan.ViewBindings.Count > 0 || actionPlan.ViewShortcuts.Count > 0 || actionPlan.ItemViewBindings.Count > 0 || topLevelMenuMembers.Count > 0)
        {
            builder.AppendLine("    protected override void RegisterGeneratedActions()");
            builder.AppendLine("    {");
            foreach (var binding in actionPlan.ViewBindings)
                builder.Append("        ").AppendLine(binding);
            if (actionPlan.ItemViewBindings.Count > 0)
            {
                builder.AppendLine("        if (ItemContext is null)");
                builder.AppendLine("        {");
                foreach (var binding in actionPlan.ItemViewBindings)
                    builder.Append("            ").AppendLine(binding.Replace("BindingLifetime", "Lifetime"));
                builder.AppendLine("        }");
            }
            foreach (var shortcut in actionPlan.ViewShortcuts)
                builder.Append("        ").AppendLine(shortcut);
            foreach (var menuName in topLevelMenuMembers)
                builder.Append("        SyncMenuAccelerators(_giral_").Append(menuName).AppendLine(");");
            builder.AppendLine("    }");
        }
        if (actionPlan.ActivationShortcuts.Count > 0)
        {
            builder.AppendLine("    protected override void RegisterGeneratedActivationShortcuts()");
            builder.AppendLine("    {");
            foreach (var shortcut in actionPlan.ActivationShortcuts)
                builder.Append("        ").AppendLine(shortcut);
            builder.AppendLine("    }");
        }
        builder.AppendLine("    protected override void BindViewModel()");
        builder.AppendLine("    {");
        foreach (var projection in projections.Where(p => p.Bind))
            builder.Append("        ((global::Giral.INativeModelProjection<").Append(projection.ModelType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).Append(">)_giral_").Append(projection.MemberName).AppendLine(").Attach(ViewModel, BindingLifetime);");
        if (actionPlan.ItemViewBindings.Count > 0)
        {
            builder.AppendLine("        if (ItemContext is not null)");
            builder.AppendLine("        {");
            foreach (var binding in actionPlan.ItemViewBindings)
                builder.Append("            ").AppendLine(binding);
            builder.AppendLine("        }");
        }
        if (actionPlan.ViewModelBindings.Count > 0)
        {
            builder.AppendLine("        if (HasViewModel && ViewModel is { } vm)");
            builder.AppendLine("        {");
            foreach (var binding in actionPlan.ViewModelBindings)
                builder.Append("            ").AppendLine(binding);
            builder.AppendLine("        }");
        }
        builder.AppendLine("    }");
        foreach (var member in members)
        {
            var type = member.TypeFullName;
            builder.Append("    private ").Append(type).Append(" _giral_").Append(member.Name).AppendLine(" = null!;");
            builder.Append("    private ").Append(type).Append(' ').Append(Escape(member.Name)).Append(" => _giral_").Append(member.Name).AppendLine(";");
        }
        foreach (var extra in actionPlan.ExtraFields)
            builder.Append("    private ").Append(extra.TypeName).Append(' ').Append(extra.FieldName).AppendLine(" = null!;");
        if (closures.Count != 0)
            ComputedClosures.AppendTrampolines(builder, closures);
        if (implementsFeatureScope)
        {
            var viewType = view.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            builder.AppendLine("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            builder.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
            builder.AppendLine("    internal static void _giral_RegisterFeatureScope() =>");
            builder.Append("        global::Giral.FeatureScopeRegistry.Register<").Append(viewType).Append(">(").Append(viewType).AppendLine(".ConfigureServices);");
        }
        if (actionPlan.CatalogRegistrations.Count > 0)
        {
            builder.AppendLine("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            builder.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
            builder.AppendLine("    internal static void _giral_RegisterCommandDefinitions()");
            builder.AppendLine("    {");
            foreach (var reg in actionPlan.CatalogRegistrations)
                builder.Append("        ").AppendLine(reg);
            builder.AppendLine("    }");
        }
        builder.AppendLine("}");
        context.AddSource(HintName(view), SourceText.From(builder.ToString(), Encoding.UTF8));
    }

    private static string HintName(INamedTypeSymbol view) => view.ToDisplayString().Replace('.', '_').Replace('+', '_') + ".Giral.g.cs";
    private static string Literal(string value) => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, true);
    private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static bool IsRootTypeCompatible(ResolvedObjectType resolved, ITypeSymbol expected)
    {
        if (resolved.EffectiveSymbol is { } effective && IsAssignable(effective, expected))
            return true;
        if (expected.TypeKind == TypeKind.Error && resolved.NativeEntry is not null)
        {
            var expectedFull = expected.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return string.Equals(expectedFull, resolved.TypeFullName, StringComparison.Ordinal);
        }
        return false;
    }

    private static string? ResolveNativeTypeNameForRegistration(XElement element, Compilation compilation, NativeTypeCatalog nativeCatalog)
    {
        var mapped = (string?)element.Attribute("giral-managed");
        if (!string.IsNullOrEmpty(mapped))
        {
            var normalized = mapped!.StartsWith("global::", StringComparison.Ordinal)
                ? mapped.Substring("global::".Length)
                : mapped;
            var symbol = compilation.GetTypeByMetadataName(normalized);
            if (IsNativeComponent(symbol) || IsViewHost(symbol, compilation))
                return normalized;
            if (nativeCatalog.TryGetByManagedType(normalized, out var entry) &&
                entry!.Kind is NativeTypeKind.Component or NativeTypeKind.ViewHost)
            {
                return entry.ManagedType;
            }
        }
        var nativeClass = (string?)element.Attribute("class");
        if (!string.IsNullOrEmpty(nativeClass) &&
            nativeCatalog.TryGetByNativeType(nativeClass!, out var byNative) &&
            byNative!.Kind is NativeTypeKind.Component or NativeTypeKind.ViewHost)
        {
            return byNative.ManagedType;
        }
        return null;
    }

    private static string? ResolveContextFactoryTypeName(XElement element, Compilation compilation, NativeTypeCatalog nativeCatalog)
    {
        var mapped = (string?)element.Attribute("giral-managed");
        if (!string.IsNullOrEmpty(mapped))
        {
            var normalized = mapped!.StartsWith("global::", StringComparison.Ordinal)
                ? mapped.Substring("global::".Length)
                : mapped;
            var symbol = compilation.GetTypeByMetadataName(normalized);
            if (symbol is not null && (IsContextAttachedFactory(symbol, compilation) || IsViewHost(symbol, compilation)))
                return normalized;
            if (nativeCatalog.TryGetByManagedType(normalized, out var entry) &&
                entry!.Kind is NativeTypeKind.TemplateFactory or NativeTypeKind.ViewHost)
            {
                return entry.ManagedType;
            }
        }
        var nativeClass = (string?)element.Attribute("class");
        if (!string.IsNullOrEmpty(nativeClass) &&
            nativeCatalog.TryGetByNativeType(nativeClass!, out var byNative) &&
            byNative!.Kind is NativeTypeKind.TemplateFactory or NativeTypeKind.ViewHost)
        {
            return byNative.ManagedType;
        }
        return null;
    }

    private static bool TryResolveObjectType(XElement element, Compilation compilation, NativeTypeCatalog nativeCatalog, out ResolvedObjectType resolved)
    {
        resolved = default;
        var mappedName = (string?)element.Attribute("giral-managed");
        if (mappedName is not null)
        {
            var normalized = mappedName.StartsWith("global::", StringComparison.Ordinal)
                ? mappedName.Substring("global::".Length)
                : mappedName;
            nativeCatalog.TryGetByManagedType(normalized, out var entry);
            if (compilation.GetTypeByMetadataName(normalized) is { } mapped &&
                DerivesFromGObject(mapped, compilation))
            {
                resolved = new ResolvedObjectType(mapped.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), mapped, entry);
                return true;
            }
            if (entry is not null && entry.EffectiveBaseSymbol is { } effective && DerivesFromGObject(effective, compilation))
            {
                resolved = new ResolvedObjectType(entry.FullyQualifiedManagedType, entry.ResolvedSymbol, entry);
                return true;
            }
        }
        var nativeName = (string?)element.Attribute("class");
        if (nativeName is null || nativeName.Length == 0)
            return false;
        foreach (var nativeNamespace in NativeNamespaces)
        {
            if (!nativeName.StartsWith(nativeNamespace, StringComparison.Ordinal) || nativeName.Length <= nativeNamespace.Length)
                continue;
            var nameOffset = nativeNamespace.Length;
            if (nativeName[nameOffset] == '.')
                nameOffset++;
            var managedName = nativeNamespace + "." + nativeName.Substring(nameOffset);
            var candidate = compilation.GetTypeByMetadataName(managedName);
            if (candidate is not null && DerivesFromGObject(candidate, compilation))
            {
                resolved = new ResolvedObjectType(candidate.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), candidate, null);
                return true;
            }
        }
        if (nativeCatalog.TryGetByNativeType(nativeName, out var byNative) &&
            byNative!.EffectiveBaseSymbol is { } nativeEffective &&
            DerivesFromGObject(nativeEffective, compilation))
        {
            resolved = new ResolvedObjectType(byNative.FullyQualifiedManagedType, byNative.ResolvedSymbol, byNative);
            return true;
        }
        return false;
    }

    internal static bool IsNativeComponent(INamedTypeSymbol? symbol) =>
        symbol?.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == "Giral.ComponentAttribute") == true;

    internal static bool IsContextAttachedFactory(INamedTypeSymbol? symbol, Compilation compilation)
    {
        if (symbol is null)
            return false;
        var iface = compilation.GetTypeByMetadataName("Giral.IContextAttachedFactory");
        return iface is not null && symbol.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, iface));
    }

    internal static bool IsViewHost(INamedTypeSymbol? symbol, Compilation compilation)
    {
        if (symbol is null)
            return false;
        var hostType = compilation.GetTypeByMetadataName("Giral.ViewHost");
        if (hostType is null)
            return false;
        for (var current = symbol; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, hostType))
                return true;
        return false;
    }

    private static bool IsFeatureScope(INamedTypeSymbol symbol, Compilation compilation)
    {
        var iface = compilation.GetTypeByMetadataName("Giral.IFeatureScope");
        return iface is not null && symbol.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, iface));
    }

    private static bool DerivesFromGObject(ITypeSymbol type, Compilation compilation)
    {
        var gobject = compilation.GetTypeByMetadataName("GObject.Object");
        if (gobject == null)
            return false;
        for (var current = type; current != null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, gobject))
                return true;
        return false;
    }

    private static bool IsAssignable(ITypeSymbol actual, ITypeSymbol expected)
    {
        for (var current = actual; current != null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, expected))
                return true;
        return expected.TypeKind == TypeKind.Interface && actual.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, expected));
    }

    private static string ToPascalCase(string value)
    {
        var result = new StringBuilder(value.Length);
        var upper = true;
        foreach (var c in value)
        {
            if (!char.IsLetterOrDigit(c))
            {
                upper = true;
                continue;
            }
            result.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }
        if (result.Length == 0 || char.IsDigit(result[0]))
            result.Insert(0, '_');
        return result.ToString();
    }

    private static DiagnosticDescriptor Rule(string id, string title, string message) => new(id, title, message, "Giral", DiagnosticSeverity.Error, true);
}
