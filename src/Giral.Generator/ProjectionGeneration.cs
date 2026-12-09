using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Giral.Generator;

internal static class ProjectionGeneration
{
    private static readonly DiagnosticDescriptor InvalidProjection = new(
        "GIRAL008", "Invalid native model projection", "{0}", "Giral", DiagnosticSeverity.Error, true);
    internal sealed class Binding
    {
        internal Binding(string id, string memberName, string adapterName, ITypeSymbol modelType, bool bind)
        {
            Id = id;
            MemberName = memberName;
            AdapterName = adapterName;
            ModelType = modelType;
            Bind = bind;
        }

        internal string Id { get; }
        internal string MemberName { get; }
        internal string AdapterName { get; }
        internal ITypeSymbol ModelType { get; }
        internal bool Bind { get; }
    }

    internal static bool TryCreate(
        SourceProductionContext context,
        INamedTypeSymbol view,
        Compilation compilation,
        NativeTypeCatalog nativeCatalog,
        XElement documentRoot,
        List<(string Id, string Name, string TypeFullName, ITypeSymbol? Type, NativeTypeEntry? NativeEntry)> members,
        out List<Binding> bindings)
    {
        bindings = new List<Binding>();
        var mapped = documentRoot.DescendantsAndSelf()
            .Where(e => e.Name.LocalName == "object" && IsModelProjectionCandidate(e, compilation, nativeCatalog))
            .ToArray();
        if (mapped.Length == 0)
            return true;

        var viewModel = GetViewModelType(view);
        var projectionInterface = compilation.GetTypeByMetadataName("Giral.INativeModelProjection`1");
        if (viewModel == null || projectionInterface == null)
        {
            Report(context, view, "A giral-managed object requires a view derived from View<TRoot, TViewModel> and the Giral.INativeModelProjection<TModel> runtime contract.");
            return false;
        }

        var memberById = members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var candidates = new List<Binding>();
        var valid = true;
        foreach (var element in mapped)
        {
            var id = (string?)element.Attribute("id") ?? "(missing id)";
            var adapterName = ResolveAdapterName(element, nativeCatalog);
            if (!IsQualifiedName(adapterName))
            {
                Report(context, view, $"Object '{id}' has an invalid managed projection name '{adapterName}'.");
                valid = false;
                continue;
            }
            var adapter = compilation.GetTypeByMetadataName(adapterName);
            var modelType = viewModel;
            if (adapter != null)
            {
                var projection = adapter.AllInterfaces.FirstOrDefault(i =>
                    SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, projectionInterface));
                if (projection == null)
                {
                    Report(context, view, $"Mapped type '{adapter.ToDisplayString()}' on object '{id}' does not implement Giral.INativeModelProjection<TModel>.");
                    valid = false;
                    continue;
                }
                if (!SymbolEqualityComparer.Default.Equals(projection.TypeArguments[0], viewModel))
                {
                    Report(context, view, $"Mapped type '{adapter.ToDisplayString()}' on object '{id}' projects '{projection.TypeArguments[0].ToDisplayString()}', but view '{view.Name}' declares view model '{viewModel.ToDisplayString()}'.");
                    valid = false;
                    continue;
                }
                modelType = projection.TypeArguments[0];
            }
            else if (nativeCatalog.TryGetByManagedType(adapterName, out var entry) &&
                     entry!.Kind == NativeTypeKind.Projection &&
                     entry.ModelTypeSymbol is { } catalogModelType)
            {
                if (!SymbolEqualityComparer.Default.Equals(catalogModelType, viewModel))
                {
                    Report(context, view, $"Mapped type '{adapterName}' on object '{id}' projects '{catalogModelType.ToDisplayString()}', but view '{view.Name}' declares view model '{viewModel.ToDisplayString()}'.");
                    valid = false;
                    continue;
                }
                modelType = catalogModelType;
            }

            if (!memberById.TryGetValue(id, out var member))
            {
                Report(context, view, $"Mapped object '{id}' must be a non-root Builder object with an ID so its projection can be attached.");
                valid = false;
                continue;
            }
            candidates.Add(new Binding(id, member.Name, adapterName, modelType, true));
        }

        if (!valid)
            return false;
        if (candidates.Count > 1)
        {
            var canonical = candidates.Where(c => string.Equals(c.Id, "model", StringComparison.Ordinal)).ToArray();
            if (canonical.Length != 1)
            {
                Report(context, view, $"View '{view.Name}' has multiple matching native model projections ({string.Join(", ", candidates.Select(c => c.Id))}); name the intended projection object 'model'.");
                return false;
            }
            candidates = candidates.Select(c => new Binding(c.Id, c.MemberName, c.AdapterName, c.ModelType, ReferenceEquals(c, canonical[0]))).ToList();
        }

        bindings = candidates;
        return true;
    }

    private static bool IsModelProjectionCandidate(XElement element, Compilation compilation, NativeTypeCatalog nativeCatalog)
    {
        var managedName = (string?)element.Attribute("giral-managed");
        if (managedName is null)
        {
            var nativeClass = (string?)element.Attribute("class");
            if (!string.IsNullOrEmpty(nativeClass) && nativeCatalog.TryGetByNativeType(nativeClass!, out var byClass))
                return byClass!.Kind == NativeTypeKind.Projection;
            return false;
        }

        var normalized = managedName.StartsWith("global::", StringComparison.Ordinal)
            ? managedName.Substring("global::".Length)
            : managedName;
        if (nativeCatalog.TryGetByManagedType(normalized, out var entry))
            return entry!.Kind == NativeTypeKind.Projection;

        var symbol = compilation.GetTypeByMetadataName(normalized);
        return !ViewGenerator.IsNativeComponent(symbol) &&
               !ViewGenerator.IsContextAttachedFactory(symbol, compilation) &&
               !ViewGenerator.IsViewHost(symbol, compilation);
    }

    private static string ResolveAdapterName(XElement element, NativeTypeCatalog nativeCatalog)
    {
        var raw = ((string?)element.Attribute("giral-managed") ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            var nativeClass = (string?)element.Attribute("class");
            if (!string.IsNullOrEmpty(nativeClass) && nativeCatalog.TryGetByNativeType(nativeClass!, out var byClass))
                return byClass!.ManagedType;
        }
        return raw.StartsWith("global::", StringComparison.Ordinal)
            ? raw.Substring("global::".Length)
            : raw;
    }

    private static ITypeSymbol? GetViewModelType(INamedTypeSymbol view)
    {
        for (var current = view.BaseType; current != null; current = current.BaseType)
        {
            var definition = current.OriginalDefinition;
            if (definition.ContainingNamespace.ToDisplayString() == "Giral" &&
                (definition.Name == "View" || definition.Name == "Window") &&
                definition.TypeParameters.Length == 2)
                return current.TypeArguments[1];
        }
        return null;
    }

    private static bool IsQualifiedName(string name)
    {
        if (name.Length == 0)
            return false;
        foreach (var part in name.Split('.'))
            if (!Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(part))
                return false;
        return true;
    }

    private static void Report(SourceProductionContext context, INamedTypeSymbol view, string message) =>
        context.ReportDiagnostic(Diagnostic.Create(InvalidProjection, view.Locations.FirstOrDefault() ?? Location.None, message));
}
