#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Giral.NativeSchema;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Giral.Generator;

internal enum NativeTypeKind
{
    Component = 0,
    Projection = 1,
    TemplateFactory = 2,
    ViewHost = 3
}

internal sealed class NativeTypeEntry
{
    public NativeTypeEntry(
        string girNamespace,
        string girName,
        string nativeType,
        string managedType,
        NativeTypeKind kind,
        bool isSameAssembly,
        INamedTypeSymbol? resolvedSymbol,
        INamedTypeSymbol? effectiveBaseSymbol,
        ITypeSymbol? modelTypeSymbol,
        IReadOnlyList<NativeModelProperty>? modelProperties,
        ITypeSymbol? viewModelTypeSymbol,
        INamedTypeSymbol? componentSymbol,
        IReadOnlyList<string>? componentSignals)
    {
        GirNamespace = girNamespace;
        GirName = girName;
        NativeType = nativeType;
        ManagedType = managedType;
        FullyQualifiedManagedType = "global::" + managedType;
        Kind = kind;
        IsSameAssembly = isSameAssembly;
        ResolvedSymbol = resolvedSymbol;
        EffectiveBaseSymbol = effectiveBaseSymbol;
        ModelTypeSymbol = modelTypeSymbol;
        ModelProperties = modelProperties;
        ViewModelTypeSymbol = viewModelTypeSymbol;
        ComponentSymbol = componentSymbol;
        ComponentSignals = componentSignals;
    }

    public string GirNamespace { get; }
    public string GirName { get; }
    public string NativeType { get; }
    public string ManagedType { get; }
    public string FullyQualifiedManagedType { get; }
    public NativeTypeKind Kind { get; }
    public bool IsSameAssembly { get; }
    public INamedTypeSymbol? ResolvedSymbol { get; }
    public INamedTypeSymbol? EffectiveBaseSymbol { get; }
    public ITypeSymbol? ModelTypeSymbol { get; }
    public IReadOnlyList<NativeModelProperty>? ModelProperties { get; }
    public ITypeSymbol? ViewModelTypeSymbol { get; }
    public INamedTypeSymbol? ComponentSymbol { get; }
    public IReadOnlyList<string>? ComponentSignals { get; }
}

internal sealed class NativeTypeCatalog
{
    private static readonly SymbolDisplayFormat ManagedTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

    private readonly Dictionary<string, NativeTypeEntry> byBlueprintName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeTypeEntry> byNativeType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeTypeEntry> byManagedType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<NativeTypeEntry>> sameAssemblyHostsByClassName = new(StringComparer.Ordinal);

    private NativeTypeCatalog()
    {
    }

    internal static NativeTypeCatalog Empty { get; } = new();

