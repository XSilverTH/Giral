using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Giral.Localization;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Giral.Build;

public sealed class PrepareLocalization : Microsoft.Build.Utilities.Task
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    [Required] public string ProjectDirectory { get; set; } = "";
    [Required] public string OutputDirectory { get; set; } = "";
    [Required] public string MsgfmtCompiler { get; set; } = "";
    public string DefineConstants { get; set; } = "";
    public ITaskItem[] Sources { get; set; } = [];
    public ITaskItem[] References { get; set; } = [];
    public ITaskItem[] ExistingAdditionalFiles { get; set; } = [];

    [Output] public ITaskItem[] SourcePoFiles { get; private set; } = [];
    [Output] public ITaskItem[] MoFiles { get; private set; } = [];
    [Output] public ITaskItem[] EmbeddedMoFiles { get; private set; } = [];
    [Output] public ITaskItem[] WrittenFiles { get; private set; } = [];

    public override bool Execute()
    {
        try
        {
            var project = Path.GetFullPath(ProjectDirectory);
            var output = Path.GetFullPath(OutputDirectory, project);
            var sourcePaths = Sources
                .Select(item => ResolveItem(item, project))
                .Distinct(PathComparer)
                .OrderBy(path => path, PathComparer)
                .ToArray();

            var mayUseLocalization = false;
            foreach (var source in sourcePaths)
            {
                if (!File.Exists(source))
                    continue;
                if (File.ReadAllText(source).Contains("UseLocalization", StringComparison.Ordinal))
                {
                    mayUseLocalization = true;
                    break;
                }
            }

            if (!mayUseLocalization)
            {
                CleanupDirectory(output, expected: null);
                SourcePoFiles = [];
                MoFiles = [];
                EmbeddedMoFiles = [];
                WrittenFiles = [];
                return true;
            }

            var referencePaths = References
                .Select(item => ResolveItem(item, project))
                .Where(File.Exists)
                .Distinct(PathComparer)
                .OrderBy(path => path, PathComparer)
                .ToArray();

            var parseOptions = new CSharpParseOptions(
                LanguageVersion.Preview,
                preprocessorSymbols: ParseConstants(DefineConstants));
            var syntaxTrees = sourcePaths
                .Where(File.Exists)
                .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), parseOptions, path))
                .ToArray();
            var metadataReferences = referencePaths
                .Select(path => MetadataReference.CreateFromFile(path))
                .ToArray();
            var compilation = CSharpCompilation.Create(
                "Giral.LocalizationDiscovery",
                syntaxTrees,
                metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var discoveryErrors = new List<LocalizationConfigError>();
            var config = LocalizationConfigDiscovery.Discover(compilation, discoveryErrors, CancellationToken.None);
            if (discoveryErrors.Count > 0)
            {
                foreach (var error in discoveryErrors)
                    LogRoslynError("GIRAL051", error.Location, error.Message);
                return false;
            }

            if (config is null)
            {
                CleanupDirectory(output, expected: null);
                SourcePoFiles = [];
                MoFiles = [];
                EmbeddedMoFiles = [];
                WrittenFiles = [];
                return true;
            }

            var sourcePoPath = Path.GetFullPath(config.SourcePoFile, project);
            var translationsDirPath = Path.GetFullPath(config.TranslationsDirectory, project);
            if (!File.Exists(sourcePoPath))
            {
                LogRoslynError("GIRAL051", config.Location, $"Source PO catalog '{config.SourcePoFile}' was not found at '{sourcePoPath}'.");
                return false;
            }
            if (!Directory.Exists(translationsDirPath))
            {
                LogRoslynError("GIRAL051", config.Location, $"Translations directory '{config.TranslationsDirectory}' was not found at '{translationsDirPath}'.");
                return false;
            }

            var sourcePoText = File.ReadAllText(sourcePoPath, Encoding.UTF8);
            var sourceCatalog = PoCatalog.Parse(sourcePoText, out var sourceErrors);
            if (sourceCatalog is null || sourceErrors.Count > 0)
            {
                foreach (var err in sourceErrors)
                    Log.LogError(null, "GIRAL052", null, sourcePoPath, err.Line, 1, 0, 0, err.Message);
                return false;
            }

            var sourceValidationFailed = false;
            var sourceArities = new Dictionary<PoKey, int>();
            foreach (var entry in sourceCatalog.Entries)
            {
                if (!entry.IsPlural)
                {
                    if (entry.Translation.Length == 0)
                    {
                        Log.LogError(null, "GIRAL052", null, sourcePoPath, entry.Line, 1, 0, 0,
                            $"Source PO entry '{entry.Id}' must provide a non-empty 'msgstr'.");
                        sourceValidationFailed = true;
                        continue;
                    }

                    var analysis = PoCatalog.AnalyzePlaceholders(entry.Translation);
                    if (!analysis.IsValid)
                    {
                        Log.LogError(null, "GIRAL052", null, sourcePoPath, entry.Line, 1, 0, 0,
                            $"Source PO entry '{entry.Id}': {analysis.ErrorMessage}");
                        sourceValidationFailed = true;
                        continue;
                    }
                    sourceArities[new PoKey(entry.Context, entry.Id)] = analysis.Arity;
                }
                else
                {
                    if (entry.PluralTranslations.Count == 0 || entry.PluralTranslations.Any(t => t.Length == 0))
                    {
                        Log.LogError(null, "GIRAL052", null, sourcePoPath, entry.Line, 1, 0, 0,
                            $"Plural source PO entry '{entry.Id}' must provide non-empty 'msgstr[N]' forms.");
                        sourceValidationFailed = true;
                        continue;
                    }

                    var maxArity = 0;
                    foreach (var form in entry.PluralTranslations)
                    {
                        var analysis = PoCatalog.AnalyzePlaceholders(form);
                        if (!analysis.IsValid)
                        {
                            Log.LogError(null, "GIRAL052", null, sourcePoPath, entry.Line, 1, 0, 0,
                                $"Plural source PO entry '{entry.Id}': {analysis.ErrorMessage}");
                            sourceValidationFailed = true;
                            break;
                        }
                        if (analysis.Arity > maxArity)
                            maxArity = analysis.Arity;
                    }
                    sourceArities[new PoKey(entry.Context, entry.Id)] = maxArity;
                }
            }
            if (sourceValidationFailed)
                return false;

            Directory.CreateDirectory(output);
            var mergedDir = Path.Combine(output, "merged");
            var moRoot = Path.Combine(output, "mo");
            Directory.CreateDirectory(mergedDir);
            Directory.CreateDirectory(moRoot);

            var expected = new HashSet<string>(PathComparer);

            var poFiles = Directory.EnumerateFiles(translationsDirPath, "*.po", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, PathComparer)
                .ToArray();

            var msgfmtFingerprint = poFiles.Length == 0 ? "" : FileFingerprint(MsgfmtCompiler);
            var sourcePoHash = Hash(Encoding.UTF8.GetBytes(sourcePoText));
            var normalizedTranslationsRel = NormalizeRelativePath(config.TranslationsDirectory);
            var moItems = new List<ITaskItem>();
            var embeddedMoItems = new List<ITaskItem>();

            foreach (var poPath in poFiles)
            {
                var locale = Path.GetFileNameWithoutExtension(poPath);
                if (string.IsNullOrWhiteSpace(locale))
                    continue;

                var isSource = PathComparer.Equals(poPath, sourcePoPath);
                string compileInputPath;
                string compileInputText;

                if (isSource)
                {
                    compileInputPath = poPath;
                    compileInputText = sourcePoText;
                }
                else
                {
                    var targetText = File.ReadAllText(poPath, Encoding.UTF8);
                    var targetCatalog = PoCatalog.Parse(targetText, out var targetErrors);
                    if (targetCatalog is null || targetErrors.Count > 0)
                    {
                        foreach (var err in targetErrors)
                            Log.LogError(null, "GIRAL052", null, poPath, err.Line, 1, 0, 0, err.Message);
                        return false;
                    }

                    if (!ValidateTargetPlaceholders(poPath, targetCatalog, sourceArities))
                        return false;

                    compileInputText = PoCatalog.MergeWithSource(targetCatalog, sourceCatalog);
                    compileInputPath = Path.Combine(mergedDir, locale + ".po");
                    StableWrite(compileInputPath, Encoding.UTF8.GetBytes(compileInputText));
                    expected.Add(compileInputPath);
                }

                var moRelative = string.IsNullOrEmpty(normalizedTranslationsRel)
                    ? Path.Combine(locale, "LC_MESSAGES", config.Domain + ".mo")
                    : Path.Combine(normalizedTranslationsRel, locale, "LC_MESSAGES", config.Domain + ".mo");
                var moPath = Path.Combine(moRoot, locale, "LC_MESSAGES", config.Domain + ".mo");
                var stampPath = moPath + ".hash";
                Directory.CreateDirectory(Path.GetDirectoryName(moPath)!);

                var inputBytes = Encoding.UTF8.GetBytes(compileInputText);
                var fingerprint = Hash(inputBytes) + "\n" + sourcePoHash + "\n" + msgfmtFingerprint + "\n" + config.Domain + "\n" + locale;
                if (!File.Exists(moPath) || !File.Exists(stampPath) || File.ReadAllText(stampPath) != fingerprint)
                {
                    Run(MsgfmtCompiler, ["-o", moPath, compileInputPath], project, $"msgfmt failed for '{poPath}'.");
                    if (!File.Exists(moPath))
                        throw new InvalidOperationException($"msgfmt did not produce '{moPath}'.");
                    StableWrite(stampPath, Encoding.UTF8.GetBytes(fingerprint));
                }

                expected.Add(moPath);
                expected.Add(stampPath);

                var item = new TaskItem(moPath);
                if (config.EmbedTranslations)
                {
                    var resourceName = $"Giral.Locales.{locale}.{config.Domain}.mo";
                    item.SetMetadata("LogicalName", resourceName);
                    item.SetMetadata("ManifestResourceName", resourceName);
                    item.SetMetadata("WithCulture", "false");
                    embeddedMoItems.Add(item);
                }
                else
                {
                    item.SetMetadata("Link", moRelative);
                    item.SetMetadata("CopyToOutputDirectory", "PreserveNewest");
                    item.SetMetadata("CopyToPublishDirectory", "PreserveNewest");
                    moItems.Add(item);
                }
            }

            CleanupDirectory(output, expected);

            var alreadyInAdditionalFiles = ExistingAdditionalFiles
                .Any(item => PathComparer.Equals(ResolveItem(item, project), sourcePoPath));

            if (alreadyInAdditionalFiles)
            {
                SourcePoFiles = [];
            }
            else
            {
                var sourceItem = new TaskItem(sourcePoPath);
                sourceItem.SetMetadata("GiralLocalizationSourcePo", "true");
                sourceItem.SetMetadata("GiralLocalizationDomain", config.Domain);
                SourcePoFiles = [sourceItem];
            }
            MoFiles = moItems.ToArray();
            EmbeddedMoFiles = embeddedMoItems.ToArray();
            WrittenFiles = expected.Select(p => new TaskItem(p)).ToArray();
            return true;
        }
        catch (Exception ex)
        {
            Log.LogError($"GIRAL051: {ex.Message}");
            return false;
        }
    }

    private bool ValidateTargetPlaceholders(string poPath, PoCatalog targetCatalog, Dictionary<PoKey, int> sourceArities)
    {
        var valid = true;
        foreach (var entry in targetCatalog.Entries)
        {
            if (!entry.IsTranslated)
                continue;
            if (!sourceArities.TryGetValue(new PoKey(entry.Context, entry.Id), out var expectedArity))
                continue;

            if (!entry.IsPlural)
            {
                var analysis = PoCatalog.AnalyzePlaceholders(entry.Translation);
                if (!analysis.IsValid || analysis.Arity > expectedArity)
                {
                    var detail = !analysis.IsValid
                        ? analysis.ErrorMessage!
                        : $"Translation for '{entry.Id}' requires {analysis.Arity} format argument(s), but source only supplies {expectedArity}.";
                    Log.LogError(null, "GIRAL053", null, poPath, entry.Line, 1, 0, 0, detail);
                    valid = false;
                }
            }
            else
            {
                foreach (var form in entry.PluralTranslations)
                {
                    var analysis = PoCatalog.AnalyzePlaceholders(form);
                    if (!analysis.IsValid || analysis.Arity > expectedArity)
                    {
                        var detail = !analysis.IsValid
                            ? analysis.ErrorMessage!
                            : $"Plural translation for '{entry.Id}' requires {analysis.Arity} format argument(s), but source only supplies {expectedArity}.";
                        Log.LogError(null, "GIRAL053", null, poPath, entry.Line, 1, 0, 0, detail);
                        valid = false;
                        break;
                    }
                }
            }
        }
        return valid;
    }

    private void LogRoslynError(string code, Location location, string message)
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
        }
        else
        {
            Log.LogError($"{code}: {message}");
        }
    }

    private static void CleanupDirectory(string directory, HashSet<string>? expected)
    {
        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToArray())
        {
            if (expected is null || !expected.Contains(file))
                File.Delete(file);
        }
    }

    private static string NormalizeRelativePath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        return normalized == "." ? "" : normalized.Replace('/', Path.DirectorySeparatorChar);
    }

    private static string[] ParseConstants(string constants) =>
        constants.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static string ResolveItem(ITaskItem item, string project)
    {
        var path = item.GetMetadata("FullPath");
        return Path.GetFullPath(string.IsNullOrEmpty(path) ? item.ItemSpec : path, project);
    }

    private static string FileFingerprint(string executable)
    {
        var candidate = Path.IsPathRooted(executable) ? executable : FindOnPath(executable);
        return candidate is not null && File.Exists(candidate) ? Hash(File.ReadAllBytes(candidate)) : executable;
    }

    private static string? FindOnPath(string tool)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(dir, tool);
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void StableWrite(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, true);
    }

    private void Run(string executable, IReadOnlyList<string> arguments, string workingDirectory, string failure)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{executable}'.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var outText = stdout.GetAwaiter().GetResult();
        var errText = stderr.GetAwaiter().GetResult();
        if (!string.IsNullOrWhiteSpace(outText))
            Log.LogMessage(MessageImportance.High, outText.TrimEnd());
        if (!string.IsNullOrWhiteSpace(errText))
            Log.LogMessage(MessageImportance.High, errText.TrimEnd());
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{failure} Exit code {process.ExitCode}. {errText.Trim()}");
    }
}
