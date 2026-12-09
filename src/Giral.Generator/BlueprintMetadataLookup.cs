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
using Microsoft.CodeAnalysis.Diagnostics;

namespace Giral.Generator;

internal sealed class BlueprintMetadataLookup
{
    private const string ViewAttributeName = "Giral.ViewAttribute";
    private const string ComponentAttributeName = "Giral.ComponentAttribute";
    private static readonly string[] NativeNamespaces =
    {
        "Gtk", "Adw", "Gio", "Gdk", "Gsk", "Pango", "GObject", "GLib", "GdkPixbuf", "Graphene", "Atk", "Soup", "Cairo"
    };

    internal readonly struct ResolvedMember
    {
        public ResolvedMember(ITypeSymbol? type, NativeTypeEntry? nativeEntry)
        {
            Type = type;
            NativeEntry = nativeEntry;
        }

        public ITypeSymbol? Type { get; }
        public NativeTypeEntry? NativeEntry { get; }
    }

    private readonly Compilation compilation;
    private readonly NativeTypeCatalog nativeCatalog;
    private readonly List<MetadataEntry> entries;
    private readonly Dictionary<INamedTypeSymbol, Dictionary<string, ResolvedMember>> typeCache =
        new(SymbolEqualityComparer.Default);

    private BlueprintMetadataLookup(Compilation compilation, NativeTypeCatalog nativeCatalog, List<MetadataEntry> entries)
    {
        this.compilation = compilation;
        this.nativeCatalog = nativeCatalog;
        this.entries = entries;
    }

    internal static BlueprintMetadataLookup Create(
        Compilation compilation,
        ImmutableArray<AdditionalText> files,
        AnalyzerConfigOptionsProvider? optionsProvider,
        CancellationToken ct)
    {
        var nativeCatalog = NativeTypeCatalog.Create(compilation, optionsProvider);
        var entries = new List<MetadataEntry>();
        foreach (var file in files)
        {
            if (!file.Path.EndsWith(".giral.xml", StringComparison.OrdinalIgnoreCase))
                continue;
            var text = file.GetText(ct);
            if (text is null)
                continue;
            try
            {
                var doc = XDocument.Parse(text.ToString(), LoadOptions.None);
                var root = doc.Root;
                var source = (string?)root?.Attribute("giral-source");
                if (root?.Name.LocalName != "interface" || string.IsNullOrWhiteSpace(source))
                    continue;
                entries.Add(new MetadataEntry(Normalize(source!), root));
            }
            catch (Exception ex) when (ex is System.Xml.XmlException || ex is IOException)
            {
            }
        }
        return new BlueprintMetadataLookup(compilation, nativeCatalog, entries);
    }

    internal ITypeSymbol? ResolveGeneratedMemberType(INamedTypeSymbol enclosingType, string memberName) =>
        TryResolveGeneratedMember(enclosingType, memberName, out var member) ? member.Type : null;

    internal bool TryResolveGeneratedMember(INamedTypeSymbol enclosingType, string memberName, out ResolvedMember member)
    {
        if (!typeCache.TryGetValue(enclosingType, out var members))
        {
            members = BuildMembersMap(enclosingType);
            typeCache[enclosingType] = members;
        }
        return members.TryGetValue(memberName, out member);
    }