    internal static NativeTypeCatalog Create(Compilation compilation, AnalyzerConfigOptionsProvider? optionsProvider)
    {
        var catalog = new NativeTypeCatalog();
        string? nsOverride = null;
        if (optionsProvider is not null &&
            optionsProvider.GlobalOptions.TryGetValue("build_property.GiralNativeNamespace", out var configuredNs) &&
            !string.IsNullOrWhiteSpace(configuredNs))
        {
            nsOverride = configuredNs;
        }

        var gobjectType = compilation.GetTypeByMetadataName("GObject.Object");
        var factoryBaseType = compilation.GetTypeByMetadataName("Gtk.SignalListItemFactory");
        var viewHostBaseType = compilation.GetTypeByMetadataName("Giral.ViewHost");

        var ignoredErrors = new List<NativeSchemaError>();

        foreach (var model in NativeSchemaDiscovery.ReadModels(compilation, nsOverride, ignoredErrors))
        {
            var resolved = compilation.GetTypeByMetadataName(model.ManagedType);
            catalog.Add(new NativeTypeEntry(
                model.Namespace,
                model.Name,
                model.NativeType,
                model.ManagedType,
                NativeTypeKind.Projection,
                isSameAssembly: true,
                resolvedSymbol: resolved,
                effectiveBaseSymbol: resolved ?? gobjectType,
                modelTypeSymbol: model.ModelTypeSymbol,
                modelProperties: model.Properties,
                viewModelTypeSymbol: null,
                componentSymbol: null,
                componentSignals: null));
        }

        foreach (var component in NativeSchemaDiscovery.ReadComponents(compilation, nsOverride, ignoredErrors))
        {
            catalog.Add(new NativeTypeEntry(
                component.Namespace,
                component.Name,
                component.NativeType,
                component.ManagedType,
                NativeTypeKind.Component,
                isSameAssembly: true,
                resolvedSymbol: component.ComponentSymbol,
                effectiveBaseSymbol: component.ComponentSymbol,
                modelTypeSymbol: null,
                modelProperties: null,
                viewModelTypeSymbol: null,
                componentSymbol: component.ComponentSymbol,
                componentSignals: component.Signals));
        }

        foreach (var factory in NativeSchemaDiscovery.ReadTemplateFactories(compilation, nsOverride, ignoredErrors))
        {
            var resolved = compilation.GetTypeByMetadataName(factory.ManagedType);
            catalog.Add(new NativeTypeEntry(
                factory.Namespace,
                factory.Name,
                factory.NativeType,
                factory.ManagedType,
                NativeTypeKind.TemplateFactory,
                isSameAssembly: true,
                resolvedSymbol: resolved,
                effectiveBaseSymbol: resolved ?? factoryBaseType,
                modelTypeSymbol: null,
                modelProperties: null,
                viewModelTypeSymbol: null,
                componentSymbol: null,
                componentSignals: null));
        }

        foreach (var host in NativeSchemaDiscovery.ReadViewHosts(compilation, nsOverride, ignoredErrors))
        {
            var resolved = compilation.GetTypeByMetadataName(host.ManagedType);
            catalog.Add(new NativeTypeEntry(
                host.Namespace,
                host.Name,
                host.NativeType,
                host.ManagedType,
                NativeTypeKind.ViewHost,
                isSameAssembly: true,
                resolvedSymbol: resolved,
                effectiveBaseSymbol: resolved ?? viewHostBaseType,
                modelTypeSymbol: null,
                modelProperties: null,
                viewModelTypeSymbol: host.ViewModelTypeSymbol,
                componentSymbol: null,
                componentSignals: null));
        }

        var nativeTypeAttr = compilation.GetTypeByMetadataName("Giral.Internal.GiralNativeTypeAttribute");
        if (nativeTypeAttr is not null)
        {
            var visitedAssemblies = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default)
            {
                compilation.Assembly
            };

            var referencedAssemblies = new Queue<IAssemblySymbol>();
            foreach (var reference in compilation.References)
            {
                if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol asm && visitedAssemblies.Add(asm))
                    referencedAssemblies.Enqueue(asm);
            }
            foreach (var asm in compilation.SourceModule.ReferencedAssemblySymbols)
            {
                if (visitedAssemblies.Add(asm))
                    referencedAssemblies.Enqueue(asm);
            }

            while (referencedAssemblies.Count > 0)
            {
                var asm = referencedAssemblies.Dequeue();
                foreach (var module in asm.Modules)
                {
                    foreach (var transitive in module.ReferencedAssemblySymbols)
                    {
                        if (visitedAssemblies.Add(transitive))
                            referencedAssemblies.Enqueue(transitive);
                    }
                }

                foreach (var attr in asm.GetAttributes())
                {
                    if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, nativeTypeAttr) ||
                        attr.ConstructorArguments.Length != 5)
                    {
                        continue;
                    }

                    if (attr.ConstructorArguments[0].Value is not string girNamespace ||
                        attr.ConstructorArguments[1].Value is not string girName ||
                        attr.ConstructorArguments[2].Value is not string nativeType ||
                        attr.ConstructorArguments[3].Value is not string managedType ||
                        attr.ConstructorArguments[4].Value is not int kindValue)
                    {
                        continue;
                    }

