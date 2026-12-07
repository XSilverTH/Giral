using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Giral.Build;

internal sealed record ModelContract(string Namespace, string Name, string ModelType, IReadOnlyList<ModelProperty> Properties);
internal sealed record ModelProperty(string ManagedName, string NativeName, string Kind, bool Writable, bool Nullable);

internal static class NativeModelSchema
{
    private static readonly SymbolDisplayFormat ModelTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat;

    internal static IReadOnlyList<ModelContract> Read(Compilation compilation, string? defaultNamespaceOverride = null)
    {
        var models = new List<ModelContract>();
        foreach (var attribute in compilation.Assembly.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != "Giral.ProjectModelAttribute")
                continue;

            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation();
            if (attribute.ConstructorArguments.Length != 3 ||
                attribute.ConstructorArguments[0].Value is not INamedTypeSymbol modelType)
                throw Error(location, "Assembly-level [Giral.ProjectModel] requires (modelType, namespace, name).");

            var explicitNamespace = attribute.ConstructorArguments[1].Value as string
                ?? GetNamedString(attribute, "ModelNamespace")
                ?? GetNamedString(attribute, "NativeNamespace");
            var explicitName = attribute.ConstructorArguments[2].Value as string
                ?? GetNamedString(attribute, "ModelName")
                ?? GetNamedString(attribute, "NativeName");
            AddModel(models, modelType, explicitNamespace, explicitName, compilation, defaultNamespaceOverride, location);
        }

        foreach (var modelType in NativeComponentSchema.GetTypesRecursively(compilation.Assembly.GlobalNamespace))
        {
            foreach (var attribute in modelType.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() != "Giral.ProjectModelAttribute")
                    continue;

                var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? modelType.Locations.FirstOrDefault();
                string? explicitNamespace = null;
                string? explicitName = null;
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
                        if (attribute.ConstructorArguments[0].Value is INamedTypeSymbol ctorType &&
                            !SymbolEqualityComparer.Default.Equals(ctorType, modelType))
                            throw Error(location, $"[Giral.ProjectModel] on '{modelType.Name}' cannot target a different type '{ctorType.Name}'.");
                        explicitNamespace = attribute.ConstructorArguments[1].Value as string;
                        explicitName = attribute.ConstructorArguments[2].Value as string;
                        break;
                    default:
                        throw Error(location, "Invalid [Giral.ProjectModel] arguments.");
                }