    internal ITypeSymbol? ResolveViewModelHostValueType(
        ExpressionSyntax expr,
        SyntaxNode contextNode,
        SemanticModel model,
        CancellationToken ct)
    {
        while (expr is ParenthesizedExpressionSyntax paren)
            expr = paren.Expression;

        var infoType = model.GetTypeInfo(expr, ct).Type;
        if (infoType is INamedTypeSymbol named && named.TypeKind != TypeKind.Error)
        {
            if (ExtractViewModelHostArg(named) is { } vm)
                return vm;
            if (nativeCatalog.TryFindViewHostByType(named, out var byNamed) && byNamed!.ViewModelTypeSymbol is { } catalogVm)
                return catalogVm;
        }
        else if (infoType is { TypeKind: TypeKind.Error })
        {
            if (nativeCatalog.TryFindViewHostByType(infoType, out var byErr) && byErr!.ViewModelTypeSymbol is { } errVm)
                return errVm;
        }

        var enclosing = model.GetEnclosingSymbol(contextNode.SpanStart, ct)?.ContainingType;
        if (expr is IdentifierNameSyntax id)
        {
            for (var current = enclosing; current is not null; current = current.ContainingType)
            {
                if (TryResolveGeneratedMember(current, id.Identifier.ValueText, out var member))
                {
                    if (member.NativeEntry is { Kind: NativeTypeKind.ViewHost, ViewModelTypeSymbol: { } vm })
                        return vm;
                    if (member.Type is INamedTypeSymbol memberNamed && ExtractViewModelHostArg(memberNamed) is { } ifaceVm)
                        return ifaceVm;
                }
            }
        }
        else if (expr is MemberAccessExpressionSyntax ma)
        {
            ITypeSymbol? leftType = ma.Expression is ThisExpressionSyntax
                ? enclosing
                : model.GetTypeInfo(ma.Expression, ct).Type;
            if (leftType is INamedTypeSymbol leftNamed)
            {
                if (TryResolveGeneratedMember(leftNamed, ma.Name.Identifier.ValueText, out var member))
                {
                    if (member.NativeEntry is { Kind: NativeTypeKind.ViewHost, ViewModelTypeSymbol: { } vm })
                        return vm;
                    if (member.Type is INamedTypeSymbol memberNamed && ExtractViewModelHostArg(memberNamed) is { } ifaceVm)
                        return ifaceVm;
                }
                for (var cur = leftNamed; cur is not null; cur = cur.BaseType)
                {
                    var prop = cur.GetMembers(ma.Name.Identifier.ValueText).OfType<IPropertySymbol>().FirstOrDefault();
                    if (prop is not null)
                    {
                        if (prop.Type is INamedTypeSymbol propNamed && propNamed.TypeKind != TypeKind.Error && ExtractViewModelHostArg(propNamed) is { } propVm)
                            return propVm;
                        if (nativeCatalog.TryFindViewHostByType(prop.Type, out var byProp) && byProp!.ViewModelTypeSymbol is { } propCatalogVm)
                            return propCatalogVm;
                        break;
                    }
                }
            }
        }

        return null;
    }

    private static ITypeSymbol? ExtractViewModelHostArg(INamedTypeSymbol type)
    {
        foreach (var iface in type.AllInterfaces)
        {
            if (iface.OriginalDefinition.MetadataName == "IViewModelHost`1" &&
                iface.ContainingNamespace?.ToDisplayString() == "Giral" &&
                iface.TypeArguments.Length == 1)
            {
                return iface.TypeArguments[0];
            }
        }
        return null;
    }

