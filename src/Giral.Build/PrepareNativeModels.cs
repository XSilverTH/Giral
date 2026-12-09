using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Giral.NativeSchema;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Giral.Build;

public sealed class PrepareNativeModels : Microsoft.Build.Utilities.Task
{
    [Required] public string ProjectDirectory { get; set; } = "";
    [Required] public string OutputDirectory { get; set; } = "";
    [Required] public string GirCompiler { get; set; } = "";
    public string AssemblyName { get; set; } = "";
    public string NativeNamespace { get; set; } = "";
    public string DefineConstants { get; set; } = "";
    public ITaskItem[] Sources { get; set; } = [];
    public ITaskItem[] ReferencedTypelibFiles { get; set; } = [];
    public ITaskItem[] References { get; set; } = [];
    [Output] public ITaskItem[] CompileFiles { get; private set; } = [];
    [Output] public ITaskItem[] TypeMapFiles { get; private set; } = [];
    [Output] public ITaskItem[] TypelibFiles { get; private set; } = [];
    [Output] public ITaskItem[] WrittenFiles { get; private set; } = [];

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public override bool Execute()
    {
        try
        {
            var project = Path.GetFullPath(ProjectDirectory);
            var output = Path.GetFullPath(OutputDirectory, project);
            var typelibDirectory = Path.Combine(output, "typelibs");
            Directory.CreateDirectory(output);
            Directory.CreateDirectory(typelibDirectory);
            var compilePath = Path.Combine(output, "NativeModels.g.cs");
            var templateFactoryCompilePath = Path.Combine(output, "TemplateFactories.g.cs");
            var viewHostCompilePath = Path.Combine(output, "ViewHosts.g.cs");
            var subclassesPath = Path.Combine(output, "NativeSubclasses.g.cs");
            foreach (var stalePath in new[] { compilePath, templateFactoryCompilePath, viewHostCompilePath })
                if (File.Exists(stalePath)) File.Delete(stalePath);

            var mapPath = Path.Combine(output, "NativeModels.giral-types");
            var sourcePaths = Sources.Select(item => ResolveItem(item, project))
                .Where(path => !PathComparer.Equals(path, subclassesPath))
                .Distinct(PathComparer)
                .OrderBy(path => path, PathComparer)
                .ToArray();
            var referencePaths = References.Select(item => ResolveItem(item, project)).Distinct(PathComparer).OrderBy(path => path, PathComparer).ToArray();
            var referencedTypelibPaths = ReferencedTypelibFiles.Select(item => ResolveItem(item, project)).Distinct(PathComparer).OrderBy(path => path, PathComparer).ToArray();
            foreach (var source in sourcePaths)
                if (!File.Exists(source)) throw new FileNotFoundException($"C# source '{source}' was not found.", source);
            foreach (var reference in referencePaths)
                if (!File.Exists(reference)) throw new FileNotFoundException($"C# reference '{reference}' was not found.", reference);
            foreach (var typelib in referencedTypelibPaths)
                if (!File.Exists(typelib)) throw new FileNotFoundException($"Referenced typelib '{typelib}' was not found.", typelib);

            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: ParseConstants(DefineConstants));
            var syntaxTrees = sourcePaths.Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), parseOptions, path)).ToArray();
            var metadataReferences = referencePaths.Select(path => MetadataReference.CreateFromFile(path)).ToArray();
            var assemblyName = string.IsNullOrWhiteSpace(AssemblyName) ? "Giral.NativeModels" : AssemblyName;
            var compilation = CSharpCompilation.Create(assemblyName, syntaxTrees, metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var schemaErrors = new List<NativeSchemaError>();
            var models = NativeSchemaDiscovery.ReadModels(compilation, NativeNamespace, schemaErrors);
            var components = NativeSchemaDiscovery.ReadComponents(compilation, NativeNamespace, schemaErrors);
            var templateFactories = NativeSchemaDiscovery.ReadTemplateFactories(compilation, NativeNamespace, schemaErrors);
            var viewHosts = NativeSchemaDiscovery.ReadViewHosts(compilation, NativeNamespace, schemaErrors);
            if (schemaErrors.Count > 0)
            {
                foreach (var error in schemaErrors)
                    LogRoslynError("GIRAL002", error.Location, error.Message);
                return false;
            }

            var expected = new HashSet<string>(PathComparer);
            var typelibPaths = new List<string>();
            var includedDirectories = referencedTypelibPaths.Select(path => Path.GetDirectoryName(path)!).Distinct(PathComparer).OrderBy(path => path, PathComparer).ToArray();
            var referencedFingerprint = referencedTypelibPaths.Length == 0 ? "" : string.Join("\n", referencedTypelibPaths.Select(path =>
                path + ":" + Hash(File.ReadAllBytes(path)) + ":" +
                (File.Exists(Path.ChangeExtension(path, ".gir")) ? Hash(File.ReadAllBytes(Path.ChangeExtension(path, ".gir"))) : "missing")));

            if (models.Count != 0 || templateFactories.Count != 0 || viewHosts.Count != 0)
            {
                StableWrite(subclassesPath, Encoding.UTF8.GetBytes(EmitNativeSubclasses(models, templateFactories, viewHosts)));
                expected.Add(subclassesPath);
                CompileFiles = [new TaskItem(subclassesPath)];
            }
            else
            {
                if (File.Exists(subclassesPath)) File.Delete(subclassesPath);
                CompileFiles = [];
            }
            if (models.Count != 0 || components.Count != 0 || templateFactories.Count != 0 || viewHosts.Count != 0)
            {
                var typeMapEntries = models.Select(model => (model.NativeType, model.ManagedType))
                    .Concat(components.Select(component => (component.NativeType, component.ManagedType)))
                    .Concat(templateFactories.Select(factory => (factory.NativeType, factory.ManagedType)))
                    .Concat(viewHosts.Select(host => (host.NativeType, host.ManagedType)))
                    .OrderBy(entry => entry.Item1, StringComparer.Ordinal);
                StableWrite(mapPath, Encoding.UTF8.GetBytes(string.Join("\n", typeMapEntries.Select(entry => $"{entry.Item1}\t{entry.Item2}")) + "\n"));
                expected.Add(mapPath);
                TypeMapFiles = [new TaskItem(mapPath)];

                var girs = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (var (girNamespace, girText) in NativeModelSchema.CreateGirs(models))
                    girs.Add(girNamespace, girText);
                foreach (var (girNamespace, girText) in NativeComponentSchema.CreateGirs(components))
                {
                    if (girs.TryGetValue(girNamespace, out var existing))
                        girs[girNamespace] = MergeGirs(girNamespace, existing, girText);
                    else
                        girs.Add(girNamespace, girText);
                }
                foreach (var (girNamespace, girText) in NativeComponentSchema.CreateTemplateFactoryGirs(templateFactories))
                {
                    if (girs.TryGetValue(girNamespace, out var existing))
                        girs[girNamespace] = MergeGirs(girNamespace, existing, girText);
                    else
                        girs.Add(girNamespace, girText);
                }
                foreach (var (girNamespace, girText) in NativeComponentSchema.CreateViewHostGirs(viewHosts))
                {
                    if (girs.TryGetValue(girNamespace, out var existing))
                        girs[girNamespace] = MergeGirs(girNamespace, existing, girText);
                    else
                        girs.Add(girNamespace, girText);
                }
                var toolFingerprint = FileFingerprint(GirCompiler);
                var compilerFingerprint = Encoding.UTF8.GetBytes(toolFingerprint);
                foreach (var (girNamespace, girText) in girs)
                {
                    var stem = girNamespace + "-1.0";
                    var girPath = Path.Combine(typelibDirectory, stem + ".gir");
                    var typelibPath = Path.Combine(typelibDirectory, stem + ".typelib");
                    var stampPath = Path.Combine(typelibDirectory, stem + ".hash");
                    var girBytes = Encoding.UTF8.GetBytes(girText);
                    var fingerprint = Hash(compilerFingerprint.Concat(Encoding.UTF8.GetBytes(referencedFingerprint)).Concat(girBytes).ToArray());
                    StableWrite(girPath, girBytes);
                    expected.UnionWith([girPath, typelibPath, stampPath]);
                    if (!File.Exists(typelibPath) || !File.Exists(stampPath) || File.ReadAllText(stampPath) != fingerprint)
                    {
                        RunCompiler(girPath, typelibPath, project, includedDirectories);
                        if (!File.Exists(typelibPath)) throw new InvalidOperationException($"g-ir-compiler did not produce '{typelibPath}'.");
                        StableWrite(stampPath, Encoding.UTF8.GetBytes(fingerprint));
                    }
                    typelibPaths.Add(typelibPath);
                }
                TypelibFiles = typelibPaths.OrderBy(path => path, PathComparer).Select(path => new TaskItem(path)).ToArray();
            }
            else
            {
                if (File.Exists(mapPath)) File.Delete(mapPath);
            }

            foreach (var path in Directory.EnumerateFiles(typelibDirectory, "*", SearchOption.AllDirectories).ToArray())
                if (!expected.Contains(path)) File.Delete(path);
            WrittenFiles = expected.Select(path => new TaskItem(path)).ToArray();
            return true;
        }
        catch (Exception ex)
        {
            Log.LogError($"GIRAL002: {ex.Message}");
            return false;
        }
    }

    private void LogRoslynError(string code, Location? location, string message)
    {
        if (location is not null && location.IsInSource)
        {
            var span = location.GetLineSpan();
            if (span.IsValid && !string.IsNullOrEmpty(span.Path))
            {
                Log.LogError(
                    null,
                    code,
                    null,
                    span.Path,
                    span.StartLinePosition.Line + 1,
                    span.StartLinePosition.Character + 1,
                    span.EndLinePosition.Line + 1,
                    span.EndLinePosition.Character + 1,
                    message);
                return;
            }
        }
        Log.LogError($"{code}: {message}");
    }

    private static string MergeGirs(string girNamespace, string firstText, string secondText)
    {
        XNamespace gir = "http://www.gtk.org/introspection/core/1.0";
        XNamespace c = "http://www.gtk.org/introspection/c/1.0";
        var first = XDocument.Parse(firstText);
        var second = XDocument.Parse(secondText);
        var repository = first.Root ?? throw new InvalidOperationException($"GIR for namespace '{girNamespace}' has no repository.");
        var otherRepository = second.Root ?? throw new InvalidOperationException($"GIR for namespace '{girNamespace}' has no repository.");
        var ns = repository.Element(gir + "namespace") ?? throw new InvalidOperationException($"GIR for namespace '{girNamespace}' has no namespace element.");
        var otherNs = otherRepository.Element(gir + "namespace") ?? throw new InvalidOperationException($"GIR for namespace '{girNamespace}' has no namespace element.");
        if ((string?)ns.Attribute("version") != (string?)otherNs.Attribute("version"))
            throw new InvalidOperationException($"Cannot merge incompatible GIR versions for namespace '{girNamespace}'.");

        foreach (var include in otherRepository.Elements(gir + "include"))
            if (!repository.Elements(gir + "include").Any(existing =>
                    (string?)existing.Attribute("name") == (string?)include.Attribute("name") &&
                    (string?)existing.Attribute("version") == (string?)include.Attribute("version")))
                ns.AddBeforeSelf(new XElement(include));

        var nativeTypes = new HashSet<string>(ns.Elements().Select(element => (string?)element.Attribute(c + "type")).OfType<string>(), StringComparer.Ordinal);
        var girNames = new HashSet<string>(ns.Elements().Select(element => (string?)element.Attribute("name")).OfType<string>(), StringComparer.Ordinal);
        foreach (var element in otherNs.Elements())
        {
            var nativeType = (string?)element.Attribute(c + "type");
            var name = (string?)element.Attribute("name");
            if ((nativeType is not null && !nativeTypes.Add(nativeType)) || (name is not null && !girNames.Add(name)))
                throw new InvalidOperationException($"Cannot merge GIR namespace '{girNamespace}': duplicate native class '{nativeType ?? name}'.");
            ns.Add(new XElement(element));
        }
        return first.ToString(SaveOptions.DisableFormatting) + "\n";
    }

    private void RunCompiler(string gir, string typelib, string workingDirectory, IReadOnlyList<string> includedDirectories)
    {
        var start = new ProcessStartInfo(GirCompiler) { WorkingDirectory = workingDirectory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--output");
        start.ArgumentList.Add(typelib);
        foreach (var directory in includedDirectories)
        {
            start.ArgumentList.Add("--includedir");
            start.ArgumentList.Add(directory);
        }
        start.ArgumentList.Add(gir);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{GirCompiler}'.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        System.Threading.Tasks.Task.WaitAll(stdoutTask, stderrTask);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"g-ir-compiler failed with exit code {process.ExitCode}.{Environment.NewLine}{stdoutTask.Result}{stderrTask.Result}".TrimEnd());
    }

    private static string[] ParseConstants(string constants) => constants.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();

    private static string ResolveItem(ITaskItem item, string project)
    {
        var path = item.GetMetadata("FullPath");
        return Path.GetFullPath(string.IsNullOrEmpty(path) ? item.ItemSpec : path, project);
    }

    private static string FileFingerprint(string executable)
    {
        var resolved = FindOnPath(executable) ?? executable;
        if (!File.Exists(resolved)) throw new FileNotFoundException($"GIR compiler '{executable}' was not found.", executable);
        return resolved + ":" + Hash(File.ReadAllBytes(resolved));
    }

    private static string? FindOnPath(string executable)
    {
        if (Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar))
            return File.Exists(executable) ? Path.GetFullPath(executable) : null;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, executable);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string EmitNativeSubclasses(
        IReadOnlyList<NativeModelContract> models,
        IReadOnlyList<NativeTemplateFactoryContract> templateFactories,
        IReadOnlyList<NativeViewHostContract> viewHosts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591");

        foreach (var model in models)
        {
            sb.AppendLine();
            var typeName = EscapeIdentifier(model.Name + "Projection");
            sb.AppendLine($"namespace Giral.Generated.{model.Namespace}");
            sb.AppendLine("{");
            sb.AppendLine($"[global::GObject.Subclass<global::GObject.Object>(\"{EscapeString(model.NativeType)}\")]");
            sb.AppendLine($"internal sealed unsafe partial class {typeName} : global::GObject.Object {{ }}");
            sb.AppendLine("}");
        }

        foreach (var f in templateFactories)
        {
            sb.AppendLine();
            var vis = f.IsPublic ? "public" : "internal";
            var className = EscapeIdentifier(f.Name + "Factory");
            sb.AppendLine($"namespace Giral.Generated.{f.Namespace}");
            sb.AppendLine("{");
            sb.AppendLine($"[global::GObject.Subclass<global::Gtk.SignalListItemFactory>(\"{EscapeString(f.NativeType)}\")]");
            sb.AppendLine($"{vis} sealed partial class {className} : global::Gtk.SignalListItemFactory {{ }}");
            sb.AppendLine("}");
        }

        foreach (var h in viewHosts)
        {
            sb.AppendLine();
            var vis = h.IsPublic ? "public" : "internal";
            var className = EscapeIdentifier(h.Name + "Host");
            sb.AppendLine($"namespace Giral.Generated.{h.Namespace}");
            sb.AppendLine("{");
            sb.AppendLine($"[global::GObject.Subclass<global::Giral.ViewHost>(\"{EscapeString(h.NativeType)}\")]");
            sb.AppendLine($"{vis} sealed partial class {className} : global::Giral.ViewHost {{ }}");
            sb.AppendLine("}");
        }

        return sb.ToString();
    }

    private static string EscapeIdentifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string EscapeString(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void StableWrite(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, true);
    }
}
