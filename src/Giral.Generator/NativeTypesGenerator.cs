#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Giral.NativeSchema;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Giral.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class NativeTypesGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor InvalidNativeContract = new(
        "GIRAL009",
        "Invalid native contract",
        "{0}",
        "Giral",
        DiagnosticSeverity.Error,
        true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var input = context.CompilationProvider.Combine(context.AnalyzerConfigOptionsProvider);
        context.RegisterSourceOutput(input, static (spc, pair) => ExecuteNativeTypes(spc, pair.Left, pair.Right));

        var blueprintFiles = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(".blp", StringComparison.OrdinalIgnoreCase) ||
                                  file.Path.EndsWith(".giral.xml", StringComparison.OrdinalIgnoreCase))
            .Collect();
        var inventoryInput = context.CompilationProvider
            .Combine(blueprintFiles)
            .Combine(context.AnalyzerConfigOptionsProvider);
        context.RegisterSourceOutput(inventoryInput, static (spc, pair) =>
            ExecuteBlueprintInventory(spc, pair.Left.Left, pair.Left.Right, pair.Right));
    }

    private static void ExecuteNativeTypes(
        SourceProductionContext context,
        Compilation compilation,
        AnalyzerConfigOptionsProvider optionsProvider)
    {
        var globalOptions = optionsProvider.GlobalOptions;
        if (globalOptions.TryGetValue("build_property.GiralBlueprint", out var giralBlueprint) &&
            string.Equals(giralBlueprint, "false", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if ((globalOptions.TryGetValue("build_property.GiralNativeModels", out var nativeModels) &&
             string.Equals(nativeModels, "false", StringComparison.OrdinalIgnoreCase)) ||
            (globalOptions.TryGetValue("build_property.GiralNativeModelsEnabled", out var nativeModelsEnabled) &&
             string.Equals(nativeModelsEnabled, "false", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (compilation.GetTypeByMetadataName("Giral.NativeProjectionInterop") is null)
            return;

        string? nsOverride = null;
        if (globalOptions.TryGetValue("build_property.GiralNativeNamespace", out var configuredNs) &&
            !string.IsNullOrWhiteSpace(configuredNs))
        {
            nsOverride = configuredNs;
        }

        var modelErrors = new List<NativeSchemaError>();
        var componentErrors = new List<NativeSchemaError>();
        var factoryErrors = new List<NativeSchemaError>();
        var hostErrors = new List<NativeSchemaError>();

        var models = NativeSchemaDiscovery.ReadModels(compilation, nsOverride, modelErrors);
        var components = NativeSchemaDiscovery.ReadComponents(compilation, nsOverride, componentErrors);
        var templateFactories = NativeSchemaDiscovery.ReadTemplateFactories(compilation, nsOverride, factoryErrors);
        var viewHosts = NativeSchemaDiscovery.ReadViewHosts(compilation, nsOverride, hostErrors);

        foreach (var err in modelErrors)
            context.ReportDiagnostic(Diagnostic.Create(InvalidNativeContract, err.Location ?? Location.None, err.Message));
        foreach (var err in factoryErrors)
            context.ReportDiagnostic(Diagnostic.Create(InvalidNativeContract, err.Location ?? Location.None, err.Message));
        foreach (var err in hostErrors)
        {
            if (!err.ReportedByPeerGenerator)
                context.ReportDiagnostic(Diagnostic.Create(InvalidNativeContract, err.Location ?? Location.None, err.Message));
        }

        if (models.Count != 0)
            context.AddSource("NativeModels.Giral.g.cs", SourceText.From(EmitModels(models), Encoding.UTF8));

        if (templateFactories.Count != 0)
            context.AddSource("TemplateFactories.Giral.g.cs", SourceText.From(EmitTemplateFactories(templateFactories), Encoding.UTF8));

        if (viewHosts.Count != 0)
            context.AddSource("ViewHosts.Giral.g.cs", SourceText.From(EmitViewHosts(viewHosts), Encoding.UTF8));

        if (compilation.GetTypeByMetadataName("Giral.Internal.GiralNativeTypeAttribute") is not null &&
            (models.Count != 0 || components.Count != 0 || templateFactories.Count != 0 || viewHosts.Count != 0))
        {
            context.AddSource(
                "GiralNativeTypeExports.Giral.g.cs",
                SourceText.From(EmitExports(models, components, templateFactories, viewHosts), Encoding.UTF8));
        }
    }

    private static void ExecuteBlueprintInventory(
        SourceProductionContext context,
        Compilation compilation,
        System.Collections.Immutable.ImmutableArray<AdditionalText> files,
        AnalyzerConfigOptionsProvider optionsProvider)
    {
        var globalOptions = optionsProvider.GlobalOptions;
        if (globalOptions.TryGetValue("build_property.GiralBlueprint", out var giralBlueprint) &&
            string.Equals(giralBlueprint, "false", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (compilation.GetTypeByMetadataName("Giral.ViewAttribute") is null)
            return;

        var prefix = BlueprintSourceLoader.ResolveResourcePrefix(compilation, optionsProvider);
        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            if (!file.Path.EndsWith(".blp", StringComparison.OrdinalIgnoreCase))
                continue;
            var logical = BlueprintSourceLoader.ResolveLogicalPath(file, optionsProvider);
            entries[logical] = BlueprintSourceLoader.ComputeResourcePath(prefix, logical);
        }

        foreach (var file in files)
        {
            if (!file.Path.EndsWith(".giral.xml", StringComparison.OrdinalIgnoreCase))
                continue;
            var text = file.GetText(context.CancellationToken);
            if (text is null)
                continue;
            try
            {
                var doc = System.Xml.Linq.XDocument.Parse(text.ToString(), System.Xml.Linq.LoadOptions.None);
                var root = doc.Root;
                var source = (string?)root?.Attribute("giral-source");
                var resource = (string?)root?.Attribute("giral-resource");
                if (root?.Name.LocalName == "interface" &&
                    !string.IsNullOrWhiteSpace(source) &&
                    !string.IsNullOrWhiteSpace(resource))
                {
                    entries[BlueprintSourceLoader.NormalizePath(source!)] = resource!;
                }
            }
            catch (Exception ex) when (ex is System.Xml.XmlException || ex is System.IO.IOException)
            {
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591");
        sb.AppendLine("namespace Giral.Generated;");
        sb.AppendLine();
        sb.AppendLine("internal static class BlueprintInventory");
        sb.AppendLine("{");
        sb.AppendLine("    internal static readonly (string Source, string Resource)[] Items =");
        sb.AppendLine("    [");
        foreach (var pair in entries)
        {
            sb.Append("        (\"")
                .Append(EscapeString(pair.Key))
                .Append("\", \"")
                .Append(EscapeString(pair.Value))
                .AppendLine("\"),");
        }
        sb.AppendLine("    ];");
        sb.AppendLine("}");

        context.AddSource("BlueprintInventory.Giral.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static string EmitModels(IReadOnlyList<NativeModelContract> models)
    {
        var output = new StringBuilder();
        output.AppendLine("// <auto-generated />");
        output.AppendLine("#nullable enable");
        output.AppendLine("#pragma warning disable CS1591");
        foreach (var model in models)
        {
            output.AppendLine();
            var modelType = model.ModelTypeName;
            var rawClassName = model.Name + "Projection";
            var typeName = "@" + rawClassName;
            output.AppendLine($"namespace Giral.Generated.{model.Namespace}");
            output.AppendLine("{");
            output.AppendLine($"internal sealed unsafe partial class {typeName} : global::GObject.Object, global::GObject.GTypeProvider, global::Giral.INativeModelProjection<{modelType}>");
            output.AppendLine("{");
            output.AppendLine($"    private static readonly global::GObject.Type GType = global::GObject.Internal.SubclassRegistrar.Register<{typeName}, global::GObject.Object>(&ClassInit, &InstanceInit, \"{EscapeString(model.NativeType)}\");");
            output.AppendLine();
            output.AppendLine("    public static new global::GObject.Type GetGType() => GType;");
            output.AppendLine();
            output.AppendLine($"    public static new {typeName} NewWithProperties(global::GObject.ConstructArgument[] constructArguments)");
            output.AppendLine("    {");
            output.AppendLine("        var ptr = global::GObject.Internal.Object.NewWithProperties(GetGType(), constructArguments);");
            output.AppendLine("        if (!global::GObject.Internal.InstanceCache.TryGetObject(ptr, out var obj))");
            output.AppendLine($"            throw new global::System.Exception($\"Could not find {EscapeString(rawClassName)} instance for {{ptr}}.\");");
            output.AppendLine("        global::GObject.Internal.Object.Unref(ptr);");
            output.AppendLine($"        return ({typeName})obj;");
            output.AppendLine("    }");
            output.AppendLine();
            output.AppendLine($"    public static new {typeName} NewFromPointer(global::System.IntPtr ptr, bool ownsHandle) =>");
            output.AppendLine($"        ({typeName})global::GObject.Internal.InstanceWrapper.WrapHandle<{typeName}>(ptr, ownsHandle);");
            output.AppendLine();
            output.AppendLine($"    internal {typeName}(global::GObject.Internal.ObjectHandle handle) : base(handle)");
            output.AppendLine("    {");
            output.AppendLine("    }");
            output.AppendLine();
            output.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            output.AppendLine("    private static void ClassInit(global::System.IntPtr cls, global::System.IntPtr clsData)");
            output.AppendLine("    {");
            output.AppendLine("        var classDefinition = (global::GObject.Internal.ObjectClassUnmanaged*)cls;");
            output.AppendLine("        classDefinition->Dispose = &Dispose;");
            output.AppendLine("        classDefinition->Constructed = &Constructed;");
            output.AppendLine("        try");
            output.AppendLine("        {");
            output.AppendLine("            global::Giral.NativeProjectionInterop.Install(cls, &GetNativeProperty, &SetNativeProperty, [");
            foreach (var property in model.Properties)
            {
                output.AppendLine($"                new global::Giral.NativeProjectionProperty(\"{EscapeString(property.NativeName)}\", global::Giral.NativeValueKind.{property.Kind}, {(property.Writable ? "true" : "false")}, {(property.Nullable ? "true" : "false")}),");
            }
            output.AppendLine("            ]);");
            output.AppendLine("        }");
            output.AppendLine("        catch (global::System.Exception exception) { global::Giral.NativeProjectionInterop.Report(exception, \"ProjectionClassInit\"); }");
            output.AppendLine("    }");
            output.AppendLine();
            output.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            output.AppendLine("    private static void InstanceInit(global::System.IntPtr instance, global::System.IntPtr cls)");
            output.AppendLine("    {");
            output.AppendLine("    }");
            output.AppendLine();
            output.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            output.AppendLine("    private static void Dispose(global::System.IntPtr instance)");
            output.AppendLine("    {");
            output.AppendLine("        GetParentTypeClass()->Dispose(instance);");
            output.AppendLine("    }");
            output.AppendLine();
            output.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            output.AppendLine("    private static void Constructed(global::System.IntPtr instance)");
            output.AppendLine("    {");
            output.AppendLine("        if (!global::GObject.Internal.InstanceCache.TryGetObject(instance, out _))");
            output.AppendLine("        {");
            output.AppendLine("            var handle = new global::GObject.Internal.ObjectHandle(instance);");
            output.AppendLine($"            var obj = new {typeName}(handle);");
            output.AppendLine("            global::GObject.Internal.InstanceCache.AddToggleRef(obj);");
            output.AppendLine("        }");
            output.AppendLine("        GetParentTypeClass()->Constructed(instance);");
            output.AppendLine("    }");
            output.AppendLine();
            output.AppendLine("    private static global::GObject.Internal.ObjectClassUnmanaged* GetParentTypeClass()");
            output.AppendLine("    {");
            output.AppendLine("        var parentType = global::GObject.Internal.Functions.TypeParent(GType);");
            output.AppendLine("        return (global::GObject.Internal.ObjectClassUnmanaged*)global::GObject.Internal.TypeClass.Peek(parentType).DangerousGetHandle();");
            output.AppendLine("    }");
            output.AppendLine();
            output.AppendLine($"    private readonly global::Giral.ProjectionAttachment<{modelType}> state = new();");
            output.AppendLine($"    private static readonly (string Managed, string Native)[] Names = [{string.Join(", ", model.Properties.Select(p => $"(\"{EscapeString(p.ManagedName)}\", \"{EscapeString(p.NativeName)}\")"))}];");
            output.AppendLine();
            output.AppendLine($"    public void Attach({modelType} model, global::Giral.LifetimeScope lifetime) =>");
            output.AppendLine("        state.Attach(this, model, lifetime, Names);");
            output.AppendLine();
            output.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            output.AppendLine("    private static void GetNativeProperty(nint instance, uint propertyId, nint value, nint spec)");
            output.AppendLine("    {");
            output.AppendLine($"        {typeName}? self = null;");
            output.AppendLine("        try");
            output.AppendLine("        {");
            output.AppendLine($"            self = global::Giral.NativeProjectionInterop.Find<{typeName}>(instance);");
            output.AppendLine("            var model = self?.state.Model;");
            output.AppendLine("            if (model is null)");
            output.AppendLine("            {");
            output.AppendLine("                global::Giral.NativeProjectionInterop.SetDefault(spec, value);");
            output.AppendLine("                return;");
            output.AppendLine("            }");
            output.AppendLine("            switch (propertyId)");
            output.AppendLine("            {");
            for (var i = 0; i < model.Properties.Count; i++)
            {
                var p = model.Properties[i];
                output.AppendLine($"                case {i + 1}: global::Giral.NativeProjectionInterop.Set{p.Kind}(value, model.@{p.ManagedName}); return;");
            }
            output.AppendLine("                default: return;");
            output.AppendLine("            }");
            output.AppendLine("        }");
            output.AppendLine("        catch (global::System.Exception exception)");
            output.AppendLine("        {");
            output.AppendLine("            if (self is not null) self.state.ReportError(exception, \"GetProperty\");");
            output.AppendLine("            else global::Giral.NativeProjectionInterop.Report(exception, \"GetProperty\");");
            output.AppendLine("        }");
            output.AppendLine("    }");
            output.AppendLine();
            output.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            output.AppendLine("    private static void SetNativeProperty(nint instance, uint propertyId, nint value, nint spec)");
            output.AppendLine("    {");
            output.AppendLine($"        {typeName}? self = null;");
            output.AppendLine("        try");
            output.AppendLine("        {");
            output.AppendLine($"            self = global::Giral.NativeProjectionInterop.Find<{typeName}>(instance);");
            output.AppendLine("            var model = self?.state.Model;");
            output.AppendLine("            if (model is null) return;");
            output.AppendLine("            switch (propertyId)");
            output.AppendLine("            {");
            for (var i = 0; i < model.Properties.Count; i++)
            {
                var p = model.Properties[i];
                if (!p.Writable)
                    continue;
                var read = p.Kind == "String" && p.Nullable
                    ? "global::Giral.NativeProjectionInterop.GetString(value)"
                    : p.Kind == "String"
                        ? "(global::Giral.NativeProjectionInterop.GetString(value) ?? string.Empty)"
                        : $"global::Giral.NativeProjectionInterop.Get{p.Kind}(value)";
                output.AppendLine($"                case {i + 1}:");
                output.AppendLine($"                    model.@{p.ManagedName} = {read};");
                output.AppendLine($"                    if ((object)model is not global::System.ComponentModel.INotifyPropertyChanged) self!.Notify(\"{EscapeString(p.NativeName)}\");");
                output.AppendLine("                    return;");
            }
            output.AppendLine("                default: return;");
            output.AppendLine("            }");
            output.AppendLine("        }");
            output.AppendLine("        catch (global::System.Exception exception)");
            output.AppendLine("        {");
            output.AppendLine("            if (self is not null) self.state.ReportError(exception, \"SetProperty\");");
            output.AppendLine("            else global::Giral.NativeProjectionInterop.Report(exception, \"SetProperty\");");
            output.AppendLine("        }");
            output.AppendLine("    }");
            output.AppendLine("}");
            output.AppendLine("}");
        }
        return output.ToString();
    }

    private static string EmitTemplateFactories(IReadOnlyList<NativeTemplateFactoryContract> factories)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591");
        foreach (var f in factories)
        {
            sb.AppendLine();
            var vis = f.IsPublic ? "public" : "internal";
            var className = f.Name + "Factory";
            sb.AppendLine($"namespace Giral.Generated.{f.Namespace}");
            sb.AppendLine("{");
            sb.AppendLine($"{vis} sealed unsafe partial class {className} : global::Gtk.SignalListItemFactory, global::GObject.GTypeProvider, global::Giral.IItemTemplateFactory<{f.ItemTypeName}>");
            sb.AppendLine("{");
            sb.AppendLine($"    private static readonly global::GObject.Type GType = global::GObject.Internal.SubclassRegistrar.Register<{className}, global::Gtk.SignalListItemFactory>(&ClassInit, &InstanceInit, \"{EscapeString(f.NativeType)}\");");
            sb.AppendLine("    public static new global::GObject.Type GetGType() => GType;");
            sb.AppendLine($"    public static new {className} NewWithProperties(global::GObject.ConstructArgument[] constructArguments)");
            sb.AppendLine("    {");
            sb.AppendLine("        var ptr = global::GObject.Internal.Object.NewWithProperties(GetGType(), constructArguments);");
            sb.AppendLine("        if (!global::GObject.Internal.InstanceCache.TryGetObject(ptr, out var obj))");
            sb.AppendLine($"            throw new global::System.Exception($\"Could not find {EscapeString(className)} instance for {{ptr}}.\");");
            sb.AppendLine("        global::GObject.Internal.Object.Unref(ptr);");
            sb.AppendLine($"        return ({className})obj;");
            sb.AppendLine("    }");
            sb.AppendLine($"    public static new {className} NewFromPointer(global::System.IntPtr ptr, bool ownsHandle) =>");
            sb.AppendLine($"        ({className})global::GObject.Internal.InstanceWrapper.WrapHandle<{className}>(ptr, ownsHandle);");
            sb.AppendLine($"    internal {className}(global::Gtk.Internal.SignalListItemFactoryHandle handle) : base(handle)");
            sb.AppendLine("    {");
            sb.AppendLine("    }");
            sb.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            sb.AppendLine("    private static void ClassInit(global::System.IntPtr cls, global::System.IntPtr clsData)");
            sb.AppendLine("    {");
            sb.AppendLine("        var classDefinition = (global::GObject.Internal.ObjectClassUnmanaged*)cls;");
            sb.AppendLine("        classDefinition->Dispose = &Dispose;");
            sb.AppendLine("        classDefinition->Constructed = &Constructed;");
            sb.AppendLine("    }");
            sb.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            sb.AppendLine("    private static void InstanceInit(global::System.IntPtr instance, global::System.IntPtr cls)");
            sb.AppendLine("    {");
            sb.AppendLine("    }");
            sb.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            sb.AppendLine("    private static void Dispose(global::System.IntPtr instance)");
            sb.AppendLine("    {");
            sb.AppendLine("        GetParentTypeClass()->Dispose(instance);");
            sb.AppendLine("    }");
            sb.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            sb.AppendLine("    private static void Constructed(global::System.IntPtr instance)");
            sb.AppendLine("    {");
            sb.AppendLine("        if (!global::GObject.Internal.InstanceCache.TryGetObject(instance, out _))");
            sb.AppendLine("        {");
            sb.AppendLine("            var handle = new global::Gtk.Internal.SignalListItemFactoryHandle(instance);");
            sb.AppendLine($"            var obj = new {className}(handle);");
            sb.AppendLine("            global::GObject.Internal.InstanceCache.AddToggleRef(obj);");
            sb.AppendLine("        }");
            sb.AppendLine("        GetParentTypeClass()->Constructed(instance);");
            sb.AppendLine("    }");
            sb.AppendLine("    private static global::GObject.Internal.ObjectClassUnmanaged* GetParentTypeClass()");
            sb.AppendLine("    {");
            sb.AppendLine("        var parentType = global::GObject.Internal.Functions.TypeParent(GType);");
            sb.AppendLine("        return (global::GObject.Internal.ObjectClassUnmanaged*)global::GObject.Internal.TypeClass.Peek(parentType).DangerousGetHandle();");
            sb.AppendLine("    }");
            sb.AppendLine($"    private readonly global::Giral.Internal.TemplateFactoryAdapter<{f.ItemTypeName}, {f.ViewTypeName}> _adapter = new();");
            sb.AppendLine("    public global::Gtk.ListItemFactory NativeFactory => this;");
            sb.AppendLine($"    global::Giral.Internal.ITemplateFactoryBridge<{f.ItemTypeName}> global::Giral.IItemTemplateFactory<{f.ItemTypeName}>.Bridge => _adapter;");
            sb.AppendLine("    public void AttachContext(global::Giral.ViewContext context) => _adapter.AttachContext(this, context);");
            sb.AppendLine("}");
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    private static string EmitViewHosts(IReadOnlyList<NativeViewHostContract> hosts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591");
        foreach (var h in hosts)
        {
            sb.AppendLine();
            var vis = h.IsPublic ? "public" : "internal";
            var className = h.Name + "Host";
            sb.AppendLine($"namespace Giral.Generated.{h.Namespace}");
            sb.AppendLine("{");
            var ifaceClause = h.ViewModelTypeName is { } vmType
                ? $", global::Giral.IViewModelHost<{vmType}>"
                : string.Empty;
            sb.AppendLine($"{vis} sealed unsafe partial class {className} : global::Giral.ViewHost, global::GObject.GTypeProvider{ifaceClause}");
            sb.AppendLine("{");
            sb.AppendLine($"    private static readonly global::GObject.Type GType = global::GObject.Internal.SubclassRegistrar.Register<{className}, global::Giral.ViewHost>(&ClassInit, &InstanceInit, \"{EscapeString(h.NativeType)}\");");
            sb.AppendLine("    public static new global::GObject.Type GetGType() => GType;");
            sb.AppendLine($"    public static new {className} NewWithProperties(global::GObject.ConstructArgument[] constructArguments)");
            sb.AppendLine("    {");
            sb.AppendLine("        var ptr = global::GObject.Internal.Object.NewWithProperties(GetGType(), constructArguments);");
            sb.AppendLine("        if (!global::GObject.Internal.InstanceCache.TryGetObject(ptr, out var obj))");
            sb.AppendLine($"            throw new global::System.Exception($\"Could not find {EscapeString(className)} instance for {{ptr}}.\");");
            sb.AppendLine("        global::GObject.Internal.Object.RefSink(ptr);");
            sb.AppendLine("        global::GObject.Internal.Object.Unref(ptr);");
            sb.AppendLine($"        return ({className})obj;");
            sb.AppendLine("    }");
            sb.AppendLine($"    public static new {className} NewFromPointer(global::System.IntPtr ptr, bool ownsHandle) =>");
            sb.AppendLine($"        ({className})global::GObject.Internal.InstanceWrapper.WrapHandle<{className}>(ptr, ownsHandle);");
            sb.AppendLine($"    internal {className}(global::Gtk.Internal.WidgetHandle handle) : base(handle)");
            sb.AppendLine("    {");
            if (h.IsLazy)
                sb.AppendLine("        Lazy = true;");
            sb.AppendLine("    }");
            sb.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            sb.AppendLine("    private static void ClassInit(global::System.IntPtr cls, global::System.IntPtr clsData)");
            sb.AppendLine("    {");
            sb.AppendLine("        var classDefinition = (global::GObject.Internal.ObjectClassUnmanaged*)cls;");
            sb.AppendLine("        classDefinition->Dispose = &Dispose;");
            sb.AppendLine("        classDefinition->Constructed = &Constructed;");
            sb.AppendLine("    }");
            sb.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            sb.AppendLine("    private static void InstanceInit(global::System.IntPtr instance, global::System.IntPtr cls)");
            sb.AppendLine("    {");
            sb.AppendLine("    }");
            sb.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            sb.AppendLine("    private static void Dispose(global::System.IntPtr instance)");
            sb.AppendLine("    {");
            sb.AppendLine("        GetParentTypeClass()->Dispose(instance);");
            sb.AppendLine("    }");
            sb.AppendLine("    [global::System.Runtime.InteropServices.UnmanagedCallersOnly]");
            sb.AppendLine("    private static void Constructed(global::System.IntPtr instance)");
            sb.AppendLine("    {");
            sb.AppendLine("        if (!global::GObject.Internal.InstanceCache.TryGetObject(instance, out _))");
            sb.AppendLine("        {");
            sb.AppendLine("            var handle = new global::Gtk.Internal.WidgetHandle(instance);");
            sb.AppendLine($"            var obj = new {className}(handle);");
            sb.AppendLine("            global::GObject.Internal.InstanceCache.AddToggleRef(obj);");
            sb.AppendLine("        }");
            sb.AppendLine("        GetParentTypeClass()->Constructed(instance);");
            sb.AppendLine("    }");
            sb.AppendLine("    private static global::GObject.Internal.ObjectClassUnmanaged* GetParentTypeClass()");
            sb.AppendLine("    {");
            sb.AppendLine("        var parentType = global::GObject.Internal.Functions.TypeParent(GType);");
            sb.AppendLine("        return (global::GObject.Internal.ObjectClassUnmanaged*)global::GObject.Internal.TypeClass.Peek(parentType).DangerousGetHandle();");
            sb.AppendLine("    }");
            sb.AppendLine($"    public {h.ViewTypeName}? View => MountedView as {h.ViewTypeName};");
            if (h.ViewModelTypeName is { } modelType)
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
            sb.AppendLine($"    protected override global::System.Type DefaultViewType => typeof({h.ViewTypeName});");
            if (h.ImplementsFeatureScope)
                sb.AppendLine($"    protected override global::System.Action<global::Microsoft.Extensions.DependencyInjection.IServiceCollection>? DefaultFeatureConfigurator => {h.ViewTypeName}.ConfigureServices;");
            sb.AppendLine($"    protected override global::Giral.IManagedView CreateDefaultView(global::System.IServiceProvider services) =>");
            sb.AppendLine($"        global::Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<{h.ViewTypeName}>(services);");
            sb.AppendLine($"    public new global::System.Threading.Tasks.ValueTask<{h.ViewTypeName}> LoadAsync(");
            sb.AppendLine("        global::System.Threading.CancellationToken cancellationToken = default) =>");
            sb.AppendLine($"        LoadTypedAsync<{h.ViewTypeName}>(cancellationToken);");
            sb.AppendLine("}");
            sb.AppendLine("}");
        }
        return sb.ToString();
    }

    private static string EmitExports(
        IReadOnlyList<NativeModelContract> models,
        IReadOnlyList<NativeComponentContract> components,
        IReadOnlyList<NativeTemplateFactoryContract> templateFactories,
        IReadOnlyList<NativeViewHostContract> viewHosts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        foreach (var component in components)
        {
            AppendExport(sb, component.Namespace, component.Name, component.NativeType, component.ManagedType, "Component");
        }
        foreach (var model in models)
        {
            AppendExport(sb, model.Namespace, model.Name, model.NativeType, model.ManagedType, "Projection");
        }
        foreach (var factory in templateFactories)
        {
            AppendExport(sb, factory.Namespace, factory.Name, factory.NativeType, factory.ManagedType, "TemplateFactory");
        }
        foreach (var host in viewHosts)
        {
            AppendExport(sb, host.Namespace, host.Name, host.NativeType, host.ManagedType, "ViewHost");
        }
        return sb.ToString();
    }

    private static void AppendExport(
        StringBuilder sb,
        string girNamespace,
        string girName,
        string nativeType,
        string managedType,
        string kindName)
    {
        sb.Append("[assembly: global::Giral.Internal.GiralNativeType(")
            .Append('"').Append(EscapeString(girNamespace)).Append("\", ")
            .Append('"').Append(EscapeString(girName)).Append("\", ")
            .Append('"').Append(EscapeString(nativeType)).Append("\", ")
            .Append('"').Append(EscapeString(managedType)).Append("\", ")
            .Append("global::Giral.Internal.GiralNativeTypeKind.").Append(kindName)
            .AppendLine(")]");
    }

    private static string EscapeString(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