    private Dictionary<string, ResolvedMember> BuildMembersMap(INamedTypeSymbol type)
    {
        var result = new Dictionary<string, ResolvedMember>(StringComparer.Ordinal);
        if (entries.Count == 0)
            return result;

        var viewAttr = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ViewAttributeName);
        var compAttr = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ComponentAttributeName);
        if (viewAttr is null && compAttr is null)
            return result;

        var requestedPath = (viewAttr ?? compAttr)?.ConstructorArguments.FirstOrDefault().Value as string
            ?? compAttr?.NamedArguments.FirstOrDefault(a => a.Key == "File").Value.Value as string;
        var selected = SelectMetadata(requestedPath, type, isView: viewAttr is not null);
        if (selected is null)
            return result;

        if (compAttr is not null)
        {
            var template = selected.Root.Elements().FirstOrDefault(e => e.Name.LocalName == "template");
            if (template is null)
                return result;
            foreach (var element in template.DescendantsAndSelf().Where(e => e.Name.LocalName == "object"))
            {
                var id = (string?)element.Attribute("id");
                if (string.IsNullOrEmpty(id))
                    continue;
                if (TryResolveObjectType(element, out var objType, out var nativeEntry))
                    result[ToPascalCase(id!)] = new ResolvedMember(objType, nativeEntry);
            }
            return result;
        }

        // View
        var explicitRoot = viewAttr?.NamedArguments.FirstOrDefault(p => p.Key == "Root").Value.Value as string;
        var topLevel = selected.Root.Elements().Where(e => e.Name.LocalName == "object").ToArray();
        XElement? rootObj = null;
        if (!string.IsNullOrEmpty(explicitRoot))
        {
            rootObj = topLevel.FirstOrDefault(e => (string?)e.Attribute("id") == explicitRoot);
        }
        else if (TryGetViewRootType(type, out var rootType))
        {
            foreach (var el in topLevel)
            {
                if (TryResolveObjectType(el, out var objType, out _) && objType is not null && IsAssignable(objType, rootType))
                {
                    rootObj = el;
                    break;
                }
            }
        }

        foreach (var element in selected.Root.DescendantsAndSelf().Where(e => e.Name.LocalName == "object"))
        {
            var id = (string?)element.Attribute("id");
            if (string.IsNullOrEmpty(id) || id!.StartsWith("__giral_", StringComparison.Ordinal) || ReferenceEquals(element, rootObj))
                continue;
            if (TryResolveObjectType(element, out var objType, out var nativeEntry))
                result[ToPascalCase(id)] = new ResolvedMember(objType, nativeEntry);
        }

        return result;
    }

    private MetadataEntry? SelectMetadata(string? requestedPath, INamedTypeSymbol symbol, bool isView)
    {
        if (!string.IsNullOrWhiteSpace(requestedPath))
        {
            var wanted = Normalize(requestedPath!);
            var exact = entries.Where(e => string.Equals(e.Source, wanted, StringComparison.Ordinal)).ToList();
            return exact.Count == 1 ? exact[0] : null;
        }

        var matches = ConventionalMatches(symbol.Name + ".blp");
        if (isView && matches.Count == 0 && symbol.Name.EndsWith("View", StringComparison.Ordinal))
            matches = ConventionalMatches(symbol.Name.Substring(0, symbol.Name.Length - 4) + ".blp");
        if (matches.Count > 1)
        {
            var sourcePath = Normalize(symbol.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath ?? "");
            var sourceDir = Normalize(Path.GetDirectoryName(sourcePath) ?? "");
            if (sourceDir.Length > 0)
            {
                var parts = sourceDir.Split('/');
                for (var len = Math.Min(3, parts.Length); len > 0; len--)
                {
                    var suffix = string.Join("/", parts.Skip(parts.Length - len));
                    var sub = matches.Where(m => EndsWithPath(Normalize(Path.GetDirectoryName(m.Source) ?? ""), suffix)).ToList();
                    if (sub.Count > 0)
                    {
                        matches = sub;
                        break;
                    }
                }
            }
        }
        return matches.Count == 1 ? matches[0] : null;
    }

    private List<MetadataEntry> ConventionalMatches(string name)
    {
        var normalized = Normalize(name);
        return entries.Where(e => string.Equals(Path.GetFileName(e.Source), normalized, StringComparison.Ordinal)).ToList();
    }

    private bool TryResolveObjectType(XElement element, out ITypeSymbol? symbol, out NativeTypeEntry? nativeEntry)
    {
        symbol = null;
        nativeEntry = null;
        var mappedName = (string?)element.Attribute("giral-managed");
        if (mappedName is not null)
        {
            var normalized = mappedName.StartsWith("global::", StringComparison.Ordinal)
                ? mappedName.Substring("global::".Length)
                : mappedName;
            nativeCatalog.TryGetByManagedType(normalized, out nativeEntry);
            if (compilation.GetTypeByMetadataName(normalized) is { } mapped &&
                DerivesFromGObject(mapped))
            {
                symbol = mapped;
                return true;
            }
            if (nativeEntry is not null && nativeEntry.EffectiveBaseSymbol is { } effective && DerivesFromGObject(effective))
            {
                symbol = effective;
                return true;
            }
        }
        var nativeName = (string?)element.Attribute("class");
        if (string.IsNullOrEmpty(nativeName))
            return false;
        foreach (var nativeNamespace in NativeNamespaces)
        {
            if (!nativeName!.StartsWith(nativeNamespace, StringComparison.Ordinal) || nativeName.Length <= nativeNamespace.Length)
                continue;
            var offset = nativeName[nativeNamespace.Length] == '.' ? nativeNamespace.Length + 1 : nativeNamespace.Length;
            var candidate = compilation.GetTypeByMetadataName(nativeNamespace + "." + nativeName.Substring(offset));
            if (candidate is not null && DerivesFromGObject(candidate))
            {
                symbol = candidate;
                return true;
            }
        }
        if (nativeCatalog.TryGetByNativeType(nativeName!, out var byNative) &&
            byNative!.EffectiveBaseSymbol is { } nativeEffective &&
            DerivesFromGObject(nativeEffective))
        {
            nativeEntry = byNative;
            symbol = nativeEffective;
            return true;
        }
        return false;
    }

    private bool DerivesFromGObject(ITypeSymbol type)
    {
        var gobject = compilation.GetTypeByMetadataName("GObject.Object");
        if (gobject is null)
            return false;
        for (var current = type; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, gobject))
                return true;
        return false;
    }

    private static bool TryGetViewRootType(INamedTypeSymbol view, out ITypeSymbol root)
    {
        for (var type = view.BaseType; type is not null; type = type.BaseType)
        {
            var def = type.OriginalDefinition;
            if (def.ContainingNamespace.ToDisplayString() == "Giral" &&
                (def.Name == "View" || def.Name == "Window") &&
                def.TypeParameters.Length is 1 or 2)
            {
                root = type.TypeArguments[0];
                return true;
            }
        }
        root = null!;
        return false;
    }

    private static bool IsAssignable(ITypeSymbol actual, ITypeSymbol expected)
    {
        for (var current = actual; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, expected))
                return true;
        return expected.TypeKind == TypeKind.Interface && actual.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, expected));
    }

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

    private sealed class MetadataEntry
    {
        public MetadataEntry(string source, XElement root)
        {
            Source = source;
            Root = root;
        }
        public string Source { get; }
        public XElement Root { get; }
    }
}
