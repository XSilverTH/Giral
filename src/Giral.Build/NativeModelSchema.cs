using System.Xml.Linq;
using Giral.NativeSchema;

namespace Giral.Build;

internal static class NativeModelSchema
{
    internal static IReadOnlyDictionary<string, string> CreateGirs(IReadOnlyList<NativeModelContract> models)
    {
        return models.GroupBy(model => model.Namespace, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => CreateGir(group.Key, group.ToArray()), StringComparer.Ordinal);
    }

    private static string CreateGir(string modelNamespace, IReadOnlyList<NativeModelContract> models)
    {
        XNamespace gir = "http://www.gtk.org/introspection/core/1.0";
        XNamespace c = "http://www.gtk.org/introspection/c/1.0";
        XNamespace glib = "http://www.gtk.org/introspection/glib/1.0";
        var ns = new XElement(gir + "namespace", new XAttribute("name", modelNamespace), new XAttribute("version", "1.0"));
        foreach (var model in models.OrderBy(model => model.Name, StringComparer.Ordinal))
        {
            var nativeClass = new XElement(gir + "class",
                new XAttribute("name", model.Name),
                new XAttribute(c + "type", model.NativeType),
                new XAttribute(glib + "type-name", model.NativeType),
                new XAttribute(glib + "get-type", "giral_" + NativeSchemaDiscovery.ToSnakeCase(model.Namespace) + "_" + NativeSchemaDiscovery.ToSnakeCase(model.Name) + "_get_type"),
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

    private static (string GirType, string CType, bool Nullable) GirType(string kind, bool nullable) => kind switch
    {
        "String" => ("utf8", "const gchar*", nullable),
        "Boolean" => ("gboolean", "gboolean", false),
        "Int32" => ("gint", "gint", false),
        "UInt32" => ("guint", "guint", false),
        "Double" => ("gdouble", "gdouble", false),
        _ => throw new InvalidOperationException($"Unsupported native model property kind '{kind}'.")
    };
}
