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
        XElement documentRoot,
        List<(string Id, string Name, ITypeSymbol Type)> members,
        out List<Binding> bindings)
    {
        bindings = new List<Binding>();
        var mapped = documentRoot.DescendantsAndSelf()
            .Where(e => e.Name.LocalName == "object" && (string?)e.Attribute("giral-managed") is { } name &&
                        compilation.GetTypeByMetadataName(name) is var symbol &&
                        !ViewGenerator.IsNativeComponent(symbol) &&
                        !ViewGenerator.IsContextAttachedFactory(symbol, compilation) &&
                        !ViewGenerator.IsViewHost(symbol, compilation))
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
            var adapterName = ((string?)element.Attribute("giral-managed") ?? string.Empty).Trim();
            if (adapterName.StartsWith("global::", StringComparison.Ordinal))
                adapterName = adapterName.Substring("global::".Length);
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
