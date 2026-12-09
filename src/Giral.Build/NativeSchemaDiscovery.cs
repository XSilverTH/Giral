#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Giral.NativeSchema;

internal sealed class NativeSchemaError
{
    public NativeSchemaError(Location? location, string message, bool reportedByPeerGenerator = false)
    {
        Location = location;
        Message = message;
        ReportedByPeerGenerator = reportedByPeerGenerator;
    }

    public Location? Location { get; }
    public string Message { get; }
    public bool ReportedByPeerGenerator { get; }
}

internal sealed class NativeModelProperty
{
    public NativeModelProperty(
        string managedName,
        string nativeName,
        string kind,
        bool writable,
        bool nullable,
        ITypeSymbol typeSymbol)
    {
        ManagedName = managedName;
        NativeName = nativeName;
        Kind = kind;
        Writable = writable;
        Nullable = nullable;
        TypeSymbol = typeSymbol;
    }

    public string ManagedName { get; }
    public string NativeName { get; }
    public string Kind { get; }
    public bool Writable { get; }
    public bool Nullable { get; }
    public ITypeSymbol TypeSymbol { get; }
}

internal sealed class NativeModelContract
{
    public NativeModelContract(
        string @namespace,
        string name,
        string nativeType,
        string managedType,
        string modelTypeName,
        INamedTypeSymbol modelTypeSymbol,
        IReadOnlyList<NativeModelProperty> properties)
    {
        Namespace = @namespace;
        Name = name;
        NativeType = nativeType;
        ManagedType = managedType;
        ModelTypeName = modelTypeName;
        ModelTypeSymbol = modelTypeSymbol;
        Properties = properties;
    }

    public string Namespace { get; }
    public string Name { get; }
    public string NativeType { get; }
    public string ManagedType { get; }
    public string ModelTypeName { get; }
    public INamedTypeSymbol ModelTypeSymbol { get; }
    public IReadOnlyList<NativeModelProperty> Properties { get; }
}

internal sealed class NativeComponentProperty
{
    public NativeComponentProperty(string name, string kind, bool nullable, bool construct)
    {
        Name = name;
        Kind = kind;
        Nullable = nullable;
        Construct = construct;
    }

    public string Name { get; }
    public string Kind { get; }
    public bool Nullable { get; }
    public bool Construct { get; }
}

internal sealed class NativeComponentContract
{
    public NativeComponentContract(
        string @namespace,
        string name,
        string managedType,
        INamedTypeSymbol componentSymbol,
        string parentNamespace,
        string parentName,
        string nativeType,
        IReadOnlyList<NativeComponentProperty> properties,
        IReadOnlyList<string> signals)
    {
        Namespace = @namespace;
        Name = name;
        ManagedType = managedType;
        ComponentSymbol = componentSymbol;
        ParentNamespace = parentNamespace;
        ParentName = parentName;
        NativeType = nativeType;
        Properties = properties;
        Signals = signals;
    }

    public string Namespace { get; }
    public string Name { get; }
    public string ManagedType { get; }
    public INamedTypeSymbol ComponentSymbol { get; }
    public string ParentNamespace { get; }
    public string ParentName { get; }
    public string NativeType { get; }
    public IReadOnlyList<NativeComponentProperty> Properties { get; }
    public IReadOnlyList<string> Signals { get; }
}

internal sealed class NativeTemplateFactoryContract
{
    public NativeTemplateFactoryContract(
        string @namespace,
        string name,
        string nativeType,
        string managedType,
        string viewTypeName,
        string itemTypeName,
        ITypeSymbol itemTypeSymbol,
        bool isPublic)
    {
        Namespace = @namespace;
        Name = name;
        NativeType = nativeType;
        ManagedType = managedType;
        ViewTypeName = viewTypeName;
        ItemTypeName = itemTypeName;
        ItemTypeSymbol = itemTypeSymbol;
        IsPublic = isPublic;
    }

