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
    string NativeType);

internal static class NativeComponentSchema
{
    private static readonly SymbolDisplayFormat ManagedTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

    internal static IReadOnlyList<NativeComponentContract> Read(Compilation compilation)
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

            if (componentAttribute.ConstructorArguments.Length != 3 ||
                componentAttribute.ConstructorArguments[1].Value is not string componentNamespace ||
                componentAttribute.ConstructorArguments[2].Value is not string componentName)
                throw Error(location, "Native components require [Giral.Component(file, nativeNamespace, nativeName)].");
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
            if (parentComponentAttribute is { ConstructorArguments.Length: 3 } &&
                parentComponentAttribute.ConstructorArguments[1].Value is string declaredParentNamespace &&
                parentComponentAttribute.ConstructorArguments[2].Value is string declaredParentName)
            {
                parentNamespace = declaredParentNamespace;
                parentName = declaredParentName;
            }

            if (parentType.ContainingType is not null || !IsQualifiedIdentifier(parentNamespace) || !IsIdentifier(parentName))
                throw Error(location, "Component parent must be a top-level type in a valid GIR namespace.");

            result.Add(new NativeComponentContract(componentNamespace, componentName,
                componentType.ToDisplayString(ManagedTypeFormat), parentNamespace, parentName, nativeType));
        }

        var duplicate = result.GroupBy(component => (component.Namespace, component.Name))
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Multiple Giral.Component attributes declare native type '{duplicate.Key.Namespace}.{duplicate.Key.Name}'.");

        return result.OrderBy(component => component.Namespace, StringComparer.Ordinal)
            .ThenBy(component => component.Name, StringComparer.Ordinal).ToArray();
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
            namespaceElement.Add(new XElement(gir + "class",
                new XAttribute("name", component.Name),
                new XAttribute(c + "type", component.NativeType),
                new XAttribute(glib + "type-name", component.NativeType),
                new XAttribute(glib + "get-type", "giral_" + ToSnakeCase(component.Namespace) + "_" + ToSnakeCase(component.Name) + "_get_type"),
                new XAttribute("parent", component.ParentNamespace + "." + component.ParentName)));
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
                     parent is not "Gtk" and not "Adw" and not "GObject" and not "GLib" &&
                     localNamespaces.Contains(parent)).OrderBy(parent => parent, StringComparer.Ordinal))
            repository.Add(new XElement(gir + "include", new XAttribute("name", parentNamespace), new XAttribute("version", "1.0")));
        repository.Add(namespaceElement);
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), repository)
            .ToString(SaveOptions.DisableFormatting) + "\n";
    }

    private static IEnumerable<INamedTypeSymbol> GetTypesRecursively(INamespaceSymbol namespaceSymbol)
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

    private static string ToSnakeCase(string value)
    {
        var result = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (char.IsUpper(character) && i > 0 && (char.IsLower(value[i - 1]) ||
                (i + 1 < value.Length && char.IsLower(value[i + 1]) && char.IsUpper(value[i - 1]))))
                result.Append('_');
            result.Append(char.ToLowerInvariant(character));
        }
        return result.ToString();
    }
}