                explicitNamespace ??= GetNamedString(attribute, "ModelNamespace") ?? GetNamedString(attribute, "NativeNamespace");
                explicitName ??= GetNamedString(attribute, "ModelName") ?? GetNamedString(attribute, "NativeName");
                AddModel(models, modelType, explicitNamespace, explicitName, compilation, defaultNamespaceOverride, location);
            }
        }

        var duplicates = models.GroupBy(model => (model.Namespace, model.Name)).FirstOrDefault(group => group.Count() > 1);
        if (duplicates is not null)
            throw new InvalidOperationException($"Multiple Giral.ProjectModel attributes declare native type '{duplicates.Key.Namespace}.{duplicates.Key.Name}'.");
        return models.OrderBy(model => model.Namespace, StringComparer.Ordinal).ThenBy(model => model.Name, StringComparer.Ordinal).ToArray();
    }

    private static void AddModel(
        List<ModelContract> models,
        INamedTypeSymbol modelType,
        string? explicitNamespace,
        string? explicitName,
        Compilation compilation,
        string? defaultNamespaceOverride,
        Location? location)
    {
        if (modelType.TypeKind != TypeKind.Class || modelType.IsStatic)
            throw Error(location, "Giral.ProjectModelAttribute requires a non-static class model type.");

        var modelNamespace = NativeComponentSchema.ResolveNativeNamespace(compilation, defaultNamespaceOverride, explicitNamespace);
        var modelName = explicitName ?? modelType.Name;
        if (!IsIdentifier(modelNamespace) || !IsIdentifier(modelName))
            throw Error(location, $"[Giral.ProjectModel] native type '{modelNamespace}.{modelName}' must use ASCII identifiers beginning with an uppercase letter.");

        models.Add(new ModelContract(modelNamespace, modelName, modelType.ToDisplayString(ModelTypeFormat), ReadProperties(modelType)));
    }

    private static string? GetNamedString(AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value as string;

    internal static IReadOnlyDictionary<string, string> CreateGirs(IReadOnlyList<ModelContract> models)
    {
        return models.GroupBy(model => model.Namespace, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => CreateGir(group.Key, group.ToArray()), StringComparer.Ordinal);
    }

    private static string CreateGir(string modelNamespace, IReadOnlyList<ModelContract> models)
    {
        XNamespace gir = "http://www.gtk.org/introspection/core/1.0";
        XNamespace c = "http://www.gtk.org/introspection/c/1.0";
        XNamespace glib = "http://www.gtk.org/introspection/glib/1.0";
        var ns = new XElement(gir + "namespace", new XAttribute("name", modelNamespace), new XAttribute("version", "1.0"));
        foreach (var model in models.OrderBy(model => model.Name, StringComparer.Ordinal))
        {
            var nativeType = "Giral" + model.Namespace + model.Name;
            var nativeClass = new XElement(gir + "class",
                new XAttribute("name", model.Name),
                new XAttribute(c + "type", nativeType),
                new XAttribute(glib + "type-name", nativeType),
                new XAttribute(glib + "get-type", "giral_" + ToSnakeCase(model.Namespace) + "_" + ToSnakeCase(model.Name) + "_get_type"),
                new XAttribute("parent", "GObject.Object"));
            foreach (var property in model.Properties)
            {
                var (girType, cType, nullable) = GirType(property.Kind, property.Nullable);
                nativeClass.Add(new XElement(gir + "property",
                    new XAttribute("name", property.NativeName),
                    new XAttribute("writable", property.Writable ? "1" : "0"),
                    new XAttribute("transfer-ownership", "none"),
                    new XElement(gir + "type", new XAttribute("name", girType), new XAttribute(c + "type", cType),
                        nullable ? new XAttribute("nullable", "1") : null)));
            }
            ns.Add(nativeClass);
        }

        var repository = new XElement(gir + "repository",
            new XAttribute("version", "1.2"),
            new XAttribute(XNamespace.Xmlns + "c", c),
            new XAttribute(XNamespace.Xmlns + "glib", glib),
            new XElement(gir + "include", new XAttribute("name", "GLib"), new XAttribute("version", "2.0")),
            new XElement(gir + "include", new XAttribute("name", "GObject"), new XAttribute("version", "2.0")),
            ns);
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), repository).ToString(SaveOptions.DisableFormatting) + "\n";
    }

    private static IReadOnlyList<ModelProperty> ReadProperties(INamedTypeSymbol modelType)
    {
        var result = new List<ModelProperty>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = modelType; current is not null; current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>().OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                if (property.IsStatic || property.IsIndexer || property.GetMethod?.DeclaredAccessibility != Accessibility.Public || !seen.Add(property.Name))
                    continue;
                if (!TryGetKind(property.Type, out var kind, out var nullable))
                    throw Error(property.Locations.FirstOrDefault() ?? modelType.Locations.FirstOrDefault(),
                        $"Model property '{property.Name}' has unsupported type '{property.Type.ToDisplayString()}'. Supported property types are string, bool, int, uint, and double.");
                var writable = property.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };
                result.Add(new ModelProperty(property.Name, ToKebabCase(property.Name), kind, writable, nullable));
            }
        }
        result.Sort((left, right) => StringComparer.Ordinal.Compare(left.NativeName, right.NativeName));
        return result;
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
        _ => throw new InvalidOperationException($"Unsupported native model property kind '{kind}'.")
    };

    private static InvalidOperationException Error(Location? location, string message)
    {
        if (location is null || !location.IsInSource)
            return new InvalidOperationException(message);
        var span = location.GetLineSpan();
        return new InvalidOperationException($"{span.Path}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1}): {message}");
    }

    private static bool IsIdentifier(string value)
    {
        if (value.Length == 0 || value[0] is not (>= 'A' and <= 'Z')) return false;
        for (var i = 1; i < value.Length; i++)
            if (!(value[i] is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_')) return false;
        return true;
    }

    private static string ToKebabCase(string value)
    {
        var output = new StringBuilder(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsUpper(ch))
            {
                if (i > 0 && (char.IsLower(value[i - 1]) || char.IsDigit(value[i - 1]) || (i + 1 < value.Length && char.IsLower(value[i + 1]))))
                    output.Append('-');
                output.Append(char.ToLowerInvariant(ch));
            }
            else output.Append(ch);
        }
        return output.ToString();
    }

    private static string ToSnakeCase(string value) => ToKebabCase(value).Replace('-', '_');
}