    public string Namespace { get; }
    public string Name { get; }
    public string NativeType { get; }
    public string ManagedType { get; }
    public string ViewTypeName { get; }
    public string ItemTypeName { get; }
    public ITypeSymbol ItemTypeSymbol { get; }
    public bool IsPublic { get; }
}

internal sealed class NativeViewHostContract
{
    public NativeViewHostContract(
        string @namespace,
        string name,
        string nativeType,
        string managedType,
        string viewTypeName,
        string? viewModelTypeName,
        ITypeSymbol? viewModelTypeSymbol,
        bool isPublic,
        bool isLazy,
        bool implementsFeatureScope)
    {
        Namespace = @namespace;
        Name = name;
        NativeType = nativeType;
        ManagedType = managedType;
        ViewTypeName = viewTypeName;
        ViewModelTypeName = viewModelTypeName;
        ViewModelTypeSymbol = viewModelTypeSymbol;
        IsPublic = isPublic;
        IsLazy = isLazy;
        ImplementsFeatureScope = implementsFeatureScope;
    }

    public string Namespace { get; }
    public string Name { get; }
    public string NativeType { get; }
    public string ManagedType { get; }
    public string ViewTypeName { get; }
    public string? ViewModelTypeName { get; }
    public ITypeSymbol? ViewModelTypeSymbol { get; }
    public bool IsPublic { get; }
    public bool IsLazy { get; }
    public bool ImplementsFeatureScope { get; }
}

