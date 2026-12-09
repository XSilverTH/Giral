using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Giral.Build;

public sealed class PrepareBlueprint : Microsoft.Build.Utilities.Task
{
    public const string CompiledMetadataExtension = ".giralbp";

    [Required] public string ProjectDirectory { get; set; } = "";
    [Required] public string OutputDirectory { get; set; } = "";
    [Required] public string Prefix { get; set; } = "";
    [Required] public string BlueprintCompiler { get; set; } = "";
    [Required] public string ResourceCompiler { get; set; } = "";
    public ITaskItem[] Blueprints { get; set; } = [];
    public ITaskItem[] Assets { get; set; } = [];
    public ITaskItem[] TypeMapFiles { get; set; } = [];
    public ITaskItem[] TypelibFiles { get; set; } = [];
    [Output] public ITaskItem[] MetadataFiles { get; private set; } = [];
    [Output] public ITaskItem[] CompileFiles { get; private set; } = [];
    [Output] public ITaskItem[] Resource { get; private set; } = [];
    [Output] public ITaskItem[] WrittenFiles { get; private set; } = [];

    public override bool Execute()
    {
        try
        {
            var project = Path.GetFullPath(ProjectDirectory);
            var output = Path.GetFullPath(OutputDirectory, project);
            var compiledDirectory = Path.Combine(output, "compiled");
            var metadataDirectory = Path.Combine(output, "metadata");
            Directory.CreateDirectory(compiledDirectory);
            Directory.CreateDirectory(metadataDirectory);
            var typelibPaths = TypelibFiles.Select(item => ResolveItem(item, project)).Distinct(PathComparer).OrderBy(path => path, PathComparer).ToArray();
            var managedTypes = ReadTypeMap(TypeMapFiles, project);
            var typelibFingerprint = string.Join("\n", typelibPaths.Select(path => path + ":" + (File.Exists(path) ? Hash(File.ReadAllBytes(path)) : "missing")));
            var blueprintCompilerFingerprint = Blueprints.Length == 0 ? "" : FileFingerprint(BlueprintCompiler);
            var typeMapFingerprint = string.Join("\n", managedTypes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));
            var typelibDirectories = typelibPaths.Select(path => Path.GetDirectoryName(path)!).Distinct(PathComparer).ToArray();
            var records = new List<BlueprintRecord>(Blueprints.Length);
            foreach (var item in Blueprints)
            {
                var logical = LogicalPath(item, project);
                if (!logical.EndsWith(".blp", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Blueprint input '{logical}' must have a .blp extension.");
                var source = ResolveItem(item, project);
                if (!File.Exists(source)) throw new FileNotFoundException($"Blueprint input '{logical}' was not found.", source);
                var compilerXmlPath = Path.Combine(compiledDirectory, logical + ".ui");
                var runtimeXmlPath = Path.Combine(compiledDirectory, logical[..^Path.GetExtension(logical).Length] + ".ui");
                var metadataPath = Path.Combine(metadataDirectory, logical + CompiledMetadataExtension);
                Directory.CreateDirectory(Path.GetDirectoryName(compilerXmlPath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(runtimeXmlPath)!);
                Directory.CreateDirectory(Path.GetDirectoryName(metadataPath)!);
                var sourceBytes = File.ReadAllBytes(source);
                var fingerprint = Hash(sourceBytes) + "\n" + blueprintCompilerFingerprint + "\n" + typelibFingerprint + "\n" + typeMapFingerprint + "\ncompile\n" + logical + "\n" + source;
                var stamp = compilerXmlPath + ".hash";
                if (!File.Exists(compilerXmlPath) || !File.Exists(stamp) || File.ReadAllText(stamp) != fingerprint)
                {
                    var arguments = new List<string> { "compile", "--output", compilerXmlPath };
                    foreach (var directory in typelibDirectories)
                    {
                        arguments.Add("--typelib-path");
                        arguments.Add(directory);
                    }
                    arguments.Add(source);
                    Run(BlueprintCompiler, arguments, project, $"Blueprint compiler failed for '{logical}'.");
                    if (!File.Exists(compilerXmlPath)) throw new InvalidOperationException($"Blueprint compiler did not produce '{compilerXmlPath}'.");
                    StableWrite(stamp, Encoding.UTF8.GetBytes(fingerprint));
                }
                var document = XDocument.Load(compilerXmlPath, LoadOptions.PreserveWhitespace);
                if (document.Root?.Name != "interface") throw new InvalidOperationException($"Blueprint compiler output for '{logical}' has no interface root.");
                var root = document.Root;
                ApplyManagedTypes(root, managedTypes);
                var hasTemplate = root.Elements("template").Any();
                if (!hasTemplate)
                    AssignSyntheticIds(root);

                AttachTranslationLines(root, Encoding.UTF8.GetString(sourceBytes));
                root.SetAttributeValue("giral-source", logical.Replace('\\', '/'));
                root.SetAttributeValue("giral-resource", ResourcePath(Prefix, logical));
                StableWrite(metadataPath, Serialize(document));
                root.SetAttributeValue("giral-source", null);
                root.SetAttributeValue("giral-resource", null);
                foreach (var obj in root.DescendantsAndSelf("object"))
                    obj.SetAttributeValue("giral-managed", null);
                foreach (var element in root.Descendants())
                    element.SetAttributeValue("giral-line", null);

                if (!hasTemplate)
                    foreach (var signal in root.Descendants("signal").ToArray())
                        signal.Remove();
                StableWrite(runtimeXmlPath, Serialize(document));
                records.Add(new BlueprintRecord(logical, source, compilerXmlPath, runtimeXmlPath, metadataPath));
            }

            var assetRecords = DeduplicateAssets(
                Assets.Select(item => (Logical: LogicalPath(item, project), Source: ResolveItem(item, project))));
            var aliases = records.Select(r => r.Logical[..^Path.GetExtension(r.Logical).Length] + ".ui")
                .Concat(assetRecords.Select(a => a.Logical)).ToList();
            EnsureUnique(aliases);
            foreach (var asset in assetRecords)
                if (!File.Exists(asset.Source)) throw new FileNotFoundException($"Asset '{asset.Logical}' was not found.", asset.Source);

            var manifest = Path.Combine(output, "resources.xml");
            var resource = Path.Combine(output, "Giral.gresource");
            var expected = new HashSet<string>(records.SelectMany(r => new[] { r.MetadataPath, r.CompilerXmlPath, r.CompilerXmlPath + ".hash", r.RuntimeXmlPath }), PathComparer);
            if (records.Count != 0 || assetRecords.Count != 0)
            {
                var manifestText = BuildManifest(Prefix, records, assetRecords);
                StableWrite(manifest, Encoding.UTF8.GetBytes(manifestText));
                var resourceInputs = string.Join("\n", records.Select(r => r.Logical + ":" + Hash(File.ReadAllBytes(r.RuntimeXmlPath))))
                    + "\n" + string.Join("\n", assetRecords.Select(a => a.Logical + ":" + Hash(File.ReadAllBytes(a.Source))));
                var resourceFingerprint = Hash(Encoding.UTF8.GetBytes(manifestText + "\n" + FileFingerprint(ResourceCompiler) + "\n" + typelibFingerprint + "\n" + resourceInputs));
                var resourceStamp = resource + ".hash";
                if (!File.Exists(resource) || !File.Exists(resourceStamp) || File.ReadAllText(resourceStamp) != resourceFingerprint)
                {
                    Run(ResourceCompiler, ["--target", resource, manifest], project, "GLib resource compiler failed.");
                    if (!File.Exists(resource)) throw new InvalidOperationException($"Resource compiler did not produce '{resource}'.");
                    StableWrite(resourceStamp, Encoding.UTF8.GetBytes(resourceFingerprint));
                }

                expected.Add(manifest);
                expected.Add(resource);
                expected.Add(resourceStamp);
                Resource = [new TaskItem(resource)];
            }
            else
            {
                Resource = [];
            }

            foreach (var path in Directory.EnumerateFiles(output, "*", SearchOption.TopDirectoryOnly).ToArray())
                if (!expected.Contains(path)) File.Delete(path);
            foreach (var path in Directory.EnumerateFiles(metadataDirectory, "*", SearchOption.AllDirectories).ToArray())
                if (!expected.Contains(path)) File.Delete(path);
            foreach (var path in Directory.EnumerateFiles(compiledDirectory, "*", SearchOption.AllDirectories).ToArray())
                if (!expected.Contains(path)) File.Delete(path);
            MetadataFiles = records.Select(r => new TaskItem(r.MetadataPath)).ToArray();
            CompileFiles = [];
            WrittenFiles = expected.Select(p => new TaskItem(p)).ToArray();
            return true;
        }
        catch (Exception ex)
        {
            Log.LogError($"GIRAL001: {ex.Message}");
            return false;
        }
    }

    private sealed record BlueprintRecord(string Logical, string Source, string CompilerXmlPath, string RuntimeXmlPath, string MetadataPath);
    private static Dictionary<string, string> ReadTypeMap(IEnumerable<ITaskItem> files, string project)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenPaths = new HashSet<string>(PathComparer);
        foreach (var item in files)
        {
            var path = ResolveItem(item, project);
            if (!seenPaths.Add(path)) continue;
            if (!File.Exists(path)) throw new FileNotFoundException($"Native model type map '{path}' was not found.", path);
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var fields = line.Split('\t');
                if (fields.Length != 2 || fields.Any(string.IsNullOrWhiteSpace))
                    throw new InvalidOperationException($"Invalid native model type-map line in '{path}': '{line}'.");
                if (!result.TryAdd(fields[0], fields[1]) && result[fields[0]] != fields[1])
                    throw new InvalidOperationException($"Conflicting managed mappings for native type '{fields[0]}'.");
            }
        }
        return result;
    }

