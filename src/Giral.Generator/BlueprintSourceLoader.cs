#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Giral.Generator;

internal sealed class BlueprintDocument
{
    public BlueprintDocument(string source, string resource, XElement root, bool isCompiledMetadata)
    {
        Source = source;
        Resource = resource;
        Root = root;
        IsCompiledMetadata = isCompiledMetadata;
    }

    public string Source { get; }
    public string Resource { get; }
    public XElement Root { get; }
    public bool IsCompiledMetadata { get; }
}

internal sealed class BlueprintLoadError
{
    public BlueprintLoadError(string path, string message)
    {
        Path = path;
        Message = message;
    }

    public string Path { get; }
    public string Message { get; }
}

internal static class BlueprintSourceLoader
{
    internal const string CompiledMetadataExtension = ".giralbp";
    internal const string BlueprintSourceExtension = ".blp";

    internal static bool IsCompiledMetadataPath(string? path) =>
        path is not null && path.EndsWith(CompiledMetadataExtension, StringComparison.OrdinalIgnoreCase);

    internal static bool IsBlueprintSourcePath(string? path) =>
        path is not null && path.EndsWith(BlueprintSourceExtension, StringComparison.OrdinalIgnoreCase);

    internal static bool IsBlueprintInputPath(string? path) =>
        IsCompiledMetadataPath(path) || IsBlueprintSourcePath(path);

    internal static List<BlueprintDocument> Load(
        Compilation compilation,
        ImmutableArray<AdditionalText> additionalFiles,
        AnalyzerConfigOptionsProvider? optionsProvider,
        NativeTypeCatalog nativeCatalog,
        CancellationToken ct,
        List<BlueprintLoadError>? errors = null)
    {
        var bySource = new Dictionary<string, BlueprintDocument>(StringComparer.Ordinal);

        // Pass 1: Prefer authoritative compiler-produced .giralbp metadata when present.
        foreach (var file in additionalFiles)
        {
            if (!IsCompiledMetadataPath(file.Path))
                continue;
            var text = file.GetText(ct);
            if (text is null)
                continue;

            try
            {
                var doc = XDocument.Parse(text.ToString(), LoadOptions.None);
                var root = doc.Root;
                var source = (string?)root?.Attribute("giral-source");
                var resource = (string?)root?.Attribute("giral-resource");
                if (root?.Name.LocalName != "interface" ||
                    string.IsNullOrWhiteSpace(source) ||
                    string.IsNullOrWhiteSpace(resource))
                {
                    errors?.Add(new BlueprintLoadError(file.Path, "expected interface metadata with giral-source and giral-resource attributes"));
                    continue;
                }

                var normalizedSource = NormalizePath(source!);
                bySource[normalizedSource] = new BlueprintDocument(normalizedSource, resource!, root, isCompiledMetadata: true);
            }
            catch (Exception ex) when (ex is System.Xml.XmlException || ex is IOException)
            {
                errors?.Add(new BlueprintLoadError(file.Path, ex.Message));
            }
        }

        // Pass 2: Parse live .blp sources directly whenever compiled .giralbp is absent (e.g. design-time builds).
        var prefix = ResolveResourcePrefix(compilation, optionsProvider);
        foreach (var file in additionalFiles)
        {
            if (!IsBlueprintSourcePath(file.Path))
                continue;

            var logical = ResolveLogicalPath(file, optionsProvider);
            if (bySource.ContainsKey(logical))
                continue;

            var text = file.GetText(ct);
            if (text is null)
                continue;

            var resourcePath = ComputeResourcePath(prefix, logical);
            var root = BlueprintParser.Parse(text.ToString(), logical, resourcePath, compilation, nativeCatalog);
            bySource[logical] = new BlueprintDocument(logical, resourcePath, root, isCompiledMetadata: false);
        }

        return bySource.Values.OrderBy(doc => doc.Source, StringComparer.Ordinal).ToList();
    }

    internal static string ResolveResourcePrefix(Compilation compilation, AnalyzerConfigOptionsProvider? optionsProvider)
    {
        if (optionsProvider is not null &&
            optionsProvider.GlobalOptions.TryGetValue("build_property.GiralResourcePrefix", out var prefix) &&
            !string.IsNullOrWhiteSpace(prefix))
        {
            return prefix;
        }
        return "/giral/" + (compilation.AssemblyName ?? "App");
    }

    internal static string ResolveLogicalPath(AdditionalText file, AnalyzerConfigOptionsProvider? optionsProvider)
    {
        if (optionsProvider is not null)
        {
            var opts = optionsProvider.GetOptions(file);
            if (opts.TryGetValue("build_metadata.AdditionalFiles.GiralLogicalPath", out var logicalMeta) &&
                !string.IsNullOrWhiteSpace(logicalMeta))
            {
                return NormalizePath(logicalMeta);
            }
            if (opts.TryGetValue("build_metadata.AdditionalFiles.Link", out var linkMeta) &&
                !string.IsNullOrWhiteSpace(linkMeta))
            {
                return NormalizePath(linkMeta);
            }

            if (optionsProvider.GlobalOptions.TryGetValue("build_property.MSBuildProjectDirectory", out var projectDir) &&
                !string.IsNullOrWhiteSpace(projectDir))
            {
                var normalizedProject = NormalizeDirectory(projectDir);
                var normalizedFile = file.Path.Replace('\\', '/');
                var comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (normalizedFile.StartsWith(normalizedProject, comparison))
                {
                    var rel = normalizedFile.Substring(normalizedProject.Length);
                    var normalizedRel = NormalizePath(rel);
                    if (normalizedRel.Length > 0)
                        return normalizedRel;
                }
            }
        }

        return NormalizePath(file.Path);
    }

    internal static string ComputeResourcePath(string? prefix, string logicalPath)
    {
        var trimmedPrefix = string.IsNullOrWhiteSpace(prefix) ? "giral/App" : prefix!.Trim('/');
        var normalized = NormalizePath(logicalPath);
        var ext = Path.GetExtension(normalized);
        var withoutExt = ext.Length > 0
            ? normalized.Substring(0, normalized.Length - ext.Length)
            : normalized;
        return "/" + trimmedPrefix + "/" + withoutExt + ".ui";
    }

    internal static string NormalizePath(string path)
    {
        var components = path.Replace('\\', '/').Split('/');
        var normalized = new List<string>(components.Length);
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

    private static string NormalizeDirectory(string directory)
    {
        var normalized = directory.Replace('\\', '/');
        if (!normalized.EndsWith("/", StringComparison.Ordinal))
            normalized += "/";
        return normalized;
    }
}
