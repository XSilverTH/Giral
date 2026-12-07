#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Giral.Localization;

internal sealed class LocalizationConfig
{
    public LocalizationConfig(
        string domain,
        string sourcePoFile,
        string translationsDirectory,
        Location location,
        bool embedTranslations = false)
    {
        Domain = domain;
        SourcePoFile = sourcePoFile;
        TranslationsDirectory = translationsDirectory;
        Location = location;
        EmbedTranslations = embedTranslations;
    }

    public string Domain { get; }
    public string SourcePoFile { get; }
    public string TranslationsDirectory { get; }
    public Location Location { get; }
    public bool EmbedTranslations { get; }
}

internal sealed class LocalizationConfigError
{
    public LocalizationConfigError(Location location, string message)
    {
        Location = location;
        Message = message;
    }

    public Location Location { get; }
    public string Message { get; }
}

internal static class LocalizationConfigDiscovery
{
    public static LocalizationConfig? Discover(
        Compilation compilation,
        List<LocalizationConfigError> errors,
        CancellationToken cancellationToken)
    {
        var appBuilderType = compilation.GetTypeByMetadataName("Giral.ApplicationBuilder");
        if (appBuilderType is null)
            return null;

        LocalizationConfig? found = null;

        foreach (var tree in compilation.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = tree.GetRoot(cancellationToken);
            SemanticModel? semanticModel = null;

            foreach (var invocation in root.DescendantNodes())
            {
                if (invocation is not InvocationExpressionSyntax call)
                    continue;

                var invokedName = GetInvokedMethodName(call.Expression);
                if (!string.Equals(invokedName, "UseLocalization", StringComparison.Ordinal))
                    continue;

                semanticModel ??= compilation.GetSemanticModel(tree);
                var symbol = semanticModel.GetSymbolInfo(call, cancellationToken).Symbol as IMethodSymbol;
                if (symbol is null ||
                    !string.Equals(symbol.Name, "UseLocalization", StringComparison.Ordinal) ||
                    !SymbolEqualityComparer.Default.Equals(symbol.ContainingType, appBuilderType))
                {
                    continue;
                }

                if (!HasCatalogParameters(symbol))
                    continue;

                if (!TryReadStringArgument(call, symbol, semanticModel, "translationsDirectory", errors, cancellationToken, out var translationsDirectory))
                    continue;

                var sourcePoFile = "en.po";
                if (TryFindArgument(call, symbol, "sourcePoFile", out var sourceArg))
                {
                    var sourceConst = semanticModel.GetConstantValue(sourceArg!.Expression, cancellationToken);
                    if (!sourceConst.HasValue || sourceConst.Value is not string s || string.IsNullOrWhiteSpace(s))
                    {
                        errors.Add(new LocalizationConfigError(
                            sourceArg.Expression.GetLocation(),
                            "UseLocalization argument 'sourcePoFile' must be a non-empty compile-time constant string."));
                        continue;
                    }
                    sourcePoFile = s;
                }
                if (!System.IO.Path.IsPathRooted(sourcePoFile) &&
                    sourcePoFile.IndexOf('/') < 0 &&
                    sourcePoFile.IndexOf('\\') < 0)
                {
                    sourcePoFile = System.IO.Path.Combine(translationsDirectory, sourcePoFile).Replace('\\', '/');
                }

                string domain;
                if (TryFindArgument(call, symbol, "domain", out _))
                {
                    if (!TryReadOptionalStringArgument(call, symbol, semanticModel, "domain", cancellationToken, out var explicitDomain))
                    {
                        errors.Add(new LocalizationConfigError(
                            call.GetLocation(),
                            "UseLocalization argument 'domain' must be a compile-time constant string or null."));
                        continue;
                    }
                    domain = string.IsNullOrWhiteSpace(explicitDomain)
                        ? (DiscoverApplicationId(compilation, cancellationToken) ?? compilation.AssemblyName ?? "app")
                        : explicitDomain!;
                }
                else
                {
                    domain = DiscoverApplicationId(compilation, cancellationToken) ?? compilation.AssemblyName ?? "app";
                }

                if (domain.IndexOf('/') >= 0 || domain.IndexOf('\\') >= 0)
                {
                    errors.Add(new LocalizationConfigError(
                        call.GetLocation(),
                        "A gettext domain must be a name, not a path."));
                    continue;
                }

                if (found is not null)
                {
                    errors.Add(new LocalizationConfigError(
                        call.GetLocation(),
                        "ApplicationBuilder.UseLocalization with a source PO catalog can only be configured once per project."));
                    continue;
                }

                var embedTranslations = false;
                if (TryFindArgument(call, symbol, "embedTranslations", out var embedArg))
                {
                    var embedConst = semanticModel.GetConstantValue(embedArg!.Expression, cancellationToken);
                    if (!embedConst.HasValue || embedConst.Value is not bool b)
                    {
                        errors.Add(new LocalizationConfigError(
                            embedArg.Expression.GetLocation(),
                            "UseLocalization argument 'embedTranslations' must be a compile-time constant boolean."));
                        continue;
                    }
                    embedTranslations = b;
                }

                found = new LocalizationConfig(domain, sourcePoFile, translationsDirectory, call.GetLocation(), embedTranslations);
            }
        }

        return found;
    }