    private static void AttachTranslationLines(XElement root, string sourceText)
    {
        var cursor = 0;
        foreach (var element in root.Descendants())
        {
            var translatable = (string?)element.Attribute("translatable");
            if (!string.Equals(translatable, "yes", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(translatable, "true", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var key = element.Value;
            if (string.IsNullOrEmpty(key))
                continue;

            var quoted = "\"" + key.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            var idx = sourceText.IndexOf(quoted, cursor, StringComparison.Ordinal);
            if (idx < 0)
                idx = sourceText.IndexOf(quoted, StringComparison.Ordinal);
            if (idx < 0)
                continue;

            cursor = idx + quoted.Length;
            var line = 1;
            for (var i = 0; i < idx; i++)
            {
                if (sourceText[i] == '\n')
                    line++;
            }
            element.SetAttributeValue("giral-line", line.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static void ApplyManagedTypes(XElement root, IReadOnlyDictionary<string, string> managedTypes)
    {
        foreach (var obj in root.Descendants("object"))
        {
            var nativeType = (string?)obj.Attribute("class");
            if (nativeType is not null && managedTypes.TryGetValue(nativeType, out var managedType))
                obj.SetAttributeValue("giral-managed", managedType);
        }
    }
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static List<(string Logical, string Source)> DeduplicateAssets(IEnumerable<(string Logical, string Source)> rawAssets)
    {
        var result = new List<(string Logical, string Source)>();
        var seenExact = new HashSet<(string Logical, string Source)>(new AssetPairComparer());
        foreach (var asset in rawAssets)
        {
            if (seenExact.Add(asset))
                result.Add(asset);
        }
        return result;
    }

    private sealed class AssetPairComparer : IEqualityComparer<(string Logical, string Source)>
    {
        public bool Equals((string Logical, string Source) x, (string Logical, string Source) y) =>
            PathComparer.Equals(x.Logical, y.Logical) && PathComparer.Equals(x.Source, y.Source);

        public int GetHashCode((string Logical, string Source) obj) =>
            HashCode.Combine(PathComparer.GetHashCode(obj.Logical), PathComparer.GetHashCode(obj.Source));
    }

    private static string LogicalPath(ITaskItem item, string project)
    {
        var raw = item.GetMetadata("GiralLogicalPath");
        if (string.IsNullOrWhiteSpace(raw)) raw = item.GetMetadata("Link");
        if (string.IsNullOrWhiteSpace(raw)) raw = item.ItemSpec;
        raw = raw.Replace('\\', '/');
        if (Path.IsPathRooted(raw))
        {
            var absolute = Path.GetFullPath(raw);
            var rel = Path.GetRelativePath(project, absolute);
            raw = rel.Replace('\\', '/');
        }
        var segments = raw.Split('/');
        if (segments.Any(s => s == "..") || raw == ".." || raw.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(raw))
            throw new InvalidOperationException($"Input path '{raw}' escapes the project directory.");
        var normalized = string.Join('/', segments.Where(s => s.Length > 0 && s != "."));
        if (normalized.Length == 0) throw new InvalidOperationException("An input has an empty logical path.");
        return normalized;
    }

    private static string ResolveItem(ITaskItem item, string project)
    {
        var path = item.ItemSpec;
        if (!Path.IsPathRooted(path)) path = Path.Combine(project, path);
        return Path.GetFullPath(path);
    }

    private static void EnsureUnique(IEnumerable<string> paths)
    {
        var seen = new HashSet<string>(PathComparer);
        foreach (var path in paths)
            if (!seen.Add(path)) throw new InvalidOperationException($"Duplicate logical input path '{path}'.");
    }

    private static string ResourcePath(string prefix, string logical) => "/" + prefix.Trim('/') + "/" + logical[..^Path.GetExtension(logical).Length] + ".ui";

    private static void AssignSyntheticIds(XElement iface)
    {
        var used = new HashSet<string>(iface.DescendantsAndSelf().Attributes("id").Select(a => a.Value), StringComparer.Ordinal);
        var index = 0;
        foreach (var element in iface.Descendants("object"))
        {
            var hasActionTarget = element.Elements("property").Any(p => (string?)p.Attribute("name") == "action-name") &&
                                  element.Elements("property").Any(p => (string?)p.Attribute("name") == "action-target");
            if (element.Attribute("id") is not null ||
                (element.Parent != iface && element.Element("signal") is null && element.Attribute("giral-managed") is null && !hasActionTarget))
                continue;

            string id;
            do id = "__giral_" + index++; while (!used.Add(id));
            element.SetAttributeValue("id", id);
        }
    }

    private static string BuildManifest(string prefix, IReadOnlyCollection<BlueprintRecord> blueprints, IReadOnlyCollection<(string Logical, string Source)> assets)
    {
        var root = new XElement("gresources", new XElement("gresource", new XAttribute("prefix", "/" + prefix.Trim('/'))));
        var group = root.Element("gresource")!;
        foreach (var b in blueprints.OrderBy(b => b.Logical, StringComparer.Ordinal))
            group.Add(new XElement("file", new XAttribute("alias", b.Logical[..^Path.GetExtension(b.Logical).Length] + ".ui"), b.RuntimeXmlPath));
        foreach (var a in assets.OrderBy(a => a.Logical, StringComparer.Ordinal))
            group.Add(new XElement("file", new XAttribute("alias", a.Logical), a.Source));
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), root).ToString(SaveOptions.DisableFormatting) + "\n";
    }

    private static byte[] Serialize(XDocument document) => Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting) + "\n");

    private static string FileFingerprint(string tool)
    {
        var candidate = Path.IsPathRooted(tool) ? tool : FindOnPath(tool);
        return candidate is not null && File.Exists(candidate) ? Hash(File.ReadAllBytes(candidate)) : tool;
    }

    private static string? FindOnPath(string tool)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var path = Path.Combine(dir, tool);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void StableWrite(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, true);
    }

    private void Run(string executable, IReadOnlyList<string> arguments, string workingDirectory, string failure)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = workingDirectory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{executable}'.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var outText = stdout.GetAwaiter().GetResult();
        var errText = stderr.GetAwaiter().GetResult();
        if (!string.IsNullOrWhiteSpace(outText)) Log.LogMessage(MessageImportance.High, outText.TrimEnd());
        if (!string.IsNullOrWhiteSpace(errText)) Log.LogMessage(MessageImportance.High, errText.TrimEnd());
        if (process.ExitCode != 0) throw new InvalidOperationException($"{failure} Exit code {process.ExitCode}. {errText.Trim()}");
    }
}