                    var kind = (NativeTypeKind)kindValue;
                    var resolved = compilation.GetTypeByMetadataName(managedType);
                    ITypeSymbol? vmType = null;
                    if (kind == NativeTypeKind.ViewHost && resolved is not null)
                        vmType = ExtractViewModelTypeFromHost(resolved);

                    catalog.Add(new NativeTypeEntry(
                        girNamespace,
                        girName,
                        nativeType,
                        managedType,
                        kind,
                        isSameAssembly: false,
                        resolvedSymbol: resolved,
                        effectiveBaseSymbol: resolved ?? FallbackBase(kind, gobjectType, factoryBaseType, viewHostBaseType),
                        modelTypeSymbol: null,
                        modelProperties: null,
                        viewModelTypeSymbol: vmType,
                        componentSymbol: kind == NativeTypeKind.Component ? resolved : null,
                        componentSignals: null));
                }
            }
        }

        return catalog;
    }

    private static INamedTypeSymbol? FallbackBase(
        NativeTypeKind kind,
        INamedTypeSymbol? gobjectType,
        INamedTypeSymbol? factoryBaseType,
        INamedTypeSymbol? viewHostBaseType) => kind switch
    {
        NativeTypeKind.TemplateFactory => factoryBaseType,
        NativeTypeKind.ViewHost => viewHostBaseType,
        _ => gobjectType
    };

    private static ITypeSymbol? ExtractViewModelTypeFromHost(INamedTypeSymbol hostSymbol)
    {
        foreach (var iface in hostSymbol.AllInterfaces)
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

    private void Add(NativeTypeEntry entry)
    {
        var bpKey = entry.GirNamespace + "." + entry.GirName;
        if (!byBlueprintName.ContainsKey(bpKey))
            byBlueprintName.Add(bpKey, entry);
        if (!byNativeType.ContainsKey(entry.NativeType))
            byNativeType.Add(entry.NativeType, entry);
        if (!byManagedType.ContainsKey(entry.ManagedType))
            byManagedType.Add(entry.ManagedType, entry);

        if (entry.IsSameAssembly && entry.Kind == NativeTypeKind.ViewHost)
        {
            var shortName = entry.GirName + "Host";
            if (!sameAssemblyHostsByClassName.TryGetValue(shortName, out var list))
            {
                list = new List<NativeTypeEntry>();
                sameAssemblyHostsByClassName.Add(shortName, list);
            }
            list.Add(entry);
        }
    }

    internal bool TryGetByBlueprintName(string girNamespace, string girName, out NativeTypeEntry? entry) =>
        byBlueprintName.TryGetValue(girNamespace + "." + girName, out entry);

    internal bool TryGetByNativeType(string nativeType, out NativeTypeEntry? entry) =>
        byNativeType.TryGetValue(nativeType, out entry);

    internal bool TryGetByManagedType(string managedType, out NativeTypeEntry? entry)
    {
        var normalized = managedType.StartsWith("global::", StringComparison.Ordinal)
            ? managedType.Substring("global::".Length)
            : managedType;
        return byManagedType.TryGetValue(normalized, out entry);
    }

    internal bool TryFindViewHostByType(ITypeSymbol? typeSymbol, out NativeTypeEntry? entry)
    {
        entry = null;
        if (typeSymbol is null)
            return false;

        var managedName = typeSymbol.ToDisplayString(ManagedTypeFormat);
        if (TryGetByManagedType(managedName, out var byManaged) && byManaged!.Kind == NativeTypeKind.ViewHost)
        {
            entry = byManaged;
            return true;
        }

        if (typeSymbol.TypeKind == TypeKind.Error &&
            sameAssemblyHostsByClassName.TryGetValue(typeSymbol.Name, out var list) &&
            list.Count == 1)
        {
            entry = list[0];
            return true;
        }

        return false;
    }
}
