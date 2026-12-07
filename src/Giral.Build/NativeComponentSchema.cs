using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Giral.Build;

internal sealed record NativeComponentContract(
    string Namespace,
    string Name,
    string ManagedType,
    string ParentNamespace,
    string ParentName,
    string NativeType,
    IReadOnlyList<NativeComponentProperty> Properties,
    IReadOnlyList<string> Signals);
internal sealed record NativeComponentProperty(string Name, string Kind, bool Nullable, bool Construct);
internal sealed record NativeTemplateFactoryContract(
    string Namespace,
    string Name,
    string NativeType,
    string ManagedType,
    string ViewType,
    string ItemType,
    bool IsPublic);

internal sealed record NativeViewHostContract(
    string Namespace,
    string Name,
    string NativeType,
    string ManagedType,
    string ViewType,
    string? ViewModelType,
    bool IsPublic,
    bool IsLazy,
    bool ImplementsFeatureScope);

internal static class NativeComponentSchema
{
    private static readonly SymbolDisplayFormat ManagedTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);
    private static readonly SymbolDisplayFormat TypeWithNullabilityFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    internal static string ResolveNativeNamespace(
        Compilation compilation,
        string? defaultNamespaceOverride,
        string? explicitNamespace) =>
        explicitNamespace is not null
            ? explicitNamespace
            : !string.IsNullOrWhiteSpace(defaultNamespaceOverride)
                ? defaultNamespaceOverride!
                : SanitizeIdentifier(compilation.AssemblyName ?? "App");

    internal static IReadOnlyList<NativeComponentContract> Read(Compilation compilation, string? defaultNamespaceOverride = null)
    {
        var result = new List<NativeComponentContract>();
        foreach (var componentType in GetTypesRecursively(compilation.Assembly.GlobalNamespace))
        {
            var componentAttribute = componentType.GetAttributes()
                .FirstOrDefault(attribute => attribute.AttributeClass?.ToDisplayString() == "Giral.ComponentAttribute");
            if (componentAttribute is null)
                continue;
            var location = componentAttribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ??
                componentType.Locations.FirstOrDefault();

            if (componentType.TypeKind != TypeKind.Class || componentType.Arity != 0 || componentType.IsStatic ||
                componentType.ContainingType is not null || componentType.DeclaringSyntaxReferences.Length == 0 ||
                componentType.DeclaringSyntaxReferences.Any(reference =>
                    reference.GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax declaration ||
                    !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
                throw Error(location, $"'{componentType.ToDisplayString()}' must be a non-generic, top-level partial class.");

            string? explicitNamespace = null;
            string? explicitName = null;
            if (componentAttribute.ConstructorArguments.Length == 3)
            {
                explicitNamespace = componentAttribute.ConstructorArguments[1].Value as string;
                explicitName = componentAttribute.ConstructorArguments[2].Value as string;
            }
            explicitNamespace ??= componentAttribute.NamedArguments.FirstOrDefault(a => a.Key == "NativeNamespace").Value.Value as string;
            explicitName ??= componentAttribute.NamedArguments.FirstOrDefault(a => a.Key == "NativeName").Value.Value as string;

            var componentNamespace = ResolveNativeNamespace(compilation, defaultNamespaceOverride, explicitNamespace);
            var componentName = explicitName ?? componentType.Name;
            if (!IsIdentifier(componentNamespace) || !IsIdentifier(componentName))
                throw Error(location, "Component native namespace and name must be ASCII identifiers beginning with an uppercase letter.");

            var subclassAttribute = componentType.GetAttributes().FirstOrDefault(attribute =>
                attribute.AttributeClass?.OriginalDefinition.Name == "SubclassAttribute" &&
                attribute.AttributeClass.ContainingNamespace.ToDisplayString() == "GObject");
            if (subclassAttribute?.AttributeClass is not INamedTypeSymbol subclassClass ||
                subclassClass.TypeArguments.Length != 1 || subclassAttribute.ConstructorArguments.FirstOrDefault().Value is not string nativeType)
                throw Error(location, "A native component must declare [GObject.Subclass<T>(nativeType)].");

            var parentType = componentType.BaseType;
            if (parentType is null || parentType.SpecialType == SpecialType.System_Object ||
                !SymbolEqualityComparer.Default.Equals(parentType, subclassClass.TypeArguments[0]))
                throw Error(location, "The GObject.Subclass<T> type argument must match the component's declared base type.");

            var expectedNativeType = "Giral" + componentNamespace + componentName;
            if (!string.Equals(nativeType, expectedNativeType, StringComparison.Ordinal))
                throw Error(location, $"Component native type '{nativeType}' must be '{expectedNativeType}' to match its declared namespace and name.");

            var parentNamespace = parentType.ContainingNamespace.IsGlobalNamespace
                ? throw Error(location, "A component parent must have a GIR namespace.")
                : parentType.ContainingNamespace.ToDisplayString();
            var parentName = parentType.Name;
            var parentComponentAttribute = parentType.GetAttributes().FirstOrDefault(attribute =>
                attribute.AttributeClass?.ToDisplayString() == "Giral.ComponentAttribute");
            if (parentComponentAttribute is not null)
            {
                string? declaredParentNamespace = null;
                string? declaredParentName = null;
                if (parentComponentAttribute.ConstructorArguments.Length == 3)
                {
                    declaredParentNamespace = parentComponentAttribute.ConstructorArguments[1].Value as string;
                    declaredParentName = parentComponentAttribute.ConstructorArguments[2].Value as string;
                }
                declaredParentNamespace ??= parentComponentAttribute.NamedArguments.FirstOrDefault(a => a.Key == "NativeNamespace").Value.Value as string;
                declaredParentName ??= parentComponentAttribute.NamedArguments.FirstOrDefault(a => a.Key == "NativeName").Value.Value as string;
                parentName = declaredParentName ?? parentType.Name;
                if (declaredParentNamespace is not null)
                {
                    parentNamespace = declaredParentNamespace;
                }
                else
                {
                    var parentSubclassAttr = parentType.GetAttributes().FirstOrDefault(attribute =>
                        attribute.AttributeClass?.OriginalDefinition.Name == "SubclassAttribute" &&
                        attribute.AttributeClass.ContainingNamespace.ToDisplayString() == "GObject");
                    if (parentSubclassAttr?.ConstructorArguments.FirstOrDefault().Value is string parentNativeType &&
                        parentNativeType.StartsWith("Giral", StringComparison.Ordinal) &&
                        parentNativeType.EndsWith(parentName, StringComparison.Ordinal) &&
                        parentNativeType.Length > 5 + parentName.Length)
                    {
                        parentNamespace = parentNativeType.Substring(5, parentNativeType.Length - 5 - parentName.Length);
                    }
                    else
                    {
                        var sameAssembly = SymbolEqualityComparer.Default.Equals(parentType.ContainingAssembly, compilation.Assembly);
                        parentNamespace = sameAssembly
                            ? ResolveNativeNamespace(compilation, defaultNamespaceOverride, null)
                            : SanitizeIdentifier(parentType.ContainingAssembly.Name);
                    }
                }
            }

            if (parentType.ContainingType is not null || !IsQualifiedIdentifier(parentNamespace) || !IsIdentifier(parentName))
                throw Error(location, "Component parent must be a top-level type in a valid GIR namespace.");

            result.Add(new NativeComponentContract(componentNamespace, componentName,
                componentType.ToDisplayString(ManagedTypeFormat), parentNamespace, parentName, nativeType,
                ReadProperties(componentType), ReadSignals(componentType)));
        }

        var duplicate = result.GroupBy(component => (component.Namespace, component.Name))
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Multiple Giral.Component attributes declare native type '{duplicate.Key.Namespace}.{duplicate.Key.Name}'.");

        return result.OrderBy(component => component.Namespace, StringComparer.Ordinal)
            .ThenBy(component => component.Name, StringComparer.Ordinal).ToArray();
    }

    internal static IReadOnlyList<NativeTemplateFactoryContract> ReadTemplateFactories(Compilation compilation, string? defaultNamespaceOverride = null)
    {
        var result = new List<NativeTemplateFactoryContract>();
        foreach (var viewType in GetTypesRecursively(compilation.Assembly.GlobalNamespace))
        {
            var attr = viewType.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Giral.TemplateFactoryAttribute");
            if (attr is null)
                continue;

            var location = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ??
                viewType.Locations.FirstOrDefault();

            if (viewType.TypeKind != TypeKind.Class || viewType.Arity != 0 || viewType.IsStatic ||
                viewType.IsAbstract || viewType.ContainingType is not null)
                throw Error(location, $"'{viewType.ToDisplayString()}' with [TemplateFactory] must be a non-generic, non-abstract, top-level class.");

            string? explicitNamespace = null;
            string? explicitName = null;
            switch (attr.ConstructorArguments.Length)
            {
                case 0:
                    break;
                case 1:
                    explicitName = attr.ConstructorArguments[0].Value as string;
                    break;
                case 2:
                    explicitNamespace = attr.ConstructorArguments[0].Value as string;
                    explicitName = attr.ConstructorArguments[1].Value as string;
                    break;
                default:
                    throw Error(location, "[TemplateFactory] arguments are invalid.");
            }
            explicitNamespace ??= attr.NamedArguments.FirstOrDefault(a => a.Key == "NativeNamespace").Value.Value as string;
            explicitName ??= attr.NamedArguments.FirstOrDefault(a => a.Key == "NativeName").Value.Value as string;

            var factoryNamespace = ResolveNativeNamespace(compilation, defaultNamespaceOverride, explicitNamespace);
            var defaultName = viewType.Name.EndsWith("Factory", StringComparison.Ordinal)
                ? viewType.Name
                : viewType.Name + "Factory";
            var factoryName = explicitName ?? defaultName;

            if (!IsIdentifier(factoryNamespace) || !IsIdentifier(factoryName))
                throw Error(location, "[TemplateFactory] native namespace and name must be ASCII identifiers beginning with an uppercase letter.");

            ITypeSymbol? itemType = null;
            for (var current = viewType.BaseType; current is not null; current = current.BaseType)
            {
                if (current.OriginalDefinition.ContainingNamespace.ToDisplayString() == "Giral" &&
                    current.OriginalDefinition.Name == "View" &&
                    current.TypeArguments.Length == 2)
                {
                    itemType = current.TypeArguments[1];
                    break;
                }
            }
            if (itemType is null)
                throw Error(location, $"'{viewType.ToDisplayString()}' with [TemplateFactory] must derive from Giral.View<TRoot, TItem>.");

            var nativeType = "Giral" + factoryNamespace + factoryName;
            var managedType = $"Giral.Generated.{factoryNamespace}.{factoryName}Factory";
            result.Add(new NativeTemplateFactoryContract(
                factoryNamespace,
                factoryName,
                nativeType,
                managedType,
                viewType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                itemType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                viewType.DeclaredAccessibility == Accessibility.Public));
        }

        var duplicate = result.GroupBy(f => (f.Namespace, f.Name)).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Multiple [TemplateFactory] attributes declare '{duplicate.Key.Namespace}.{duplicate.Key.Name}'.");

        return result.OrderBy(f => f.Namespace, StringComparer.Ordinal)
            .ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
    }

    internal static IReadOnlyList<NativeViewHostContract> ReadViewHosts(Compilation compilation, string? defaultNamespaceOverride)
    {
        var result = new List<NativeViewHostContract>();
        foreach (var viewType in GetTypesRecursively(compilation.Assembly.GlobalNamespace))
        {
            var attr = viewType.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Giral.ViewAttribute");
            if (attr is null)
                continue;

            bool? composableArg = null;
            bool lazy = false;
            bool hasLazy = false;
            string? explicitNamespace = null;
            string? explicitName = null;
            foreach (var named in attr.NamedArguments)
            {
                switch (named.Key)
                {
                    case "Composable" when named.Value.Value is bool c:
                        composableArg = c;
                        break;
                    case "Lazy" when named.Value.Value is bool l:
                        lazy = l;
                        hasLazy = true;
                        break;
                    case "NativeNamespace":
                        explicitNamespace = named.Value.Value as string;
                        break;
                    case "NativeName":
                        explicitName = named.Value.Value as string;
                        break;
                }
            }

            if (composableArg is false && (hasLazy && lazy || explicitNamespace is not null || explicitName is not null))
            {
                var errLoc = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? viewType.Locations.FirstOrDefault();
                throw Error(errLoc, $"'{viewType.ToDisplayString()}' cannot set Composable = false together with Lazy, NativeNamespace, or NativeName.");
            }

            var isComposable = composableArg is true ||
                (composableArg is null && ((hasLazy && lazy) || explicitNamespace is not null || explicitName is not null));
            if (!isComposable)
                continue;

            var location = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ??
                viewType.Locations.FirstOrDefault();

            if (viewType.TypeKind != TypeKind.Class || viewType.Arity != 0 || viewType.IsStatic ||
                viewType.IsAbstract || viewType.ContainingType is not null ||
                viewType.DeclaringSyntaxReferences.Length == 0 ||
                viewType.DeclaringSyntaxReferences.Any(reference =>
                    reference.GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax declaration ||
                    !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
                throw Error(location, $"'{viewType.ToDisplayString()}' with Composable = true must be a non-generic, non-abstract, top-level partial class.");

            var derivesFromView = false;
            var derivesFromWindow = false;
            ITypeSymbol? viewModelType = null;
            for (var current = viewType.BaseType; current is not null; current = current.BaseType)
            {
                var def = current.OriginalDefinition;
                if (def.ContainingNamespace.ToDisplayString() == "Giral" && def.TypeParameters.Length is 1 or 2)
                {
                    if (def.Name == "Window")
                    {
                        derivesFromWindow = true;
                        break;
                    }
                    if (def.Name == "View")
                    {
                        derivesFromView = true;
                        if (current.TypeArguments.Length == 2)
                            viewModelType = current.TypeArguments[1];
                        break;
                    }
                }
            }
            if (derivesFromWindow || !derivesFromView)
                throw Error(location, $"'{viewType.ToDisplayString()}' with Composable = true must derive from Giral.View<TRoot> or Giral.View<TRoot, TViewModel> (not Window).");

            var hostNamespace = explicitNamespace is not null
                ? explicitNamespace
                : !string.IsNullOrWhiteSpace(defaultNamespaceOverride)
                    ? defaultNamespaceOverride!
                    : SanitizeIdentifier(compilation.AssemblyName ?? "App");
            var hostName = explicitName ?? viewType.Name;

            if (!IsIdentifier(hostNamespace) || !IsIdentifier(hostName))
                throw Error(location, $"Composable view '{viewType.ToDisplayString()}' resolved invalid Blueprint type '{hostNamespace}.{hostName}'. Both namespace and name must be ASCII identifiers beginning with an uppercase letter.");

            var nativeType = "Giral" + hostNamespace + hostName;
            var managedType = $"Giral.Generated.{hostNamespace}.{hostName}Host";
            var implementsFeatureScope = viewType.AllInterfaces.Any(i => i.ToDisplayString() == "Giral.IFeatureScope");

            result.Add(new NativeViewHostContract(
                hostNamespace,
                hostName,
                nativeType,
                managedType,
                viewType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                viewModelType?.ToDisplayString(TypeWithNullabilityFormat),
                viewType.DeclaredAccessibility == Accessibility.Public,
                lazy,
                implementsFeatureScope));
        }

        var duplicate = result.GroupBy(h => (h.Namespace, h.Name)).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Multiple composable views declare Blueprint type '{duplicate.Key.Namespace}.{duplicate.Key.Name}'.");

        return result.OrderBy(h => h.Namespace, StringComparer.Ordinal)
            .ThenBy(h => h.Name, StringComparer.Ordinal).ToArray();
    }

    internal static IReadOnlyDictionary<string, string> CreateViewHostGirs(IReadOnlyList<NativeViewHostContract> hosts)
    {
        return hosts.GroupBy(h => h.Namespace, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => CreateViewHostGir(g.Key, g.ToArray()), StringComparer.Ordinal);
    }

    private static string CreateViewHostGir(string ns, IReadOnlyList<NativeViewHostContract> hosts)
    {
        XNamespace gir = "http://www.gtk.org/introspection/core/1.0";
        XNamespace c = "http://www.gtk.org/introspection/c/1.0";
        XNamespace glib = "http://www.gtk.org/introspection/glib/1.0";
        var namespaceElement = new XElement(gir + "namespace",
            new XAttribute("name", ns), new XAttribute("version", "1.0"));
        foreach (var host in hosts.OrderBy(h => h.Name, StringComparer.Ordinal))
        {
            var cls = new XElement(gir + "class",
                new XAttribute("name", host.Name),
                new XAttribute(c + "type", host.NativeType),
                new XAttribute(glib + "type-name", host.NativeType),
                new XAttribute(glib + "get-type", "giral_" + ToSnakeCase(host.Namespace) + "_" + ToSnakeCase(host.Name) + "_get_type"),
                new XAttribute("parent", "Gtk.Widget"));
            cls.Add(new XElement(gir + "property",
                new XAttribute("name", "lazy"),
                new XAttribute("writable", "1"),
                new XAttribute("construct", "0"),
                new XAttribute("transfer-ownership", "none"),
                new XElement(gir + "type", new XAttribute("name", "gboolean"), new XAttribute(c + "type", "gboolean"))));
            namespaceElement.Add(cls);
        }

        var repository = new XElement(gir + "repository",
            new XAttribute("version", "1.2"),
            new XAttribute(XNamespace.Xmlns + "c", c),
            new XAttribute(XNamespace.Xmlns + "glib", glib),
            new XElement(gir + "include", new XAttribute("name", "GLib"), new XAttribute("version", "2.0")),
            new XElement(gir + "include", new XAttribute("name", "GObject"), new XAttribute("version", "2.0")),
            new XElement(gir + "include", new XAttribute("name", "Gtk"), new XAttribute("version", "4.0")),
            namespaceElement);
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), repository)
            .ToString(SaveOptions.DisableFormatting) + "\n";
    }

    internal static string EmitViewHosts(IReadOnlyList<NativeViewHostContract> hosts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        foreach (var h in hosts)
        {
            sb.AppendLine();
            var vis = h.IsPublic ? "public" : "internal";
            var className = h.Name + "Host";
            sb.AppendLine($"namespace Giral.Generated.{h.Namespace}");
            sb.AppendLine("{");
            sb.AppendLine($"[global::GObject.Subclass<global::Giral.ViewHost>(\"{h.NativeType}\")]");
            var ifaceClause = h.ViewModelType is { } vmType
                ? $", global::Giral.IViewModelHost<{vmType}>"
                : string.Empty;
            sb.AppendLine($"{vis} sealed partial class {className} : global::Giral.ViewHost{ifaceClause}");
            sb.AppendLine("{");
            sb.AppendLine($"    public {h.ViewType}? View => MountedView as {h.ViewType};");
            if (h.ViewModelType is { } modelType)
            {
                sb.AppendLine($"    public {modelType} ViewModel");
                sb.AppendLine("    {");
                sb.AppendLine($"        get => GetHostedViewModel<{modelType}>();");
                sb.AppendLine("        set => _ = SetHostedViewModelAsync(value);");
                sb.AppendLine("    }");
                sb.AppendLine($"    public global::System.Threading.Tasks.ValueTask SetViewModelAsync({modelType} viewModel) => SetHostedViewModelAsync(viewModel);");
            }
            sb.AppendLine($"    public static new {className} Create(params global::GObject.ConstructArgument[] arguments) =>");
            sb.AppendLine("        global::Giral.NativeComponentMembers.NormalizeFloating(NewWithProperties(arguments));");
            sb.AppendLine($"    protected override global::System.Type DefaultViewType => typeof({h.ViewType});");
            if (h.ImplementsFeatureScope)
                sb.AppendLine($"    protected override global::System.Action<global::Microsoft.Extensions.DependencyInjection.IServiceCollection>? DefaultFeatureConfigurator => {h.ViewType}.ConfigureServices;");
            if (h.IsLazy)
            {
                sb.AppendLine("    partial void Initialize()");
                sb.AppendLine("    {");
                sb.AppendLine("        Lazy = true;");
                sb.AppendLine("    }");
            }
            sb.AppendLine($"    protected override global::Giral.IManagedView CreateDefaultView(global::System.IServiceProvider services) =>");
            sb.AppendLine($"        global::Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<{h.ViewType}>(services);");
            sb.AppendLine($"    public new global::System.Threading.Tasks.ValueTask<{h.ViewType}> LoadAsync(");
            sb.AppendLine("        global::System.Threading.CancellationToken cancellationToken = default) =>");
            sb.AppendLine($"        LoadTypedAsync<{h.ViewType}>(cancellationToken);");
            sb.AppendLine("}");
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    private static string SanitizeIdentifier(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        var upper = true;
        foreach (var ch in raw)
        {
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
            {
                if (sb.Length == 0 && ch is >= '0' and <= '9')
                    sb.Append('G');
                sb.Append(upper && ch is >= 'a' and <= 'z' ? char.ToUpperInvariant(ch) : ch);
                upper = false;
            }
            else
            {
                upper = true;
            }
        }
        return sb.Length == 0 ? "App" : sb.ToString();
    }

    internal static IReadOnlyDictionary<string, string> CreateTemplateFactoryGirs(IReadOnlyList<NativeTemplateFactoryContract> factories)
    {
        return factories.GroupBy(f => f.Namespace, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => CreateTemplateFactoryGir(g.Key, g.ToArray()), StringComparer.Ordinal);
    }

    private static string CreateTemplateFactoryGir(string ns, IReadOnlyList<NativeTemplateFactoryContract> factories)
    {
        XNamespace gir = "http://www.gtk.org/introspection/core/1.0";
        XNamespace c = "http://www.gtk.org/introspection/c/1.0";
        XNamespace glib = "http://www.gtk.org/introspection/glib/1.0";
        var namespaceElement = new XElement(gir + "namespace",
            new XAttribute("name", ns), new XAttribute("version", "1.0"));
        foreach (var factory in factories.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            namespaceElement.Add(new XElement(gir + "class",
                new XAttribute("name", factory.Name),
                new XAttribute(c + "type", factory.NativeType),
                new XAttribute(glib + "type-name", factory.NativeType),
                new XAttribute(glib + "get-type", "giral_" + ToSnakeCase(factory.Namespace) + "_" + ToSnakeCase(factory.Name) + "_get_type"),
                new XAttribute("parent", "Gtk.SignalListItemFactory")));
        }

        var repository = new XElement(gir + "repository",
            new XAttribute("version", "1.2"),
            new XAttribute(XNamespace.Xmlns + "c", c),
            new XAttribute(XNamespace.Xmlns + "glib", glib),
            new XElement(gir + "include", new XAttribute("name", "GLib"), new XAttribute("version", "2.0")),
            new XElement(gir + "include", new XAttribute("name", "GObject"), new XAttribute("version", "2.0")),
            new XElement(gir + "include", new XAttribute("name", "Gtk"), new XAttribute("version", "4.0")),
            namespaceElement);
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), repository)
            .ToString(SaveOptions.DisableFormatting) + "\n";
    }

    internal static string EmitTemplateFactories(IReadOnlyList<NativeTemplateFactoryContract> factories)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        foreach (var f in factories)
        {
            sb.AppendLine();
            var vis = f.IsPublic ? "public" : "internal";
            var className = f.Name + "Factory";
            sb.AppendLine($"namespace Giral.Generated.{f.Namespace}");
            sb.AppendLine("{");
            sb.AppendLine($"[global::GObject.Subclass<global::Gtk.SignalListItemFactory>(\"{f.NativeType}\")]");
            sb.AppendLine($"{vis} sealed partial class {className} : global::Gtk.SignalListItemFactory, global::Giral.IItemTemplateFactory<{f.ItemType}>");
            sb.AppendLine("{");
            sb.AppendLine($"    private readonly global::Giral.Internal.TemplateFactoryAdapter<{f.ItemType}, {f.ViewType}> _adapter = new();");
            sb.AppendLine("    public global::Gtk.ListItemFactory NativeFactory => this;");
            sb.AppendLine($"    global::Giral.Internal.ITemplateFactoryBridge<{f.ItemType}> global::Giral.IItemTemplateFactory<{f.ItemType}>.Bridge => _adapter;");
            sb.AppendLine("    public void AttachContext(global::Giral.ViewContext context) => _adapter.AttachContext(this, context);");
            sb.AppendLine("}");
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    internal static IReadOnlyDictionary<string, string> CreateGirs(IReadOnlyList<NativeComponentContract> components)
    {
        var localNamespaces = components.Select(component => component.Namespace).ToHashSet(StringComparer.Ordinal);
        return components.GroupBy(component => component.Namespace, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => CreateGir(group.Key, group.ToArray(), localNamespaces), StringComparer.Ordinal);
    }

    private static string CreateGir(string componentNamespace, IReadOnlyList<NativeComponentContract> components, IReadOnlySet<string> localNamespaces)
    {
        XNamespace gir = "http://www.gtk.org/introspection/core/1.0";
        XNamespace c = "http://www.gtk.org/introspection/c/1.0";
        XNamespace glib = "http://www.gtk.org/introspection/glib/1.0";
        var namespaceElement = new XElement(gir + "namespace",
            new XAttribute("name", componentNamespace), new XAttribute("version", "1.0"));
        foreach (var component in components.OrderBy(component => component.Name, StringComparer.Ordinal))
        {
            var nativeClass = new XElement(gir + "class",
                new XAttribute("name", component.Name),
                new XAttribute(c + "type", component.NativeType),
                new XAttribute(glib + "type-name", component.NativeType),
                new XAttribute(glib + "get-type", "giral_" + ToSnakeCase(component.Namespace) + "_" + ToSnakeCase(component.Name) + "_get_type"),
                new XAttribute("parent", component.ParentNamespace + "." + component.ParentName));
            foreach (var property in component.Properties)
            {
                var (girType, cType, nullable) = GirType(property.Kind, property.Nullable);
                nativeClass.Add(new XElement(gir + "property",
                    new XAttribute("name", property.Name),
                    new XAttribute("writable", "1"),
                    new XAttribute("construct", property.Construct ? "1" : "0"),
                    new XAttribute("transfer-ownership", "none"),
                    new XElement(gir + "type", new XAttribute("name", girType), new XAttribute(c + "type", cType),
                        nullable ? new XAttribute("nullable", "1") : null)));
            }
            foreach (var signal in component.Signals)
                nativeClass.Add(new XElement(glib + "signal",
                    new XAttribute("name", signal),
                    new XAttribute("when", "last"),
                    new XElement(gir + "return-value",
                        new XAttribute("transfer-ownership", "none"),
                        new XElement(gir + "type", new XAttribute("name", "none"), new XAttribute(c + "type", "void")))));
            namespaceElement.Add(nativeClass);
        }

        var parents = components.Select(component => component.ParentNamespace).ToHashSet(StringComparer.Ordinal);
        var repository = new XElement(gir + "repository",
            new XAttribute("version", "1.2"),
            new XAttribute(XNamespace.Xmlns + "c", c),
            new XAttribute(XNamespace.Xmlns + "glib", glib),
            new XElement(gir + "include", new XAttribute("name", "GLib"), new XAttribute("version", "2.0")),
            new XElement(gir + "include", new XAttribute("name", "GObject"), new XAttribute("version", "2.0")));
        foreach (var include in new[] { (Name: "Gtk", Version: "4.0"), (Name: "Adw", Version: "1") })
            if (parents.Contains(include.Name) && include.Name != componentNamespace)
                repository.Add(new XElement(gir + "include", new XAttribute("name", include.Name), new XAttribute("version", include.Version)));
        foreach (var parentNamespace in parents.Where(parent => parent != componentNamespace &&
                     parent is not "Gtk" and not "Adw" and not "GObject" and not "GLib")
                 .OrderBy(parent => parent, StringComparer.Ordinal))
            repository.Add(new XElement(gir + "include", new XAttribute("name", parentNamespace), new XAttribute("version", "1.0")));
        repository.Add(namespaceElement);
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), repository)
            .ToString(SaveOptions.DisableFormatting) + "\n";
    }

    private static IReadOnlyList<NativeComponentProperty> ReadProperties(INamedTypeSymbol componentType)
    {
        var properties = new List<NativeComponentProperty>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in componentType.GetMembers().OfType<IPropertySymbol>())
        {
            var attribute = property.GetAttributes().FirstOrDefault(candidate =>
                candidate.AttributeClass?.ToDisplayString() == "Giral.ComponentPropertyAttribute");
            if (attribute is null)
                continue;
            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ??
                property.Locations.FirstOrDefault();
            var nativeName = attribute.ConstructorArguments.Length == 1
                ? attribute.ConstructorArguments[0].Value as string
                : attribute.NamedArguments.FirstOrDefault(a => a.Key == "NativeName").Value.Value as string
                  ?? ToKebabCase(property.Name);
            if (string.IsNullOrEmpty(nativeName))
                throw Error(location, $"Component property '{property.Name}' has an empty native name.");
            if (!IsNativeMemberName(nativeName))
                throw Error(location, $"Component property name '{nativeName}' must be a lowercase ASCII GObject name.");
            if (!names.Add(nativeName))
                throw Error(location, $"Component property name '{nativeName}' is declared more than once.");
            if (property.IsStatic || property.IsIndexer ||
                property.DeclaredAccessibility != Accessibility.Public ||
                property.GetMethod?.DeclaredAccessibility != Accessibility.Public ||
                property.SetMethod is not { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false } ||
                property.DeclaringSyntaxReferences.Length == 0 ||
                property.DeclaringSyntaxReferences.Any(reference =>
                    reference.GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax declaration ||
                    !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
                throw Error(location, $"Component property '{property.Name}' must be a public, non-static partial get/set property.");
            if (!TryGetKind(property.Type, out var kind, out var nullable))
                throw Error(location,
                    $"Component property '{property.Name}' has unsupported type '{property.Type.ToDisplayString()}'. Supported types are string, bool, int, uint, and double.");
            var construct = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Construct").Value.Value is true;
            properties.Add(new NativeComponentProperty(nativeName, kind, nullable, construct));
        }
        return properties.OrderBy(property => property.Name, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<string> ReadSignals(INamedTypeSymbol componentType)
    {
        var signals = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in componentType.GetAttributes().Where(candidate =>
                     candidate.AttributeClass?.ToDisplayString() == "Giral.ComponentSignalAttribute"))
        {
            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ??
                componentType.Locations.FirstOrDefault();
            if (attribute.ConstructorArguments.Length != 1 ||
                attribute.ConstructorArguments[0].Value is not string name)
                throw Error(location, "Component signals require [Giral.ComponentSignal(name)].");
            if (!IsNativeMemberName(name))
                throw Error(location, $"Component signal name '{name}' must be a lowercase ASCII GObject name.");
            if (!names.Add(name))
                throw Error(location, $"Component signal name '{name}' is declared more than once.");
            signals.Add(name);
        }
        return signals.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    private static bool TryGetKind(ITypeSymbol type, out string kind, out bool nullable)
    {
        nullable = false;
        if (type.SpecialType == SpecialType.System_String)
        {
            nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
            kind = "String";
            return true;
        }
        kind = type.SpecialType switch
        {
            SpecialType.System_Boolean => "Boolean",
            SpecialType.System_Int32 => "Int32",
            SpecialType.System_UInt32 => "UInt32",
            SpecialType.System_Double => "Double",
            _ => ""
        };
        return kind.Length != 0;
    }

    private static (string GirType, string CType, bool Nullable) GirType(string kind, bool nullable) => kind switch
    {
        "String" => ("utf8", "const gchar*", nullable),
        "Boolean" => ("gboolean", "gboolean", false),
        "Int32" => ("gint", "gint", false),
        "UInt32" => ("guint", "guint", false),
        "Double" => ("gdouble", "gdouble", false),
        _ => throw new InvalidOperationException($"Unsupported native component property kind '{kind}'.")
    };

    private static bool IsNativeMemberName(string value) => value.Length > 0 &&
        value[0] is >= 'a' and <= 'z' &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') &&
        !value.Contains("--", StringComparison.Ordinal) && value[^1] != '-';

    internal static IEnumerable<INamedTypeSymbol> GetTypesRecursively(INamespaceSymbol namespaceSymbol)
    {
        foreach (var type in namespaceSymbol.GetTypeMembers())
        {
            yield return type;
            foreach (var nestedType in GetNestedTypes(type))
                yield return nestedType;
        }
        foreach (var childNamespace in namespaceSymbol.GetNamespaceMembers())
            foreach (var type in GetTypesRecursively(childNamespace))
                yield return type;
    }

    private static IEnumerable<INamedTypeSymbol> GetNestedTypes(INamedTypeSymbol type)
    {
        foreach (var nestedType in type.GetTypeMembers())
        {
            yield return nestedType;
            foreach (var descendant in GetNestedTypes(nestedType))
                yield return descendant;
        }
    }

    private static InvalidOperationException Error(Location? location, string message)
    {
        if (location is null || !location.IsInSource)
            return new InvalidOperationException(message);
        var line = location.GetLineSpan();
        return new InvalidOperationException($"{line.Path}({line.StartLinePosition.Line + 1},{line.StartLinePosition.Character + 1}): {message}");
    }

    private static bool IsIdentifier(string value) => value.Length > 0 && value[0] is >= 'A' and <= 'Z' &&
        value.All(character => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    private static bool IsQualifiedIdentifier(string value) => value.Split('.').All(IsIdentifier);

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

    private static string ToSnakeCase(string value) => ToKebabCase(value).Replace('-', '_');
}