    private static string? GetInvokedMethodName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        _ => null
    };

    private static bool HasCatalogParameters(IMethodSymbol method)
    {
        var hasSourcePo = false;
        var hasTranslationsDir = false;
        foreach (var p in method.Parameters)
        {
            if (string.Equals(p.Name, "sourcePoFile", StringComparison.Ordinal))
                hasSourcePo = true;
            else if (string.Equals(p.Name, "translationsDirectory", StringComparison.Ordinal))
                hasTranslationsDir = true;
        }
        return hasSourcePo && hasTranslationsDir;
    }

    private static string? DiscoverApplicationId(Compilation compilation, CancellationToken cancellationToken)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = tree.GetRoot(cancellationToken);
            SemanticModel? model = null;
            foreach (var node in root.DescendantNodes())
            {
                if (node is not InvocationExpressionSyntax call)
                    continue;
                if (!string.Equals(GetInvokedMethodName(call.Expression), "CreateBuilder", StringComparison.Ordinal))
                    continue;
                model ??= compilation.GetSemanticModel(tree);
                var sym = model.GetSymbolInfo(call, cancellationToken).Symbol as IMethodSymbol;
                if (sym is null || call.ArgumentList.Arguments.Count == 0)
                    continue;
                var typeName = sym.ContainingType?.ToDisplayString();
                if (typeName is not ("Giral.GtkApplication" or "Giral.Adwaita.AdwaitaApplication"))
                    continue;
                var constant = model.GetConstantValue(call.ArgumentList.Arguments[0].Expression, cancellationToken);
                if (constant.HasValue && constant.Value is string appId && !string.IsNullOrWhiteSpace(appId))
                    return appId;
            }
        }
        return null;
    }

    private static bool TryReadOptionalStringArgument(
        InvocationExpressionSyntax call,
        IMethodSymbol method,
        SemanticModel semanticModel,
        string parameterName,
        CancellationToken cancellationToken,
        out string? value)
    {
        value = null;
        if (!TryFindArgument(call, method, parameterName, out var matched) || matched is null)
            return false;

        var constant = semanticModel.GetConstantValue(matched.Expression, cancellationToken);
        if (!constant.HasValue)
            return false;
        if (constant.Value is null)
            return true;
        if (constant.Value is string str)
        {
            value = str;
            return true;
        }
        return false;
    }

    private static bool TryFindArgument(
        InvocationExpressionSyntax call,
        IMethodSymbol method,
        string parameterName,
        out ArgumentSyntax? matched)
    {
        matched = null;
        var paramIndex = -1;
        for (var i = 0; i < method.Parameters.Length; i++)
        {
            if (string.Equals(method.Parameters[i].Name, parameterName, StringComparison.Ordinal))
            {
                paramIndex = i;
                break;
            }
        }
        if (paramIndex < 0)
            return false;

        var args = call.ArgumentList.Arguments;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.NameColon is not null)
            {
                if (string.Equals(arg.NameColon.Name.Identifier.ValueText, parameterName, StringComparison.Ordinal))
                {
                    matched = arg;
                    return true;
                }
            }
            else if (i == paramIndex)
            {
                matched = arg;
                return true;
            }
        }
        return false;
    }

    private static bool TryReadStringArgument(
        InvocationExpressionSyntax call,
        IMethodSymbol method,
        SemanticModel semanticModel,
        string parameterName,
        List<LocalizationConfigError> errors,
        CancellationToken cancellationToken,
        out string value)
    {
        value = "";
        var paramIndex = -1;
        for (var i = 0; i < method.Parameters.Length; i++)
        {
            if (string.Equals(method.Parameters[i].Name, parameterName, StringComparison.Ordinal))
            {
                paramIndex = i;
                break;
            }
        }

        if (paramIndex < 0)
            return false;

        ArgumentSyntax? matched = null;
        var args = call.ArgumentList.Arguments;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.NameColon is not null)
            {
                if (string.Equals(arg.NameColon.Name.Identifier.ValueText, parameterName, StringComparison.Ordinal))
                {
                    matched = arg;
                    break;
                }
            }
            else if (i == paramIndex)
            {
                matched = arg;
                break;
            }
        }

        if (matched is null)
        {
            errors.Add(new LocalizationConfigError(
                call.GetLocation(),
                $"UseLocalization argument '{parameterName}' could not be resolved."));
            return false;
        }

        var constant = semanticModel.GetConstantValue(matched.Expression, cancellationToken);
        if (!constant.HasValue || constant.Value is not string str || string.IsNullOrWhiteSpace(str))
        {
            errors.Add(new LocalizationConfigError(
                matched.Expression.GetLocation(),
                $"UseLocalization argument '{parameterName}' must be a non-empty compile-time constant string."));
            return false;
        }

        value = str;
        return true;
    }
}
