using System.Xml.Linq;
using Giral.NativeSchema;

namespace Giral.Build;

internal static class NativeComponentSchema
{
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
                new XAttribute(glib + "get-type", "giral_" + NativeSchemaDiscovery.ToSnakeCase(host.Namespace) + "_" + NativeSchemaDiscovery.ToSnakeCase(host.Name) + "_get_type"),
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
                new XAttribute(glib + "get-type", "giral_" + NativeSchemaDiscovery.ToSnakeCase(factory.Namespace) + "_" + NativeSchemaDiscovery.ToSnakeCase(factory.Name) + "_get_type"),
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

    internal static IReadOnlyDictionary<string, string> CreateGirs(IReadOnlyList<NativeComponentContract> components)
    {
        return components.GroupBy(component => component.Namespace, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => CreateGir(group.Key, group.ToArray()), StringComparer.Ordinal);
    }

    private static string CreateGir(string componentNamespace, IReadOnlyList<NativeComponentContract> components)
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
                new XAttribute(glib + "get-type", "giral_" + NativeSchemaDiscovery.ToSnakeCase(component.Namespace) + "_" + NativeSchemaDiscovery.ToSnakeCase(component.Name) + "_get_type"),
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

    private static (string GirType, string CType, bool Nullable) GirType(string kind, bool nullable) => kind switch
    {
        "String" => ("utf8", "const gchar*", nullable),
        "Boolean" => ("gboolean", "gboolean", false),
        "Int32" => ("gint", "gint", false),
        "UInt32" => ("guint", "guint", false),
        "Double" => ("gdouble", "gdouble", false),
        _ => throw new InvalidOperationException($"Unsupported native component property kind '{kind}'.")
    };
}
