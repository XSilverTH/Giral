using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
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
    public string DefineConstants { get; set; } = "";
    public ITaskItem[] Sources { get; set; } = [];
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
            var mapPath = Path.Combine(output, "NativeModels.giral-types");
            var sourcePaths = Sources.Select(item => ResolveItem(item, project)).Distinct(PathComparer).OrderBy(path => path, PathComparer).ToArray();
            var referencePaths = References.Select(item => ResolveItem(item, project)).Distinct(PathComparer).OrderBy(path => path, PathComparer).ToArray();
            foreach (var source in sourcePaths)
                if (!File.Exists(source)) throw new FileNotFoundException($"C# source '{source}' was not found.", source);
            foreach (var reference in referencePaths)
                if (!File.Exists(reference)) throw new FileNotFoundException($"C# reference '{reference}' was not found.", reference);

            var parseOptions = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: ParseConstants(DefineConstants));
            var syntaxTrees = sourcePaths.Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), parseOptions, path)).ToArray();
            var metadataReferences = referencePaths.Select(path => MetadataReference.CreateFromFile(path)).ToArray();
            var compilation = CSharpCompilation.Create("Giral.NativeModels", syntaxTrees, metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var models = NativeModelSchema.Read(compilation);
            var expected = new HashSet<string>(PathComparer);
            var typelibPaths = new List<string>();

            if (models.Count != 0)
            {
                var generatedSource = NativeModelEmitter.Emit(models);
                var typeMap = string.Join("\n", models.OrderBy(model => "Giral" + model.Namespace + model.Name, StringComparer.Ordinal)
                    .Select(model => $"Giral{model.Namespace}{model.Name}\tGiral.Generated.{model.Namespace}.{model.Name}Projection")) + "\n";
                StableWrite(compilePath, Encoding.UTF8.GetBytes(generatedSource));
                StableWrite(mapPath, Encoding.UTF8.GetBytes(typeMap));
                expected.UnionWith([compilePath, mapPath]);
                var toolFingerprint = FileFingerprint(GirCompiler);
                var compilerFingerprint = Encoding.UTF8.GetBytes(toolFingerprint);
                foreach (var (modelNamespace, girText) in NativeModelSchema.CreateGirs(models))
                {
                    var stem = modelNamespace + "-1.0";
                    var girPath = Path.Combine(typelibDirectory, stem + ".gir");
                    var typelibPath = Path.Combine(typelibDirectory, stem + ".typelib");
                    var stampPath = Path.Combine(typelibDirectory, stem + ".hash");
                    var girBytes = Encoding.UTF8.GetBytes(girText);
                    var fingerprint = Hash(compilerFingerprint.Concat(girBytes).ToArray());
                    StableWrite(girPath, girBytes);
                    expected.UnionWith([girPath, typelibPath, stampPath]);
                    if (!File.Exists(typelibPath) || !File.Exists(stampPath) || File.ReadAllText(stampPath) != fingerprint)
                    {
                        RunCompiler(girPath, typelibPath, project);
                        if (!File.Exists(typelibPath)) throw new InvalidOperationException($"g-ir-compiler did not produce '{typelibPath}'.");
                        StableWrite(stampPath, Encoding.UTF8.GetBytes(fingerprint));
                    }
                    typelibPaths.Add(typelibPath);
                }
                CompileFiles = [new TaskItem(compilePath)];
                TypeMapFiles = [new TaskItem(mapPath)];
                TypelibFiles = typelibPaths.OrderBy(path => path, PathComparer).Select(path => new TaskItem(path)).ToArray();
            }
            else
            {
                foreach (var path in new[] { compilePath, mapPath })
                    if (File.Exists(path)) File.Delete(path);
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

    private void RunCompiler(string gir, string typelib, string workingDirectory)
    {
        var start = new ProcessStartInfo(GirCompiler) { WorkingDirectory = workingDirectory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--output");
        start.ArgumentList.Add(typelib);
        start.ArgumentList.Add(gir);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start g-ir-compiler '{GirCompiler}'.");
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

    private static void StableWrite(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }
}
