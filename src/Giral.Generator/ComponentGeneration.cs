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
public sealed class ComponentGeneration : IIncrementalGenerator
{
    private const string AttributeName = "Giral.ComponentAttribute";
    private static readonly DiagnosticDescriptor Invalid = Rule("GIRAL020", "Invalid component declaration", "{0}");
    private static readonly DiagnosticDescriptor MissingMetadata = Rule("GIRAL021", "Component Blueprint was not found", "No compiled Blueprint metadata matches component '{0}' (requested path: '{1}')");
    private static readonly DiagnosticDescriptor InvalidMetadata = Rule("GIRAL022", "Invalid component metadata", "Could not read compiled Blueprint metadata '{0}': {1}");
    private static readonly DiagnosticDescriptor UnsupportedCallback = Rule("GIRAL023", "Unsupported component callback", "Component '{0}' contains unsupported Blueprint callback declaration '{1}'");
    private static readonly DiagnosticDescriptor UnsupportedType = Rule("GIRAL024", "Unsupported template object", "Template object '{0}' has unsupported native type '{1}'");
    private static readonly DiagnosticDescriptor InvalidMember = Rule("GIRAL025", "Invalid component member", "{0}");
    private static readonly string[] NativeNamespaces = { "Gtk", "Adw", "Gio", "Gdk", "Gsk", "Pango", "GObject", "GLib", "GdkPixbuf", "Graphene", "Atk", "Soup", "Cairo" };

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var components = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeName,
            static (node, _) => node is ClassDeclarationSyntax,
            static (ctx, _) => (INamedTypeSymbol)ctx.TargetSymbol);
        var input = context.CompilationProvider.Combine(context.AdditionalTextsProvider.Collect())
            .Combine(context.AnalyzerConfigOptionsProvider);
        context.RegisterSourceOutput(components.Combine(input), static (spc, pair) =>
        {
            var optionsProvider = pair.Right.Right;
            var options = optionsProvider.GlobalOptions;
            var designTime = options.TryGetValue("build_property.DesignTimeBuild", out var value) &&
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            Generate(spc, pair.Left, pair.Right.Left.Left, pair.Right.Left.Right, optionsProvider, designTime);
        });
    }

    private static void Generate(SourceProductionContext context, INamedTypeSymbol component, Compilation compilation, ImmutableArray<AdditionalText> files, Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider optionsProvider, bool designTime)
    {
        var nativeCatalog = NativeTypeCatalog.Create(compilation, optionsProvider);
        var location = component.Locations.FirstOrDefault() ?? Location.None;
        if (component.TypeKind != TypeKind.Class || component.Arity != 0 || component.ContainingType != null ||
            component.IsStatic || component.IsAbstract || !IsPartial(component))
        {
            context.ReportDiagnostic(Diagnostic.Create(Invalid, location, $"'{component.ToDisplayString()}' must be a non-generic, non-abstract, top-level partial class."));
            return;
        }

        var attribute = component.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == AttributeName);
        var requestedPath = attribute?.ConstructorArguments.FirstOrDefault().Value as string
            ?? attribute?.NamedArguments.FirstOrDefault(a => a.Key == "File").Value.Value as string;
        var subclass = component.GetAttributes().FirstOrDefault(IsSubclassAttribute);
        var nativeName = subclass?.ConstructorArguments.FirstOrDefault().Value as string;
        if (subclass?.AttributeClass is not INamedTypeSymbol subclassType || subclassType.TypeArguments.Length != 1 ||
            string.IsNullOrWhiteSpace(nativeName) || component.BaseType == null ||
            !SymbolEqualityComparer.Default.Equals(component.BaseType, subclassType.TypeArguments[0]))
        {
            context.ReportDiagnostic(Diagnostic.Create(Invalid, location, "A component must declare [GObject.Subclass<T>(nativeName)] with T matching its declared base type."));
            return;
        }

        var metadata = ParseMetadata(context, files);
        var matches = SelectMetadata(metadata, requestedPath, component);
        if (matches.Count == 0)
        {
            if (!designTime)
                context.ReportDiagnostic(Diagnostic.Create(MissingMetadata, location, component.Name, requestedPath ?? "(conventional name)"));
            return;
        }
        if (matches.Count != 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(Invalid, location, $"Component '{component.Name}' matches multiple compiled Blueprint files: {string.Join(", ", matches.Select(m => m.Source))}. Specify a path explicitly."));
            return;
        }

        var selected = matches[0];
        var templates = selected.Root.Elements().Where(e => e.Name.LocalName == "template").ToArray();
        if (templates.Length != 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(Invalid, location, $"'{selected.Source}' must contain exactly one top-level template."));
            return;
        }
        var template = templates[0];
        var templateClass = (string?)template.Attribute("class");
        var declaredParent = (string?)template.Attribute("parent");
        if (!string.Equals(templateClass, nativeName, StringComparison.Ordinal))
        {
            context.ReportDiagnostic(Diagnostic.Create(Invalid, location, $"Blueprint template class '{templateClass ?? "(missing)"}' must match [GObject.Subclass] native name '{nativeName}'."));
            return;
        }
        var parentType = ResolveTemplateParent(declaredParent, component, compilation);
        if (parentType == null || !SymbolEqualityComparer.Default.Equals(parentType, component.BaseType))
        {
            context.ReportDiagnostic(Diagnostic.Create(Invalid, location, $"Blueprint template parent '{declaredParent ?? "(missing)"}' must match source parent '{component.BaseType.ToDisplayString()}'."));
            return;
        }

        var objects = template.DescendantsAndSelf().Where(e => e.Name.LocalName == "object").ToArray();
        var properties = new List<ComponentProperty>();
        var signals = new List<ComponentSignal>();
        if (!TryDiscoverMembers(context, component, properties, signals))
            return;
        var memberNames = new HashSet<string>(component.GetMembers()
            .Where(m => !m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Giral.ComponentPropertyAttribute"))
            .Select(m => m.Name.TrimStart('@')), StringComparer.Ordinal)
        {
            "CompositeTemplateClassInit", "CompositeTemplateInstanceInit", "CompositeTemplateDispose", "CompositeTemplateInitialize"
        };
        for (var baseType = component.BaseType; baseType != null; baseType = baseType.BaseType)
            foreach (var inherited in baseType.GetMembers())
                if (inherited.Name != "Create" && inherited.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Private)
                    memberNames.Add(inherited.Name.TrimStart('@'));
        foreach (var property in properties)
        {
            if (!memberNames.Add(property.Name))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidMember, location, $"Component property '{property.Name}' conflicts with another member."));
                return;
            }
            if (!memberNames.Add(property.Name + "PropertyDefinition"))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidMember, location, $"Component property '{property.Name}PropertyDefinition' conflicts with another member."));
                return;
            }
        }
        foreach (var signal in signals)
            if (!memberNames.Add(signal.EventName) || !memberNames.Add(signal.EmitName) || !memberNames.Add(signal.FieldName))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidMember, location, $"Component signal '{signal.NativeName}' generates a conflicting member."));
                return;
            }
        if (component.GetMembers("Create").Any())
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidMember, location, $"Component '{component.Name}' declares 'Create', which is reserved for generated native construction."));
            return;
        }
        var children = new List<Child>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in objects)
        {
            var id = (string?)element.Attribute("id");
            if (id is null || id.Length == 0)
                continue;
            if (!ids.Add(id))
            {
                context.ReportDiagnostic(Diagnostic.Create(Invalid, location, $"Template child ID '{id}' is declared more than once."));
                return;
            }
            if (!TryResolveObjectType(element, compilation, nativeCatalog, out var childTypeFullName, out _, out _))
            {
                context.ReportDiagnostic(Diagnostic.Create(UnsupportedType, location, id, (string?)element.Attribute("class") ?? "(missing class)"));
                return;
            }
            var name = ToPascalCase(id);
            if (!SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ||
                SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None || !memberNames.Add(name))
            {
                context.ReportDiagnostic(Diagnostic.Create(Invalid, location, $"Template child '{id}' generates invalid or conflicting property name '{name}'."));
                return;
            }
            children.Add(new Child(id, name, childTypeFullName));
        }
        var callbacks = new List<Callback>();
        foreach (var signal in template.Descendants().Where(e => e.Name.LocalName == "signal"))
        {
            if (!TryCreateCallback(context, component, signal, compilation, nativeCatalog, callbacks.Count, out var callback))
                return;
            var existingCallback = callbacks.FirstOrDefault(c => string.Equals(c.Handler, callback.Handler, StringComparison.Ordinal));
            if (existingCallback != null)
            {
                if (existingCallback.TakesSender != callback.TakesSender || existingCallback.Swapped != callback.Swapped ||
                    existingCallback.TakesSender && !SymbolEqualityComparer.Default.Equals(existingCallback.SenderType, callback.SenderType))
                {
                    context.ReportDiagnostic(Diagnostic.Create(UnsupportedCallback, location, component.Name, $"handler '{callback.Handler}' is reused with incompatible signal callback contracts."));
                    return;
                }
                continue;
            }
            callbacks.Add(callback);
        }
        if (!ComputedClosures.TryCreate(context, component, template,
                element => ReferenceEquals(element, template)
                    ? (component, null)
                    : TryResolveObjectType(element, compilation, nativeCatalog, out _, out var resolved, out var entry)
                        ? (resolved, entry)
                        : (null, null),
                out var closures))
            return;
        if (closures.Any(closure => callbacks.Any(callback => callback.Handler == closure.Handler)))
        {
            context.ReportDiagnostic(Diagnostic.Create(Invalid, location, "A native callback name cannot be shared by a signal and a computed expression."));
            return;
        }

        var nestedComponents = objects
            .Select(e => ResolveNestedComponentTypeName(e, compilation, nativeCatalog))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var inheritedCreate = IsNativeComponent(component.BaseType);
        Emit(context, component, selected.Resource, children, callbacks, closures, nestedComponents, properties, signals, inheritedCreate);
    }

    private static List<BlueprintMetadata> ParseMetadata(SourceProductionContext context, ImmutableArray<AdditionalText> files)
    {
        var result = new List<BlueprintMetadata>();
        foreach (var file in files)
        {
            if (!file.Path.EndsWith(".giral.xml", StringComparison.OrdinalIgnoreCase))
                continue;
            var text = file.GetText(context.CancellationToken);
            if (text == null)
                continue;
            try
            {
                var root = XDocument.Parse(text.ToString()).Root;
                var source = (string?)root?.Attribute("giral-source");
                var resource = (string?)root?.Attribute("giral-resource");
                if (root?.Name.LocalName != "interface" || source is null || resource is null ||
                    string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(resource))
                {
                    context.ReportDiagnostic(Diagnostic.Create(InvalidMetadata, Location.None, file.Path, "expected interface metadata with giral-source and giral-resource attributes"));
                    continue;
                }
                result.Add(new BlueprintMetadata(Normalize(source), resource, root));
            }
            catch (Exception ex) when (ex is System.Xml.XmlException || ex is IOException)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidMetadata, Location.None, file.Path, ex.Message));
            }
        }
        return result;
    }

    private static List<BlueprintMetadata> SelectMetadata(List<BlueprintMetadata> metadata, string? requestedPath, INamedTypeSymbol component)
    {
        if (requestedPath is not null && !string.IsNullOrWhiteSpace(requestedPath))
        {
            var wanted = Normalize(requestedPath);
            return metadata.Where(m => string.Equals(m.Source, wanted, StringComparison.Ordinal)).ToList();
        }
        var conventional = component.Name + ".blp";
        var matches = metadata.Where(m => string.Equals(Path.GetFileName(m.Source), conventional, StringComparison.Ordinal)).ToList();
        if (matches.Count > 1)
        {
            var sourcePath = Normalize(component.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath ?? "");
            var sourceDirectory = Normalize(Path.GetDirectoryName(sourcePath) ?? "");
            if (sourceDirectory.Length != 0)
            {
                var relevant = matches.Where(m => EndsWithPath(Normalize(Path.GetDirectoryName(m.Source) ?? ""), sourceDirectory)).ToList();
                if (relevant.Count == 1)
                    matches = relevant;
            }
        }
        return matches;
    }

    private static bool TryCreateCallback(SourceProductionContext context, INamedTypeSymbol component, XElement signal, Compilation compilation, NativeTypeCatalog nativeCatalog, int index, out Callback callback)
    {
        callback = null!;
        var location = component.Locations.FirstOrDefault() ?? Location.None;
        var handlerName = (string?)signal.Attribute("handler");
        var signalName = (string?)signal.Attribute("name");
        var swappedText = (string?)signal.Attribute("swapped");
        var unsupportedAttributes = signal.Attributes().Any(a => a.Name.LocalName is not ("name" or "handler" or "swapped" or "after"));
        if (handlerName is null || signalName is null || string.IsNullOrWhiteSpace(handlerName) ||
            string.IsNullOrWhiteSpace(signalName) || unsupportedAttributes ||
            (swappedText != null && !TryParseBoolean(swappedText, out _)))
        {
            context.ReportDiagnostic(Diagnostic.Create(UnsupportedCallback, location, component.Name, signal.ToString(SaveOptions.DisableFormatting)));
            return false;
        }

        var senderElement = signal.Ancestors().FirstOrDefault(e => e.Name.LocalName == "object");
        if (senderElement == null || !TryResolveObjectType(senderElement, compilation, nativeCatalog, out _, out var senderType, out _) || senderType is null)
        {
            context.ReportDiagnostic(Diagnostic.Create(UnsupportedCallback, location, component.Name, signal.ToString(SaveOptions.DisableFormatting)));
            return false;
        }
        var signalEventName = "On" + ToPascalCase(signalName);
        var signalEvents = GetSignalEvents(senderType, signalEventName);
        var validEvent = signalEvents.FirstOrDefault(e => e.Type is INamedTypeSymbol delegateType &&
            delegateType.TypeKind == TypeKind.Delegate && delegateType.DelegateInvokeMethod is { ReturnsVoid: true } invoke &&
            invoke.Parameters.Length == 2 && IsAssignable(senderType, invoke.Parameters[0].Type) &&
            invoke.Parameters[1].Type.ToDisplayString() == "System.EventArgs");
        if (validEvent == null)
        {
            context.ReportDiagnostic(Diagnostic.Create(UnsupportedCallback, location, component.Name, $"signal '{signalName}' does not resolve to a supported zero-payload '{signalEventName}' delegate on '{senderType.ToDisplayString()}'."));
            return false;
        }
        var nativeSenderType = ((INamedTypeSymbol)validEvent.Type).DelegateInvokeMethod!.Parameters[0].Type;

        var methods = component.GetMembers(handlerName).OfType<IMethodSymbol>()
            .Where(m => !m.IsStatic && !m.IsGenericMethod && m.ReturnsVoid &&
                (m.Parameters.Length == 0 || m.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, nativeSenderType)))
            .ToArray();
        if (methods.Length != 1)
        {
            context.ReportDiagnostic(Diagnostic.Create(UnsupportedCallback, location, component.Name,
                $"handler '{handlerName}' must identify exactly one instance void method with signature void {handlerName}() or void {handlerName}({nativeSenderType.ToDisplayString()})."));
            return false;
        }
        callback = new Callback(index, handlerName, nativeSenderType, methods[0].Parameters.Length == 1, TryParseBoolean(swappedText, out var swapped) && swapped);
        return true;
    }

    private static void Emit(SourceProductionContext context, INamedTypeSymbol component, string resource, List<Child> children,
        List<Callback> callbacks, List<ComputedClosures.Callback> closures, string[] nestedComponents,
        List<ComponentProperty> properties, List<ComponentSignal> signals, bool inheritedCreate)
    {
        var typeName = component.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var builder = new StringBuilder();
        var hasScope = callbacks.Count != 0 || closures.Count != 0;
        builder.AppendLine("// <auto-generated />").AppendLine("#nullable enable");
        if (!component.ContainingNamespace.IsGlobalNamespace)
            builder.Append("namespace ").Append(component.ContainingNamespace.ToDisplayString()).AppendLine(";");
        builder.Append(Accessibility(component)).Append(hasScope ? "unsafe " : "").Append("partial class ").Append(Escape(component.Name)).AppendLine().AppendLine("{");
        foreach (var signal in signals)
        {
            builder.Append("    public static readonly global::GObject.Signal<").Append(typeName).Append("> ").Append(signal.DescriptorName).Append(" = new(").Append(Literal(signal.NativeName)).Append(", nameof(").Append(Escape(signal.EventName)).AppendLine("));");
            builder.Append("    private static uint ").Append(signal.FieldName).AppendLine(";");
        }
        builder.AppendLine("    static partial void CompositeTemplateClassInit(nint cls, nint clsData)");
        builder.AppendLine("    {");
        builder.AppendLine("        try");
        builder.AppendLine("        {");
        if (hasScope)
        {
            builder.AppendLine("            using var scope = global::Gtk.BuilderCScope.New();");
            foreach (var callback in callbacks)
                builder.Append("            global::Giral.ComponentTemplate.AddCallback(scope, ").Append(Literal(callback.Handler)).Append(", (nint)(delegate* unmanaged<nint, nint, void>)&").Append(CallbackName(callback)).AppendLine(");");
            ComputedClosures.AppendRegistrations(builder, closures, "scope", "            ");
        }
        foreach (var nested in nestedComponents)
            builder.Append("            global::").Append(nested).AppendLine(".GetGType();");
        if (properties.Count != 0)
        {
            var nativeName = (string?)component.GetAttributes().FirstOrDefault(IsSubclassAttribute)?.ConstructorArguments.FirstOrDefault().Value ?? "";
            builder.Append("            global::Giral.NativeComponentMembers.InstallProperties(cls, ").Append(Literal(nativeName)).AppendLine(", new global::Giral.NativeComponentMembers.NativeComponentProperty[]");
            builder.AppendLine("            {");
            foreach (var property in properties)
                builder.Append("                new(").Append(Literal(property.NativeName)).Append(", global::Giral.NativeValueKind.").Append(property.Kind).Append(", ").Append(property.Nullable ? "true" : "false").Append(", ").Append(property.Construct ? "true" : "false").AppendLine("),");
            builder.AppendLine("            });");
        }
        foreach (var signal in signals)
            builder.Append("            ").Append(signal.FieldName).Append(" = global::Giral.NativeComponentMembers.RegisterSignal(GetGType(), ").Append(Literal(signal.NativeName)).AppendLine(");");
        builder.Append("            global::Giral.ComponentTemplate.SetTemplate(cls, typeof(").Append(typeName).Append(" ).Assembly, ").Append(Literal(resource));
        if (hasScope)
            builder.Append(", scope");
        builder.AppendLine(");");
        foreach (var child in children)
            builder.Append("            global::Giral.ComponentTemplate.BindChild(cls, ").Append(Literal(child.Id)).AppendLine(");");
        builder.AppendLine("        }");
        builder.AppendLine("        catch (global::System.Exception exception)");
        builder.AppendLine("        {");
        builder.Append("            global::Giral.ComponentTemplate.Report(exception, \"TemplateClassInit\", ").Append(Literal(component.Name)).AppendLine(");");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("    static partial void CompositeTemplateInstanceInit(nint instance, nint cls)");
        builder.AppendLine("    {");
        builder.AppendLine("        try");
        builder.AppendLine("        {");
        builder.AppendLine("            global::Giral.ComponentTemplate.Initialize(instance);");
        builder.AppendLine("        }");
        builder.AppendLine("        catch (global::System.Exception exception)");
        builder.AppendLine("        {");
        builder.Append("            global::Giral.ComponentTemplate.Report(exception, \"TemplateInstanceInit\", ").Append(Literal(component.Name)).AppendLine(");");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("    static partial void CompositeTemplateDispose(nint instance)");
        builder.AppendLine("    {");
        builder.AppendLine("        try");
        builder.AppendLine("        {");
        builder.AppendLine("            global::Giral.ComponentTemplate.Dispose(instance, GetGType());");
        builder.AppendLine("        }");
        builder.AppendLine("        catch (global::System.Exception exception)");
        builder.AppendLine("        {");
        builder.Append("            global::Giral.ComponentTemplate.Report(exception, \"TemplateDispose\", ").Append(Literal(component.Name)).AppendLine(");");
        builder.AppendLine("        }");
        builder.AppendLine("    }");
        builder.AppendLine("    partial void CompositeTemplateInitialize()");
        builder.AppendLine("    {");
        foreach (var child in children)
            builder.Append("        ").Append(Escape(child.Name)).Append(" = (").Append(child.TypeFullName).Append(")GetTemplateChild(GetGType(), ").Append(Literal(child.Id)).AppendLine(")!;");
        builder.AppendLine("    }");
        foreach (var callback in callbacks)
        {
            builder.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            builder.Append("    private static void ").Append(CallbackName(callback)).AppendLine("(nint first, nint second)");
            builder.AppendLine("    {");
            builder.AppendLine("        try");
            builder.AppendLine("        {");
            builder.Append("            var selfPointer = ").Append(callback.Swapped ? "first" : "second").AppendLine(";");
            builder.Append("            var senderPointer = ").Append(callback.Swapped ? "second" : "first").AppendLine(";");
            builder.Append("            var self = global::Giral.ComponentTemplate.Callback<").Append(typeName).AppendLine(">(selfPointer);");
            builder.AppendLine("            if (self is null) return;");
            if (callback.TakesSender)
            {
                builder.Append("            var sender = global::Giral.ComponentTemplate.Callback<").Append(callback.SenderType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).AppendLine(">(senderPointer);");
                builder.AppendLine("            if (sender is null) return;");
            }
            builder.Append("            self.").Append(Escape(callback.Handler)).Append('(');
            if (callback.TakesSender)
                builder.Append("sender");
            builder.AppendLine(");");
            builder.AppendLine("        }");
            builder.AppendLine("        catch (global::System.Exception exception)");
            builder.AppendLine("        {");
            builder.Append("            global::Giral.ComponentTemplate.Report(exception, \"TemplateCallback\", ").Append(Literal(component.Name + "." + callback.Handler)).AppendLine(");");
            builder.AppendLine("        }");
            builder.AppendLine("    }");
        }
        ComputedClosures.AppendTrampolines(builder, closures);
        foreach (var property in properties)
        {
            var propTypeName = property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat
                .WithMiscellaneousOptions(SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
                    SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier));
            builder.Append("    public static readonly global::GObject.Property<").Append(propTypeName).Append(", ").Append(typeName).Append("> ")
                .Append(property.Name).Append("PropertyDefinition = new(").Append(Literal(property.NativeName)).Append(", nameof(").Append(Escape(property.Name)).AppendLine("));");
            builder.Append("    public partial ").Append(propTypeName).Append(' ').Append(Escape(property.Name)).AppendLine();
            builder.AppendLine("    {");
            builder.AppendLine("        get");
            builder.AppendLine("        {");
            builder.Append("            using var value = new global::GObject.Value(global::GObject.Type.").Append(GObjectType(property.Kind)).AppendLine(");");
            builder.Append("            GetProperty(").Append(Literal(property.NativeName)).AppendLine(", value);");
            builder.Append("            return value.Get").Append(ValueGetter(property.Kind)).Append("()").Append(property.Kind == "String" && !property.Nullable ? " ?? \"\"" : "").AppendLine(";");
            builder.AppendLine("        }");
            builder.AppendLine("        set");
            builder.AppendLine("        {");
            builder.Append("            using var native = new global::GObject.Value(global::GObject.Type.").Append(GObjectType(property.Kind)).AppendLine(");");
            builder.Append("            native.Set").Append(ValueGetter(property.Kind)).AppendLine("(value);");
            builder.Append("            SetProperty(").Append(Literal(property.NativeName)).AppendLine(", native);");
            builder.AppendLine("        }");
            builder.AppendLine("    }");
        }
        foreach (var signal in signals)
        {
            builder.Append("    ").Append(Accessibility(component)).Append("event global::GObject.SignalHandler<").Append(typeName).Append("> ").Append(Escape(signal.EventName)).AppendLine();
            builder.AppendLine("    {");
            builder.Append("        add => ").Append(signal.DescriptorName).AppendLine(".Connect(this, value);");
            builder.Append("        remove => ").Append(signal.DescriptorName).AppendLine(".Disconnect(this, value);");
            builder.AppendLine("    }");
            builder.Append("    ").Append(component.IsSealed ? "private" : "protected").Append(" void ").Append(Escape(signal.EmitName)).Append("() => global::Giral.NativeComponentMembers.EmitSignal(this, GetGType(), ").Append(signal.FieldName).AppendLine(");");
        }
        builder.Append("    public static ").Append(inheritedCreate ? "new " : "").Append(typeName).AppendLine(" Create(params global::GObject.ConstructArgument[] arguments)");
        builder.AppendLine("    {");
        builder.AppendLine("        return global::Giral.NativeComponentMembers.NormalizeFloating(NewWithProperties(arguments));");
        builder.AppendLine("    }");
        foreach (var child in children)
            builder.Append("    public ").Append(child.TypeFullName).Append(' ')
                .Append(Escape(child.Name)).AppendLine(" { get; private set; } = null!;");
        builder.AppendLine("}");
        context.AddSource(HintName(component), SourceText.From(builder.ToString(), Encoding.UTF8));
    }

    private static bool TryDiscoverMembers(SourceProductionContext context, INamedTypeSymbol component, List<ComponentProperty> properties, List<ComponentSignal> signals)
    {
        var location = component.Locations.FirstOrDefault() ?? Location.None;
        foreach (var member in component.GetMembers().OfType<IPropertySymbol>())
        {
            var attribute = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Giral.ComponentPropertyAttribute");
            if (attribute == null)
                continue;
            var nativeName = attribute.ConstructorArguments.Length > 0
                ? attribute.ConstructorArguments[0].Value as string
                : attribute.NamedArguments.FirstOrDefault(a => a.Key == "NativeName").Value.Value as string
                  ?? ToKebabCase(member.Name);
            var constructArgument = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Construct");
            var construct = constructArgument.Value.Value is bool value && value;
            var syntax = member.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<PropertyDeclarationSyntax>().FirstOrDefault();
            var kind = PropertyKind(member.Type, out var nullable);
            if (string.IsNullOrWhiteSpace(nativeName) || member.IsStatic ||
                member.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public ||
                syntax == null || !syntax.Modifiers.Any(SyntaxKind.PartialKeyword) || kind == null ||
                member.GetMethod == null || member.SetMethod == null || member.SetMethod.IsInitOnly ||
                member.GetMethod.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public ||
                member.SetMethod.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidMember, location, $"Component property '{member.Name}' must be a public partial read/write property of string, bool, int, uint, or double with a nonempty native name."));
                return false;
            }
            if (properties.Any(p => p.Name == member.Name || p.NativeName == nativeName))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidMember, location, $"Component property '{member.Name}' or native property '{nativeName}' is declared more than once."));
                return false;
            }
            properties.Add(new ComponentProperty(member.Name, nativeName!, kind, nullable, construct, member.Type));
        }
        foreach (var attribute in component.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == "Giral.ComponentSignalAttribute"))
        {
            var nativeName = attribute.ConstructorArguments.FirstOrDefault().Value as string;
            var eventName = "On" + ToPascalCase(nativeName ?? "");
            if (string.IsNullOrWhiteSpace(nativeName) || eventName == "On" ||
                signals.Any(s => s.NativeName == nativeName || s.EventName == eventName))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidMember, location, $"Component signal '{nativeName ?? "(missing)"}' is empty, invalid, or duplicated."));
                return false;
            }
            signals.Add(new ComponentSignal(nativeName!, eventName));
        }
        return true;
    }

    private static string? PropertyKind(ITypeSymbol type, out bool nullable)
    {
        nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
        if (type.SpecialType == SpecialType.System_String) return "String";
        if (type.SpecialType == SpecialType.System_Boolean) return "Boolean";
        if (type.SpecialType == SpecialType.System_Int32) return "Int32";
        if (type.SpecialType == SpecialType.System_UInt32) return "UInt32";
        if (type.SpecialType == SpecialType.System_Double) return "Double";
        return null;
    }
    private static string GObjectType(string kind) => kind switch
    {
        "String" => "String",
        "Boolean" => "Boolean",
        "Int32" => "Int",
        "UInt32" => "UInt",
        "Double" => "Double",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string ValueGetter(string kind) => kind switch
    {
        "String" => "String",
        "Boolean" => "Boolean",
        "Int32" => "Int",
        "UInt32" => "Uint",
        "Double" => "Double",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };


    private sealed class ComponentProperty
    {
        public ComponentProperty(string name, string nativeName, string kind, bool nullable, bool construct, ITypeSymbol type)
        { Name = name; NativeName = nativeName; Kind = kind; Nullable = nullable; Construct = construct; Type = type; }
        public string Name { get; }
        public string NativeName { get; }
        public string Kind { get; }
        public bool Nullable { get; }
        public bool Construct { get; }
        public ITypeSymbol Type { get; }
    }

    private sealed class ComponentSignal
    {
        public ComponentSignal(string nativeName, string eventName)
        { NativeName = nativeName; EventName = eventName; EmitName = "Emit" + eventName.Substring(2); FieldName = "_giral_signal_id_" + ToPascalCase(nativeName); DescriptorName = ToPascalCase(nativeName) + "Signal"; }
        public string NativeName { get; }
        public string EventName { get; }
        public string EmitName { get; }
        public string FieldName { get; }
        public string DescriptorName { get; }
    }

    private static string? ResolveNestedComponentTypeName(XElement element, Compilation compilation, NativeTypeCatalog nativeCatalog)
    {
        var mapped = (string?)element.Attribute("giral-managed");
        if (!string.IsNullOrEmpty(mapped))
        {
            var normalized = mapped!.StartsWith("global::", StringComparison.Ordinal)
                ? mapped.Substring("global::".Length)
                : mapped;
            var symbol = compilation.GetTypeByMetadataName(normalized);
            if (IsNativeComponent(symbol) || ViewGenerator.IsViewHost(symbol, compilation))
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

    private static bool TryResolveObjectType(XElement element, Compilation compilation, NativeTypeCatalog nativeCatalog, out string typeFullName, out ITypeSymbol? type, out NativeTypeEntry? entry)
    {
        typeFullName = "";
        type = null;
        entry = null;
        var mappedName = (string?)element.Attribute("giral-managed");
        if (mappedName != null)
        {
            var normalized = mappedName.StartsWith("global::", StringComparison.Ordinal)
                ? mappedName.Substring("global::".Length)
                : mappedName;
            nativeCatalog.TryGetByManagedType(normalized, out entry);
            if (compilation.GetTypeByMetadataName(normalized) is { } mapped && DerivesFromGObject(mapped, compilation))
            {
                type = mapped;
                typeFullName = mapped.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                return true;
            }
            if (entry is not null && entry.EffectiveBaseSymbol is { } effective && DerivesFromGObject(effective, compilation))
            {
                type = effective;
                typeFullName = entry.FullyQualifiedManagedType;
                return true;
            }
            return false;
        }
        var nativeName = (string?)element.Attribute("class");
        if (nativeName is null || nativeName.Length == 0)
            return false;
        foreach (var nativeNamespace in NativeNamespaces)
        {
            if (!nativeName.StartsWith(nativeNamespace, StringComparison.Ordinal) || nativeName.Length <= nativeNamespace.Length)
                continue;
            var offset = nativeName[nativeNamespace.Length] == '.' ? nativeNamespace.Length + 1 : nativeNamespace.Length;
            var candidate = compilation.GetTypeByMetadataName(nativeNamespace + "." + nativeName.Substring(offset));
            if (candidate != null && DerivesFromGObject(candidate, compilation))
            {
                type = candidate;
                typeFullName = candidate.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                return true;
            }
        }
        if (nativeCatalog.TryGetByNativeType(nativeName, out var byNative) &&
            byNative!.EffectiveBaseSymbol is { } nativeEffective &&
            DerivesFromGObject(nativeEffective, compilation))
        {
            entry = byNative;
            type = nativeEffective;
            typeFullName = byNative.FullyQualifiedManagedType;
            return true;
        }
        return false;
    }
    private static IEnumerable<IEventSymbol> GetSignalEvents(ITypeSymbol senderType, string eventName)
    {
        for (var current = senderType as INamedTypeSymbol; current != null; current = current.BaseType)
            foreach (var signalEvent in current.GetMembers(eventName).OfType<IEventSymbol>())
                yield return signalEvent;
    }

    private static bool IsAssignable(ITypeSymbol actual, ITypeSymbol expected)
    {
        for (var current = actual as INamedTypeSymbol; current != null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, expected))
                return true;
        return false;
    }

    private static ITypeSymbol? ResolveTemplateParent(string? nativeParent, INamedTypeSymbol component, Compilation compilation)
    {
        if (nativeParent is null || string.IsNullOrWhiteSpace(nativeParent))
            return null;
        var directParent = component.BaseType;
        if (directParent != null && IsNativeComponent(directParent))
        {
            var parentSubclass = directParent.GetAttributes().FirstOrDefault(IsSubclassAttribute);
            var declaredName = parentSubclass?.ConstructorArguments.FirstOrDefault().Value as string;
            if (string.Equals(declaredName, nativeParent, StringComparison.Ordinal))
                return directParent;
        }
        var direct = ResolveNative(nativeParent, compilation);
        if (direct != null)
            return direct;
        var subclass = component.GetAttributes().FirstOrDefault(IsSubclassAttribute);
        return subclass?.AttributeClass is INamedTypeSymbol subclassType && subclassType.TypeArguments.Length == 1 &&
            string.Equals(subclass.ConstructorArguments.FirstOrDefault().Value as string, nativeParent, StringComparison.Ordinal)
            ? subclassType.TypeArguments[0]
            : null;
    }

    private static ITypeSymbol? ResolveNative(string native, Compilation compilation)
    {
        foreach (var nativeNamespace in NativeNamespaces)
        {
            if (!native.StartsWith(nativeNamespace, StringComparison.Ordinal) || native.Length <= nativeNamespace.Length)
                continue;
            var offset = native[nativeNamespace.Length] == '.' ? nativeNamespace.Length + 1 : nativeNamespace.Length;
            var candidate = compilation.GetTypeByMetadataName(nativeNamespace + "." + native.Substring(offset));
            if (candidate != null)
                return candidate;
        }
        return null;
    }

    private static bool DerivesFromGObject(ITypeSymbol type, Compilation compilation)
    {
        var gobject = compilation.GetTypeByMetadataName("GObject.Object");
        for (var current = type as INamedTypeSymbol; current != null; current = current.BaseType)
            if (gobject != null && SymbolEqualityComparer.Default.Equals(current, gobject))
                return true;
        return false;
    }

    private static bool IsNativeComponent(INamedTypeSymbol? symbol) =>
        symbol?.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == AttributeName) == true;

    private static bool IsSubclassAttribute(AttributeData attribute) =>
        attribute.AttributeClass?.OriginalDefinition.MetadataName == "SubclassAttribute`1" &&
        attribute.AttributeClass.ContainingNamespace.ToDisplayString() == "GObject";

    private static bool IsPartial(INamedTypeSymbol type) => type.DeclaringSyntaxReferences.Length > 0 &&
        type.DeclaringSyntaxReferences.All(r => r.GetSyntax() is ClassDeclarationSyntax c && c.Modifiers.Any(SyntaxKind.PartialKeyword));

    private static string Normalize(string path) => string.Join("/", path.Replace('\\', '/').Split('/').Where(p => p.Length > 0 && p != "."));
    private static bool EndsWithPath(string path, string suffix) => path.Equals(suffix, StringComparison.Ordinal) || path.EndsWith("/" + suffix, StringComparison.Ordinal);
    private static string ToKebabCase(string value)
    {
        var result = new StringBuilder(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (char.IsUpper(character))
            {
                if (i > 0 && (char.IsLower(value[i - 1]) || char.IsDigit(value[i - 1]) ||
                    (i + 1 < value.Length && char.IsLower(value[i + 1]))))
                    result.Append('-');
                result.Append(char.ToLowerInvariant(character));
            }
            else
                result.Append(character);
        }
        return result.ToString();
    }

    private static string ToPascalCase(string value)
    {
        var result = new StringBuilder(value.Length);
        var upper = true;
        foreach (var c in value)
        {
            if (!char.IsLetterOrDigit(c)) { upper = true; continue; }
            result.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }
        if (result.Length == 0 || char.IsDigit(result[0])) result.Insert(0, '_');
        return result.ToString();
    }
    private static bool TryParseBoolean(string? value, out bool result)
    {
        if (bool.TryParse(value, out result))
            return true;
        if (string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) || value == "1") { result = true; return true; }
        if (string.Equals(value, "no", StringComparison.OrdinalIgnoreCase) || value == "0") { result = false; return true; }
        result = false;
        return false;
    }
    private static string Accessibility(INamedTypeSymbol type) => type.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public ? "public " : type.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Internal ? "internal " : "";
    private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, true);
    private static string HintName(INamedTypeSymbol type) => type.ToDisplayString().Replace('.', '_').Replace('+', '_') + ".Component.g.cs";
    private static string CallbackName(Callback callback) => "_giral_callback_" + callback.Index;
    private static DiagnosticDescriptor Rule(string id, string title, string message) => new(id, title, message, "Giral", DiagnosticSeverity.Error, true);

    private sealed class BlueprintMetadata
    {
        public BlueprintMetadata(string source, string resource, XElement root) { Source = source; Resource = resource; Root = root; }
        public string Source { get; }
        public string Resource { get; }
        public XElement Root { get; }
    }
    private sealed class Child
    {
        public Child(string id, string name, string typeFullName) { Id = id; Name = name; TypeFullName = typeFullName; }
        public string Id { get; }
        public string Name { get; }
        public string TypeFullName { get; }
    }
    private sealed class Callback
    {
        public Callback(int index, string handler, ITypeSymbol senderType, bool takesSender, bool swapped)
        { Index = index; Handler = handler; SenderType = senderType; TakesSender = takesSender; Swapped = swapped; }
        public int Index { get; }
        public string Handler { get; }
        public ITypeSymbol SenderType { get; }
        public bool TakesSender { get; }
        public bool Swapped { get; }
    }
}