internal static class NativeSchemaDiscovery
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

    internal static IReadOnlyList<NativeModelContract> ReadModels(
        Compilation compilation,
        string? defaultNamespaceOverride,
        List<NativeSchemaError> errors)
    {
        var models = new List<NativeModelContract>();
        foreach (var attribute in compilation.Assembly.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != "Giral.ProjectModelAttribute")
                continue;

            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation();
            if (attribute.ConstructorArguments.Length != 3 ||
                attribute.ConstructorArguments[0].Value is not INamedTypeSymbol modelType)
            {
                errors.Add(new NativeSchemaError(location, "Assembly-level [Giral.ProjectModel] requires (modelType, namespace, name)."));
                continue;
            }

            if (modelType.TypeKind == TypeKind.Error)
                continue;

            var explicitNamespace = attribute.ConstructorArguments[1].Value as string
                ?? GetNamedString(attribute, "ModelNamespace")
                ?? GetNamedString(attribute, "NativeNamespace");
            var explicitName = attribute.ConstructorArguments[2].Value as string
                ?? GetNamedString(attribute, "ModelName")
                ?? GetNamedString(attribute, "NativeName");
            TryAddModel(models, modelType, explicitNamespace, explicitName, compilation, defaultNamespaceOverride, location, errors);
        }

        foreach (var modelType in GetTypesRecursively(compilation.Assembly.GlobalNamespace))
        {
            foreach (var attribute in modelType.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() != "Giral.ProjectModelAttribute")
                    continue;

                var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? modelType.Locations.FirstOrDefault();
                string? explicitNamespace = null;
                string? explicitName = null;
                var invalidCtor = false;
                switch (attribute.ConstructorArguments.Length)
                {
                    case 0:
                        break;
                    case 1:
                        explicitName = attribute.ConstructorArguments[0].Value as string;
                        break;
                    case 2:
                        explicitNamespace = attribute.ConstructorArguments[0].Value as string;
                        explicitName = attribute.ConstructorArguments[1].Value as string;
                        break;
                    case 3:
                        if (attribute.ConstructorArguments[0].Value is INamedTypeSymbol ctorType)
                        {
                            if (ctorType.TypeKind == TypeKind.Error)
                            {
                                invalidCtor = true;
                                break;
                            }
                            if (!SymbolEqualityComparer.Default.Equals(ctorType, modelType))
                            {
                                errors.Add(new NativeSchemaError(location, $"[Giral.ProjectModel] on '{modelType.Name}' cannot target a different type '{ctorType.Name}'."));
                                invalidCtor = true;
                                break;
                            }
                        }
                        explicitNamespace = attribute.ConstructorArguments[1].Value as string;
                        explicitName = attribute.ConstructorArguments[2].Value as string;
                        break;
                    default:
                        errors.Add(new NativeSchemaError(location, "Invalid [Giral.ProjectModel] arguments."));
                        invalidCtor = true;
                        break;
                }

                if (invalidCtor)
                    continue;

                explicitNamespace ??= GetNamedString(attribute, "ModelNamespace") ?? GetNamedString(attribute, "NativeNamespace");
                explicitName ??= GetNamedString(attribute, "ModelName") ?? GetNamedString(attribute, "NativeName");
                TryAddModel(models, modelType, explicitNamespace, explicitName, compilation, defaultNamespaceOverride, location, errors);
            }
        }

        var seenKeys = new HashSet<(string Namespace, string Name)>();
        var unique = new List<NativeModelContract>(models.Count);
        foreach (var model in models)
        {
            if (!seenKeys.Add((model.Namespace, model.Name)))
            {
                var loc = model.ModelTypeSymbol.Locations.FirstOrDefault();
                errors.Add(new NativeSchemaError(loc, $"Multiple Giral.ProjectModel attributes declare native type '{model.Namespace}.{model.Name}'."));
                continue;
            }
            unique.Add(model);
        }

        return unique
            .OrderBy(model => model.Namespace, StringComparer.Ordinal)
            .ThenBy(model => model.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static void TryAddModel(
        List<NativeModelContract> models,
        INamedTypeSymbol modelType,
        string? explicitNamespace,
        string? explicitName,
        Compilation compilation,
        string? defaultNamespaceOverride,
        Location? location,
        List<NativeSchemaError> errors)
    {
        if (modelType.TypeKind != TypeKind.Class || modelType.IsStatic)
        {
            errors.Add(new NativeSchemaError(location, "Giral.ProjectModelAttribute requires a non-static class model type."));
            return;
        }

        var modelNamespace = ResolveNativeNamespace(compilation, defaultNamespaceOverride, explicitNamespace);
        var modelName = explicitName ?? modelType.Name;
        if (!IsIdentifier(modelNamespace) || !IsIdentifier(modelName))
        {
            errors.Add(new NativeSchemaError(location, $"[Giral.ProjectModel] native type '{modelNamespace}.{modelName}' must use ASCII identifiers beginning with an uppercase letter."));
            return;
        }

        if (!TryReadModelProperties(modelType, errors, out var properties))
            return;

        var nativeType = "Giral" + modelNamespace + modelName;
        var managedType = $"Giral.Generated.{modelNamespace}.{modelName}Projection";
        models.Add(new NativeModelContract(
            modelNamespace,
            modelName,
            nativeType,
            managedType,
            modelType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            modelType,
            properties));
    }

    private static bool TryReadModelProperties(
        INamedTypeSymbol modelType,
        List<NativeSchemaError> errors,
        out IReadOnlyList<NativeModelProperty> properties)
    {
        var result = new List<NativeModelProperty>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var valid = true;
        for (var current = modelType; current is not null; current = current.BaseType)
        {
            if (current.TypeKind == TypeKind.Error)
                continue;

            foreach (var property in current.GetMembers().OfType<IPropertySymbol>().OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                if (property.IsStatic || property.IsIndexer || property.GetMethod?.DeclaredAccessibility != Accessibility.Public || !seen.Add(property.Name))
                    continue;
                if (property.Type.TypeKind == TypeKind.Error)
                    continue;
                if (!TryGetKind(property.Type, out var kind, out var nullable))
                {
                    var loc = property.Locations.FirstOrDefault() ?? modelType.Locations.FirstOrDefault();
                    errors.Add(new NativeSchemaError(loc,
                        $"Model property '{property.Name}' has unsupported type '{property.Type.ToDisplayString()}'. Supported property types are string, bool, int, uint, and double."));
                    valid = false;
                    continue;
                }
                var writable = property.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };
                result.Add(new NativeModelProperty(property.Name, ToKebabCase(property.Name), kind, writable, nullable, property.Type));
            }
        }

        result.Sort((left, right) => StringComparer.Ordinal.Compare(left.NativeName, right.NativeName));
        properties = result;
        return valid;
    }

    internal static IReadOnlyList<NativeComponentContract> ReadComponents(
        Compilation compilation,
        string? defaultNamespaceOverride,
        List<NativeSchemaError> errors)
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
                    reference.GetSyntax() is not ClassDeclarationSyntax declaration ||
                    !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
            {
                errors.Add(new NativeSchemaError(location, $"'{componentType.ToDisplayString()}' must be a non-generic, top-level partial class.", reportedByPeerGenerator: true));
                continue;
            }

            string? explicitNamespace = null;
            string? explicitName = null;
            if (componentAttribute.ConstructorArguments.Length == 3)
            {
                explicitNamespace = componentAttribute.ConstructorArguments[1].Value as string;
                explicitName = componentAttribute.ConstructorArguments[2].Value as string;
            }
            explicitNamespace ??= GetNamedString(componentAttribute, "NativeNamespace");
            explicitName ??= GetNamedString(componentAttribute, "NativeName");

            var componentNamespace = ResolveNativeNamespace(compilation, defaultNamespaceOverride, explicitNamespace);
            var componentName = explicitName ?? componentType.Name;
            if (!IsIdentifier(componentNamespace) || !IsIdentifier(componentName))
            {
                errors.Add(new NativeSchemaError(location, "Component native namespace and name must be ASCII identifiers beginning with an uppercase letter."));
                continue;
            }

            var subclassAttribute = componentType.GetAttributes().FirstOrDefault(attribute =>
                attribute.AttributeClass?.OriginalDefinition.Name == "SubclassAttribute" &&
                attribute.AttributeClass.ContainingNamespace.ToDisplayString() == "GObject");
            if (subclassAttribute?.AttributeClass is not INamedTypeSymbol subclassClass ||
                subclassClass.TypeArguments.Length != 1 || subclassAttribute.ConstructorArguments.FirstOrDefault().Value is not string nativeType)
            {
                errors.Add(new NativeSchemaError(location, "A native component must declare [GObject.Subclass<T>(nativeType)].", reportedByPeerGenerator: true));
                continue;
            }

            var parentType = componentType.BaseType;
            if (parentType is null || parentType.TypeKind == TypeKind.Error || subclassClass.TypeArguments[0].TypeKind == TypeKind.Error)
                continue;

            if (parentType.SpecialType == SpecialType.System_Object ||
                !SymbolEqualityComparer.Default.Equals(parentType, subclassClass.TypeArguments[0]))
            {
                errors.Add(new NativeSchemaError(location, "The GObject.Subclass<T> type argument must match the component's declared base type.", reportedByPeerGenerator: true));
                continue;
            }

            var expectedNativeType = "Giral" + componentNamespace + componentName;
            if (!string.Equals(nativeType, expectedNativeType, StringComparison.Ordinal))
            {
                errors.Add(new NativeSchemaError(location, $"Component native type '{nativeType}' must be '{expectedNativeType}' to match its declared namespace and name."));
                continue;
            }

            if (parentType.ContainingNamespace.IsGlobalNamespace)
            {
                errors.Add(new NativeSchemaError(location, "A component parent must have a GIR namespace."));
                continue;
            }

            var parentNamespace = parentType.ContainingNamespace.ToDisplayString();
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
                declaredParentNamespace ??= GetNamedString(parentComponentAttribute, "NativeNamespace");
                declaredParentName ??= GetNamedString(parentComponentAttribute, "NativeName");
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
            {
                errors.Add(new NativeSchemaError(location, "Component parent must be a top-level type in a valid GIR namespace."));
                continue;
            }

            if (!TryReadComponentProperties(componentType, errors, out var properties) ||
                !TryReadComponentSignals(componentType, errors, out var signals))
            {
                continue;
            }

            result.Add(new NativeComponentContract(
                componentNamespace,
                componentName,
                componentType.ToDisplayString(ManagedTypeFormat),
                componentType,
                parentNamespace,
                parentName,
                nativeType,
                properties,
                signals));
        }

        var seenKeys = new HashSet<(string Namespace, string Name)>();
        var unique = new List<NativeComponentContract>(result.Count);
        foreach (var component in result)
        {
            if (!seenKeys.Add((component.Namespace, component.Name)))
            {
                errors.Add(new NativeSchemaError(component.ComponentSymbol.Locations.FirstOrDefault(),
                    $"Multiple Giral.Component attributes declare native type '{component.Namespace}.{component.Name}'."));
                continue;
            }
            unique.Add(component);
        }

        return unique
            .OrderBy(component => component.Namespace, StringComparer.Ordinal)
            .ThenBy(component => component.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool TryReadComponentProperties(
        INamedTypeSymbol componentType,
        List<NativeSchemaError> errors,
        out IReadOnlyList<NativeComponentProperty> properties)
    {
        var list = new List<NativeComponentProperty>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var valid = true;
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
                : GetNamedString(attribute, "NativeName") ?? ToKebabCase(property.Name);
            if (string.IsNullOrEmpty(nativeName))
            {
                errors.Add(new NativeSchemaError(location, $"Component property '{property.Name}' has an empty native name.", reportedByPeerGenerator: true));
                valid = false;
                continue;
            }
            if (!IsNativeMemberName(nativeName!))
            {
                errors.Add(new NativeSchemaError(location, $"Component property name '{nativeName}' must be a lowercase ASCII GObject name."));
                valid = false;
                continue;
            }
            if (!names.Add(nativeName!))
            {
                errors.Add(new NativeSchemaError(location, $"Component property name '{nativeName}' is declared more than once.", reportedByPeerGenerator: true));
                valid = false;
                continue;
            }
            if (property.IsStatic || property.IsIndexer ||
                property.DeclaredAccessibility != Accessibility.Public ||
                property.GetMethod?.DeclaredAccessibility != Accessibility.Public ||
                property.SetMethod is not { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false } ||
                property.DeclaringSyntaxReferences.Length == 0 ||
                property.DeclaringSyntaxReferences.Any(reference =>
                    reference.GetSyntax() is not PropertyDeclarationSyntax declaration ||
                    !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
            {
                errors.Add(new NativeSchemaError(location, $"Component property '{property.Name}' must be a public, non-static partial get/set property.", reportedByPeerGenerator: true));
                valid = false;
                continue;
            }
            if (property.Type.TypeKind == TypeKind.Error)
                continue;
            if (!TryGetKind(property.Type, out var kind, out var nullable))
            {
                errors.Add(new NativeSchemaError(location,
                    $"Component property '{property.Name}' has unsupported type '{property.Type.ToDisplayString()}'. Supported types are string, bool, int, uint, and double.",
                    reportedByPeerGenerator: true));
                valid = false;
                continue;
            }
            var construct = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Construct").Value.Value is true;
            list.Add(new NativeComponentProperty(nativeName!, kind, nullable, construct));
        }

        properties = list.OrderBy(property => property.Name, StringComparer.Ordinal).ToArray();
        return valid;
    }

    private static bool TryReadComponentSignals(
        INamedTypeSymbol componentType,
        List<NativeSchemaError> errors,
        out IReadOnlyList<string> signals)
    {
        var list = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var valid = true;
        foreach (var attribute in componentType.GetAttributes().Where(candidate =>
                     candidate.AttributeClass?.ToDisplayString() == "Giral.ComponentSignalAttribute"))
        {
            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ??
                componentType.Locations.FirstOrDefault();
            if (attribute.ConstructorArguments.Length != 1 ||
                attribute.ConstructorArguments[0].Value is not string name)
            {
                errors.Add(new NativeSchemaError(location, "Component signals require [Giral.ComponentSignal(name)].", reportedByPeerGenerator: true));
                valid = false;
                continue;
            }
            if (!IsNativeMemberName(name))
            {
                errors.Add(new NativeSchemaError(location, $"Component signal name '{name}' must be a lowercase ASCII GObject name."));
                valid = false;
                continue;
            }
            if (!names.Add(name))
            {
                errors.Add(new NativeSchemaError(location, $"Component signal name '{name}' is declared more than once.", reportedByPeerGenerator: true));
                valid = false;
                continue;
            }
            list.Add(name);
        }

        signals = list.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        return valid;
    }

    internal static IReadOnlyList<NativeTemplateFactoryContract> ReadTemplateFactories(
        Compilation compilation,
        string? defaultNamespaceOverride,
        List<NativeSchemaError> errors)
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
            {
                errors.Add(new NativeSchemaError(location, $"'{viewType.ToDisplayString()}' with [TemplateFactory] must be a non-generic, non-abstract, top-level class."));
                continue;
            }

            string? explicitNamespace = null;
            string? explicitName = null;
            var invalidCtor = false;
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
                    errors.Add(new NativeSchemaError(location, "[TemplateFactory] arguments are invalid."));
                    invalidCtor = true;
                    break;
            }
            if (invalidCtor)
                continue;

            explicitNamespace ??= GetNamedString(attr, "NativeNamespace");
            explicitName ??= GetNamedString(attr, "NativeName");

            var factoryNamespace = ResolveNativeNamespace(compilation, defaultNamespaceOverride, explicitNamespace);
            var defaultName = viewType.Name.EndsWith("Factory", StringComparison.Ordinal)
                ? viewType.Name
                : viewType.Name + "Factory";
            var factoryName = explicitName ?? defaultName;

            if (!IsIdentifier(factoryNamespace) || !IsIdentifier(factoryName))
            {
                errors.Add(new NativeSchemaError(location, "[TemplateFactory] native namespace and name must be ASCII identifiers beginning with an uppercase letter."));
                continue;
            }

            ITypeSymbol? itemType = null;
            var hasErrorBase = false;
            for (var current = viewType.BaseType; current is not null; current = current.BaseType)
            {
                if (current.TypeKind == TypeKind.Error)
                {
                    hasErrorBase = true;
                    break;
                }
                if (current.OriginalDefinition.ContainingNamespace.ToDisplayString() == "Giral" &&
                    current.OriginalDefinition.Name == "View" &&
                    current.TypeArguments.Length == 2)
                {
                    itemType = current.TypeArguments[1];
                    break;
                }
            }
            if (hasErrorBase)
                continue;
            if (itemType is null)
            {
                errors.Add(new NativeSchemaError(location, $"'{viewType.ToDisplayString()}' with [TemplateFactory] must derive from Giral.View<TRoot, TItem>."));
                continue;
            }
            if (itemType.TypeKind == TypeKind.Error)
                continue;

            var nativeType = "Giral" + factoryNamespace + factoryName;
            var managedType = $"Giral.Generated.{factoryNamespace}.{factoryName}Factory";
            result.Add(new NativeTemplateFactoryContract(
                factoryNamespace,
                factoryName,
                nativeType,
                managedType,
                viewType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                itemType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                itemType,
                viewType.DeclaredAccessibility == Accessibility.Public));
        }

        var seenKeys = new HashSet<(string Namespace, string Name)>();
        var unique = new List<NativeTemplateFactoryContract>(result.Count);
        foreach (var factory in result)
        {
            if (!seenKeys.Add((factory.Namespace, factory.Name)))
            {
                errors.Add(new NativeSchemaError(null, $"Multiple [TemplateFactory] attributes declare '{factory.Namespace}.{factory.Name}'."));
                continue;
            }
            unique.Add(factory);
        }

        return unique
            .OrderBy(f => f.Namespace, StringComparer.Ordinal)
            .ThenBy(f => f.Name, StringComparer.Ordinal)
            .ToArray();
    }

    internal static IReadOnlyList<NativeViewHostContract> ReadViewHosts(
        Compilation compilation,
        string? defaultNamespaceOverride,
        List<NativeSchemaError> errors)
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

            if (composableArg is false && ((hasLazy && lazy) || explicitNamespace is not null || explicitName is not null))
            {
                var errLoc = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? viewType.Locations.FirstOrDefault();
                errors.Add(new NativeSchemaError(errLoc, $"'{viewType.ToDisplayString()}' cannot set Composable = false together with Lazy, NativeNamespace, or NativeName.", reportedByPeerGenerator: true));
                continue;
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
                    reference.GetSyntax() is not ClassDeclarationSyntax declaration ||
                    !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
            {
                errors.Add(new NativeSchemaError(location, $"'{viewType.ToDisplayString()}' with Composable = true must be a non-generic, non-abstract, top-level partial class.", reportedByPeerGenerator: true));
                continue;
            }

            var derivesFromView = false;
            var derivesFromWindow = false;
            var hasErrorBase = false;
            ITypeSymbol? viewModelType = null;
            for (var current = viewType.BaseType; current is not null; current = current.BaseType)
            {
                if (current.TypeKind == TypeKind.Error)
                {
                    hasErrorBase = true;
                    break;
                }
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
            if (hasErrorBase)
                continue;
            if (derivesFromWindow || !derivesFromView)
            {
                errors.Add(new NativeSchemaError(location, $"'{viewType.ToDisplayString()}' with Composable = true must derive from Giral.View<TRoot> or Giral.View<TRoot, TViewModel> (not Window).", reportedByPeerGenerator: true));
                continue;
            }
            if (viewModelType is { TypeKind: TypeKind.Error })
                viewModelType = null;

            var hostNamespace = ResolveNativeNamespace(compilation, defaultNamespaceOverride, explicitNamespace);
            var hostName = explicitName ?? viewType.Name;

            if (!IsIdentifier(hostNamespace) || !IsIdentifier(hostName))
            {
                errors.Add(new NativeSchemaError(location, $"Composable view '{viewType.ToDisplayString()}' resolved invalid Blueprint type '{hostNamespace}.{hostName}'. Both namespace and name must be ASCII identifiers beginning with an uppercase letter."));
                continue;
            }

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
                viewModelType,
                viewType.DeclaredAccessibility == Accessibility.Public,
                lazy,
                implementsFeatureScope));
        }

        var seenKeys = new HashSet<(string Namespace, string Name)>();
        var unique = new List<NativeViewHostContract>(result.Count);
        foreach (var host in result)
        {
            if (!seenKeys.Add((host.Namespace, host.Name)))
            {
                errors.Add(new NativeSchemaError(null, $"Multiple composable views declare Blueprint type '{host.Namespace}.{host.Name}'."));
                continue;
            }
            unique.Add(host);
        }

        return unique
            .OrderBy(h => h.Namespace, StringComparer.Ordinal)
            .ThenBy(h => h.Name, StringComparer.Ordinal)
            .ToArray();
    }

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

    private static string? GetNamedString(AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value as string;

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

    internal static string SanitizeIdentifier(string raw)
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

    internal static bool IsIdentifier(string value) => value.Length > 0 && value[0] is >= 'A' and <= 'Z' &&
        value.All(character => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    internal static bool IsQualifiedIdentifier(string value) => value.Split('.').All(IsIdentifier);

    internal static bool IsNativeMemberName(string value) => value.Length > 0 &&
        value[0] is >= 'a' and <= 'z' &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') &&
        value.IndexOf("--", StringComparison.Ordinal) < 0 && value[value.Length - 1] != '-';

    internal static string ToKebabCase(string value)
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

    internal static string ToSnakeCase(string value) => ToKebabCase(value).Replace('-', '_');
}
