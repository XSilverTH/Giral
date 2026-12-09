using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Giral.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class BindingGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor InvalidTargetSelector = new(
        "GIRAL030",
        "Invalid binding target selector",
        "{0}",
        "Giral",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor UnsupportedTargetProperty = new(
        "GIRAL031",
        "Unsupported binding target property",
        "{0}",
        "Giral",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidSourceSelector = new(
        "GIRAL032",
        "Invalid binding source selector",
        "{0}",
        "Giral",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidBindingDirection = new(
        "GIRAL033",
        "Invalid binding mode or direction",
        "{0}",
        "Giral",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InaccessibleBindingType = new(
        "GIRAL034",
        "Inaccessible type in compile-time binding",
        "{0}",
        "Giral",
        DiagnosticSeverity.Error,
        true);

    private static readonly SymbolDisplayFormat FullTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var candidates = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => IsCandidateInvocation(node),
            static (ctx, _) => (InvocationExpressionSyntax)ctx.Node);

        var blueprintFiles = context.AdditionalTextsProvider
            .Where(static file => BlueprintSourceLoader.IsBlueprintInputPath(file.Path))
            .Collect();
        var input = context.CompilationProvider.Combine(blueprintFiles).Combine(context.AnalyzerConfigOptionsProvider);
        context.RegisterSourceOutput(candidates.Collect().Combine(input), static (spc, pair) =>
        {
            var invocations = pair.Left;
            if (invocations.IsDefaultOrEmpty)
                return;

            var compilation = pair.Right.Left.Left;
            var additionalTexts = pair.Right.Left.Right;
            var optionsProvider = pair.Right.Right;
            var ct = spc.CancellationToken;
            var blueprintLookup = BlueprintMetadataLookup.Create(compilation, additionalTexts, optionsProvider, ct);
            var semanticModels = new Dictionary<SyntaxTree, SemanticModel>();
            var items = ImmutableArray.CreateBuilder<SiteItem>(invocations.Length);

            foreach (var invocation in invocations)
            {
                if (!semanticModels.TryGetValue(invocation.SyntaxTree, out var model))
                {
                    model = compilation.GetSemanticModel(invocation.SyntaxTree);
                    semanticModels[invocation.SyntaxTree] = model;
                }

                if (Transform(invocation, model, blueprintLookup, ct) is { } item)
                    items.Add(item);
            }

            EmitAll(spc, items.ToImmutable());
        });
    }

    private static bool IsCandidateInvocation(SyntaxNode node)
    {
        if (node is not InvocationExpressionSyntax invocation)
            return false;

        var name = invocation.Expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            MemberAccessExpressionSyntax { Name: IdentifierNameSyntax id } => id.Identifier.ValueText,
            MemberAccessExpressionSyntax { Name: GenericNameSyntax generic } => generic.Identifier.ValueText,
            _ => null
        };

        return name is "Bind" or "Observe" or "From" or "FromAsync" or "ValidationTo" or "ValidatingTo" or "LoadingTo" or "ErrorTo"
            or "ItemsSource" or "SelectedItem" or "SelectedItems" or "Filter" or "Sort"
            or "AddToggle" or "TextColumn";
    }

    private static SiteItem? Transform(
        InvocationExpressionSyntax invocation,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct)
    {
        var symbolInfo = model.GetSymbolInfo(invocation, ct);
        IMethodSymbol? method = symbolInfo.Symbol as IMethodSymbol;
        var kind = method is not null && method.OriginalDefinition.ContainingNamespace?.ToDisplayString() == "Giral"
            ? ClassifyMethod(method.OriginalDefinition)
            : InvocationKind.None;

        if (kind == InvocationKind.None && symbolInfo.Symbol is null)
        {
            TrySelectCandidate(invocation, symbolInfo, model, ct, out method, out kind);
        }

        if (method is null || kind == InvocationKind.None)
        {
            if (symbolInfo.Symbol is IMethodSymbol)
                return null;
            return TryTransformUnresolvedChainCall(invocation, model, blueprintLookup, ct);
        }

        var location = model.GetInterceptableLocation(invocation, ct);
        if (location is null)
            return null;

        var attrSyntax = location.GetInterceptsLocationAttributeSyntax();
        var diagLocation = invocation.GetLocation();

        return kind switch
        {
            InvocationKind.BindTarget => BuildTargetSite(invocation, method, model, blueprintLookup, attrSyntax, diagLocation, TargetFeedbackKind.None, ct),
            InvocationKind.ValidationTo => BuildTargetSite(invocation, method, model, blueprintLookup, attrSyntax, diagLocation, TargetFeedbackKind.ValidationTo, ct),
            InvocationKind.ValidatingTo => BuildTargetSite(invocation, method, model, blueprintLookup, attrSyntax, diagLocation, TargetFeedbackKind.ValidatingTo, ct),
            InvocationKind.LoadingTo => BuildTargetSite(invocation, method, model, blueprintLookup, attrSyntax, diagLocation, TargetFeedbackKind.LoadingTo, ct),
            InvocationKind.ErrorTo => BuildTargetSite(invocation, method, model, blueprintLookup, attrSyntax, diagLocation, TargetFeedbackKind.ErrorTo, ct),
            InvocationKind.SourceSingle => BuildSingleSourceSite(invocation, method, model, blueprintLookup, attrSyntax, diagLocation, isAsync: false, ct),
            InvocationKind.SourceAsync => BuildSingleSourceSite(invocation, method, model, blueprintLookup, attrSyntax, diagLocation, isAsync: true, ct),
            InvocationKind.SourceMulti2 => BuildMultiSourceSite(invocation, method, model, blueprintLookup, attrSyntax, diagLocation, 2, ct),
            InvocationKind.SourceMulti3 => BuildMultiSourceSite(invocation, method, model, blueprintLookup, attrSyntax, diagLocation, 3, ct),
            InvocationKind.CollectionItemsSource => BuildCollectionItemsSourceSite(invocation, method, model, attrSyntax, diagLocation, ct),
            InvocationKind.CollectionSelectedItem => BuildCollectionSelectedItemSite(invocation, method, model, attrSyntax, diagLocation, ct),
            InvocationKind.CollectionSelectedItems => BuildCollectionSelectedItemsSite(invocation, method, model, attrSyntax, diagLocation, isObservableCollection: false, ct),
            InvocationKind.CollectionSelectedObservable => BuildCollectionSelectedItemsSite(invocation, method, model, attrSyntax, diagLocation, isObservableCollection: true, ct),
            InvocationKind.CollectionFilterArg => BuildCollectionArgTransformSite(invocation, method, model, attrSyntax, diagLocation, isSort: false, ct),
            InvocationKind.CollectionSortArg => BuildCollectionArgTransformSite(invocation, method, model, attrSyntax, diagLocation, isSort: true, ct),
            InvocationKind.MenuSourceSingle => BuildMenuSourceSite(invocation, method, model, attrSyntax, diagLocation, ct),
            InvocationKind.ActionToggleSource => BuildActionToggleSite(invocation, method, model, attrSyntax, diagLocation, ct),
            InvocationKind.ColumnText => BuildColumnTextSite(invocation, method, model, attrSyntax, diagLocation, ct),
            InvocationKind.ObserveSource => BuildObserveSite(invocation, method, model, attrSyntax, diagLocation, ct),
            _ => null
        };
    }

    private static void TrySelectCandidate(
        InvocationExpressionSyntax invocation,
        SymbolInfo symbolInfo,
        SemanticModel model,
        CancellationToken ct,
        out IMethodSymbol? selectedMethod,
        out InvocationKind selectedKind)
    {
        selectedMethod = null;
        selectedKind = InvocationKind.None;

        var args = invocation.ArgumentList.Arguments;
        IMethodSymbol? firstIntercepted = null;
        var firstInterceptedKind = InvocationKind.None;
        var hasApplicableNonIntercepted = false;

        foreach (var candidate in symbolInfo.CandidateSymbols.OfType<IMethodSymbol>())
        {
            if (candidate.OriginalDefinition.ContainingNamespace?.ToDisplayString() != "Giral")
                continue;
            if (!IsCandidateApplicable(candidate, args, model, ct))
                continue;

            var candidateKind = ClassifyMethod(candidate.OriginalDefinition);
            if (candidateKind == InvocationKind.None)
            {
                hasApplicableNonIntercepted = true;
            }
            else if (firstIntercepted is null)
            {
                firstIntercepted = candidate;
                firstInterceptedKind = candidateKind;
            }
        }

        if (firstIntercepted is not null && !hasApplicableNonIntercepted)
        {
            selectedMethod = firstIntercepted;
            selectedKind = firstInterceptedKind;
        }
    }

    private static bool IsCandidateApplicable(
        IMethodSymbol candidate,
        SeparatedSyntaxList<ArgumentSyntax> args,
        SemanticModel model,
        CancellationToken ct)
    {
        var parameters = candidate.Parameters;
        if (args.Count > parameters.Length)
            return false;

        var assigned = new bool[parameters.Length];
        var nextPositional = 0;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            int paramIndex;
            if (arg.NameColon is { } nameColon)
            {
                var argName = nameColon.Name.Identifier.ValueText;
                paramIndex = -1;
                for (var p = 0; p < parameters.Length; p++)
                {
                    if (parameters[p].Name == argName)
                    {
                        paramIndex = p;
                        break;
                    }
                }
                if (paramIndex < 0 || assigned[paramIndex])
                    return false;
            }
            else
            {
                if (nextPositional >= parameters.Length || assigned[nextPositional])
                    return false;
                paramIndex = nextPositional++;
            }

            assigned[paramIndex] = true;
            if (!IsArgumentShapeCompatible(parameters[paramIndex], arg.Expression, model, ct))
                return false;
        }

        for (var p = 0; p < parameters.Length; p++)
        {
            if (!assigned[p] && !parameters[p].IsOptional)
                return false;
        }

        return true;
    }

    private static bool IsArgumentShapeCompatible(
        IParameterSymbol parameter,
        ExpressionSyntax expr,
        SemanticModel model,
        CancellationToken ct)
    {
        var paramType = parameter.OriginalDefinition.Type;
        var isLambda = expr is AnonymousFunctionExpressionSyntax;

        // A lambda cannot bind to a non-delegate parameter (including unconstrained type parameters like TOther/TSource).
        if (isLambda)
            return paramType.TypeKind == TypeKind.Delegate;

        var argTypeInfo = model.GetTypeInfo(expr, ct);
        var argType = argTypeInfo.Type ?? argTypeInfo.ConvertedType;
        var hasKnownArgType = argType is not null && !ContainsUnresolvedType(argType);

        // A Func<,> or Action<> delegate parameter requires a lambda, method group, or delegate-typed expression.
        if (paramType.TypeKind == TypeKind.Delegate)
        {
            if (hasKnownArgType && argType!.TypeKind != TypeKind.Delegate)
                return false;
            return true;
        }

        if (!hasKnownArgType)
            return true;

        // Reference-type constrained generic parameter (e.g. AddToggle<TSource> where TSource : class) cannot accept value types (like bool).
        if (paramType is ITypeParameterSymbol tp && tp.HasReferenceTypeConstraint && argType!.IsValueType)
            return false;

        // Check concrete bool mismatch (e.g. non-bool passed to bool initialState / invokeImmediately).
        if (paramType.SpecialType == SpecialType.System_Boolean && argType!.SpecialType != SpecialType.System_Boolean)
            return false;

        // Check BindingEndpoint<T> mismatch so BindingEndpoint<T> arguments route to the non-intercepted endpoint overload.
        var paramIsEndpoint = paramType is INamedTypeSymbol { Name: "BindingEndpoint", Arity: 1 } pEp &&
            pEp.ContainingNamespace?.ToDisplayString() == "Giral";
        var argIsEndpoint = argType is INamedTypeSymbol { Name: "BindingEndpoint", Arity: 1 } aEp &&
            aEp.ContainingNamespace?.ToDisplayString() == "Giral";

        if (paramIsEndpoint != argIsEndpoint && paramType.SpecialType != SpecialType.System_Object)
            return false;

        return true;
    }

    private static SiteItem? TryTransformUnresolvedChainCall(
        InvocationExpressionSyntax invocation,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct)
    {
        MemberAccessExpressionSyntax? member = invocation.Expression as MemberAccessExpressionSyntax;
        var methodName = invocation.Expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax gen => gen.Identifier.ValueText,
            MemberAccessExpressionSyntax { Name: IdentifierNameSyntax mid } => mid.Identifier.ValueText,
            MemberAccessExpressionSyntax { Name: GenericNameSyntax mgen } => mgen.Identifier.ValueText,
            _ => null
        };

        if (methodName is not ("Bind" or "From" or "FromAsync" or "ValidationTo" or "ValidatingTo" or "LoadingTo" or "ErrorTo"
            or "ItemsSource" or "SelectedItem" or "SelectedItems" or "Filter" or "Sort" or "TextColumn"))
            return null;

        if (methodName != "Bind" && member is null)
            return null;

        var compilation = model.Compilation;
        var location = model.GetInterceptableLocation(invocation, ct);
        if (location is null)
            return null;

        var attrSyntax = location.GetInterceptsLocationAttributeSyntax();
        var diagLocation = invocation.GetLocation();
        var args = invocation.ArgumentList.Arguments;

        if (methodName is "ValidationTo" or "ValidatingTo" or "LoadingTo" or "ErrorTo")
        {
            var feedbackKind = methodName switch
            {
                "ValidationTo" => TargetFeedbackKind.ValidationTo,
                "ValidatingTo" => TargetFeedbackKind.ValidatingTo,
                "LoadingTo" => TargetFeedbackKind.LoadingTo,
                _ => TargetFeedbackKind.ErrorTo
            };
            var validArgCount = feedbackKind is TargetFeedbackKind.ValidatingTo or TargetFeedbackKind.LoadingTo
                ? args.Count == 2
                : args.Count is (2 or 3);
            if (!validArgCount)
                return null;

            var builderType = ResolveFluentBuilderType(member!.Expression, model, blueprintLookup, ct);
            if (builderType is null)
                return null;
            var widgetType = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
            if (widgetType is null)
                return null;
            var expectedParamCount = feedbackKind is TargetFeedbackKind.ValidatingTo or TargetFeedbackKind.LoadingTo ? 2 : 3;
            var feedbackDef = builderType.GetMembers(methodName).OfType<IMethodSymbol>()
                .FirstOrDefault(m => m.Parameters.Length == expectedParamCount && IsFunc2(m.Parameters[1].Type));
            if (feedbackDef is null)
                return null;
            var constructed = feedbackDef.Construct(widgetType);
            return BuildTargetSite(invocation, constructed, model, blueprintLookup, attrSyntax, diagLocation, feedbackKind, ct);
        }

        if (methodName == "Bind")
        {
            if (args.Count != 2)
                return null;
            var hostType = member is not null
                ? ResolveExpressionType(member.Expression, invocation, model, blueprintLookup, ct) as INamedTypeSymbol
                : model.GetEnclosingSymbol(invocation.SpanStart, ct)?.ContainingType;
            if (hostType is null || ContainsUnresolvedType(hostType))
                return null;

            IMethodSymbol? bindDef = null;
            for (var cur = hostType; cur is not null && bindDef is null; cur = cur.BaseType)
            {
                bindDef = cur.GetMembers("Bind").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 2 && m.TypeParameters.Length == 2 && IsFunc2(m.Parameters[1].Type));
            }
            if (bindDef is null)
                return null;

            var targetWidgetType = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
            if (targetWidgetType is null || ContainsUnresolvedType(targetWidgetType))
                return null;

            var propType = TryExtractTargetProperty(args[1].Expression, targetWidgetType, model, ct, out var propSym, out _) && propSym is not null
                ? propSym.Type
                : targetWidgetType;
            return BuildTargetSite(invocation, bindDef.Construct(targetWidgetType, propType), model, blueprintLookup, attrSyntax, diagLocation, TargetFeedbackKind.None, ct);
        }

        if (methodName is "ItemsSource" or "SelectedItem" or "SelectedItems" or "Filter" or "Sort" or "TextColumn")
        {
            return TryTransformUnresolvedCollectionCall(invocation, member!, methodName, model, blueprintLookup, attrSyntax, diagLocation, ct);
        }

        if (methodName == "From" &&
            TryResolveBindMenuHost(member!.Expression, model, blueprintLookup, ct, out var isBindMenuCall, out var menuImplicitSource))
        {
            if (!isBindMenuCall)
                return null;

            if (args.Count == 1 && menuImplicitSource is not null)
            {
                if (ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct) is INamedTypeSymbol argNamed &&
                    argNamed.OriginalDefinition.MetadataName == "BindingEndpoint`1")
                    return null;

                if (!TryBindLambdaSpeculatively(invocation, args[0].Expression, menuImplicitSource, model, ct, out _, out _, out _, out var srcValType) &&
                    !TryGetChainResultType(invocation, args[0].Expression, menuImplicitSource, model, ct, out srcValType))
                {
                    return SiteItem.Error(InvalidSourceSelector, diagLocation,
                        "Menu source selector must be an inline lambda expression (for example vm => vm.Items) so dependencies can be tracked without reflection; use BindingEndpoint<T> for dynamic delegates.");
                }
                var mt = compilation.GetTypeByMetadataName("Giral.MenuBindingTarget`1")!.Construct(menuImplicitSource);
                var fromDef = mt.GetMembers("From").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 1 && IsFunc2(m.Parameters[0].Type));
                return fromDef is null || srcValType is null
                    ? null
                    : BuildMenuSourceSite(invocation, fromDef.Construct(srcValType), model, attrSyntax, diagLocation, ct);
            }

            if (args.Count == 2)
            {
                var expSrc = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
                if (expSrc is null || ContainsUnresolvedType(expSrc))
                    return null;
                if (!TryBindLambdaSpeculatively(invocation, args[1].Expression, expSrc, model, ct, out _, out _, out _, out var srcValType) &&
                    !TryGetChainResultType(invocation, args[1].Expression, expSrc, model, ct, out srcValType))
                {
                    return SiteItem.Error(InvalidSourceSelector, diagLocation,
                        "Menu source selector must be an inline lambda expression (for example model => model.Items) so dependencies can be tracked without reflection; use BindingEndpoint<T> for dynamic delegates.");
                }
                var mt = compilation.GetTypeByMetadataName("Giral.MenuBindingTarget")!;
                var fromDef = mt.GetMembers("From").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 2 && IsFunc2(m.Parameters[1].Type));
                return fromDef is null || srcValType is null
                    ? null
                    : BuildMenuSourceSite(invocation, fromDef.Construct(expSrc, srcValType), model, attrSyntax, diagLocation, ct);
            }

            return null;
        }

        // From or FromAsync
        var bindInfo = ResolveRootBindInfo(member!.Expression, model, blueprintLookup, ct);
        if (bindInfo is null || ContainsUnresolvedType(bindInfo.Value.TargetValueType))
            return null;

        var targetValType = bindInfo.Value.TargetValueType;
        var implicitSourceType = bindInfo.Value.ImplicitSourceType;

        if (methodName == "From")
        {
            if (args.Count == 1 && implicitSourceType is not null)
            {
                if (ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct) is INamedTypeSymbol argNamed &&
                    argNamed.OriginalDefinition.MetadataName == "BindingEndpoint`1")
                    return null;

                if (!TryBindLambdaSpeculatively(invocation, args[0].Expression, implicitSourceType, model, ct, out _, out _, out _, out var srcValType) &&
                    !TryGetChainResultType(invocation, args[0].Expression, implicitSourceType, model, ct, out srcValType))
                {
                    if (AnalyzeFluentChain(invocation, model, ct).ExplicitOneTime)
                        return null;
                    return SiteItem.Error(InvalidSourceSelector, diagLocation,
                        "Source selector must be an inline lambda expression (such as vm => vm.Property) so dependencies can be tracked without reflection; use BindingEndpoint<T> for dynamic delegates.");
                }
                var tb = compilation.GetTypeByMetadataName("Giral.TargetBinding`2")!.Construct(implicitSourceType, targetValType);
                var fromDef = tb.GetMembers("From").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 1 && IsFunc2(m.Parameters[0].Type));
                if (fromDef is null)
                    return null;
                return BuildSingleSourceSite(invocation, fromDef.Construct(srcValType!), model, blueprintLookup, attrSyntax, diagLocation, isAsync: false, ct);
            }

            if (args.Count == 2)
            {
                var explicitSrcType = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
                if (explicitSrcType is null)
                    return null;
                if (!TryBindLambdaSpeculatively(invocation, args[1].Expression, explicitSrcType, model, ct, out _, out _, out _, out var srcValType))
                    return null;
                var tb = compilation.GetTypeByMetadataName("Giral.TargetBinding`1")!.Construct(targetValType);
                var fromDef = tb.GetMembers("From").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 2 && IsFunc2(m.Parameters[1].Type));
                if (fromDef is null)
                    return null;
                return BuildSingleSourceSite(invocation, fromDef.Construct(explicitSrcType, srcValType!), model, blueprintLookup, attrSyntax, diagLocation, isAsync: false, ct);
            }

            if (args.Count == 3 && implicitSourceType is not null && args[0].Expression is LambdaExpressionSyntax)
            {
                if (!TryBindLambdaSpeculatively(invocation, args[0].Expression, implicitSourceType, model, ct, out _, out _, out _, out var t1) ||
                    !TryBindLambdaSpeculatively(invocation, args[1].Expression, implicitSourceType, model, ct, out _, out _, out _, out var t2) ||
                    !TryBindCombineSpeculatively(invocation, args[2].Expression, [t1!, t2!], model, ct, out var resType))
                    return null;
                var tb = compilation.GetTypeByMetadataName("Giral.TargetBinding`2")!.Construct(implicitSourceType, targetValType);
                var fromDef = tb.GetMembers("From").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 3 && IsFunc2(m.Parameters[0].Type) && IsFunc2(m.Parameters[1].Type));
                if (fromDef is null)
                    return null;
                return BuildMultiSourceSite(invocation, fromDef.Construct(t1!, t2!, resType!), model, blueprintLookup, attrSyntax, diagLocation, 2, ct);
            }

            if (args.Count == 4 && implicitSourceType is not null && args[0].Expression is LambdaExpressionSyntax)
            {
                if (!TryBindLambdaSpeculatively(invocation, args[0].Expression, implicitSourceType, model, ct, out _, out _, out _, out var t1) ||
                    !TryBindLambdaSpeculatively(invocation, args[1].Expression, implicitSourceType, model, ct, out _, out _, out _, out var t2) ||
                    !TryBindLambdaSpeculatively(invocation, args[2].Expression, implicitSourceType, model, ct, out _, out _, out _, out var t3) ||
                    !TryBindCombineSpeculatively(invocation, args[3].Expression, [t1!, t2!, t3!], model, ct, out var resType))
                    return null;
                var tb = compilation.GetTypeByMetadataName("Giral.TargetBinding`2")!.Construct(implicitSourceType, targetValType);
                var fromDef = tb.GetMembers("From").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 4 && IsFunc2(m.Parameters[0].Type) && IsFunc2(m.Parameters[1].Type) && IsFunc2(m.Parameters[2].Type));
                if (fromDef is null)
                    return null;
                return BuildMultiSourceSite(invocation, fromDef.Construct(t1!, t2!, t3!, resType!), model, blueprintLookup, attrSyntax, diagLocation, 3, ct);
            }

            if (args.Count == 4 && args[0].Expression is not LambdaExpressionSyntax && args[1].Expression is LambdaExpressionSyntax)
            {
                var explicitSrcType = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
                if (explicitSrcType is null ||
                    (explicitSrcType is INamedTypeSymbol expNamed && expNamed.OriginalDefinition.MetadataName == "BindingEndpoint`1"))
                    return null;
                if (!TryBindLambdaSpeculatively(invocation, args[1].Expression, explicitSrcType, model, ct, out _, out _, out _, out var t1) ||
                    !TryBindLambdaSpeculatively(invocation, args[2].Expression, explicitSrcType, model, ct, out _, out _, out _, out var t2) ||
                    !TryBindCombineSpeculatively(invocation, args[3].Expression, [t1!, t2!], model, ct, out var resType))
                    return null;
                var tb = compilation.GetTypeByMetadataName("Giral.TargetBinding`1")!.Construct(targetValType);
                var fromDef = tb.GetMembers("From").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 4 && IsFunc2(m.Parameters[1].Type) && IsFunc2(m.Parameters[2].Type));
                if (fromDef is null)
                    return null;
                return BuildMultiSourceSite(invocation, fromDef.Construct(explicitSrcType, t1!, t2!, resType!), model, blueprintLookup, attrSyntax, diagLocation, 2, ct);
            }

            if (args.Count == 5 && args[0].Expression is not LambdaExpressionSyntax && args[1].Expression is LambdaExpressionSyntax)
            {
                var explicitSrcType = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
                if (explicitSrcType is null ||
                    (explicitSrcType is INamedTypeSymbol expNamed && expNamed.OriginalDefinition.MetadataName == "BindingEndpoint`1"))
                    return null;
                if (!TryBindLambdaSpeculatively(invocation, args[1].Expression, explicitSrcType, model, ct, out _, out _, out _, out var t1) ||
                    !TryBindLambdaSpeculatively(invocation, args[2].Expression, explicitSrcType, model, ct, out _, out _, out _, out var t2) ||
                    !TryBindLambdaSpeculatively(invocation, args[3].Expression, explicitSrcType, model, ct, out _, out _, out _, out var t3) ||
                    !TryBindCombineSpeculatively(invocation, args[4].Expression, [t1!, t2!, t3!], model, ct, out var resType))
                    return null;
                var tb = compilation.GetTypeByMetadataName("Giral.TargetBinding`1")!.Construct(targetValType);
                var fromDef = tb.GetMembers("From").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 5 && IsFunc2(m.Parameters[1].Type) && IsFunc2(m.Parameters[2].Type) && IsFunc2(m.Parameters[3].Type));
                if (fromDef is null)
                    return null;
                return BuildMultiSourceSite(invocation, fromDef.Construct(explicitSrcType, t1!, t2!, t3!, resType!), model, blueprintLookup, attrSyntax, diagLocation, 3, ct);
            }
        }
        else if (methodName == "FromAsync")
        {
            if (args.Count == 2 && implicitSourceType is not null)
            {
                if (!TryBindLambdaSpeculatively(invocation, args[0].Expression, implicitSourceType, model, ct, out _, out _, out _, out var inputType))
                    return null;
                var execInfo = TryInferAsyncExecuteInfo(invocation, args[1].Expression, inputType!, model, ct);
                if (execInfo is null)
                    return null;
                var tb = compilation.GetTypeByMetadataName("Giral.TargetBinding`2")!.Construct(implicitSourceType, targetValType);
                var fromAsyncDef = FindMatchingFromAsyncMethod(tb, 2, execInfo.Value.HasCancellationToken, execInfo.Value.ReturnsTask);
                if (fromAsyncDef is null)
                    return null;
                return BuildSingleSourceSite(invocation, fromAsyncDef.Construct(inputType!, execInfo.Value.ResultType), model, blueprintLookup, attrSyntax, diagLocation, isAsync: true, ct, execInfo);
            }

            if (args.Count == 3)
            {
                var explicitSrcType = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
                if (explicitSrcType is null)
                    return null;
                if (!TryBindLambdaSpeculatively(invocation, args[1].Expression, explicitSrcType, model, ct, out _, out _, out _, out var inputType))
                    return null;
                var execInfo = TryInferAsyncExecuteInfo(invocation, args[2].Expression, inputType!, model, ct);
                if (execInfo is null)
                    return null;
                var tb = compilation.GetTypeByMetadataName("Giral.TargetBinding`1")!.Construct(targetValType);
                var fromAsyncDef = FindMatchingFromAsyncMethod(tb, 3, execInfo.Value.HasCancellationToken, execInfo.Value.ReturnsTask);
                if (fromAsyncDef is null)
                    return null;
                return BuildSingleSourceSite(invocation, fromAsyncDef.Construct(explicitSrcType, inputType!, execInfo.Value.ResultType), model, blueprintLookup, attrSyntax, diagLocation, isAsync: true, ct, execInfo);
            }
        }

        return null;
    }

    private static (ITypeSymbol? ImplicitSourceType, ITypeSymbol TargetValueType)? ResolveRootBindInfo(
        ExpressionSyntax expr,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct)
    {
        expr = UnwrapParentheses(expr);
        if (expr is not InvocationExpressionSyntax bindInv)
            return null;

        var args = bindInv.ArgumentList.Arguments;
        ITypeSymbol? targetValType = null;
        if (args.Count == 2)
        {
            var targetType = ResolveExpressionType(args[0].Expression, bindInv, model, blueprintLookup, ct);
            if (TryExtractTargetProperty(args[1].Expression, targetType, model, ct, out var prop, out _))
                targetValType = prop!.Type;
        }
        else if (args.Count == 1)
        {
            if (blueprintLookup.ResolveViewModelHostValueType(args[0].Expression, bindInv, model, ct) is { } vmHostType)
            {
                targetValType = vmHostType;
            }
            else
            {
                var argType = ResolveExpressionType(args[0].Expression, bindInv, model, blueprintLookup, ct) as INamedTypeSymbol;
                if (argType?.OriginalDefinition.MetadataName == "BindingEndpoint`1")
                {
                    targetValType = argType.TypeArguments[0];
                }
                else if (argType is not null)
                {
                    var vmHostIface = argType.AllInterfaces.FirstOrDefault(i =>
                        i.OriginalDefinition.MetadataName == "IViewModelHost`1" &&
                        i.ContainingNamespace?.ToDisplayString() == "Giral");
                    if (vmHostIface is not null)
                        targetValType = vmHostIface.TypeArguments[0];
                    else if (blueprintLookup.TryFindViewHostModelType(argType) is { } catalogHostVm)
                        targetValType = catalogHostVm;
                    else if (argType.OriginalDefinition.MetadataName == "ItemSelection`1")
                        targetValType = argType.TypeArguments[0];
                }
            }
        }

        if (targetValType is null)
            return null;

        ITypeSymbol? implicitSource = null;
        if (bindInv.Expression is MemberAccessExpressionSyntax recvMember)
        {
            var hostType = ResolveExpressionType(recvMember.Expression, bindInv, model, blueprintLookup, ct) as INamedTypeSymbol;
            implicitSource = ExtractImplicitSourceFromHost(hostType);
        }
        else
        {
            var enclosing = model.GetEnclosingSymbol(bindInv.SpanStart, ct)?.ContainingType;
            implicitSource = ExtractImplicitSourceFromHost(enclosing);
        }

        return (implicitSource, targetValType);
    }

    private static SiteItem? TryTransformUnresolvedCollectionCall(
        InvocationExpressionSyntax invocation,
        MemberAccessExpressionSyntax member,
        string methodName,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        string attrSyntax,
        Location diagLocation,
        CancellationToken ct)
    {
        var chainInfo = ResolveRootBindItemsChain(member.Expression, model, blueprintLookup, ct);
        if (chainInfo is null)
            return null;

        var compilation = model.Compilation;
        var args = invocation.ArgumentList.Arguments;

        if (methodName == "ItemsSource")
        {
            if (args.Count == 1 && chainInfo.Value.TargetImplicitSourceType is { } impSrc && !ContainsUnresolvedType(impSrc))
            {
                if (ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct) is INamedTypeSymbol argNamed &&
                    (argNamed.OriginalDefinition.MetadataName is "BindingEndpoint`1" or "CollectionModel`2" or "PagedItems`2"))
                    return null;

                if (args[0].Expression is not LambdaExpressionSyntax)
                    return null;

                if (!TryBindLambdaSpeculatively(invocation, args[0].Expression, impSrc, model, ct, out _, out _, out _, out var colType) ||
                    colType is null ||
                    !TryExtractCollectionElementType(colType, compilation, out var itemType))
                {
                    return SiteItem.Error(InvalidSourceSelector, diagLocation,
                        "ItemsSource selector must be an inline lambda expression returning an IEnumerable<T> (such as vm => vm.Items).");
                }

                var targetType = compilation.GetTypeByMetadataName(
                    chainInfo.Value.IsColumnView ? "Giral.ColumnItemsBindingTarget`1" : "Giral.ItemsBindingTarget`1")!
                    .Construct(impSrc);
                var itemsSourceDef = targetType.GetMembers("ItemsSource").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 1 && IsFunc2(m.Parameters[0].Type));
                if (itemsSourceDef is null)
                    return null;
                return BuildCollectionItemsSourceSite(invocation, itemsSourceDef.Construct(itemType!), model, attrSyntax, diagLocation, ct);
            }

            if (args.Count == 2)
            {
                var explicitSrcType = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
                if (explicitSrcType is null || ContainsUnresolvedType(explicitSrcType))
                    return null;

                if (!TryBindLambdaSpeculatively(invocation, args[1].Expression, explicitSrcType, model, ct, out _, out _, out _, out var colType) ||
                    colType is null ||
                    !TryExtractCollectionElementType(colType, compilation, out var itemType))
                {
                    return null;
                }

                var targetType = compilation.GetTypeByMetadataName(
                    chainInfo.Value.IsColumnView ? "Giral.ColumnItemsBindingTarget" : "Giral.ItemsBindingTarget")!;
                var itemsSourceDef = targetType.GetMembers("ItemsSource").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 2 && IsFunc2(m.Parameters[1].Type));
                if (itemsSourceDef is null)
                    return null;
                return BuildCollectionItemsSourceSite(invocation, itemsSourceDef.Construct(explicitSrcType, itemType!), model, attrSyntax, diagLocation, ct);
            }

            return null;
        }

        if (chainInfo.Value.ItemType is not { } resolvedItemType || ContainsUnresolvedType(resolvedItemType))
            return null;

        var activeImplicitSource = chainInfo.Value.BuilderImplicitSourceType;
        var builderConcrete = compilation.GetTypeByMetadataName(
            chainInfo.Value.IsColumnView
                ? (activeImplicitSource is not null ? "Giral.ColumnItemsBindingBuilder`2" : "Giral.ColumnItemsBindingBuilder`1")
                : (activeImplicitSource is not null ? "Giral.ItemsBindingBuilder`2" : "Giral.ItemsBindingBuilder`1"))!;
        var concreteConstructed = activeImplicitSource is not null
            ? builderConcrete.Construct(activeImplicitSource, resolvedItemType)
            : builderConcrete.Construct(resolvedItemType);
        var baseConstructed = (INamedTypeSymbol)concreteConstructed.BaseType!;

        if (methodName == "SelectedItem")
        {
            if (args.Count is 1 or 2 && activeImplicitSource is not null && args[0].Expression is LambdaExpressionSyntax)
            {
                var def = baseConstructed.GetMembers("SelectedItem").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 2 && IsFunc2(m.Parameters[0].Type));
                return def is null ? null : BuildCollectionSelectedItemSite(invocation, def, model, attrSyntax, diagLocation, ct);
            }
            if (args.Count is 2 or 3 && args[1].Expression is LambdaExpressionSyntax)
            {
                var expSrc = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
                if (expSrc is null || ContainsUnresolvedType(expSrc))
                    return null;
                var def = baseConstructed.GetMembers("SelectedItem").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 3 && IsFunc2(m.Parameters[1].Type));
                return def is null ? null : BuildCollectionSelectedItemSite(invocation, def.Construct(expSrc), model, attrSyntax, diagLocation, ct);
            }
            return null;
        }

        if (methodName == "SelectedItems")
        {
            if (args.Count is 1 or 2 && activeImplicitSource is not null && args[0].Expression is LambdaExpressionSyntax)
            {
                if (!TryBindLambdaSpeculatively(invocation, args[0].Expression, activeImplicitSource, model, ct, out _, out _, out _, out var selType) || selType is null)
                    return null;
                var isObs = args.Count == 1 && IsObservableCollectionType(selType, resolvedItemType, compilation);
                var paramCount = isObs ? 1 : 2;
                var def = baseConstructed.GetMembers("SelectedItems").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == paramCount && IsFunc2(m.Parameters[0].Type));
                return def is null ? null : BuildCollectionSelectedItemsSite(invocation, def, model, attrSyntax, diagLocation, isObs, ct);
            }
            if (args.Count is 2 or 3 && args[1].Expression is LambdaExpressionSyntax)
            {
                var expSrc = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
                if (expSrc is null || ContainsUnresolvedType(expSrc) ||
                    !TryBindLambdaSpeculatively(invocation, args[1].Expression, expSrc, model, ct, out _, out _, out _, out var selType) || selType is null)
                    return null;
                var isObs = args.Count == 2 && IsObservableCollectionType(selType, resolvedItemType, compilation);
                var paramCount = isObs ? 2 : 3;
                var def = baseConstructed.GetMembers("SelectedItems").OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == paramCount && IsFunc2(m.Parameters[1].Type));
                return def is null ? null : BuildCollectionSelectedItemsSite(invocation, def.Construct(expSrc), model, attrSyntax, diagLocation, isObs, ct);
            }
            return null;
        }

        if (methodName is "Filter" or "Sort")
        {
            var isSort = methodName == "Sort";
            if (args.Count == 2 && activeImplicitSource is not null && args[0].Expression is LambdaExpressionSyntax)
            {
                if (!TryBindLambdaSpeculatively(invocation, args[0].Expression, activeImplicitSource, model, ct, out _, out _, out _, out var argType) ||
                    argType is null || ContainsUnresolvedType(argType))
                    return null;
                var def = baseConstructed.GetMembers(methodName).OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 2 && IsFunc2(m.Parameters[0].Type));
                return def is null ? null : BuildCollectionArgTransformSite(invocation, def.Construct(argType), model, attrSyntax, diagLocation, isSort, ct);
            }
            if (args.Count == 3 && args[1].Expression is LambdaExpressionSyntax)
            {
                var expSrc = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
                if (expSrc is null || ContainsUnresolvedType(expSrc) ||
                    !TryBindLambdaSpeculatively(invocation, args[1].Expression, expSrc, model, ct, out _, out _, out _, out var argType) ||
                    argType is null || ContainsUnresolvedType(argType))
                    return null;
                var def = baseConstructed.GetMembers(methodName).OfType<IMethodSymbol>()
                    .FirstOrDefault(m => m.Parameters.Length == 3 && IsFunc2(m.Parameters[1].Type));
                return def is null ? null : BuildCollectionArgTransformSite(invocation, def.Construct(expSrc, argType), model, attrSyntax, diagLocation, isSort, ct);
            }
            return null;
        }

        if (methodName == "TextColumn" && chainInfo.Value.IsColumnView && args.Count >= 2)
        {
            var firstArgType = ResolveExpressionType(args[0].Expression, invocation, model, blueprintLookup, ct);
            var isExistingCol = firstArgType?.Name == "ColumnViewColumn" &&
                                firstArgType.ContainingNamespace?.ToDisplayString() == "Gtk";
            var isStringTitle = firstArgType?.SpecialType == SpecialType.System_String;
            if (!isExistingCol && !isStringTitle)
                return null;

            var paramCount = isExistingCol ? 5 : 9;
            var def = concreteConstructed.GetMembers("TextColumn").OfType<IMethodSymbol>()
                .FirstOrDefault(m => m.Parameters.Length == paramCount && IsFunc2(m.Parameters[1].Type));
            return def is null ? null : BuildColumnTextSite(invocation, def, model, attrSyntax, diagLocation, ct);
        }

        return null;
    }

    private static bool TryResolveBindMenuHost(
        ExpressionSyntax expr,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct,
        out bool isBindMenu,
        out ITypeSymbol? implicitSource)
    {
        isBindMenu = false;
        implicitSource = null;
        if (UnwrapParentheses(expr) is not InvocationExpressionSyntax bindMenuInv ||
            bindMenuInv.ArgumentList.Arguments.Count != 1)
            return false;

        var name = bindMenuInv.Expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax { Name: IdentifierNameSyntax mid } => mid.Identifier.ValueText,
            _ => null
        };
        if (name != "BindMenu")
            return false;

        isBindMenu = true;
        if (bindMenuInv.Expression is MemberAccessExpressionSyntax recvMember)
        {
            var hostType = ResolveExpressionType(recvMember.Expression, bindMenuInv, model, blueprintLookup, ct) as INamedTypeSymbol;
            implicitSource = ExtractImplicitSourceFromHost(hostType);
        }
        else
        {
            var enclosing = model.GetEnclosingSymbol(bindMenuInv.SpanStart, ct)?.ContainingType;
            implicitSource = ExtractImplicitSourceFromHost(enclosing);
        }
        return true;
    }

    private readonly struct CollectionChainInfo
    {
        public CollectionChainInfo(
            ITypeSymbol? targetImplicitSourceType,
            ITypeSymbol? builderImplicitSourceType,
            ITypeSymbol? itemType,
            bool isColumnView)
        {
            TargetImplicitSourceType = targetImplicitSourceType;
            BuilderImplicitSourceType = builderImplicitSourceType;
            ItemType = itemType;
            IsColumnView = isColumnView;
        }

        public ITypeSymbol? TargetImplicitSourceType { get; }
        public ITypeSymbol? BuilderImplicitSourceType { get; }
        public ITypeSymbol? ItemType { get; }
        public bool IsColumnView { get; }
    }

    private static CollectionChainInfo? ResolveRootBindItemsChain(
        ExpressionSyntax expr,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct)
    {
        var steps = new List<InvocationExpressionSyntax>();
        var current = UnwrapParentheses(expr);
        InvocationExpressionSyntax? bindItemsInv = null;
        while (current is InvocationExpressionSyntax inv)
        {
            var invName = inv.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => (ma.Name as SimpleNameSyntax)?.Identifier.ValueText,
                _ => null
            };
            if (invName == "BindItems")
            {
                bindItemsInv = inv;
                break;
            }
            steps.Add(inv);
            if (inv.Expression is MemberAccessExpressionSyntax nextMember)
                current = UnwrapParentheses(nextMember.Expression);
            else
                break;
        }

        if (bindItemsInv is null || bindItemsInv.ArgumentList.Arguments.Count != 1)
            return null;

        var targetWidgetType = ResolveExpressionType(bindItemsInv.ArgumentList.Arguments[0].Expression, bindItemsInv, model, blueprintLookup, ct);
        if (targetWidgetType is null)
            return null;

        var isColumnView = targetWidgetType.Name == "ColumnView" &&
                           targetWidgetType.ContainingNamespace?.ToDisplayString() == "Gtk";

        ITypeSymbol? targetImplicitSource = null;
        if (bindItemsInv.Expression is MemberAccessExpressionSyntax recvMember)
        {
            var hostType = ResolveExpressionType(recvMember.Expression, bindItemsInv, model, blueprintLookup, ct) as INamedTypeSymbol;
            targetImplicitSource = ExtractImplicitSourceFromHost(hostType);
        }
        else
        {
            var enclosing = model.GetEnclosingSymbol(bindItemsInv.SpanStart, ct)?.ContainingType;
            targetImplicitSource = ExtractImplicitSourceFromHost(enclosing);
        }

        ITypeSymbol? itemType = null;
        var builderImplicitSource = targetImplicitSource;
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            var step = steps[i];
            var stepName = (step.Expression as MemberAccessExpressionSyntax)?.Name is SimpleNameSyntax sn ? sn.Identifier.ValueText : null;
            var stepArgs = step.ArgumentList.Arguments;
            if (stepName == "ItemsSource")
            {
                if (stepArgs.Count == 1)
                {
                    if (stepArgs[0].Expression is LambdaExpressionSyntax && targetImplicitSource is not null)
                    {
                        if (TryBindLambdaSpeculatively(step, stepArgs[0].Expression, targetImplicitSource, model, ct, out _, out _, out _, out var colType) &&
                            colType is not null && TryExtractCollectionElementType(colType, model.Compilation, out var elem))
                            itemType = elem;
                    }
                    else if (ResolveExpressionType(stepArgs[0].Expression, step, model, blueprintLookup, ct) is { } directType &&
                             TryExtractCollectionElementType(directType, model.Compilation, out var elem))
                    {
                        itemType = elem;
                    }
                }
                else if (stepArgs.Count == 2)
                {
                    builderImplicitSource = null;
                    var expSrc = ResolveExpressionType(stepArgs[0].Expression, step, model, blueprintLookup, ct);
                    if (expSrc is not null &&
                        TryBindLambdaSpeculatively(step, stepArgs[1].Expression, expSrc, model, ct, out _, out _, out _, out var colType) &&
                        colType is not null && TryExtractCollectionElementType(colType, model.Compilation, out var elem))
                    {
                        itemType = elem;
                    }
                }
                break;
            }
            if (stepName == "IncrementalLoading")
            {
                if ((step.Expression as MemberAccessExpressionSyntax)?.Name is GenericNameSyntax gen && gen.TypeArgumentList.Arguments.Count == 1)
                {
                    itemType = model.GetTypeInfo(gen.TypeArgumentList.Arguments[0], ct).Type;
                }
                else if (stepArgs.Count >= 1)
                {
                    var fetchInfo = model.GetTypeInfo(stepArgs[0].Expression, ct);
                    var fnType = (fetchInfo.Type ?? fetchInfo.ConvertedType) as INamedTypeSymbol;
                    if (fnType?.DelegateInvokeMethod?.ReturnType is INamedTypeSymbol { Name: "Task", Arity: 1 } taskRet &&
                        taskRet.TypeArguments[0] is INamedTypeSymbol { Name: "PagedItemsPage", Arity: 1 } pageRet)
                    {
                        itemType = pageRet.TypeArguments[0];
                    }
                }
                break;
            }
        }

        return new CollectionChainInfo(targetImplicitSource, builderImplicitSource, itemType, isColumnView);
    }

    private static bool TryExtractCollectionElementType(ITypeSymbol type, Compilation compilation, out ITypeSymbol? elementType)
    {
        elementType = null;
        if (type is INamedTypeSymbol named)
        {
            if (named.OriginalDefinition.MetadataName is "CollectionModel`2" or "PagedItems`2" && named.TypeArguments.Length == 2)
            {
                elementType = named.TypeArguments[0];
                return true;
            }
            if (named.OriginalDefinition.MetadataName == "BindingEndpoint`1" && named.TypeArguments.Length == 1)
                return TryExtractCollectionElementType(named.TypeArguments[0], compilation, out elementType);
        }

        var ienumDef = compilation.GetTypeByMetadataName("System.Collections.Generic.IEnumerable`1");
        if (ienumDef is null)
            return false;

        if (type is INamedTypeSymbol direct && SymbolEqualityComparer.Default.Equals(direct.OriginalDefinition, ienumDef))
        {
            elementType = direct.TypeArguments[0];
            return true;
        }

        var matches = type.AllInterfaces
            .Where(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, ienumDef))
            .ToArray();
        if (matches.Length == 1)
        {
            elementType = matches[0].TypeArguments[0];
            return true;
        }

        return false;
    }

    private static bool IsObservableCollectionType(ITypeSymbol type, ITypeSymbol itemType, Compilation compilation)
    {
        var obsDef = compilation.GetTypeByMetadataName("System.Collections.ObjectModel.ObservableCollection`1");
        return obsDef is not null &&
               type is INamedTypeSymbol named &&
               SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, obsDef) &&
               SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], itemType);
    }

    private static ITypeSymbol? ExtractImplicitSourceFromHost(INamedTypeSymbol? type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var def = current.OriginalDefinition;
            if (def.ContainingNamespace?.ToDisplayString() != "Giral")
                continue;
            if ((def.Name == "View" || def.Name == "Window") && def.TypeParameters.Length == 2)
                return current.TypeArguments[1];
            if ((def.Name == "BindingScope" || def.Name == "ItemContext") && def.TypeParameters.Length == 1)
                return current.TypeArguments[0];
        }
        return null;
    }

    private static INamedTypeSymbol? ResolveFluentBuilderType(
        ExpressionSyntax expr,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct)
    {
        var current = UnwrapParentheses(expr);
        while (current is InvocationExpressionSyntax inv &&
               inv.Expression is MemberAccessExpressionSyntax member)
        {
            var name = (member.Name as SimpleNameSyntax)?.Identifier.ValueText;
            if (name == "From")
            {
                var bindInfo = ResolveRootBindInfo(member.Expression, model, blueprintLookup, ct);
                if (bindInfo is null)
                    return null;
                var args = inv.ArgumentList.Arguments;
                ITypeSymbol? srcValType = null;
                if (args.Count == 1 && bindInfo.Value.ImplicitSourceType is { } impSrc)
                {
                    TryBindLambdaSpeculatively(inv, args[0].Expression, impSrc, model, ct, out _, out _, out _, out srcValType);
                }
                else if (args.Count == 2)
                {
                    var expSrc = ResolveExpressionType(args[0].Expression, inv, model, blueprintLookup, ct);
                    if (expSrc is not null)
                        TryBindLambdaSpeculatively(inv, args[1].Expression, expSrc, model, ct, out _, out _, out _, out srcValType);
                }
                if (srcValType is null)
                    return null;
                return model.Compilation.GetTypeByMetadataName("Giral.BindingBuilder`2")!
                    .Construct(srcValType, bindInfo.Value.TargetValueType);
            }
            if (name == "FromAsync")
            {
                var bindInfo = ResolveRootBindInfo(member.Expression, model, blueprintLookup, ct);
                if (bindInfo is null)
                    return null;
                var args = inv.ArgumentList.Arguments;
                ITypeSymbol? inputType = null;
                AsyncExecuteInfo? execInfo = null;
                if (args.Count == 1)
                {
                    inputType = model.Compilation.GetSpecialType(SpecialType.System_Boolean);
                    execInfo = TryInferParameterlessAsyncExecuteInfo(inv, args[0].Expression, model, ct);
                }
                else if (args.Count == 2 && bindInfo.Value.ImplicitSourceType is { } impSrc)
                {
                    if (TryBindLambdaSpeculatively(inv, args[0].Expression, impSrc, model, ct, out _, out _, out _, out inputType))
                        execInfo = TryInferAsyncExecuteInfo(inv, args[1].Expression, inputType!, model, ct);
                }
                else if (args.Count == 3)
                {
                    var expSrc = ResolveExpressionType(args[0].Expression, inv, model, blueprintLookup, ct);
                    if (expSrc is not null &&
                        TryBindLambdaSpeculatively(inv, args[1].Expression, expSrc, model, ct, out _, out _, out _, out inputType))
                    {
                        execInfo = TryInferAsyncExecuteInfo(inv, args[2].Expression, inputType!, model, ct);
                    }
                }
                if (inputType is null || execInfo is null)
                    return null;
                return model.Compilation.GetTypeByMetadataName("Giral.AsyncBindingBuilder`3")!
                    .Construct(inputType, execInfo.Value.ResultType, bindInfo.Value.TargetValueType);
            }
            current = UnwrapParentheses(member.Expression);
        }
        return null;
    }

    private static bool TryGetChainResultType(
        SyntaxNode contextNode,
        ExpressionSyntax selectorExpr,
        ITypeSymbol sourceType,
        SemanticModel model,
        CancellationToken ct,
        out ITypeSymbol? resultType)
    {
        resultType = null;
        var info = model.GetTypeInfo(selectorExpr, ct);
        if (info.ConvertedType is INamedTypeSymbol { Name: "Func", Arity: 2 } func &&
            !ContainsUnresolvedType(func.TypeArguments[1]))
        {
            resultType = func.TypeArguments[1];
            return true;
        }
        return false;
    }

    private static bool TryBindLambdaSpeculatively(
        SyntaxNode contextNode,
        ExpressionSyntax selectorExpr,
        ITypeSymbol sourceType,
        SemanticModel model,
        CancellationToken ct,
        out SemanticModel? specModel,
        out IParameterSymbol? specParam,
        out ExpressionSyntax? specBody,
        out ITypeSymbol? resultType)
    {
        specModel = null;
        specParam = null;
        specBody = null;
        resultType = null;

        string paramName;
        string bodyText;
        if (selectorExpr is SimpleLambdaExpressionSyntax simple && simple.Body is ExpressionSyntax simpleBody)
        {
            paramName = simple.Parameter.Identifier.ValueText;
            bodyText = simpleBody.ToFullString();
        }
        else if (selectorExpr is ParenthesizedLambdaExpressionSyntax paren &&
                 paren.ParameterList.Parameters.Count == 1 &&
                 paren.Body is ExpressionSyntax parenBody)
        {
            paramName = paren.ParameterList.Parameters[0].Identifier.ValueText;
            bodyText = parenBody.ToFullString();
        }
        else
        {
            return false;
        }

        var stmt = contextNode.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
        if (stmt is null)
            return false;

        var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
        var specStmt = SyntaxFactory.ParseStatement($"var _giral_spec = ({sourceFull} {paramName}) => {bodyText};");
        if (!model.TryGetSpeculativeSemanticModel(stmt.SpanStart, specStmt, out specModel) || specModel is null)
            return false;

        var specLambda = specStmt.DescendantNodes().OfType<ParenthesizedLambdaExpressionSyntax>().FirstOrDefault();
        if (specLambda?.Body is not ExpressionSyntax lambdaBody)
            return false;

        specParam = specModel.GetDeclaredSymbol(specLambda.ParameterList.Parameters[0], ct);
        specBody = lambdaBody;
        var typeInfo = specModel.GetTypeInfo(lambdaBody, ct);
        resultType = typeInfo.Type ?? typeInfo.ConvertedType;
        return specParam is not null && resultType is not null && !ContainsUnresolvedType(resultType);
    }

    private static bool TryBindCombineSpeculatively(
        SyntaxNode contextNode,
        ExpressionSyntax combineExpr,
        ITypeSymbol[] inputTypes,
        SemanticModel model,
        CancellationToken ct,
        out ITypeSymbol? resultType)
    {
        resultType = null;
        var stmt = contextNode.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
        if (stmt is null)
            return false;

        if (combineExpr is ParenthesizedLambdaExpressionSyntax paren)
        {
            if (paren.ParameterList.Parameters.Count != inputTypes.Length)
                return false;

            var paramList = string.Join(", ", paren.ParameterList.Parameters.Select((p, i) =>
                $"{inputTypes[i].ToDisplayString(FullTypeFormat)} {p.Identifier.ValueText}"));

            if (paren.Body is ExpressionSyntax exprBody)
            {
                var specStmt = SyntaxFactory.ParseStatement($"var _giral_spec = ({paramList}) => {exprBody.ToFullString()};");
                if (!model.TryGetSpeculativeSemanticModel(stmt.SpanStart, specStmt, out var specModel) || specModel is null)
                    return false;

                var specLambda = specStmt.DescendantNodes().OfType<ParenthesizedLambdaExpressionSyntax>().FirstOrDefault();
                if (specLambda?.Body is not ExpressionSyntax lambdaBody)
                    return false;

                var typeInfo = specModel.GetTypeInfo(lambdaBody, ct);
                resultType = typeInfo.Type ?? typeInfo.ConvertedType;
                return resultType is not null && !ContainsUnresolvedType(resultType);
            }

            if (paren.Body is BlockSyntax blockBody)
            {
                var specStmt = SyntaxFactory.ParseStatement($"var _giral_spec = ({paramList}) => {blockBody.ToFullString()};");
                if (!model.TryGetSpeculativeSemanticModel(stmt.SpanStart, specStmt, out var specModel) || specModel is null)
                    return false;

                var specLambda = specStmt.DescendantNodes().OfType<ParenthesizedLambdaExpressionSyntax>().FirstOrDefault();
                if (specLambda is null)
                    return false;

                if (specModel.GetSymbolInfo(specLambda, ct).Symbol is IMethodSymbol lambdaSym &&
                    !ContainsUnresolvedType(lambdaSym.ReturnType) &&
                    lambdaSym.ReturnType.SpecialType != SpecialType.System_Void)
                {
                    resultType = lambdaSym.ReturnType;
                    return true;
                }

                if (specLambda.Body is BlockSyntax specBlock)
                {
                    foreach (var ret in specBlock.DescendantNodes(static n => n is not LambdaExpressionSyntax and not LocalFunctionStatementSyntax)
                        .OfType<ReturnStatementSyntax>())
                    {
                        if (ret.Expression is null)
                            continue;
                        var retInfo = specModel.GetTypeInfo(ret.Expression, ct);
                        var candidate = retInfo.Type ?? retInfo.ConvertedType;
                        if (candidate is not null && !ContainsUnresolvedType(candidate))
                        {
                            resultType = candidate;
                            return true;
                        }
                    }
                }

                return false;
            }

            return false;
        }

        // Method group or delegate expression (e.g. FormatLabel)
        var synthParams = string.Join(", ", inputTypes.Select((t, i) => $"{t.ToDisplayString(FullTypeFormat)} __p{i}"));
        var synthArgs = string.Join(", ", Enumerable.Range(0, inputTypes.Length).Select(static i => $"__p{i}"));
        var callSpecStmt = SyntaxFactory.ParseStatement($"var _giral_spec = ({synthParams}) => ({combineExpr.ToFullString()})({synthArgs});");
        if (!model.TryGetSpeculativeSemanticModel(stmt.SpanStart, callSpecStmt, out var callSpecModel) || callSpecModel is null)
            return false;

        var callSpecLambda = callSpecStmt.DescendantNodes().OfType<ParenthesizedLambdaExpressionSyntax>().FirstOrDefault();
        if (callSpecLambda?.Body is not ExpressionSyntax callBody)
            return false;

        var callTypeInfo = callSpecModel.GetTypeInfo(callBody, ct);
        resultType = callTypeInfo.Type ?? callTypeInfo.ConvertedType;
        return resultType is not null && !ContainsUnresolvedType(resultType);
    }

    private static IMethodSymbol? FindMatchingFromAsyncMethod(
        INamedTypeSymbol targetBinding,
        int paramCount,
        bool hasCancellationToken,
        bool returnsTask)
    {
        var selectorIndex = paramCount - 2;
        var expectedTaskName = returnsTask ? "Task" : "ValueTask";
        var expectedDelegateArity = hasCancellationToken ? 3 : 2;
        return targetBinding.GetMembers("FromAsync").OfType<IMethodSymbol>()
            .FirstOrDefault(m =>
                m.Parameters.Length == paramCount &&
                IsFunc2(m.Parameters[selectorIndex].Type) &&
                m.Parameters[selectorIndex + 1].Type is INamedTypeSymbol { Name: "Func" } fn &&
                fn.Arity == expectedDelegateArity &&
                fn.TypeArguments[fn.Arity - 1] is INamedTypeSymbol ret &&
                ret.Name == expectedTaskName);
    }

    private static AsyncExecuteInfo? TryInferParameterlessAsyncExecuteInfo(
        SyntaxNode contextNode,
        ExpressionSyntax executeExpr,
        SemanticModel model,
        CancellationToken ct)
    {
        var stmt = contextNode.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
        if (stmt is null)
            return null;

        if (executeExpr is ParenthesizedLambdaExpressionSyntax paren && paren.ParameterList.Parameters.Count == 1)
        {
            var p0 = paren.ParameterList.Parameters[0].Identifier.ValueText;
            var isAsyncLambda = paren.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
            var asyncMod = isAsyncLambda ? "async " : "";
            return InferLambdaTaskInfo(stmt, $"{asyncMod}(global::System.Threading.CancellationToken {p0}) => {paren.Body.ToFullString()}", hasCt: true, isAsyncLambda, model, ct);
        }
        if (executeExpr is SimpleLambdaExpressionSyntax simple)
        {
            var p0 = simple.Parameter.Identifier.ValueText;
            var isAsyncLambda = simple.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
            var asyncMod = isAsyncLambda ? "async " : "";
            return InferLambdaTaskInfo(stmt, $"{asyncMod}(global::System.Threading.CancellationToken {p0}) => {simple.Body.ToFullString()}", hasCt: true, isAsyncLambda, model, ct);
        }
        if (executeExpr is not LambdaExpressionSyntax)
        {
            var specStmt = SyntaxFactory.ParseStatement($"var _giral_call = {executeExpr.ToFullString()}(default(global::System.Threading.CancellationToken));");
            return InferCallTaskInfo(stmt, specStmt, hasCt: true, model, ct);
        }
        return null;
    }

    private static AsyncExecuteInfo? TryInferAsyncExecuteInfo(
        SyntaxNode contextNode,
        ExpressionSyntax executeExpr,
        ITypeSymbol inputType,
        SemanticModel model,
        CancellationToken ct)
    {
        var stmt = contextNode.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
        if (stmt is null)
            return null;

        var inputFull = inputType.ToDisplayString(FullTypeFormat);
        if (executeExpr is ParenthesizedLambdaExpressionSyntax paren)
        {
            var isAsyncLambda = paren.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
            var asyncMod = isAsyncLambda ? "async " : "";
            var bodyText = paren.Body.ToFullString();
            if (paren.ParameterList.Parameters.Count == 2)
            {
                var p0 = paren.ParameterList.Parameters[0].Identifier.ValueText;
                var p1 = paren.ParameterList.Parameters[1].Identifier.ValueText;
                return InferLambdaTaskInfo(stmt, $"{asyncMod}({inputFull} {p0}, global::System.Threading.CancellationToken {p1}) => {bodyText}", hasCt: true, isAsyncLambda, model, ct);
            }
            if (paren.ParameterList.Parameters.Count == 1)
            {
                var p0 = paren.ParameterList.Parameters[0].Identifier.ValueText;
                return InferLambdaTaskInfo(stmt, $"{asyncMod}({inputFull} {p0}) => {bodyText}", hasCt: false, isAsyncLambda, model, ct);
            }
            return null;
        }

        if (executeExpr is SimpleLambdaExpressionSyntax simple)
        {
            var isAsyncLambda = simple.AsyncKeyword.IsKind(SyntaxKind.AsyncKeyword);
            var asyncMod = isAsyncLambda ? "async " : "";
            var p0 = simple.Parameter.Identifier.ValueText;
            return InferLambdaTaskInfo(stmt, $"{asyncMod}({inputFull} {p0}) => {simple.Body.ToFullString()}", hasCt: false, isAsyncLambda, model, ct);
        }

        var exprText = executeExpr.ToFullString();
        var twoArgStmt = SyntaxFactory.ParseStatement($"var _giral_call = {exprText}(default({inputFull})!, default(global::System.Threading.CancellationToken));");
        if (InferCallTaskInfo(stmt, twoArgStmt, hasCt: true, model, ct) is { } twoArgInfo)
            return twoArgInfo;

        var oneArgStmt = SyntaxFactory.ParseStatement($"var _giral_call = {exprText}(default({inputFull})!);");
        return InferCallTaskInfo(stmt, oneArgStmt, hasCt: false, model, ct);
    }

    private static AsyncExecuteInfo? InferLambdaTaskInfo(
        StatementSyntax stmt,
        string lambdaText,
        bool hasCt,
        bool isAsyncLambda,
        SemanticModel model,
        CancellationToken ct)
    {
        var specStmt = SyntaxFactory.ParseStatement($"var _giral_spec = {lambdaText};");
        if (!model.TryGetSpeculativeSemanticModel(stmt.SpanStart, specStmt, out var specModel) || specModel is null)
            return null;

        var specLambda = specStmt.DescendantNodes().OfType<ParenthesizedLambdaExpressionSyntax>().FirstOrDefault();
        if (specLambda is null)
            return null;

        var typeInfo = specModel.GetTypeInfo(specLambda, ct);
        if ((typeInfo.Type ?? typeInfo.ConvertedType) is INamedTypeSymbol { DelegateInvokeMethod.ReturnType: INamedTypeSymbol taskType } &&
            IsGenericTaskType(taskType, out var resultType, out var returnsTask))
        {
            return new AsyncExecuteInfo(resultType!, hasCt, isAsyncLambda ? false : returnsTask);
        }

        return null;
    }

    private static AsyncExecuteInfo? InferCallTaskInfo(
        StatementSyntax stmt,
        StatementSyntax specStmt,
        bool hasCt,
        SemanticModel model,
        CancellationToken ct)
    {
        if (!model.TryGetSpeculativeSemanticModel(stmt.SpanStart, specStmt, out var specModel) || specModel is null)
            return null;
        if (specStmt is not LocalDeclarationStatementSyntax localDecl)
            return null;
        var initExpr = localDecl.Declaration.Variables[0].Initializer?.Value;
        if (initExpr is null)
            return null;
        var typeInfo = specModel.GetTypeInfo(initExpr, ct);
        if ((typeInfo.Type ?? typeInfo.ConvertedType) is INamedTypeSymbol taskType &&
            IsGenericTaskType(taskType, out var resultType, out var returnsTask))
        {
            return new AsyncExecuteInfo(resultType!, hasCt, returnsTask);
        }
        return null;
    }

    private static bool IsGenericTaskType(INamedTypeSymbol type, out ITypeSymbol? resultType, out bool returnsTask)
    {
        resultType = null;
        returnsTask = false;
        if (type.Arity != 1)
            return false;
        var ns = type.ContainingNamespace?.ToDisplayString();
        if (ns != "System.Threading.Tasks")
            return false;
        if (type.Name == "Task")
            returnsTask = true;
        else if (type.Name != "ValueTask")
            return false;
        resultType = type.TypeArguments[0];
        return !ContainsUnresolvedType(resultType);
    }

    private static InvocationKind ClassifyMethod(IMethodSymbol original)
    {
        var typeName = original.ContainingType.MetadataName;
        return (typeName, original.Name, original.Parameters.Length) switch
        {
            ("BindingScope", "Bind", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.BindTarget,
            ("BindingScope`1", "Bind", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.BindTarget,
            ("View`1", "Bind", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.BindTarget,
            ("View`2", "Bind", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.BindTarget,
            ("ItemContext`1", "Bind", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.BindTarget,

            ("BindingScope", "Observe", 4) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ObserveSource,
            ("BindingScope`1", "Observe", 3) when IsFunc2(original.Parameters[0].Type) => InvocationKind.ObserveSource,
            ("BindingScope`1", "Observe", 4) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ObserveSource,
            ("View`1", "Observe", 4) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ObserveSource,
            ("View`2", "Observe", 3) when IsFunc2(original.Parameters[0].Type) => InvocationKind.ObserveSource,
            ("ItemContext`1", "Observe", 3) when IsFunc2(original.Parameters[0].Type) => InvocationKind.ObserveSource,

            ("BindingBuilder`2", "ValidationTo", 3) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ValidationTo,
            ("BindingBuilder`2", "ValidatingTo", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ValidatingTo,
            ("AsyncBindingBuilder`3", "LoadingTo", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.LoadingTo,
            ("AsyncBindingBuilder`3", "ErrorTo", 3) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ErrorTo,

            ("TargetBinding`1", "From", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.SourceSingle,
            ("TargetBinding`2", "From", 1) when IsFunc2(original.Parameters[0].Type) => InvocationKind.SourceSingle,

            ("TargetBinding`1", "FromAsync", 3) when IsFunc2(original.Parameters[1].Type) => InvocationKind.SourceAsync,
            ("TargetBinding`2", "FromAsync", 2) when IsFunc2(original.Parameters[0].Type) => InvocationKind.SourceAsync,

            ("TargetBinding`1", "From", 4) when IsFunc2(original.Parameters[1].Type) && IsFunc2(original.Parameters[2].Type) => InvocationKind.SourceMulti2,
            ("TargetBinding`2", "From", 3) when IsFunc2(original.Parameters[0].Type) && IsFunc2(original.Parameters[1].Type) => InvocationKind.SourceMulti2,

            ("TargetBinding`1", "From", 5) when IsFunc2(original.Parameters[1].Type) && IsFunc2(original.Parameters[2].Type) && IsFunc2(original.Parameters[3].Type) => InvocationKind.SourceMulti3,
            ("TargetBinding`2", "From", 4) when IsFunc2(original.Parameters[0].Type) && IsFunc2(original.Parameters[1].Type) && IsFunc2(original.Parameters[2].Type) => InvocationKind.SourceMulti3,

            ("ItemsBindingTarget", "ItemsSource", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.CollectionItemsSource,
            ("ItemsBindingTarget`1", "ItemsSource", 1) when IsFunc2(original.Parameters[0].Type) => InvocationKind.CollectionItemsSource,
            ("ColumnItemsBindingTarget", "ItemsSource", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.CollectionItemsSource,
            ("ColumnItemsBindingTarget`1", "ItemsSource", 1) when IsFunc2(original.Parameters[0].Type) => InvocationKind.CollectionItemsSource,

            ("ItemsBindingBuilderBase`2", "SelectedItem", 3) when IsFunc2(original.Parameters[1].Type) => InvocationKind.CollectionSelectedItem,
            ("ItemsBindingBuilderBase`3", "SelectedItem", 2) when IsFunc2(original.Parameters[0].Type) => InvocationKind.CollectionSelectedItem,

            ("ItemsBindingBuilderBase`2", "SelectedItems", 3) when IsFunc2(original.Parameters[1].Type) => InvocationKind.CollectionSelectedItems,
            ("ItemsBindingBuilderBase`2", "SelectedItems", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.CollectionSelectedObservable,
            ("ItemsBindingBuilderBase`3", "SelectedItems", 2) when IsFunc2(original.Parameters[0].Type) => InvocationKind.CollectionSelectedItems,
            ("ItemsBindingBuilderBase`3", "SelectedItems", 1) when IsFunc2(original.Parameters[0].Type) => InvocationKind.CollectionSelectedObservable,

            ("ItemsBindingBuilderBase`2", "Filter", 3) when IsFunc2(original.Parameters[1].Type) => InvocationKind.CollectionFilterArg,
            ("ItemsBindingBuilderBase`3", "Filter", 2) when IsFunc2(original.Parameters[0].Type) => InvocationKind.CollectionFilterArg,

            ("ItemsBindingBuilderBase`2", "Sort", 3) when IsFunc2(original.Parameters[1].Type) => InvocationKind.CollectionSortArg,
            ("ItemsBindingBuilderBase`3", "Sort", 2) when IsFunc2(original.Parameters[0].Type) => InvocationKind.CollectionSortArg,

            ("MenuBindingTarget", "From", 2) when IsFunc2(original.Parameters[1].Type) => InvocationKind.MenuSourceSingle,
            ("MenuBindingTarget`1", "From", 1) when IsFunc2(original.Parameters[0].Type) => InvocationKind.MenuSourceSingle,

            ("ActionScope", "AddToggle", 6) when original.TypeParameters.Length == 1 && IsFunc2(original.Parameters[2].Type) => InvocationKind.ActionToggleSource,

            ("ColumnItemsBindingBuilder`1", "TextColumn", 5) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ColumnText,
            ("ColumnItemsBindingBuilder`1", "TextColumn", 9) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ColumnText,
            ("ColumnItemsBindingBuilder`2", "TextColumn", 5) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ColumnText,
            ("ColumnItemsBindingBuilder`2", "TextColumn", 9) when IsFunc2(original.Parameters[1].Type) => InvocationKind.ColumnText,

            _ => InvocationKind.None
        };
    }

    private static bool IsFunc2(ITypeSymbol type) =>
        type is INamedTypeSymbol { Name: "Func", Arity: 2 } named &&
        named.ContainingNamespace?.ToDisplayString() == "System";

    private static SiteItem BuildObserveSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        string attrSyntax,
        Location diagLocation,
        CancellationToken ct)
    {
        var original = method.OriginalDefinition;
        var typeName = original.ContainingType.MetadataName;
        var isImplicitSource = original.Parameters.Length == 3;
        var selectorArgIndex = isImplicitSource ? 0 : 1;
        var selectorExpr = invocation.ArgumentList.Arguments[selectorArgIndex].Expression;
        var compilation = model.Compilation;

        var sourceType = isImplicitSource
            ? (typeName == "View`2" ? method.ContainingType.TypeArguments[1] : method.ContainingType.TypeArguments[0])
            : method.TypeArguments[0];
        var valueType = isImplicitSource ? method.TypeArguments[0] : method.TypeArguments[1];

        if (!isImplicitSource && ContainsUnresolvedType(sourceType))
        {
            var srcArgType = model.GetTypeInfo(invocation.ArgumentList.Arguments[0].Expression, ct).Type;
            if (srcArgType is not null && !ContainsUnresolvedType(srcArgType))
                sourceType = srcArgType;
        }

        if (!TryGetSingleParamLambda(selectorExpr, model, ct, out var paramSymbol, out var lambdaBody))
        {
            return SiteItem.Error(
                InvalidSourceSelector,
                diagLocation,
                "Observe selector must be an inline lambda expression (such as vm => vm.State).");
        }

        var activeModel = model;
        if (ContainsUnresolvedType(paramSymbol!.Type) &&
            !ContainsUnresolvedType(sourceType) &&
            IsAccessible(sourceType, compilation) &&
            TryBindLambdaSpeculatively(invocation, selectorExpr, sourceType, model, ct,
                out var specModel, out var specParam, out var specBody, out _))
        {
            activeModel = specModel!;
            paramSymbol = specParam!;
            lambdaBody = specBody!;
        }

        if (ContainsUnresolvedType(valueType))
        {
            var inferredVal = activeModel.GetTypeInfo(lambdaBody!, ct).Type ?? activeModel.GetTypeInfo(lambdaBody!, ct).ConvertedType;
            if (inferredVal is not null && !ContainsUnresolvedType(inferredVal))
                valueType = inferredVal;
        }

        var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, valueType, activeModel, ct);

        var isView1 = typeName == "View`1";
        var isView2 = typeName == "View`2";
        var isItemContext1 = typeName == "ItemContext`1";
        var isScope1 = typeName == "BindingScope`1";

        var useGeneric = !IsAccessible(sourceType, compilation) ||
                         !IsAccessible(valueType, compilation) ||
                         !IsAccessible(method.ContainingType, compilation);

        if (!useGeneric && analysis.InaccessibleType is { } badType && (analysis.RequiresConcreteTypes || !analysis.IsSingleHop))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{badType.ToDisplayString()}' must be internal or public for nested or multi-value compile-time observation; use BindingEndpoint<T> for private types.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");

        if (!useGeneric)
        {
            var receiverFull = method.ContainingType.ToDisplayString(FullTypeFormat);
            var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
            var valueFull = valueType.ToDisplayString(FullTypeFormat);

            if (isImplicitSource)
            {
                sb.AppendLine($"        internal static global::Giral.BindingHandle Intercept_{SitePlaceholder}(this {receiverFull} host, global::System.Func<{sourceFull}, {valueFull}> selector, global::System.Action<{valueFull}> onChanged, bool invokeImmediately = true)");
                if (isView2 || isItemContext1)
                {
                    sb.AppendLine("        {");
                    sb.AppendLine($"            var __b = ((global::Giral.IBindingHost<{sourceFull}>)host).ViewModelBindingScope;");
                    sb.AppendLine($"            return __b.Scope.Observe({EmitEndpointExpression("__b.Scope", "__b.Source", "selector", sourceType, valueType, analysis, isOneTime: false, compilation)}, onChanged, invokeImmediately);");
                    sb.AppendLine("        }");
                }
                else
                {
                    sb.AppendLine($"            => host.Scope.Observe({EmitEndpointExpression("host.Scope", "host.Source", "selector", sourceType, valueType, analysis, isOneTime: false, compilation)}, onChanged, invokeImmediately);");
                }
            }
            else
            {
                sb.AppendLine($"        internal static global::Giral.BindingHandle Intercept_{SitePlaceholder}(this {receiverFull} host, {sourceFull} source, global::System.Func<{sourceFull}, {valueFull}> selector, global::System.Action<{valueFull}> onChanged, bool invokeImmediately = true)");
                var scopeExpr = isView1
                    ? "((global::Giral.IBindingHost)host).BindingScope"
                    : isScope1
                        ? "host.Scope"
                        : "host";
                sb.AppendLine($"            => {scopeExpr}.Observe({EmitEndpointExpression(scopeExpr, "source", "selector", sourceType, valueType, analysis, isOneTime: false, compilation)}, onChanged, invokeImmediately);");
            }
        }
        else
        {
            if (!analysis.IsSingleHop)
            {
                return SiteItem.Error(
                    InaccessibleBindingType,
                    diagLocation,
                    $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested or multi-value compile-time observation; use BindingEndpoint<T> for private types.");
            }

            if (isImplicitSource)
            {
                if (isView2)
                {
                    sb.AppendLine($"        internal static global::Giral.BindingHandle Intercept_{SitePlaceholder}<TRoot, TSrc, TVal>(this global::Giral.View<TRoot, TSrc> host, global::System.Func<TSrc, TVal> selector, global::System.Action<TVal> onChanged, bool invokeImmediately = true) where TRoot : global::Gtk.Widget");
                    sb.AppendLine("        {");
                    sb.AppendLine("            var __b = ((global::Giral.IBindingHost<TSrc>)host).ViewModelBindingScope;");
                    sb.AppendLine($"            return __b.Scope.Observe({EmitGenericSingleHopEndpoint("__b.Source", "selector", analysis)}, onChanged, invokeImmediately);");
                    sb.AppendLine("        }");
                }
                else if (isItemContext1)
                {
                    sb.AppendLine($"        internal static global::Giral.BindingHandle Intercept_{SitePlaceholder}<TSrc, TVal>(this global::Giral.ItemContext<TSrc> host, global::System.Func<TSrc, TVal> selector, global::System.Action<TVal> onChanged, bool invokeImmediately = true) where TSrc : class");
                    sb.AppendLine("        {");
                    sb.AppendLine("            var __b = ((global::Giral.IBindingHost<TSrc>)host).ViewModelBindingScope;");
                    sb.AppendLine($"            return __b.Scope.Observe({EmitGenericSingleHopEndpoint("__b.Source", "selector", analysis)}, onChanged, invokeImmediately);");
                    sb.AppendLine("        }");
                }
                else
                {
                    sb.AppendLine($"        internal static global::Giral.BindingHandle Intercept_{SitePlaceholder}<TSrc, TVal>(this global::Giral.BindingScope<TSrc> host, global::System.Func<TSrc, TVal> selector, global::System.Action<TVal> onChanged, bool invokeImmediately = true)");
                    sb.AppendLine($"            => host.Scope.Observe({EmitGenericSingleHopEndpoint("host.Source", "selector", analysis)}, onChanged, invokeImmediately);");
                }
            }
            else if (isView1)
            {
                sb.AppendLine($"        internal static global::Giral.BindingHandle Intercept_{SitePlaceholder}<TRoot, TSrc, TVal>(this global::Giral.View<TRoot> host, TSrc source, global::System.Func<TSrc, TVal> selector, global::System.Action<TVal> onChanged, bool invokeImmediately = true) where TRoot : global::Gtk.Widget");
                sb.AppendLine($"            => ((global::Giral.IBindingHost)host).BindingScope.Observe({EmitGenericSingleHopEndpoint("source", "selector", analysis)}, onChanged, invokeImmediately);");
            }
            else if (isScope1)
            {
                sb.AppendLine($"        internal static global::Giral.BindingHandle Intercept_{SitePlaceholder}<TOwner, TSrc, TVal>(this global::Giral.BindingScope<TOwner> host, TSrc source, global::System.Func<TSrc, TVal> selector, global::System.Action<TVal> onChanged, bool invokeImmediately = true)");
                sb.AppendLine($"            => host.Scope.Observe({EmitGenericSingleHopEndpoint("source", "selector", analysis)}, onChanged, invokeImmediately);");
            }
            else
            {
                sb.AppendLine($"        internal static global::Giral.BindingHandle Intercept_{SitePlaceholder}<TSrc, TVal>(this global::Giral.BindingScope host, TSrc source, global::System.Func<TSrc, TVal> selector, global::System.Action<TVal> onChanged, bool invokeImmediately = true)");
                sb.AppendLine($"            => host.Observe({EmitGenericSingleHopEndpoint("source", "selector", analysis)}, onChanged, invokeImmediately);");
            }
        }

        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildTargetSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        string attrSyntax,
        Location diagLocation,
        TargetFeedbackKind feedbackKind,
        CancellationToken ct)
    {
        var args = invocation.ArgumentList.Arguments;
        var targetExpr = args[0].Expression;
        var selectorExpr = args[1].Expression;

        var resolvedTargetType = ResolveExpressionType(targetExpr, invocation, model, blueprintLookup, ct);
        if (!TryExtractTargetProperty(selectorExpr, resolvedTargetType, model, ct, out var property, out var errorMsg))
            return SiteItem.Error(InvalidTargetSelector, diagLocation, errorMsg!);

        var propDefInfo = FindPropertyDefinition(property!, model.Compilation);
        if (propDefInfo is null)
        {
            return SiteItem.Error(
                UnsupportedTargetProperty,
                diagLocation,
                $"Property '{property!.ContainingType.ToDisplayString()}.{property.Name}' does not expose a native Gir.Core PropertyDefinition or [ComponentProperty]; use BindProperty or BindingEndpoint<T>.");
        }

        var canRead = property!.GetMethod is not null &&
                      model.Compilation.IsSymbolAccessibleWithin(property.GetMethod, model.Compilation.Assembly);
        var canWrite = property.SetMethod is not null &&
                       !property.SetMethod.IsInitOnly &&
                       model.Compilation.IsSymbolAccessibleWithin(property.SetMethod, model.Compilation.Assembly);

        if (feedbackKind is TargetFeedbackKind.ValidationTo or TargetFeedbackKind.ErrorTo)
        {
            if (property.Type.SpecialType != SpecialType.System_String || !canWrite)
            {
                return SiteItem.Error(
                    InvalidBindingDirection,
                    diagLocation,
                    $"Target property '{property.ContainingType.Name}.{property.Name}' must be a writable string property.");
            }
        }
        else if (feedbackKind is TargetFeedbackKind.ValidatingTo or TargetFeedbackKind.LoadingTo)
        {
            if (property.Type.SpecialType != SpecialType.System_Boolean || !canWrite)
            {
                return SiteItem.Error(
                    InvalidBindingDirection,
                    diagLocation,
                    $"Target property '{property.ContainingType.Name}.{property.Name}' must be a writable boolean property.");
            }
        }
        else
        {
            var chain = AnalyzeFluentChain(invocation, model, ct);
            if ((chain.ExplicitTwoWay || chain.ExplicitOneWay || chain.ExplicitOneTime) && !canWrite)
            {
                return SiteItem.Error(
                    InvalidBindingDirection,
                    diagLocation,
                    $"Target property '{property.ContainingType.Name}.{property.Name}' is read-only and cannot be used with {chain.ModeLabel}.");
            }
            if ((chain.ExplicitTwoWay || chain.ExplicitOneWayToSource) && !canRead)
            {
                return SiteItem.Error(
                    InvalidBindingDirection,
                    diagLocation,
                    $"Target property '{property.ContainingType.Name}.{property.Name}' is write-only and cannot be used with {chain.ModeLabel}.");
            }
            if (!canWrite && !chain.ExplicitOneWayToSource && chain.HasFromInChain && chain.EndsAsStatementOrConnect)
            {
                return SiteItem.Error(
                    InvalidBindingDirection,
                    diagLocation,
                    $"Target property '{property.ContainingType.Name}.{property.Name}' is read-only; add .OneWayToSource() or choose a writable property.");
            }
        }

        var ownerType = propDefInfo.Value.OwnerType;
        var propDefName = propDefInfo.Value.FieldName;
        var ownerFull = ownerType.ToDisplayString(FullTypeFormat);
        var propValueFull = propDefInfo.Value.ValueType.ToDisplayString(FullTypeFormat);

        var compilation = model.Compilation;
        if (!IsAccessible(ownerType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Property owner type '{ownerType.ToDisplayString()}' must be internal or public for compile-time binding generation.");
        }

        var isFeedback = feedbackKind != TargetFeedbackKind.None;
        var useGeneric = !IsAccessible(ownerType, compilation);
        if (!useGeneric)
        {
            var receiverAccessible = IsAccessible(method.ContainingType, compilation);
            if (!receiverAccessible)
            {
                if (isFeedback)
                {
                    var inferredBuilder = ResolveValidationReceiverBuilderType(invocation, model, blueprintLookup, ct);
                    useGeneric = inferredBuilder is null || !IsAccessible(inferredBuilder, compilation);
                }
                else
                {
                    useGeneric = true;
                }
            }
        }
        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");

        if (isFeedback)
        {
            var targetWidgetType = resolvedTargetType ?? method.TypeArguments[0];
            var builderType = IsAccessible(method.ContainingType, compilation) && !ContainsUnresolvedType(method.ContainingType)
                ? (INamedTypeSymbol)method.ContainingType
                : ResolveValidationReceiverBuilderType(invocation, model, blueprintLookup, ct);

            var isBoolFeedback = feedbackKind is TargetFeedbackKind.ValidatingTo or TargetFeedbackKind.LoadingTo;
            var isAsyncBuilder = feedbackKind is TargetFeedbackKind.LoadingTo or TargetFeedbackKind.ErrorTo;
            var runtimeHelper = feedbackKind switch
            {
                TargetFeedbackKind.ValidationTo => "ValidationToProperty",
                TargetFeedbackKind.ValidatingTo => "ValidatingToProperty",
                TargetFeedbackKind.LoadingTo => "LoadingToProperty",
                _ => "ErrorToProperty"
            };

            if (!useGeneric && builderType is not null && IsAccessible(targetWidgetType, compilation))
            {
                var builderFull = builderType.ToDisplayString(FullTypeFormat);
                var widgetFull = targetWidgetType.ToDisplayString(FullTypeFormat);
                if (isBoolFeedback)
                {
                    sb.AppendLine($"        internal static {builderFull} Intercept_{SitePlaceholder}(this {builderFull} builder, {widgetFull} widget, global::System.Func<{widgetFull}, bool> property)");
                    sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.{runtimeHelper}(builder, widget, {ownerFull}.{propDefName});");
                }
                else if (feedbackKind == TargetFeedbackKind.ErrorTo)
                {
                    sb.AppendLine($"        internal static {builderFull} Intercept_{SitePlaceholder}(this {builderFull} builder, {widgetFull} widget, global::System.Func<{widgetFull}, string?> property, global::System.Func<global::System.Exception?, string>? format = null)");
                    sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.{runtimeHelper}(builder, widget, {ownerFull}.{propDefName}, format);");
                }
                else
                {
                    sb.AppendLine($"        internal static {builderFull} Intercept_{SitePlaceholder}(this {builderFull} builder, {widgetFull} widget, global::System.Func<{widgetFull}, string?> property, global::System.Func<string?, string>? format = null)");
                    sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.{runtimeHelper}(builder, widget, {ownerFull}.{propDefName}, format);");
                }
            }
            else if (isAsyncBuilder)
            {
                if (feedbackKind == TargetFeedbackKind.LoadingTo)
                {
                    sb.AppendLine($"        internal static global::Giral.AsyncBindingBuilder<T0, T1, T2> Intercept_{SitePlaceholder}<T0, T1, T2, TTargetWidget>(this global::Giral.AsyncBindingBuilder<T0, T1, T2> builder, TTargetWidget widget, global::System.Func<TTargetWidget, bool> property) where TTargetWidget : global::GObject.Object");
                    sb.AppendLine($"            => builder.OnLoadingChanged(loading => {ownerFull}.{propDefName}.Set(({ownerFull})(object)widget, loading));");
                }
                else
                {
                    sb.AppendLine($"        internal static global::Giral.AsyncBindingBuilder<T0, T1, T2> Intercept_{SitePlaceholder}<T0, T1, T2, TTargetWidget>(this global::Giral.AsyncBindingBuilder<T0, T1, T2> builder, TTargetWidget widget, global::System.Func<TTargetWidget, string?> property, global::System.Func<global::System.Exception?, string>? format = null) where TTargetWidget : global::GObject.Object");
                    sb.AppendLine($"            => builder.OnError(error => {ownerFull}.{propDefName}.Set(({ownerFull})(object)widget, format is null ? error?.Message ?? string.Empty : format(error)));");
                }
            }
            else
            {
                if (feedbackKind == TargetFeedbackKind.ValidatingTo)
                {
                    sb.AppendLine($"        internal static global::Giral.BindingBuilder<T0, T1> Intercept_{SitePlaceholder}<T0, T1, TTargetWidget>(this global::Giral.BindingBuilder<T0, T1> builder, TTargetWidget widget, global::System.Func<TTargetWidget, bool> property) where TTargetWidget : global::GObject.Object");
                    sb.AppendLine($"            => builder.OnValidatingChanged(validating => {ownerFull}.{propDefName}.Set(({ownerFull})(object)widget, validating));");
                }
                else
                {
                    sb.AppendLine($"        internal static global::Giral.BindingBuilder<T0, T1> Intercept_{SitePlaceholder}<T0, T1, TTargetWidget>(this global::Giral.BindingBuilder<T0, T1> builder, TTargetWidget widget, global::System.Func<TTargetWidget, string?> property, global::System.Func<string?, string>? format = null) where TTargetWidget : global::GObject.Object");
                    sb.AppendLine($"            => builder.OnValidationChanged(error => {ownerFull}.{propDefName}.Set(({ownerFull})(object)widget, format is null ? error ?? string.Empty : format(error)));");
                }
            }

            return SiteItem.Code(sb.ToString());
        }

        var containingMeta = method.ContainingType.OriginalDefinition.MetadataName;
        var isView2 = containingMeta == "View`2";
        var isView1 = containingMeta == "View`1";
        var isScope1 = containingMeta == "BindingScope`1";
        var isItemContext1 = containingMeta == "ItemContext`1";

        var finalTargetType = resolvedTargetType ?? method.TypeArguments[0];
        var finalTargetValType = property!.Type;
        if (!useGeneric && (!IsAccessible(finalTargetType, compilation) || !IsAccessible(finalTargetValType, compilation)))
            useGeneric = true;

        if (!useGeneric)
        {
            var receiverFull = method.ContainingType.ToDisplayString(FullTypeFormat);
            var targetTypeFull = finalTargetType.ToDisplayString(FullTypeFormat);
            var targetValFull = finalTargetValType.ToDisplayString(FullTypeFormat);
            var retFull = ComputeTargetBindingReturnType(method, finalTargetValType, compilation).ToDisplayString(FullTypeFormat);

            sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} host, {targetTypeFull} target, global::System.Func<{targetTypeFull}, {targetValFull}> property)");
            if (isView2 || isItemContext1)
            {
                var vmIdx = isView2 ? 1 : 0;
                var vmFull = method.ContainingType.TypeArguments[vmIdx].ToDisplayString(FullTypeFormat);
                sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.BindProperty(((global::Giral.IBindingHost<{vmFull}>)host).ViewModelBindingScope, target, {ownerFull}.{propDefName}, {BoolLiteral(canRead)}, {BoolLiteral(canWrite)});");
            }
            else if (isView1)
            {
                sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.BindProperty(((global::Giral.IBindingHost)host).BindingScope, target, {ownerFull}.{propDefName}, {BoolLiteral(canRead)}, {BoolLiteral(canWrite)});");
            }
            else
            {
                sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.BindProperty(host, target, {ownerFull}.{propDefName}, {BoolLiteral(canRead)}, {BoolLiteral(canWrite)});");
            }
        }
        else
        {
            if (isView2)
            {
                sb.AppendLine($"        internal static global::Giral.TargetBinding<TVm, TVal> Intercept_{SitePlaceholder}<TRoot, TVm, TTarget, TVal>(this global::Giral.View<TRoot, TVm> host, TTarget target, global::System.Func<TTarget, TVal> property) where TRoot : global::Gtk.Widget where TTarget : global::GObject.Object");
                sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.BindEndpoint(((global::Giral.IBindingHost<TVm>)host).ViewModelBindingScope, (global::Giral.BindingEndpoint<TVal>)(object)global::Giral.BindingEndpoint<{propValueFull}>.ForNativeProperty(({ownerFull})(object)target, {ownerFull}.{propDefName}, readOnly: {BoolLiteral(!canWrite)}, writeOnly: {BoolLiteral(!canRead)}));");
            }
            else if (isItemContext1)
            {
                sb.AppendLine($"        internal static global::Giral.TargetBinding<TVm, TVal> Intercept_{SitePlaceholder}<TVm, TTarget, TVal>(this global::Giral.ItemContext<TVm> host, TTarget target, global::System.Func<TTarget, TVal> property) where TVm : class where TTarget : global::GObject.Object");
                sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.BindEndpoint(((global::Giral.IBindingHost<TVm>)host).ViewModelBindingScope, (global::Giral.BindingEndpoint<TVal>)(object)global::Giral.BindingEndpoint<{propValueFull}>.ForNativeProperty(({ownerFull})(object)target, {ownerFull}.{propDefName}, readOnly: {BoolLiteral(!canWrite)}, writeOnly: {BoolLiteral(!canRead)}));");
            }
            else if (isView1)
            {
                sb.AppendLine($"        internal static global::Giral.TargetBinding<TVal> Intercept_{SitePlaceholder}<TRoot, TTarget, TVal>(this global::Giral.View<TRoot> host, TTarget target, global::System.Func<TTarget, TVal> property) where TRoot : global::Gtk.Widget where TTarget : global::GObject.Object");
                sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.BindEndpoint(((global::Giral.IBindingHost)host).BindingScope, (global::Giral.BindingEndpoint<TVal>)(object)global::Giral.BindingEndpoint<{propValueFull}>.ForNativeProperty(({ownerFull})(object)target, {ownerFull}.{propDefName}, readOnly: {BoolLiteral(!canWrite)}, writeOnly: {BoolLiteral(!canRead)}));");
            }
            else if (isScope1)
            {
                sb.AppendLine($"        internal static global::Giral.TargetBinding<TVm, TVal> Intercept_{SitePlaceholder}<TVm, TTarget, TVal>(this global::Giral.BindingScope<TVm> host, TTarget target, global::System.Func<TTarget, TVal> property) where TTarget : global::GObject.Object");
                sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.BindEndpoint(host, (global::Giral.BindingEndpoint<TVal>)(object)global::Giral.BindingEndpoint<{propValueFull}>.ForNativeProperty(({ownerFull})(object)target, {ownerFull}.{propDefName}, readOnly: {BoolLiteral(!canWrite)}, writeOnly: {BoolLiteral(!canRead)}));");
            }
            else
            {
                sb.AppendLine($"        internal static global::Giral.TargetBinding<TVal> Intercept_{SitePlaceholder}<TTarget, TVal>(this global::Giral.BindingScope host, TTarget target, global::System.Func<TTarget, TVal> property) where TTarget : global::GObject.Object");
                sb.AppendLine($"            => global::Giral.Internal.BindingRuntime.BindEndpoint(host, (global::Giral.BindingEndpoint<TVal>)(object)global::Giral.BindingEndpoint<{propValueFull}>.ForNativeProperty(({ownerFull})(object)target, {ownerFull}.{propDefName}, readOnly: {BoolLiteral(!canWrite)}, writeOnly: {BoolLiteral(!canRead)}));");
            }
        }

        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildSingleSourceSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        string attrSyntax,
        Location diagLocation,
        bool isAsync,
        CancellationToken ct,
        AsyncExecuteInfo? inferredExecute = null)
    {
        var isImplicitSource = method.ContainingType.OriginalDefinition.MetadataName == "TargetBinding`2";
        var selectorArgIndex = isImplicitSource ? 0 : 1;
        var selectorExpr = invocation.ArgumentList.Arguments[selectorArgIndex].Expression;
        var chain = isAsync ? default : AnalyzeFluentChain(invocation, model, ct);

        var compilation = model.Compilation;
        var resolvedTargetValType = ResolveTargetBindingValueType(invocation, method, model, blueprintLookup, ct);
        var sourceType = isImplicitSource
            ? method.ContainingType.TypeArguments[0]
            : method.TypeArguments[0];
        if (ContainsUnresolvedType(sourceType) && !isImplicitSource)
            sourceType = ResolveExpressionType(invocation.ArgumentList.Arguments[0].Expression, invocation, model, blueprintLookup, ct) ?? sourceType;

        var resultType = method.TypeArguments[isImplicitSource ? 0 : 1];
        var activeModel = model;
        if (!TryGetSingleParamLambda(selectorExpr, model, ct, out var paramSymbol, out var lambdaBody))
        {
            if (chain.ExplicitOneTime && !isAsync)
            {
                return EmitOneTimePassthrough(method, resolvedTargetValType, attrSyntax, isImplicitSource, compilation);
            }
            return SiteItem.Error(
                InvalidSourceSelector,
                diagLocation,
                "Source selector must be an inline lambda expression (such as vm => vm.Property) so dependencies can be tracked without reflection; use BindingEndpoint<T> for dynamic delegates.");
        }

        if ((ContainsUnresolvedType(paramSymbol!.Type) || ContainsUnresolvedType(resultType)) &&
            !ContainsUnresolvedType(sourceType) &&
            IsAccessible(sourceType, compilation) &&
            TryBindLambdaSpeculatively(invocation, selectorExpr, sourceType, model, ct,
                out var specModel, out var specParam, out var specBody, out var specResultType))
        {
            activeModel = specModel!;
            paramSymbol = specParam!;
            lambdaBody = specBody!;
            resultType = specResultType!;
        }

        var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, resultType, activeModel, ct);

        if (!isAsync && (chain.ExplicitTwoWay || chain.ExplicitOneWayToSource))
        {
            if (!analysis.IsWritablePath)
            {
                return SiteItem.Error(
                    InvalidBindingDirection,
                    diagLocation,
                    analysis.NonWritableReason ?? $"Source expression cannot be written back in {chain.ModeLabel} binding.");
            }
        }

        var asyncHasCt = true;
        var asyncReturnsTask = false;
        var asyncResultType = isAsync ? method.TypeArguments[isImplicitSource ? 1 : 2] : null;
        if (isAsync)
        {
            if (inferredExecute is { } info)
            {
                asyncHasCt = info.HasCancellationToken;
                asyncReturnsTask = info.ReturnsTask;
                asyncResultType = info.ResultType;
            }
            else if (method.Parameters[selectorArgIndex + 1].Type is INamedTypeSymbol execDelegate)
            {
                asyncHasCt = execDelegate.Arity == 3;
                if (execDelegate.TypeArguments[execDelegate.Arity - 1] is INamedTypeSymbol retTask)
                    asyncReturnsTask = retTask.Name == "Task";
            }
        }

        var targetBindingType = ConstructTargetBindingType(method, sourceType, resolvedTargetValType, isImplicitSource, compilation);
        var useGeneric = !IsAccessible(sourceType, compilation) ||
                         !IsAccessible(resultType, compilation) ||
                         !IsAccessible(resolvedTargetValType, compilation) ||
                         ContainsUnresolvedType(sourceType) ||
                         ContainsUnresolvedType(resultType) ||
                         ContainsUnresolvedType(resolvedTargetValType) ||
                         (isAsync && (!IsAccessible(asyncResultType!, compilation) || ContainsUnresolvedType(asyncResultType!)));

        if (analysis.RequiresConcreteTypes && !IsAccessible(sourceType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested or two-way compile-time binding generation; use BindingEndpoint<T> for private types.");
        }

        if (analysis.InaccessibleType is { } badType && (analysis.RequiresConcreteTypes || !analysis.IsSingleHop))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{badType.ToDisplayString()}' must be internal or public for nested or two-way compile-time binding generation; use BindingEndpoint<T> for private types.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");

        if (!useGeneric)
        {
            var receiverFull = targetBindingType.ToDisplayString(FullTypeFormat);
            var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
            var resultFull = resultType.ToDisplayString(FullTypeFormat);
            var targetValFull = resolvedTargetValType.ToDisplayString(FullTypeFormat);

            if (isAsync)
            {
                var asyncResultFull = asyncResultType!.ToDisplayString(FullTypeFormat);
                var retFull = $"global::Giral.AsyncBindingBuilder<{resultFull}, {asyncResultFull}, {targetValFull}>";
                var taskWrapper = asyncReturnsTask ? "Task" : "ValueTask";
                var executeParamType = asyncHasCt
                    ? $"global::System.Func<{resultFull}, global::System.Threading.CancellationToken, global::System.Threading.Tasks.{taskWrapper}<{asyncResultFull}>>"
                    : $"global::System.Func<{resultFull}, global::System.Threading.Tasks.{taskWrapper}<{asyncResultFull}>>";
                var executeArg = (asyncHasCt, asyncReturnsTask) switch
                {
                    (true, false) => "execute",
                    (true, true) => $"(input, ct) => new global::System.Threading.Tasks.ValueTask<{asyncResultFull}>(execute(input, ct))",
                    (false, false) => "(input, _) => execute(input)",
                    (false, true) => $"(input, _) => new global::System.Threading.Tasks.ValueTask<{asyncResultFull}>(execute(input))"
                };

                if (isImplicitSource)
                {
                    sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {resultFull}> selector, {executeParamType} execute)");
                    sb.AppendLine($"            => target.CreateAsyncBuilder({EmitEndpointExpression("target.Scope", "target.Source", "selector", sourceType, resultType, analysis, chain.ExplicitOneTime, compilation)}, {executeArg});");
                }
                else
                {
                    sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {resultFull}> selector, {executeParamType} execute)");
                    sb.AppendLine($"            => target.CreateAsyncBuilder({EmitEndpointExpression("target.Scope", "source", "selector", sourceType, resultType, analysis, chain.ExplicitOneTime, compilation)}, {executeArg});");
                }
            }
            else
            {
                var retFull = $"global::Giral.BindingBuilder<{resultFull}, {targetValFull}>";
                if (isImplicitSource)
                {
                    sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {resultFull}> selector)");
                    sb.AppendLine($"            => target.CreateBuilder({EmitEndpointExpression("target.Scope", "target.Source", "selector", sourceType, resultType, analysis, chain.ExplicitOneTime, compilation)});");
                }
                else
                {
                    sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {resultFull}> selector)");
                    sb.AppendLine($"            => target.CreateBuilder({EmitEndpointExpression("target.Scope", "source", "selector", sourceType, resultType, analysis, chain.ExplicitOneTime, compilation)});");
                }
            }
        }
        else
        {
            if (analysis.IsWritablePath && (chain.ExplicitTwoWay || chain.ExplicitOneWayToSource))
            {
                return SiteItem.Error(
                    InaccessibleBindingType,
                    diagLocation,
                    $"Type '{sourceType.ToDisplayString()}' must be internal or public for two-way compile-time binding generation; use BindingEndpoint<T> for private types.");
            }

            if (!analysis.IsSingleHop && !chain.ExplicitOneTime)
            {
                return SiteItem.Error(
                    InaccessibleBindingType,
                    diagLocation,
                    $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested or multi-value compile-time binding generation; use BindingEndpoint<T> for private types.");
            }

            if (isAsync)
            {
                var taskWrapper = asyncReturnsTask ? "Task" : "ValueTask";
                var executeParamType = asyncHasCt
                    ? $"global::System.Func<TInput, global::System.Threading.CancellationToken, global::System.Threading.Tasks.{taskWrapper}<TAsyncResult>>"
                    : $"global::System.Func<TInput, global::System.Threading.Tasks.{taskWrapper}<TAsyncResult>>";
                var executeArg = (asyncHasCt, asyncReturnsTask) switch
                {
                    (true, false) => "execute",
                    (true, true) => "(input, ct) => new global::System.Threading.Tasks.ValueTask<TAsyncResult>(execute(input, ct))",
                    (false, false) => "(input, _) => execute(input)",
                    (false, true) => "(input, _) => new global::System.Threading.Tasks.ValueTask<TAsyncResult>(execute(input))"
                };

                if (isImplicitSource)
                {
                    sb.AppendLine($"        internal static global::Giral.AsyncBindingBuilder<TInput, TAsyncResult, TTargetVal> Intercept_{SitePlaceholder}<TSrc, TTargetVal, TInput, TAsyncResult>(this global::Giral.TargetBinding<TSrc, TTargetVal> target, global::System.Func<TSrc, TInput> selector, {executeParamType} execute)");
                    sb.AppendLine($"            => target.CreateAsyncBuilder({EmitGenericSingleHopEndpoint("target.Source", "selector", analysis)}, {executeArg});");
                }
                else
                {
                    sb.AppendLine($"        internal static global::Giral.AsyncBindingBuilder<TInput, TAsyncResult, TTargetVal> Intercept_{SitePlaceholder}<TTargetVal, TSrc, TInput, TAsyncResult>(this global::Giral.TargetBinding<TTargetVal> target, TSrc source, global::System.Func<TSrc, TInput> selector, {executeParamType} execute)");
                    sb.AppendLine($"            => target.CreateAsyncBuilder({EmitGenericSingleHopEndpoint("source", "selector", analysis)}, {executeArg});");
                }
            }
            else
            {
                if (isImplicitSource)
                {
                    sb.AppendLine($"        internal static global::Giral.BindingBuilder<TSrcVal, TTargetVal> Intercept_{SitePlaceholder}<TSrc, TTargetVal, TSrcVal>(this global::Giral.TargetBinding<TSrc, TTargetVal> target, global::System.Func<TSrc, TSrcVal> selector)");
                    sb.AppendLine($"            => target.CreateBuilder({EmitGenericSingleHopEndpoint("target.Source", "selector", analysis)});");
                }
                else
                {
                    sb.AppendLine($"        internal static global::Giral.BindingBuilder<TSrcVal, TTargetVal> Intercept_{SitePlaceholder}<TTargetVal, TSrc, TSrcVal>(this global::Giral.TargetBinding<TTargetVal> target, TSrc source, global::System.Func<TSrc, TSrcVal> selector)");
                    sb.AppendLine($"            => target.CreateBuilder({EmitGenericSingleHopEndpoint("source", "selector", analysis)});");
                }
            }
        }

        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildMultiSourceSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        string attrSyntax,
        Location diagLocation,
        int arity,
        CancellationToken ct)
    {
        var isImplicitSource = method.ContainingType.OriginalDefinition.MetadataName == "TargetBinding`2";
        var firstSelectorArg = isImplicitSource ? 0 : 1;
        var chain = AnalyzeFluentChain(invocation, model, ct);
        if (chain.ExplicitTwoWay || chain.ExplicitOneWayToSource)
        {
            return SiteItem.Error(
                InvalidBindingDirection,
                diagLocation,
                $"Multi-value bindings are read-only and cannot be used with {chain.ModeLabel}.");
        }

        var compilation = model.Compilation;
        var resolvedTargetValType = ResolveTargetBindingValueType(invocation, method, model, blueprintLookup, ct);
        var sourceType = isImplicitSource ? method.ContainingType.TypeArguments[0] : method.TypeArguments[0];
        if (!IsAccessible(sourceType, compilation) || !IsAccessible(resolvedTargetValType, compilation) || ContainsUnresolvedType(resolvedTargetValType))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{sourceType.ToDisplayString()}' must be internal or public for multi-value compile-time binding generation.");
        }

        var endpoints = new string[arity];
        for (var i = 0; i < arity; i++)
        {
            var argExpr = invocation.ArgumentList.Arguments[firstSelectorArg + i].Expression;
            var valueType = method.TypeArguments[(isImplicitSource ? 0 : 1) + i];
            if (!TryGetSingleParamLambda(argExpr, model, ct, out var paramSymbol, out var lambdaBody))
            {
                if (chain.ExplicitOneTime)
                {
                    var sourceVar = isImplicitSource ? "target.Source" : "source";
                    var paramName = $"s{i + 1}";
                    endpoints[i] = $"new global::Giral.BindingEndpoint<{valueType.ToDisplayString(FullTypeFormat)}>(() => {paramName}({sourceVar}))";
                    continue;
                }
                return SiteItem.Error(
                    InvalidSourceSelector,
                    diagLocation,
                    "Multi-value source selectors must be inline lambda expressions.");
            }

            var activeModel = model;
            if (ContainsUnresolvedType(paramSymbol!.Type) &&
                !ContainsUnresolvedType(sourceType) &&
                IsAccessible(sourceType, compilation) &&
                TryBindLambdaSpeculatively(invocation, argExpr, sourceType, model, ct,
                    out var specModel, out var specParam, out var specBody, out _))
            {
                activeModel = specModel!;
                paramSymbol = specParam!;
                lambdaBody = specBody!;
            }

            var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, valueType, activeModel, ct);
            if (analysis.InaccessibleType is { } badType)
            {
                return SiteItem.Error(
                    InaccessibleBindingType,
                    diagLocation,
                    $"Type '{badType.ToDisplayString()}' must be internal or public for compile-time binding generation.");
            }

            endpoints[i] = EmitEndpointExpression(
                "target.Scope",
                isImplicitSource ? "target.Source" : "source",
                $"s{i + 1}",
                sourceType,
                valueType,
                analysis,
                chain.ExplicitOneTime,
                compilation);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");
        var targetBindingType = ConstructTargetBindingType(method, sourceType, resolvedTargetValType, isImplicitSource, compilation);
        var receiverFull = targetBindingType.ToDisplayString(FullTypeFormat);
        var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
        var t1 = method.TypeArguments[isImplicitSource ? 0 : 1].ToDisplayString(FullTypeFormat);
        var t2 = method.TypeArguments[isImplicitSource ? 1 : 2].ToDisplayString(FullTypeFormat);
        var res = method.TypeArguments[isImplicitSource ? arity : arity + 1].ToDisplayString(FullTypeFormat);
        var retFull = $"global::Giral.BindingBuilder<{res}, {resolvedTargetValType.ToDisplayString(FullTypeFormat)}>";

        if (arity == 2)
        {
            if (isImplicitSource)
            {
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {t1}> s1, global::System.Func<{sourceFull}, {t2}> s2, global::System.Func<{t1}, {t2}, {res}> combine)");
            }
            else
            {
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {t1}> s1, global::System.Func<{sourceFull}, {t2}> s2, global::System.Func<{t1}, {t2}, {res}> combine)");
            }
            sb.AppendLine($"            => target.CreateBuilder(global::Giral.BindingEndpoint<object>.Combine({endpoints[0]}, {endpoints[1]}, combine));");
        }
        else
        {
            var t3 = method.TypeArguments[isImplicitSource ? 2 : 3].ToDisplayString(FullTypeFormat);
            if (isImplicitSource)
            {
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {t1}> s1, global::System.Func<{sourceFull}, {t2}> s2, global::System.Func<{sourceFull}, {t3}> s3, global::System.Func<{t1}, {t2}, {t3}, {res}> combine)");
            }
            else
            {
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {t1}> s1, global::System.Func<{sourceFull}, {t2}> s2, global::System.Func<{sourceFull}, {t3}> s3, global::System.Func<{t1}, {t2}, {t3}, {res}> combine)");
            }
            sb.AppendLine($"            => target.CreateBuilder(global::Giral.BindingEndpoint<object>.Combine({endpoints[0]}, {endpoints[1]}, {endpoints[2]}, combine));");
        }

        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildMenuSourceSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        string attrSyntax,
        Location diagLocation,
        CancellationToken ct)
    {
        var isImplicitSource = method.ContainingType.OriginalDefinition.MetadataName == "MenuBindingTarget`1";
        var selectorArgIndex = isImplicitSource ? 0 : 1;
        var selectorExpr = invocation.ArgumentList.Arguments[selectorArgIndex].Expression;
        var compilation = model.Compilation;

        var sourceType = isImplicitSource ? method.ContainingType.TypeArguments[0] : method.TypeArguments[0];
        var resultType = method.TypeArguments[isImplicitSource ? 0 : 1];

        if (!TryGetSingleParamLambda(selectorExpr, model, ct, out var paramSymbol, out var lambdaBody))
        {
            return SiteItem.Error(
                InvalidSourceSelector,
                diagLocation,
                "Menu source selector must be an inline lambda expression (for example vm => vm.Items) so dependencies can be tracked without reflection; use BindingEndpoint<T> for dynamic delegates.");
        }

        var activeModel = model;
        if ((ContainsUnresolvedType(paramSymbol!.Type) || ContainsUnresolvedType(resultType)) &&
            !ContainsUnresolvedType(sourceType) &&
            IsAccessible(sourceType, compilation) &&
            TryBindLambdaSpeculatively(invocation, selectorExpr, sourceType, model, ct,
                out var specModel, out var specParam, out var specBody, out var specResultType))
        {
            activeModel = specModel!;
            paramSymbol = specParam!;
            lambdaBody = specBody!;
            if (specResultType is not null && !ContainsUnresolvedType(specResultType))
                resultType = specResultType;
        }

        var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, resultType, activeModel, ct);
        if (analysis.RequiresConcreteTypes && !IsAccessible(sourceType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested compile-time binding generation; use BindingEndpoint<T> for private types.");
        }
        if (analysis.InaccessibleType is { } badType && (analysis.RequiresConcreteTypes || !analysis.IsSingleHop))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{badType.ToDisplayString()}' must be internal or public for nested compile-time binding generation; use BindingEndpoint<T> for private types.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");

        var useGeneric = !IsAccessible(sourceType, compilation) || !IsAccessible(resultType, compilation) ||
                         ContainsUnresolvedType(sourceType) || ContainsUnresolvedType(resultType);
        if (!useGeneric)
        {
            var receiverFull = method.ContainingType.ToDisplayString(FullTypeFormat);
            var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
            var resultFull = resultType.ToDisplayString(FullTypeFormat);
            var retFull = $"global::Giral.MenuBindingBuilder<{resultFull}>";
            var endpointExpr = EmitEndpointExpression(
                "target.Scope",
                isImplicitSource ? "target.Source" : "source",
                "selector",
                sourceType,
                resultType,
                analysis,
                isOneTime: false,
                compilation);

            if (isImplicitSource)
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {resultFull}> selector)");
            else
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {resultFull}> selector)");
            sb.AppendLine($"            => target.FromEndpoint({endpointExpr});");
        }
        else
        {
            if (!analysis.IsSingleHop)
            {
                return SiteItem.Error(
                    InaccessibleBindingType,
                    diagLocation,
                    $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested compile-time binding generation; use BindingEndpoint<T> for private types.");
            }
            if (isImplicitSource)
            {
                sb.AppendLine($"        internal static global::Giral.MenuBindingBuilder<TSrcVal> Intercept_{SitePlaceholder}<TSrc, TSrcVal>(this global::Giral.MenuBindingTarget<TSrc> target, global::System.Func<TSrc, TSrcVal> selector)");
                sb.AppendLine($"            => target.FromEndpoint({EmitGenericSingleHopEndpoint("target.Source", "selector", analysis)});");
            }
            else
            {
                sb.AppendLine($"        internal static global::Giral.MenuBindingBuilder<TSrcVal> Intercept_{SitePlaceholder}<TSrc, TSrcVal>(this global::Giral.MenuBindingTarget target, TSrc source, global::System.Func<TSrc, TSrcVal> selector)");
                sb.AppendLine($"            => target.FromEndpoint({EmitGenericSingleHopEndpoint("source", "selector", analysis)});");
            }
        }

        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildActionToggleSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        string attrSyntax,
        Location diagLocation,
        CancellationToken ct)
    {
        var selectorExpr = invocation.ArgumentList.Arguments[2].Expression;
        var compilation = model.Compilation;
        var sourceType = method.TypeArguments[0];
        var boolType = compilation.GetSpecialType(SpecialType.System_Boolean);

        if (!TryGetSingleParamLambda(selectorExpr, model, ct, out var paramSymbol, out var lambdaBody))
        {
            return SiteItem.Error(
                InvalidSourceSelector,
                diagLocation,
                "Toggle property selector must be an inline lambda expression (for example model => model.Enabled) so two-way updates and notifications work without reflection.");
        }

        var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, boolType, model, ct);
        if (!analysis.IsWritablePath)
        {
            return SiteItem.Error(
                InvalidBindingDirection,
                diagLocation,
                analysis.NonWritableReason ?? "Toggle property selector must target a writable boolean property.");
        }
        if (analysis.RequiresConcreteTypes && !IsAccessible(sourceType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested toggle action generation; use BindingEndpoint<bool>.");
        }
        if (analysis.InaccessibleType is { } badType && (analysis.RequiresConcreteTypes || !analysis.IsSingleHop))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{badType.ToDisplayString()}' must be internal or public for nested toggle action generation; use BindingEndpoint<bool>.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");

        var useGeneric = !IsAccessible(sourceType, compilation) || ContainsUnresolvedType(sourceType);
        if (!useGeneric)
        {
            var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
            var endpointExpr = EmitEndpointExpression(
                "new global::Giral.BindingScope(routeLifetime ?? scope.Lifetime, scope.Dispatcher)",
                "source",
                "property",
                sourceType,
                boolType,
                analysis,
                isOneTime: false,
                compilation);

            sb.AppendLine($"        internal static global::Gio.SimpleAction Intercept_{SitePlaceholder}(this global::Giral.ActionScope scope, string name, {sourceFull} source, global::System.Func<{sourceFull}, bool> property, global::System.Func<bool>? canExecute = null, global::Giral.LifetimeScope? routeLifetime = null, string? shortcut = null)");
            sb.AppendLine($"            => scope.AddToggle(name, {endpointExpr}, canExecute, routeLifetime, shortcut);");
        }
        else
        {
            if (!analysis.IsSingleHop)
            {
                return SiteItem.Error(
                    InaccessibleBindingType,
                    diagLocation,
                    $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested toggle action generation.");
            }
            var endpointExpr = EmitGenericSingleHopEndpoint("source", "property", analysis).Replace("TSrcVal", "bool");
            sb.AppendLine($"        internal static global::Gio.SimpleAction Intercept_{SitePlaceholder}<TSource>(this global::Giral.ActionScope scope, string name, TSource source, global::System.Func<TSource, bool> property, global::System.Func<bool>? canExecute = null, global::Giral.LifetimeScope? routeLifetime = null, string? shortcut = null) where TSource : class");
            sb.AppendLine($"            => scope.AddToggle(name, {endpointExpr}, canExecute, routeLifetime, shortcut);");
        }

        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildColumnTextSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        string attrSyntax,
        Location diagLocation,
        CancellationToken ct)
    {
        var textArgExpr = invocation.ArgumentList.Arguments[1].Expression;
        var compilation = model.Compilation;
        var containing = method.ContainingType;
        var isImplicitSource = containing.OriginalDefinition.MetadataName == "ColumnItemsBindingBuilder`2";
        var itemType = containing.TypeArguments[isImplicitSource ? 1 : 0];
        var stringNullableType = compilation.GetSpecialType(SpecialType.System_String)
            .WithNullableAnnotation(NullableAnnotation.Annotated);

        if (!TryGetSingleParamLambda(textArgExpr, model, ct, out var paramSymbol, out var lambdaBody))
            return null!;

        var activeModel = model;
        if (ContainsUnresolvedType(paramSymbol!.Type) &&
            !ContainsUnresolvedType(itemType) &&
            IsAccessible(itemType, compilation) &&
            TryBindLambdaSpeculatively(invocation, textArgExpr, itemType, model, ct,
                out var specModel, out var specParam, out var specBody, out _))
        {
            activeModel = specModel!;
            paramSymbol = specParam!;
            lambdaBody = specBody!;
        }

        var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, stringNullableType, activeModel, ct);
        if (analysis.RequiresConcreteTypes && !IsAccessible(itemType, compilation))
            return null!;
        if (analysis.InaccessibleType is not null && (analysis.RequiresConcreteTypes || !analysis.IsSingleHop))
            return null!;

        var isExistingColumn = method.Parameters[0].Type.Name == "ColumnViewColumn";
        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");

        var useGeneric = !IsAccessible(itemType, compilation) || ContainsUnresolvedType(itemType);
        if (!useGeneric)
        {
            var receiverFull = containing.ToDisplayString(FullTypeFormat);
            var itemFull = itemType.ToDisplayString(FullTypeFormat);
            var endpointExpr = EmitEndpointExpression(
                "scope",
                "item",
                "text",
                itemType,
                stringNullableType,
                analysis,
                isOneTime: false,
                compilation,
                readOnly: true);

            if (isExistingColumn)
            {
                sb.AppendLine($"        internal static {receiverFull} Intercept_{SitePlaceholder}(this {receiverFull} builder, global::Gtk.ColumnViewColumn column, global::System.Func<{itemFull}, string?> text, global::System.Comparison<{itemFull}>? sortBy = null, float xalign = 0f, bool ellipsize = false)");
                sb.AppendLine($"            => builder.TextColumnEndpoint(column, (scope, item) => {endpointExpr}, sortBy, xalign, ellipsize);");
            }
            else
            {
                sb.AppendLine($"        internal static {receiverFull} Intercept_{SitePlaceholder}(this {receiverFull} builder, string title, global::System.Func<{itemFull}, string?> text, bool? expand = null, bool? resizable = null, int? fixedWidth = null, global::System.Comparison<{itemFull}>? sortBy = null, string? id = null, float xalign = 0f, bool ellipsize = false)");
                sb.AppendLine($"            => builder.TextColumnEndpoint(title, (scope, item) => {endpointExpr}, expand, resizable, fixedWidth, sortBy, id, xalign, ellipsize);");
            }
        }
        else
        {
            if (!analysis.IsSingleHop)
                return null!;
            var endpointExpr = EmitGenericSingleHopEndpoint("item", "text", analysis).Replace("TSrcVal", "string?");
            if (isImplicitSource)
            {
                if (isExistingColumn)
                {
                    sb.AppendLine($"        internal static global::Giral.ColumnItemsBindingBuilder<TSource, T> Intercept_{SitePlaceholder}<TSource, T>(this global::Giral.ColumnItemsBindingBuilder<TSource, T> builder, global::Gtk.ColumnViewColumn column, global::System.Func<T, string?> text, global::System.Comparison<T>? sortBy = null, float xalign = 0f, bool ellipsize = false) where T : class");
                    sb.AppendLine($"            => builder.TextColumnEndpoint(column, (scope, item) => {endpointExpr}, sortBy, xalign, ellipsize);");
                }
                else
                {
                    sb.AppendLine($"        internal static global::Giral.ColumnItemsBindingBuilder<TSource, T> Intercept_{SitePlaceholder}<TSource, T>(this global::Giral.ColumnItemsBindingBuilder<TSource, T> builder, string title, global::System.Func<T, string?> text, bool? expand = null, bool? resizable = null, int? fixedWidth = null, global::System.Comparison<T>? sortBy = null, string? id = null, float xalign = 0f, bool ellipsize = false) where T : class");
                    sb.AppendLine($"            => builder.TextColumnEndpoint(title, (scope, item) => {endpointExpr}, expand, resizable, fixedWidth, sortBy, id, xalign, ellipsize);");
                }
            }
            else
            {
                if (isExistingColumn)
                {
                    sb.AppendLine($"        internal static global::Giral.ColumnItemsBindingBuilder<T> Intercept_{SitePlaceholder}<T>(this global::Giral.ColumnItemsBindingBuilder<T> builder, global::Gtk.ColumnViewColumn column, global::System.Func<T, string?> text, global::System.Comparison<T>? sortBy = null, float xalign = 0f, bool ellipsize = false) where T : class");
                    sb.AppendLine($"            => builder.TextColumnEndpoint(column, (scope, item) => {endpointExpr}, sortBy, xalign, ellipsize);");
                }
                else
                {
                    sb.AppendLine($"        internal static global::Giral.ColumnItemsBindingBuilder<T> Intercept_{SitePlaceholder}<T>(this global::Giral.ColumnItemsBindingBuilder<T> builder, string title, global::System.Func<T, string?> text, bool? expand = null, bool? resizable = null, int? fixedWidth = null, global::System.Comparison<T>? sortBy = null, string? id = null, float xalign = 0f, bool ellipsize = false) where T : class");
                    sb.AppendLine($"            => builder.TextColumnEndpoint(title, (scope, item) => {endpointExpr}, expand, resizable, fixedWidth, sortBy, id, xalign, ellipsize);");
                }
            }
        }

        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildCollectionItemsSourceSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        string attrSyntax,
        Location diagLocation,
        CancellationToken ct)
    {
        var containingMeta = method.ContainingType.OriginalDefinition.MetadataName;
        var isImplicitSource = containingMeta is "ItemsBindingTarget`1" or "ColumnItemsBindingTarget`1";
        var isColumn = containingMeta is "ColumnItemsBindingTarget" or "ColumnItemsBindingTarget`1";
        var selectorArgIndex = isImplicitSource ? 0 : 1;
        var selectorExpr = invocation.ArgumentList.Arguments[selectorArgIndex].Expression;
        var compilation = model.Compilation;

        var sourceType = isImplicitSource ? method.ContainingType.TypeArguments[0] : method.TypeArguments[0];
        var itemType = method.TypeArguments[isImplicitSource ? 0 : 1];
        var resultType = compilation.GetTypeByMetadataName("System.Collections.Generic.IEnumerable`1")!.Construct(itemType);

        if (!TryGetSingleParamLambda(selectorExpr, model, ct, out var paramSymbol, out var lambdaBody))
        {
            return SiteItem.Error(
                InvalidSourceSelector,
                diagLocation,
                "ItemsSource selector must be an inline lambda expression (such as vm => vm.Items) so dependencies can be tracked without reflection.");
        }

        var activeModel = model;
        if (ContainsUnresolvedType(paramSymbol!.Type) &&
            !ContainsUnresolvedType(sourceType) &&
            IsAccessible(sourceType, compilation) &&
            TryBindLambdaSpeculatively(invocation, selectorExpr, sourceType, model, ct,
                out var specModel, out var specParam, out var specBody, out _))
        {
            activeModel = specModel!;
            paramSymbol = specParam!;
            lambdaBody = specBody!;
        }

        var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, resultType, activeModel, ct);
        if (analysis.RequiresConcreteTypes && !IsAccessible(sourceType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested compile-time collection binding generation.");
        }
        if (analysis.InaccessibleType is { } badType && (analysis.RequiresConcreteTypes || !analysis.IsSingleHop))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{badType.ToDisplayString()}' must be internal or public for nested compile-time collection binding generation.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");

        var useGeneric = !IsAccessible(sourceType, compilation) || !IsAccessible(itemType, compilation) ||
                         ContainsUnresolvedType(sourceType) || ContainsUnresolvedType(itemType);
        if (!useGeneric)
        {
            var receiverFull = method.ContainingType.ToDisplayString(FullTypeFormat);
            var retFull = method.ReturnType.ToDisplayString(FullTypeFormat);
            var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
            var itemFull = itemType.ToDisplayString(FullTypeFormat);
            var enumFull = $"global::System.Collections.Generic.IEnumerable<{itemFull}>";
            var endpointExpr = EmitEndpointExpression(
                "target.Scope",
                isImplicitSource ? "target.Source" : "source",
                "selector",
                sourceType,
                resultType,
                analysis,
                isOneTime: false,
                compilation);

            if (isImplicitSource)
            {
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {enumFull}> selector)");
            }
            else
            {
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {enumFull}> selector)");
            }
            sb.AppendLine($"            => target.CreateEndpointItemsSource<{enumFull}, {itemFull}>({endpointExpr});");
        }
        else
        {
            if (!analysis.IsSingleHop)
            {
                return SiteItem.Error(
                    InaccessibleBindingType,
                    diagLocation,
                    $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested compile-time collection binding generation.");
            }
            var targetPrefix = isColumn ? "ColumnItemsBindingTarget" : "ItemsBindingTarget";
            var builderPrefix = isColumn ? "ColumnItemsBindingBuilder" : "ItemsBindingBuilder";
            if (isImplicitSource)
            {
                sb.AppendLine($"        internal static global::Giral.{builderPrefix}<TSrc, TItem> Intercept_{SitePlaceholder}<TSrc, TItem>(this global::Giral.{targetPrefix}<TSrc> target, global::System.Func<TSrc, global::System.Collections.Generic.IEnumerable<TItem>> selector) where TItem : class");
                sb.AppendLine($"            => target.CreateEndpointItemsSource<global::System.Collections.Generic.IEnumerable<TItem>, TItem>({EmitGenericSingleHopEndpoint("target.Source", "selector", analysis).Replace("TSrcVal", "global::System.Collections.Generic.IEnumerable<TItem>")});");
            }
            else
            {
                sb.AppendLine($"        internal static global::Giral.{builderPrefix}<TItem> Intercept_{SitePlaceholder}<TSrcObj, TItem>(this global::Giral.{targetPrefix} target, TSrcObj source, global::System.Func<TSrcObj, global::System.Collections.Generic.IEnumerable<TItem>> selector) where TItem : class");
                sb.AppendLine($"            => target.CreateEndpointItemsSource<global::System.Collections.Generic.IEnumerable<TItem>, TItem>({EmitGenericSingleHopEndpoint("source", "selector", analysis).Replace("TSrcVal", "global::System.Collections.Generic.IEnumerable<TItem>")});");
            }
        }

        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildCollectionSelectedItemSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        string attrSyntax,
        Location diagLocation,
        CancellationToken ct)
    {
        var isImplicitSource = method.ContainingType.OriginalDefinition.MetadataName == "ItemsBindingBuilderBase`3";
        var selectorArgIndex = isImplicitSource ? 0 : 1;
        var modeArgIndex = selectorArgIndex + 1;
        var selectorExpr = invocation.ArgumentList.Arguments[selectorArgIndex].Expression;
        var compilation = model.Compilation;

        var sourceType = isImplicitSource ? method.ContainingType.TypeArguments[0] : method.TypeArguments[0];
        var itemType = method.ContainingType.TypeArguments[isImplicitSource ? 1 : 0];
        var nullableItemType = itemType.WithNullableAnnotation(NullableAnnotation.Annotated);

        if (!TryGetSingleParamLambda(selectorExpr, model, ct, out var paramSymbol, out var lambdaBody))
        {
            return SiteItem.Error(
                InvalidSourceSelector,
                diagLocation,
                "SelectedItem selector must be an inline lambda expression (such as vm => vm.SelectedItem).");
        }

        var bindingModeValue = 1; // BindingMode.TwoWay
        if (invocation.ArgumentList.Arguments.Count > modeArgIndex)
        {
            var modeConst = model.GetConstantValue(invocation.ArgumentList.Arguments[modeArgIndex].Expression, ct);
            if (modeConst.HasValue && modeConst.Value is int modeInt)
                bindingModeValue = modeInt;
        }
        var requiresWritable = bindingModeValue is 1 or 3; // TwoWay or OneWayToSource

        var activeModel = model;
        if (ContainsUnresolvedType(paramSymbol!.Type) &&
            !ContainsUnresolvedType(sourceType) &&
            IsAccessible(sourceType, compilation) &&
            TryBindLambdaSpeculatively(invocation, selectorExpr, sourceType, model, ct,
                out var specModel, out var specParam, out var specBody, out _))
        {
            activeModel = specModel!;
            paramSymbol = specParam!;
            lambdaBody = specBody!;
        }

        var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, nullableItemType, activeModel, ct);
        if (requiresWritable && !analysis.IsWritablePath)
        {
            return SiteItem.Error(
                InvalidBindingDirection,
                diagLocation,
                analysis.NonWritableReason ?? "SelectedItem expression must be a writable property path for two-way or write-back binding.");
        }
        if ((analysis.RequiresConcreteTypes || requiresWritable) && !IsAccessible(sourceType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{sourceType.ToDisplayString()}' must be internal or public for compile-time SelectedItem binding.");
        }
        if (analysis.InaccessibleType is { } badType && (analysis.RequiresConcreteTypes || !analysis.IsSingleHop))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{badType.ToDisplayString()}' must be internal or public for compile-time SelectedItem binding.");
        }

        if (!IsAccessible(sourceType, compilation) || !IsAccessible(itemType, compilation) || !IsAccessible(method.ReturnType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Types in SelectedItem binding for '{sourceType.ToDisplayString()}' must be internal or public.");
        }

        var receiverFull = method.ContainingType.ToDisplayString(FullTypeFormat);
        var retFull = method.ReturnType.ToDisplayString(FullTypeFormat);
        var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
        var itemNullFull = nullableItemType.ToDisplayString(FullTypeFormat);
        var endpointExpr = EmitEndpointExpression(
            "target.Scope",
            isImplicitSource ? "target.Source" : "source",
            "selector",
            sourceType,
            nullableItemType,
            analysis,
            isOneTime: bindingModeValue == 2,
            compilation);

        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");
        if (isImplicitSource)
        {
            sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {itemNullFull}> selector, global::Giral.BindingMode mode = global::Giral.BindingMode.TwoWay)");
        }
        else
        {
            sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {itemNullFull}> selector, global::Giral.BindingMode mode = global::Giral.BindingMode.TwoWay)");
        }
        sb.AppendLine($"            => target.SelectedItem({endpointExpr}, mode);");
        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildCollectionSelectedItemsSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        string attrSyntax,
        Location diagLocation,
        bool isObservableCollection,
        CancellationToken ct)
    {
        var isImplicitSource = method.ContainingType.OriginalDefinition.MetadataName == "ItemsBindingBuilderBase`3";
        var selectorArgIndex = isImplicitSource ? 0 : 1;
        var modeArgIndex = selectorArgIndex + 1;
        var selectorExpr = invocation.ArgumentList.Arguments[selectorArgIndex].Expression;
        var compilation = model.Compilation;

        var sourceType = isImplicitSource ? method.ContainingType.TypeArguments[0] : method.TypeArguments[0];
        var itemType = method.ContainingType.TypeArguments[isImplicitSource ? 1 : 0];
        var resultType = isObservableCollection
            ? compilation.GetTypeByMetadataName("System.Collections.ObjectModel.ObservableCollection`1")!.Construct(itemType)
            : compilation.GetTypeByMetadataName("System.Collections.Generic.IReadOnlyList`1")!.Construct(itemType);

        if (!TryGetSingleParamLambda(selectorExpr, model, ct, out var paramSymbol, out var lambdaBody))
        {
            return SiteItem.Error(
                InvalidSourceSelector,
                diagLocation,
                "SelectedItems selector must be an inline lambda expression (such as vm => vm.SelectedItems).");
        }

        var bindingModeValue = 1; // TwoWay
        if (!isObservableCollection && invocation.ArgumentList.Arguments.Count > modeArgIndex)
        {
            var modeConst = model.GetConstantValue(invocation.ArgumentList.Arguments[modeArgIndex].Expression, ct);
            if (modeConst.HasValue && modeConst.Value is int modeInt)
                bindingModeValue = modeInt;
        }
        var requiresWritable = !isObservableCollection && bindingModeValue is 1 or 3;

        var activeModel = model;
        if (ContainsUnresolvedType(paramSymbol!.Type) &&
            !ContainsUnresolvedType(sourceType) &&
            IsAccessible(sourceType, compilation) &&
            TryBindLambdaSpeculatively(invocation, selectorExpr, sourceType, model, ct,
                out var specModel, out var specParam, out var specBody, out _))
        {
            activeModel = specModel!;
            paramSymbol = specParam!;
            lambdaBody = specBody!;
        }

        var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, resultType, activeModel, ct);
        if (requiresWritable && !analysis.IsWritablePath)
        {
            return SiteItem.Error(
                InvalidBindingDirection,
                diagLocation,
                analysis.NonWritableReason ?? "SelectedItems expression must be a writable property path for two-way or write-back binding.");
        }
        if ((analysis.RequiresConcreteTypes || requiresWritable) && !IsAccessible(sourceType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{sourceType.ToDisplayString()}' must be internal or public for compile-time SelectedItems binding.");
        }
        if (analysis.InaccessibleType is { } badType && (analysis.RequiresConcreteTypes || !analysis.IsSingleHop))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{badType.ToDisplayString()}' must be internal or public for compile-time SelectedItems binding.");
        }
        if (!IsAccessible(sourceType, compilation) || !IsAccessible(itemType, compilation) || !IsAccessible(method.ReturnType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Types in SelectedItems binding for '{sourceType.ToDisplayString()}' must be internal or public.");
        }

        var receiverFull = method.ContainingType.ToDisplayString(FullTypeFormat);
        var retFull = method.ReturnType.ToDisplayString(FullTypeFormat);
        var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
        var resultFull = resultType.ToDisplayString(FullTypeFormat);
        var endpointExpr = EmitEndpointExpression(
            "target.Scope",
            isImplicitSource ? "target.Source" : "source",
            "selector",
            sourceType,
            resultType,
            analysis,
            isOneTime: !isObservableCollection && bindingModeValue == 2,
            compilation);

        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");
        if (isObservableCollection)
        {
            if (isImplicitSource)
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {resultFull}> selector)");
            else
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {resultFull}> selector)");
            sb.AppendLine($"            => target.AttachObservableSelectedItemsEndpoint({endpointExpr});");
        }
        else
        {
            if (isImplicitSource)
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {resultFull}> selector, global::Giral.BindingMode mode = global::Giral.BindingMode.TwoWay)");
            else
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {resultFull}> selector, global::Giral.BindingMode mode = global::Giral.BindingMode.TwoWay)");
            sb.AppendLine($"            => target.SelectedItems({endpointExpr}, mode);");
        }
        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem BuildCollectionArgTransformSite(
        InvocationExpressionSyntax invocation,
        IMethodSymbol method,
        SemanticModel model,
        string attrSyntax,
        Location diagLocation,
        bool isSort,
        CancellationToken ct)
    {
        var isImplicitSource = method.ContainingType.OriginalDefinition.MetadataName == "ItemsBindingBuilderBase`3";
        var selectorArgIndex = isImplicitSource ? 0 : 1;
        var selectorExpr = invocation.ArgumentList.Arguments[selectorArgIndex].Expression;
        var compilation = model.Compilation;

        var sourceType = isImplicitSource ? method.ContainingType.TypeArguments[0] : method.TypeArguments[0];
        var itemType = method.ContainingType.TypeArguments[isImplicitSource ? 1 : 0];
        var argType = method.TypeArguments[isImplicitSource ? 0 : 1];

        if (!TryGetSingleParamLambda(selectorExpr, model, ct, out var paramSymbol, out var lambdaBody))
        {
            return SiteItem.Error(
                InvalidSourceSelector,
                diagLocation,
                $"{(isSort ? "Sort" : "Filter")} argument selector must be an inline lambda expression (such as vm => vm.Query).");
        }

        var activeModel = model;
        if (ContainsUnresolvedType(paramSymbol!.Type) &&
            !ContainsUnresolvedType(sourceType) &&
            IsAccessible(sourceType, compilation) &&
            TryBindLambdaSpeculatively(invocation, selectorExpr, sourceType, model, ct,
                out var specModel, out var specParam, out var specBody, out _))
        {
            activeModel = specModel!;
            paramSymbol = specParam!;
            lambdaBody = specBody!;
        }

        var analysis = AnalyzeLambdaSource(paramSymbol!, lambdaBody!, argType, activeModel, ct);
        if (analysis.RequiresConcreteTypes && !IsAccessible(sourceType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{sourceType.ToDisplayString()}' must be internal or public for nested compile-time collection transform binding.");
        }
        if (analysis.InaccessibleType is { } badType && (analysis.RequiresConcreteTypes || !analysis.IsSingleHop))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Type '{badType.ToDisplayString()}' must be internal or public for nested compile-time collection transform binding.");
        }
        if (!IsAccessible(sourceType, compilation) || !IsAccessible(itemType, compilation) || !IsAccessible(argType, compilation) || !IsAccessible(method.ReturnType, compilation))
        {
            return SiteItem.Error(
                InaccessibleBindingType,
                diagLocation,
                $"Types in {(isSort ? "Sort" : "Filter")} binding for '{sourceType.ToDisplayString()}' must be internal or public.");
        }

        var receiverFull = method.ContainingType.ToDisplayString(FullTypeFormat);
        var retFull = method.ReturnType.ToDisplayString(FullTypeFormat);
        var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
        var itemFull = itemType.ToDisplayString(FullTypeFormat);
        var argFull = argType.ToDisplayString(FullTypeFormat);
        var endpointExpr = EmitEndpointExpression(
            "target.Scope",
            isImplicitSource ? "target.Source" : "source",
            "argSelector",
            sourceType,
            argType,
            analysis,
            isOneTime: false,
            compilation);

        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");
        if (isSort)
        {
            var cmpType = $"global::System.Func<{itemFull}, {itemFull}, {argFull}, int>";
            if (isImplicitSource)
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {argFull}> argSelector, {cmpType} comparison)");
            else
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {argFull}> argSelector, {cmpType} comparison)");
            sb.AppendLine($"            => target.Sort({endpointExpr}, comparison);");
        }
        else
        {
            var predType = $"global::System.Func<{itemFull}, {argFull}, bool>";
            if (isImplicitSource)
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {argFull}> argSelector, {predType} predicate)");
            else
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {argFull}> argSelector, {predType} predicate)");
            sb.AppendLine($"            => target.Filter({endpointExpr}, predicate);");
        }
        return SiteItem.Code(sb.ToString());
    }

    private static SiteItem EmitOneTimePassthrough(
        IMethodSymbol method,
        ITypeSymbol resolvedTargetValType,
        string attrSyntax,
        bool isImplicitSource,
        Compilation compilation)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"        {attrSyntax}");
        var sourceType = isImplicitSource ? method.ContainingType.TypeArguments[0] : method.TypeArguments[0];
        var resultType = method.TypeArguments[isImplicitSource ? 0 : 1];
        var useGeneric = !IsAccessible(sourceType, compilation) ||
                         !IsAccessible(resultType, compilation) ||
                         !IsAccessible(resolvedTargetValType, compilation) ||
                         ContainsUnresolvedType(sourceType) ||
                         ContainsUnresolvedType(resultType) ||
                         ContainsUnresolvedType(resolvedTargetValType);

        if (!useGeneric)
        {
            var receiverFull = ConstructTargetBindingType(method, sourceType, resolvedTargetValType, isImplicitSource, compilation).ToDisplayString(FullTypeFormat);
            var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
            var resultFull = resultType.ToDisplayString(FullTypeFormat);
            var retFull = $"global::Giral.BindingBuilder<{resultFull}, {resolvedTargetValType.ToDisplayString(FullTypeFormat)}>";
            if (isImplicitSource)
            {
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, global::System.Func<{sourceFull}, {resultFull}> selector)");
                sb.AppendLine($"            => target.CreateBuilder(new global::Giral.BindingEndpoint<{resultFull}>(() => selector(target.Source)));");
            }
            else
            {
                sb.AppendLine($"        internal static {retFull} Intercept_{SitePlaceholder}(this {receiverFull} target, {sourceFull} source, global::System.Func<{sourceFull}, {resultFull}> selector)");
                sb.AppendLine($"            => target.CreateBuilder(new global::Giral.BindingEndpoint<{resultFull}>(() => selector(source)));");
            }
        }
        else
        {
            if (isImplicitSource)
            {
                sb.AppendLine($"        internal static global::Giral.BindingBuilder<TSrcVal, TTargetVal> Intercept_{SitePlaceholder}<TSrc, TTargetVal, TSrcVal>(this global::Giral.TargetBinding<TSrc, TTargetVal> target, global::System.Func<TSrc, TSrcVal> selector)");
                sb.AppendLine($"            => target.CreateBuilder(new global::Giral.BindingEndpoint<TSrcVal>(() => selector(target.Source)));");
            }
            else
            {
                sb.AppendLine($"        internal static global::Giral.BindingBuilder<TSrcVal, TTargetVal> Intercept_{SitePlaceholder}<TTargetVal, TSrc, TSrcVal>(this global::Giral.TargetBinding<TTargetVal> target, TSrc source, global::System.Func<TSrc, TSrcVal> selector)");
                sb.AppendLine($"            => target.CreateBuilder(new global::Giral.BindingEndpoint<TSrcVal>(() => selector(source)));");
            }
        }
        return SiteItem.Code(sb.ToString());
    }

    private static string EmitGenericSingleHopEndpoint(string sourceVar, string selectorVar, SourceAnalysis analysis)
    {
        if (analysis.Chains.Count == 1 && analysis.Chains[0].Steps.Count == 1)
        {
            var propName = Literal(analysis.Chains[0].Steps[0].Property.Name);
            return $"global::Giral.Internal.BindingRuntime.CreatePropertyEndpoint({sourceVar}, {propName}, {selectorVar})";
        }
        if (analysis.Chains.Count == 0 && !analysis.ObserveWholeRoot)
        {
            return $"new global::Giral.BindingEndpoint<TSrcVal>(() => {selectorVar}({sourceVar}))";
        }
        var propNameFallback = analysis.Chains.Count == 1 && analysis.Chains[0].Steps.Count == 1
            ? Literal(analysis.Chains[0].Steps[0].Property.Name)
            : "null";
        return $"global::Giral.Internal.BindingRuntime.CreatePropertyEndpoint({sourceVar}, {propNameFallback}!, {selectorVar})";
    }

    private static string EmitEndpointExpression(
        string scopeExpr,
        string sourceExpr,
        string selectorExpr,
        ITypeSymbol sourceType,
        ITypeSymbol resultType,
        SourceAnalysis analysis,
        bool isOneTime,
        Compilation compilation,
        bool readOnly = false)
    {
        var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
        var resultFull = resultType.ToDisplayString(FullTypeFormat);

        if (isOneTime)
            return $"new global::Giral.BindingEndpoint<{resultFull}>(() => {selectorExpr}({sourceExpr}))";

        if (analysis.IsSinglePath && analysis.Chains.Count == 1)
        {
            var chain = analysis.Chains[0];
            if (chain.Steps.Count == 1)
            {
                if (analysis.NativeProperty is { } nativeProp && IsAccessible(nativeProp.OwnerType, compilation))
                {
                    var ownerFull = nativeProp.OwnerType.ToDisplayString(FullTypeFormat);
                    var propValFull = nativeProp.ValueType.ToDisplayString(FullTypeFormat);
                    var endpointExpr = $"global::Giral.BindingEndpoint<{propValFull}>.ForNativeProperty(({ownerFull})(object){sourceExpr}, {ownerFull}.{nativeProp.FieldName}, readOnly: {BoolLiteral(!nativeProp.CanWrite)}, writeOnly: {BoolLiteral(!nativeProp.CanRead)})";
                    if (!SymbolEqualityComparer.Default.Equals(nativeProp.ValueType, resultType))
                        endpointExpr = $"(global::Giral.BindingEndpoint<{resultFull}>)(object){endpointExpr}";
                    return endpointExpr;
                }

                var step = chain.Steps[0];
                var propLiteral = Literal(step.Property.Name);
                var rootGuard = sourceType.IsReferenceType
                    ? "if (s is null) throw new global::System.InvalidOperationException(\"Cannot update a null binding source.\"); "
                    : string.Empty;
                var writeExpr = !readOnly && analysis.IsWritablePath
                    ? $"static ({sourceFull} s, {resultFull} v) => {{ {rootGuard}s.{Escape(step.Property.Name)} = v; }}"
                    : "null";
                return $"global::Giral.Internal.BindingRuntime.CreatePropertyEndpoint<{sourceFull}, {resultFull}>({sourceExpr}, {propLiteral}, {selectorExpr}, {writeExpr})";
            }

            var tryReadExpr = BuildTryReadLambda(sourceType, resultType, chain);
            var pathWriteExpr = !readOnly && analysis.IsWritablePath
                ? BuildPathWriteLambda(sourceType, resultType, chain)
                : "null";
            var stepsExpr = BuildPathStepsArray(sourceType, chain, compilation);
            return $"global::Giral.Internal.BindingRuntime.CreatePathEndpoint<{sourceFull}, {resultFull}>({scopeExpr}, {sourceExpr}, {tryReadExpr}, {pathWriteExpr}, {stepsExpr})";
        }

        if (analysis.Chains.Count == 0 && !analysis.ObserveWholeRoot)
            return $"new global::Giral.BindingEndpoint<{resultFull}>(() => {selectorExpr}({sourceExpr}))";

        var chainsBuilder = new StringBuilder();
        chainsBuilder.Append("new global::Giral.Internal.PathChain[] { ");
        for (var i = 0; i < analysis.Chains.Count; i++)
        {
            if (i > 0) chainsBuilder.Append(", ");
            chainsBuilder.Append("new(").Append(BuildPathStepsArray(sourceType, analysis.Chains[i], compilation)).Append(')');
        }
        chainsBuilder.Append(" }");

        return $"global::Giral.Internal.BindingRuntime.CreateComputedEndpoint<{sourceFull}, {resultFull}>({scopeExpr}, {sourceExpr}, {selectorExpr}, {chainsBuilder}, observeWholeRoot: {BoolLiteral(analysis.ObserveWholeRoot)})";
    }

    private static string BuildTryReadLambda(ITypeSymbol sourceType, ITypeSymbol resultType, PropertyChain chain)
    {
        var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
        var resultFull = resultType.ToDisplayString(FullTypeFormat);
        var sb = new StringBuilder();
        sb.Append($"static ({sourceFull} root, out {resultFull} value) => {{ ");
        sb.Append($"if (root is null) {{ value = default!; return false; }} ");

        var currentVar = "root";
        for (var i = 0; i < chain.Steps.Count - 1; i++)
        {
            var step = chain.Steps[i];
            var nextVar = $"s{i}";
            var propAccess = $"{currentVar}.{Escape(step.Property.Name)}";
            var stepType = step.Property.Type;

            if (stepType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                sb.Append($"var {nextVar}Raw = {propAccess}; ");
                sb.Append($"if (!{nextVar}Raw.HasValue) {{ value = default!; return false; }} ");
                sb.Append($"var {nextVar} = {nextVar}Raw.GetValueOrDefault(); ");
            }
            else if (!stepType.IsValueType)
            {
                sb.Append($"var {nextVar} = {propAccess}; ");
                sb.Append($"if ({nextVar} is null) {{ value = default!; return false; }} ");
            }
            else
            {
                sb.Append($"var {nextVar} = {propAccess}; ");
            }

            currentVar = nextVar;
        }

        var leaf = chain.Steps[chain.Steps.Count - 1].Property;
        var leafAccess = $"{currentVar}.{Escape(leaf.Name)}";
        if (!SymbolEqualityComparer.Default.Equals(leaf.Type, resultType))
            leafAccess = $"({resultFull}){leafAccess}";
        sb.Append($"value = {leafAccess}; return true; }}");
        return sb.ToString();
    }

    private static string BuildPathWriteLambda(ITypeSymbol sourceType, ITypeSymbol valueType, PropertyChain chain)
    {
        var sourceFull = sourceType.ToDisplayString(FullTypeFormat);
        var valueFull = valueType.ToDisplayString(FullTypeFormat);
        var sb = new StringBuilder();
        sb.Append($"static ({sourceFull} root, {valueFull} value) => {{ ");
        if (sourceType.IsReferenceType)
            sb.Append("if (root is null) throw new global::System.InvalidOperationException(\"Cannot update a null binding source.\"); ");
        var currentVar = "root";
        for (var i = 0; i < chain.Steps.Count - 1; i++)
        {
            var step = chain.Steps[i];
            var nextVar = $"s{i}";
            sb.Append($"var {nextVar} = {currentVar}.{Escape(step.Property.Name)}; ");
            sb.Append($"if ({nextVar} is null) throw new global::System.InvalidOperationException(\"Cannot update a null binding source segment '{step.Property.Name}'.\"); ");
            currentVar = nextVar;
        }
        var leaf = chain.Steps[chain.Steps.Count - 1].Property;
        sb.Append($"{currentVar}.{Escape(leaf.Name)} = value; }}");
        return sb.ToString();
    }

    private static string BuildPathStepsArray(ITypeSymbol sourceType, PropertyChain chain, Compilation compilation)
    {
        var trimmedCount = 0;
        var currentReceiver = sourceType;
        for (var i = 0; i < chain.Steps.Count; i++)
        {
            if (!CanObserveObject(currentReceiver, compilation))
                break;
            trimmedCount++;
            currentReceiver = chain.Steps[i].Property.Type;
        }

        if (trimmedCount == 0)
            return "global::System.Array.Empty<global::Giral.Internal.PathStep>()";

        var sb = new StringBuilder();
        sb.Append("new global::Giral.Internal.PathStep[] { ");
        var stepReceiver = sourceType;
        for (var i = 0; i < trimmedCount; i++)
        {
            if (i > 0) sb.Append(", ");
            var step = chain.Steps[i];
            var propLit = Literal(step.Property.Name);
            if (i < trimmedCount - 1)
            {
                var recvFull = stepReceiver.ToDisplayString(FullTypeFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None));
                // Strip nullable annotation from cast target type
                var recvCast = StripNullableAnnotation(stepReceiver);
                sb.Append($"new({propLit}, static obj => (({recvCast})obj).{Escape(step.Property.Name)})");
            }
            else
            {
                sb.Append($"new({propLit}, null)");
            }
            stepReceiver = step.Property.Type;
        }
        sb.Append(" }");
        return sb.ToString();
    }

    private static string StripNullableAnnotation(ITypeSymbol type)
    {
        if (type.NullableAnnotation == NullableAnnotation.Annotated && !type.IsValueType)
            return type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private static bool CanObserveObject(ITypeSymbol type, Compilation compilation)
    {
        if (type.SpecialType == SpecialType.System_String)
            return false;
        if (type.IsValueType)
            return ImplementsInpc(type, compilation);
        if (ImplementsInpc(type, compilation))
            return true;
        return !type.IsSealed;
    }

    private static bool ImplementsInpc(ITypeSymbol type, Compilation compilation)
    {
        var inpc = compilation.GetTypeByMetadataName("System.ComponentModel.INotifyPropertyChanged");
        if (inpc is null)
            return false;
        if (SymbolEqualityComparer.Default.Equals(type, inpc))
            return true;
        return type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, inpc));
    }

    private static SourceAnalysis AnalyzeLambdaSource(
        IParameterSymbol paramSymbol,
        ExpressionSyntax body,
        ITypeSymbol resultType,
        SemanticModel model,
        CancellationToken ct)
    {
        var compilation = model.Compilation;
        var unwrapped = UnwrapParentheses(body);

        if (TryExtractPropertyChain(unwrapped, paramSymbol, null, model, ct, out var singleChain))
        {
            ITypeSymbol? inaccessible = null;
            foreach (var step in singleChain.Steps)
            {
                if (!IsAccessible(step.Property.Type, compilation))
                {
                    inaccessible = step.Property.Type;
                    break;
                }
            }

            var leaf = singleChain.Steps[singleChain.Steps.Count - 1].Property;
            var writable = true;
            string? reason = null;
            for (var i = 0; i < singleChain.Steps.Count - 1; i++)
            {
                if (singleChain.Steps[i].Property.Type.IsValueType)
                {
                    writable = false;
                    reason = $"Cannot bind two-way through value-type property '{singleChain.Steps[i].Property.Name}'.";
                    break;
                }
            }

            if (writable)
            {
                if (leaf.SetMethod is null || leaf.SetMethod.IsInitOnly ||
                    !compilation.IsSymbolAccessibleWithin(leaf.SetMethod, compilation.Assembly))
                {
                    writable = false;
                    reason = $"Property '{leaf.ContainingType.Name}.{leaf.Name}' is read-only and cannot be used in a two-way or write-back binding.";
                }
                else if (!SymbolEqualityComparer.Default.Equals(leaf.Type, resultType))
                {
                    writable = false;
                    reason = $"Property '{leaf.ContainingType.Name}.{leaf.Name}' cannot be written back through a conditional or converting path.";
                }
            }

            PropertyDefinitionInfo? nativeProp = null;
            if (singleChain.Steps.Count == 1)
            {
                nativeProp = FindPropertyDefinition(leaf, compilation);
            }

            NativeSourcePropertyInfo? nativeSourceInfo = null;
            if (nativeProp is { } propInfo)
            {
                var nativeCanRead = leaf.GetMethod is not null &&
                                    compilation.IsSymbolAccessibleWithin(leaf.GetMethod, compilation.Assembly);
                var nativeCanWrite = leaf.SetMethod is not null &&
                                     !leaf.SetMethod.IsInitOnly &&
                                     compilation.IsSymbolAccessibleWithin(leaf.SetMethod, compilation.Assembly);
                nativeSourceInfo = new NativeSourcePropertyInfo(
                    propInfo.OwnerType,
                    propInfo.FieldName,
                    propInfo.ValueType,
                    nativeCanRead,
                    nativeCanWrite);
            }

            return new SourceAnalysis(
                IsSinglePath: true,
                IsSingleHop: singleChain.Steps.Count == 1,
                IsWritablePath: writable,
                NonWritableReason: reason,
                RequiresConcreteTypes: singleChain.Steps.Count > 1 || writable,
                InaccessibleType: inaccessible,
                ObserveWholeRoot: false,
                Chains: [singleChain],
                NativeProperty: nativeSourceInfo);
        }

        // General computed / multi-property expression: collect all chains rooted at paramSymbol or pattern aliases
        var aliases = new Dictionary<ILocalSymbol, List<ChainStep>>(SymbolEqualityComparer.Default);
        CollectPatternAliases(unwrapped, paramSymbol, aliases, model, ct);

        var chains = new List<PropertyChain>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var observeWholeRoot = false;
        ITypeSymbol? computedInaccessible = null;

        CollectDependencies(unwrapped, paramSymbol, aliases, model, ct, chains, seenKeys, ref observeWholeRoot, ref computedInaccessible, compilation);

        return new SourceAnalysis(
            IsSinglePath: false,
            IsSingleHop: false,
            IsWritablePath: false,
            NonWritableReason: "Computed or multi-value source expressions are read-only and cannot be used with TwoWay or OneWayToSource.",
            RequiresConcreteTypes: chains.Count > 0,
            InaccessibleType: computedInaccessible,
            ObserveWholeRoot: observeWholeRoot,
            Chains: chains,
            NativeProperty: null);
    }

    private static void CollectPatternAliases(
        SyntaxNode root,
        IParameterSymbol paramSymbol,
        Dictionary<ILocalSymbol, List<ChainStep>> aliases,
        SemanticModel model,
        CancellationToken ct)
    {
        foreach (var isPattern in root.DescendantNodesAndSelf().OfType<IsPatternExpressionSyntax>())
        {
            var baseSteps = new List<ChainStep>();
            if (!WalkChain(isPattern.Expression, paramSymbol, aliases, model, ct, baseSteps))
                continue;
            CollectPatternDesignations(isPattern.Pattern, baseSteps, aliases, model, ct);
        }

        foreach (var switchExpr in root.DescendantNodesAndSelf().OfType<SwitchExpressionSyntax>())
        {
            var baseSteps = new List<ChainStep>();
            if (!WalkChain(switchExpr.GoverningExpression, paramSymbol, aliases, model, ct, baseSteps))
                continue;
            foreach (var arm in switchExpr.Arms)
                CollectPatternDesignations(arm.Pattern, baseSteps, aliases, model, ct);
        }
    }

    private static void CollectPatternDesignations(
        PatternSyntax pattern,
        List<ChainStep> baseSteps,
        Dictionary<ILocalSymbol, List<ChainStep>> aliases,
        SemanticModel model,
        CancellationToken ct)
    {
        if (pattern is ParenthesizedPatternSyntax paren)
        {
            CollectPatternDesignations(paren.Pattern, baseSteps, aliases, model, ct);
            return;
        }

        SingleVariableDesignationSyntax? designation = pattern switch
        {
            DeclarationPatternSyntax decl => decl.Designation as SingleVariableDesignationSyntax,
            RecursivePatternSyntax rec => rec.Designation as SingleVariableDesignationSyntax,
            VarPatternSyntax varPat => varPat.Designation as SingleVariableDesignationSyntax,
            _ => null
        };

        if (designation is not null &&
            model.GetDeclaredSymbol(designation, ct) is ILocalSymbol local)
        {
            aliases[local] = [.. baseSteps];
        }

        if (pattern is RecursivePatternSyntax { PropertyPatternClause.Subpatterns: var subpatterns })
        {
            foreach (var sub in subpatterns)
            {
                var prop = sub.ExpressionColon?.Expression is { } exprColon
                    ? model.GetSymbolInfo(exprColon, ct).Symbol as IPropertySymbol
                    : sub.NameColon?.Name is { } nameColon
                        ? model.GetSymbolInfo(nameColon, ct).Symbol as IPropertySymbol
                        : null;
                if (prop is null)
                    continue;
                var nextSteps = new List<ChainStep>(baseSteps.Count + 1);
                nextSteps.AddRange(baseSteps);
                nextSteps.Add(new ChainStep(prop));
                CollectPatternDesignations(sub.Pattern, nextSteps, aliases, model, ct);
            }
        }
    }

    private static void CollectDependencies(
        SyntaxNode node,
        IParameterSymbol paramSymbol,
        Dictionary<ILocalSymbol, List<ChainStep>> aliases,
        SemanticModel model,
        CancellationToken ct,
        List<PropertyChain> chains,
        HashSet<string> seenKeys,
        ref bool observeWholeRoot,
        ref ITypeSymbol? inaccessibleType,
        Compilation compilation)
    {
        if (node is LambdaExpressionSyntax)
            return;

        if (node is ExpressionSyntax expr && TryExtractPropertyChain(expr, paramSymbol, aliases, model, ct, out var chain))
        {
            var key = string.Join(".", chain.Steps.Select(s => s.Property.Name));
            if (seenKeys.Add(key))
            {
                foreach (var step in chain.Steps)
                {
                    if (!IsAccessible(step.Property.Type, compilation))
                        inaccessibleType ??= step.Property.Type;
                }
                chains.Add(chain);
            }
            return;
        }

        if (node is IdentifierNameSyntax id &&
            SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id, ct).Symbol, paramSymbol))
        {
            observeWholeRoot = true;
            return;
        }

        foreach (var child in node.ChildNodes())
        {
            CollectDependencies(child, paramSymbol, aliases, model, ct, chains, seenKeys, ref observeWholeRoot, ref inaccessibleType, compilation);
        }
    }

    private static bool TryExtractPropertyChain(
        ExpressionSyntax expr,
        IParameterSymbol paramSymbol,
        Dictionary<ILocalSymbol, List<ChainStep>>? aliases,
        SemanticModel model,
        CancellationToken ct,
        out PropertyChain chain)
    {
        chain = null!;
        var steps = new List<ChainStep>();
        if (!WalkChain(expr, paramSymbol, aliases, model, ct, steps) || steps.Count == 0)
            return false;

        chain = new PropertyChain(steps);
        return true;
    }

    private static bool WalkChain(
        ExpressionSyntax expr,
        IParameterSymbol paramSymbol,
        Dictionary<ILocalSymbol, List<ChainStep>>? aliases,
        SemanticModel model,
        CancellationToken ct,
        List<ChainStep> steps)
    {
        expr = UnwrapParentheses(expr);

        if (expr is IdentifierNameSyntax id)
        {
            var sym = model.GetSymbolInfo(id, ct).Symbol;
            if (SymbolEqualityComparer.Default.Equals(sym, paramSymbol))
                return true;
            if (aliases is not null && sym is ILocalSymbol local && aliases.TryGetValue(local, out var aliasSteps))
            {
                steps.AddRange(aliasSteps);
                return true;
            }
            return false;
        }

        if (expr is MemberAccessExpressionSyntax memberAccess)
        {
            if (model.GetSymbolInfo(memberAccess, ct).Symbol is not IPropertySymbol prop)
                return false;
            if (!WalkChain(memberAccess.Expression, paramSymbol, aliases, model, ct, steps))
                return false;
            steps.Add(new ChainStep(prop));
            return true;
        }

        if (expr is ConditionalAccessExpressionSyntax cond)
        {
            if (!WalkChain(cond.Expression, paramSymbol, aliases, model, ct, steps))
                return false;
            return WalkConditionalTail(cond.WhenNotNull, model, ct, steps);
        }

        return false;
    }

    private static bool WalkConditionalTail(
        ExpressionSyntax expr,
        SemanticModel model,
        CancellationToken ct,
        List<ChainStep> steps)
    {
        expr = UnwrapParentheses(expr);

        if (expr is MemberBindingExpressionSyntax binding)
        {
            if (model.GetSymbolInfo(binding, ct).Symbol is not IPropertySymbol prop)
                return false;
            steps.Add(new ChainStep(prop));
            return true;
        }

        if (expr is MemberAccessExpressionSyntax memberAccess)
        {
            if (model.GetSymbolInfo(memberAccess, ct).Symbol is not IPropertySymbol prop)
                return false;
            if (!WalkConditionalTail(memberAccess.Expression, model, ct, steps))
                return false;
            steps.Add(new ChainStep(prop));
            return true;
        }

        if (expr is ConditionalAccessExpressionSyntax nested)
        {
            if (!WalkConditionalTail(nested.Expression, model, ct, steps))
                return false;
            return WalkConditionalTail(nested.WhenNotNull, model, ct, steps);
        }

        return false;
    }

    private static bool TryGetSingleParamLambda(
        ExpressionSyntax expr,
        SemanticModel model,
        CancellationToken ct,
        out IParameterSymbol? paramSymbol,
        out ExpressionSyntax? body)
    {
        paramSymbol = null;
        body = null;

        if (expr is SimpleLambdaExpressionSyntax simple)
        {
            if (simple.Body is not ExpressionSyntax exprBody)
                return false;
            paramSymbol = model.GetDeclaredSymbol(simple.Parameter, ct);
            body = exprBody;
            return paramSymbol is not null;
        }

        if (expr is ParenthesizedLambdaExpressionSyntax paren && paren.ParameterList.Parameters.Count == 1)
        {
            if (paren.Body is not ExpressionSyntax exprBody)
                return false;
            paramSymbol = model.GetDeclaredSymbol(paren.ParameterList.Parameters[0], ct);
            body = exprBody;
            return paramSymbol is not null;
        }

        return false;
    }

    private static bool TryExtractTargetProperty(
        ExpressionSyntax expr,
        ITypeSymbol? resolvedTargetType,
        SemanticModel model,
        CancellationToken ct,
        out IPropertySymbol? property,
        out string? errorMessage)
    {
        property = null;
        errorMessage = null;

        if (!TryGetSingleParamLambda(expr, model, ct, out var paramSymbol, out var body))
        {
            errorMessage = "Target property selector must be a direct property lambda such as label => label.Label_.";
            return false;
        }

        var unwrapped = UnwrapParentheses(body!);
        if (unwrapped is not MemberAccessExpressionSyntax memberAccess ||
            UnwrapParentheses(memberAccess.Expression) is not IdentifierNameSyntax receiver ||
            !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(receiver, ct).Symbol, paramSymbol))
        {
            errorMessage = "Target property selector must access a single property directly on the lambda parameter (for example w => w.Label_).";
            return false;
        }

        property = model.GetSymbolInfo(memberAccess, ct).Symbol as IPropertySymbol;
        if (property is null && resolvedTargetType is not null)
        {
            property = LookupPropertyOnType(resolvedTargetType, memberAccess.Name.Identifier.ValueText);
        }

        if (property is null)
        {
            errorMessage = "Target selector must refer to a property.";
            return false;
        }

        return true;
    }

    private static IPropertySymbol? LookupPropertyOnType(ITypeSymbol type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault() is { } prop)
                return prop;
        }
        foreach (var iface in type.AllInterfaces)
        {
            if (iface.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault() is { } prop)
                return prop;
        }
        return null;
    }

    private static ITypeSymbol? ResolveExpressionType(
        ExpressionSyntax expr,
        SyntaxNode contextNode,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct)
    {
        expr = UnwrapParentheses(expr);
        var info = model.GetTypeInfo(expr, ct);
        if (info.Type is { TypeKind: not TypeKind.Error } directType && !ContainsUnresolvedType(directType))
            return directType;

        var enclosing = model.GetEnclosingSymbol(contextNode.SpanStart, ct)?.ContainingType;
        if (expr is IdentifierNameSyntax id)
        {
            for (var current = enclosing; current is not null; current = current.ContainingType)
            {
                if (blueprintLookup.ResolveGeneratedMemberType(current, id.Identifier.ValueText) is { } found)
                    return found;
            }
            if (ResolveLambdaParameterInCollectionCall(id, model, blueprintLookup, ct) is { } lambdaParamType)
                return lambdaParamType;
            return null;
        }

        if (expr is MemberAccessExpressionSyntax memberAccess)
        {
            var leftType = ResolveExpressionType(memberAccess.Expression, contextNode, model, blueprintLookup, ct);
            if (leftType is not null)
            {
                var prop = LookupPropertyOnType(leftType, memberAccess.Name.Identifier.ValueText);
                if (prop is not null)
                    return prop.Type;
            }
        }

        if (expr is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
        {
            var leftType = ResolveExpressionType(ma.Expression, contextNode, model, blueprintLookup, ct);
            if (leftType is not null && !ContainsUnresolvedType(leftType))
            {
                var stmt = contextNode.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
                if (stmt is not null)
                {
                    var leftFull = leftType.ToDisplayString(FullTypeFormat);
                    var replaced = inv.WithExpression(ma.WithExpression(SyntaxFactory.ParseExpression($"(({leftFull})default!)")));
                    var specStmt = SyntaxFactory.ParseStatement($"var _giral_type = {replaced.ToFullString()};");
                    if (model.TryGetSpeculativeSemanticModel(stmt.SpanStart, specStmt, out var specModel) && specModel is not null)
                    {
                        var specDecl = specStmt as LocalDeclarationStatementSyntax;
                        var specInit = specDecl?.Declaration.Variables[0].Initializer?.Value;
                        if (specInit is not null)
                        {
                            var specInfo = specModel.GetTypeInfo(specInit, ct);
                            var resolved = specInfo.Type ?? specInfo.ConvertedType;
                            if (resolved is { TypeKind: not TypeKind.Error } && !ContainsUnresolvedType(resolved))
                                return resolved;
                        }
                    }
                }
            }
        }

        return null;
    }

    private static ITypeSymbol? ResolveLambdaParameterInCollectionCall(
        IdentifierNameSyntax id,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct)
    {
        var name = id.Identifier.ValueText;
        for (SyntaxNode? cur = id.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is SimpleLambdaExpressionSyntax simple && simple.Parameter.Identifier.ValueText == name)
                return null;
            if (cur is not ParenthesizedLambdaExpressionSyntax paren)
                continue;

            var paramIndex = -1;
            for (var i = 0; i < paren.ParameterList.Parameters.Count; i++)
            {
                if (paren.ParameterList.Parameters[i].Identifier.ValueText == name)
                {
                    paramIndex = i;
                    break;
                }
            }
            if (paramIndex < 0)
                continue;

            if (paren.ParameterList.Parameters.Count != 2)
                return null;

            if (paren.Parent is not ArgumentSyntax arg ||
                arg.Parent is not ArgumentListSyntax argList ||
                argList.Parent is not InvocationExpressionSyntax inv ||
                inv.Expression is not MemberAccessExpressionSyntax ma)
                return null;

            var callName = (ma.Name as SimpleNameSyntax)?.Identifier.ValueText;
            if (callName is not ("Column" or "Template"))
                return null;

            var chainInfo = ResolveRootBindItemsChain(ma.Expression, model, blueprintLookup, ct);
            if (chainInfo is not { ItemType: { } itemType } || ContainsUnresolvedType(itemType))
                return null;

            if (paramIndex == 1)
                return model.Compilation.GetTypeByMetadataName("Giral.ItemContext`1")?.Construct(itemType);

            ExpressionSyntax? createExpr = null;
            if (arg.NameColon is not null)
            {
                createExpr = argList.Arguments
                    .FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "create")
                    ?.Expression;
            }
            else
            {
                var argIndex = argList.Arguments.IndexOf(arg);
                if (argIndex > 0)
                    createExpr = argList.Arguments[argIndex - 1].Expression;
            }

            if (createExpr is LambdaExpressionSyntax { Body: ExpressionSyntax createBody })
                return ResolveExpressionType(createBody, inv, model, blueprintLookup, ct);

            if (createExpr is not null)
            {
                var stmt = inv.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
                if (stmt is not null)
                {
                    var specStmt = SyntaxFactory.ParseStatement($"var _giral_w = ({createExpr.ToFullString()})();");
                    if (model.TryGetSpeculativeSemanticModel(stmt.SpanStart, specStmt, out var specModel) && specModel is not null &&
                        specStmt is LocalDeclarationStatementSyntax localDecl &&
                        localDecl.Declaration.Variables[0].Initializer?.Value is { } specInit)
                    {
                        var resolved = specModel.GetTypeInfo(specInit, ct).Type;
                        if (resolved is { TypeKind: not TypeKind.Error } && !ContainsUnresolvedType(resolved))
                            return resolved;
                    }
                }
            }

            return null;
        }
        return null;
    }

    private static ITypeSymbol ResolveTargetBindingValueType(
        InvocationExpressionSyntax fromInvocation,
        IMethodSymbol method,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct)
    {
        var currentVal = method.ContainingType.TypeArguments[method.ContainingType.TypeArguments.Length - 1];
        if (!ContainsUnresolvedType(currentVal))
            return currentVal;

        if (fromInvocation.Expression is MemberAccessExpressionSyntax { Expression: var receiverExpr } &&
            UnwrapParentheses(receiverExpr) is InvocationExpressionSyntax bindInvocation)
        {
            var args = bindInvocation.ArgumentList.Arguments;
            if (args.Count == 2)
            {
                var targetType = ResolveExpressionType(args[0].Expression, bindInvocation, model, blueprintLookup, ct);
                if (TryExtractTargetProperty(args[1].Expression, targetType, model, ct, out var property, out _))
                    return property!.Type;
            }
            else if (args.Count == 1 &&
                     blueprintLookup.ResolveViewModelHostValueType(args[0].Expression, bindInvocation, model, ct) is { } vmHostType)
            {
                return vmHostType;
            }
        }

        return currentVal;
    }

    private static INamedTypeSymbol? ResolveValidationReceiverBuilderType(
        InvocationExpressionSyntax validationInvocation,
        SemanticModel model,
        BlueprintMetadataLookup blueprintLookup,
        CancellationToken ct)
    {
        SyntaxNode? current = validationInvocation;
        while (current is InvocationExpressionSyntax inv &&
               inv.Expression is MemberAccessExpressionSyntax { Expression: var recvExpr })
        {
            var unwrapped = UnwrapParentheses(recvExpr);
            var recvType = model.GetTypeInfo(unwrapped, ct).Type as INamedTypeSymbol;
            if (recvType is not null && !ContainsUnresolvedType(recvType) &&
                recvType.OriginalDefinition.MetadataName is "BindingBuilder`2" or "AsyncBindingBuilder`3")
                return recvType;

            if (unwrapped is InvocationExpressionSyntax inner &&
                inner.Expression is MemberAccessExpressionSyntax { Name: IdentifierNameSyntax id } &&
                id.Identifier.ValueText is "From" or "FromAsync")
            {
                var innerInfo = model.GetSymbolInfo(inner, ct);
                var innerMethod = innerInfo.Symbol as IMethodSymbol ??
                                  innerInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault(m =>
                                      m.OriginalDefinition.ContainingNamespace?.ToDisplayString() == "Giral" &&
                                      m.Name is "From" or "FromAsync");
                if (innerMethod is not null)
                {
                    var isImplicit = innerMethod.ContainingType.OriginalDefinition.MetadataName == "TargetBinding`2";
                    var tgtVal = ResolveTargetBindingValueType(inner, innerMethod, model, blueprintLookup, ct);
                    if (id.Identifier.ValueText == "From")
                    {
                        var srcVal = innerMethod.TypeArguments[isImplicit ? 0 : 1];
                        var builderDef = model.Compilation.GetTypeByMetadataName("Giral.BindingBuilder`2");
                        if (builderDef is not null && !ContainsUnresolvedType(srcVal) && !ContainsUnresolvedType(tgtVal))
                            return builderDef.Construct(srcVal, tgtVal);
                    }
                    else
                    {
                        ITypeSymbol srcVal;
                        ITypeSymbol resVal;
                        if (innerMethod.Parameters.Length == 1)
                        {
                            srcVal = model.Compilation.GetSpecialType(SpecialType.System_Boolean);
                            resVal = innerMethod.TypeArguments[0];
                        }
                        else
                        {
                            srcVal = innerMethod.TypeArguments[isImplicit ? 0 : 1];
                            resVal = innerMethod.TypeArguments[isImplicit ? 1 : 2];
                        }
                        var builderDef = model.Compilation.GetTypeByMetadataName("Giral.AsyncBindingBuilder`3");
                        if (builderDef is not null && !ContainsUnresolvedType(srcVal) && !ContainsUnresolvedType(resVal) && !ContainsUnresolvedType(tgtVal))
                            return builderDef.Construct(srcVal, resVal, tgtVal);
                    }
                }
            }
            current = unwrapped;
        }
        return validationInvocation.Expression is MemberAccessExpressionSyntax ma
            ? ResolveFluentBuilderType(ma.Expression, model, blueprintLookup, ct)
            : null;
    }

    private static INamedTypeSymbol ComputeTargetBindingReturnType(
        IMethodSymbol bindMethod,
        ITypeSymbol targetValType,
        Compilation compilation)
    {
        var containingMeta = bindMethod.ContainingType.OriginalDefinition.MetadataName;
        if (containingMeta is "View`2" or "BindingScope`1" or "ItemContext`1")
        {
            var vmType = bindMethod.ContainingType.TypeArguments[containingMeta == "View`2" ? 1 : 0];
            return compilation.GetTypeByMetadataName("Giral.TargetBinding`2")!.Construct(vmType, targetValType);
        }
        return compilation.GetTypeByMetadataName("Giral.TargetBinding`1")!.Construct(targetValType);
    }

    private static INamedTypeSymbol ConstructTargetBindingType(
        IMethodSymbol method,
        ITypeSymbol sourceType,
        ITypeSymbol targetValType,
        bool isImplicitSource,
        Compilation compilation)
    {
        if (isImplicitSource)
            return compilation.GetTypeByMetadataName("Giral.TargetBinding`2")!.Construct(sourceType, targetValType);
        return compilation.GetTypeByMetadataName("Giral.TargetBinding`1")!.Construct(targetValType);
    }

    private static bool ContainsUnresolvedType(ITypeSymbol type)
    {
        if (type.TypeKind is TypeKind.Error or TypeKind.TypeParameter)
            return true;
        if (type is IArrayTypeSymbol array)
            return ContainsUnresolvedType(array.ElementType);
        if (type is INamedTypeSymbol named)
        {
            foreach (var arg in named.TypeArguments)
            {
                if (ContainsUnresolvedType(arg))
                    return true;
            }
        }
        return false;
    }

    private static PropertyDefinitionInfo? FindPropertyDefinition(IPropertySymbol property, Compilation compilation)
    {
        var containingType = property.ContainingType;
        var expectedFieldName = property.Name + "PropertyDefinition";

        for (var current = containingType; current is not null; current = current.BaseType)
        {
            var field = current.GetMembers(expectedFieldName).OfType<IFieldSymbol>().FirstOrDefault(f => f.IsStatic);
            if (field?.Type is INamedTypeSymbol { Name: "Property", Arity: 2 } propType &&
                propType.ContainingNamespace?.ToDisplayString() == "GObject")
            {
                return new PropertyDefinitionInfo(current, expectedFieldName, propType.TypeArguments[0]);
            }
        }

        foreach (var iface in containingType.AllInterfaces)
        {
            var field = iface.GetMembers(expectedFieldName).OfType<IFieldSymbol>().FirstOrDefault(f => f.IsStatic);
            if (field?.Type is INamedTypeSymbol { Name: "Property", Arity: 2 } propType &&
                propType.ContainingNamespace?.ToDisplayString() == "GObject")
            {
                return new PropertyDefinitionInfo(iface, expectedFieldName, propType.TypeArguments[0]);
            }
        }

        var componentPropAttr = compilation.GetTypeByMetadataName("Giral.ComponentPropertyAttribute");
        if (componentPropAttr is not null &&
            property.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, componentPropAttr)))
        {
            return new PropertyDefinitionInfo(containingType, expectedFieldName, property.Type);
        }

        return null;
    }

    private static FluentChainInfo AnalyzeFluentChain(InvocationExpressionSyntax start, SemanticModel model, CancellationToken ct)
    {
        var twoWay = false;
        var oneWay = false;
        var oneTime = false;
        var oneWayToSource = false;
        var hasFrom = false;
        var endsCleanly = false;

        SyntaxNode current = start;
        while (current.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax outer } member &&
               ReferenceEquals(member.Expression, current))
        {
            var methodName = (model.GetSymbolInfo(outer, ct).Symbol as IMethodSymbol)?.Name ??
                             (outer.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText;
            switch (methodName)
            {
                case "TwoWay":
                    twoWay = true;
                    break;
                case "OneWay":
                    oneWay = true;
                    break;
                case "OneTime":
                    oneTime = true;
                    break;
                case "OneWayToSource":
                    oneWayToSource = true;
                    break;
                case "From":
                case "FromConstant":
                case "FromAsync":
                    hasFrom = true;
                    break;
            }
            current = outer;
        }

        if (current.Parent is ExpressionStatementSyntax ||
            (current is InvocationExpressionSyntax lastInv &&
             (((model.GetSymbolInfo(lastInv, ct).Symbol as IMethodSymbol)?.Name ??
               (lastInv.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText) == "Connect")))
        {
            endsCleanly = true;
        }

        return new FluentChainInfo(twoWay, oneWay, oneTime, oneWayToSource, hasFrom, endsCleanly);
    }

    private static bool IsMethodSignatureAccessible(IMethodSymbol method, Compilation compilation)
    {
        if (!IsAccessible(method.ContainingType, compilation))
            return false;
        if (!IsAccessible(method.ReturnType, compilation))
            return false;
        foreach (var typeArg in method.TypeArguments)
        {
            if (!IsAccessible(typeArg, compilation))
                return false;
        }
        foreach (var p in method.Parameters)
        {
            if (!IsAccessible(p.Type, compilation))
                return false;
        }
        return true;
    }

    private static bool IsAccessible(ITypeSymbol type, Compilation compilation)
    {
        if (type is IArrayTypeSymbol array)
            return IsAccessible(array.ElementType, compilation);
        if (type is IPointerTypeSymbol pointer)
            return IsAccessible(pointer.PointedAtType, compilation);
        if (type is ITypeParameterSymbol)
            return true;

        if (!compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
            return false;

        if (type is INamedTypeSymbol named)
        {
            if (named.ContainingType is not null && !IsAccessible(named.ContainingType, compilation))
                return false;
            foreach (var arg in named.TypeArguments)
            {
                if (!IsAccessible(arg, compilation))
                    return false;
            }
        }

        return true;
    }

    private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expr)
    {
        while (true)
        {
            if (expr is ParenthesizedExpressionSyntax paren)
                expr = paren.Expression;
            else if (expr is PostfixUnaryExpressionSyntax postfix &&
                     postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression))
                expr = postfix.Operand;
            else
                break;
        }
        return expr;
    }

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, true);
    private static string BoolLiteral(bool value) => value ? "true" : "false";
    private static string Escape(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None
            ? "@" + name
            : name;

    private const string SitePlaceholder = "__INDEX__";

    private static void EmitAll(SourceProductionContext context, ImmutableArray<SiteItem> items)
    {
        var anyCode = false;
        foreach (var item in items)
        {
            if (item.DiagnosticDescriptor is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    item.DiagnosticDescriptor,
                    item.DiagnosticLocation,
                    item.ErrorMessage));
            }
            else if (item.CodeText is not null)
            {
                anyCode = true;
            }
        }

        if (!anyCode)
            return;

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("namespace System.Runtime.CompilerServices");
        sb.AppendLine("{");
        sb.AppendLine("    [global::System.AttributeUsage(global::System.AttributeTargets.Method, AllowMultiple = true)]");
        sb.AppendLine("    file sealed class InterceptsLocationAttribute(int version, string data) : global::System.Attribute");
        sb.AppendLine("    {");
        sb.AppendLine("        public int Version { get; } = version;");
        sb.AppendLine("        public string Data { get; } = data;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("namespace Giral.Generated");
        sb.AppendLine("{");
        sb.AppendLine("    internal static class BindingInterceptors");
        sb.AppendLine("    {");

        var index = 0;
        foreach (var item in items)
        {
            if (item.CodeText is null)
                continue;
            sb.Append(item.CodeText.Replace(SitePlaceholder, index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            index++;
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        context.AddSource("Giral.Bindings.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private enum InvocationKind
    {
        None,
        BindTarget,
        ValidationTo,
        ValidatingTo,
        LoadingTo,
        ErrorTo,
        SourceSingle,
        SourceAsync,
        SourceMulti2,
        SourceMulti3,
        CollectionItemsSource,
        CollectionSelectedItem,
        CollectionSelectedItems,
        CollectionSelectedObservable,
        CollectionFilterArg,
        CollectionSortArg,
        MenuSourceSingle,
        ActionToggleSource,
        ColumnText,
        ObserveSource
    }

    private enum TargetFeedbackKind
    {
        None,
        ValidationTo,
        ValidatingTo,
        LoadingTo,
        ErrorTo
    }

    private readonly struct AsyncExecuteInfo
    {
        public AsyncExecuteInfo(ITypeSymbol resultType, bool hasCancellationToken, bool returnsTask)
        {
            ResultType = resultType;
            HasCancellationToken = hasCancellationToken;
            ReturnsTask = returnsTask;
        }

        public ITypeSymbol ResultType { get; }
        public bool HasCancellationToken { get; }
        public bool ReturnsTask { get; }
    }

    private readonly struct NativeSourcePropertyInfo
    {
        public NativeSourcePropertyInfo(INamedTypeSymbol ownerType, string fieldName, ITypeSymbol valueType, bool canRead, bool canWrite)
        {
            OwnerType = ownerType;
            FieldName = fieldName;
            ValueType = valueType;
            CanRead = canRead;
            CanWrite = canWrite;
        }

        public INamedTypeSymbol OwnerType { get; }
        public string FieldName { get; }
        public ITypeSymbol ValueType { get; }
        public bool CanRead { get; }
        public bool CanWrite { get; }
    }

    private readonly struct PropertyDefinitionInfo
    {
        public PropertyDefinitionInfo(INamedTypeSymbol ownerType, string fieldName, ITypeSymbol valueType)
        {
            OwnerType = ownerType;
            FieldName = fieldName;
            ValueType = valueType;
        }

        public INamedTypeSymbol OwnerType { get; }
        public string FieldName { get; }
        public ITypeSymbol ValueType { get; }
    }

    private readonly struct FluentChainInfo
    {
        public FluentChainInfo(
            bool explicitTwoWay,
            bool explicitOneWay,
            bool explicitOneTime,
            bool explicitOneWayToSource,
            bool hasFromInChain,
            bool endsAsStatementOrConnect)
        {
            ExplicitTwoWay = explicitTwoWay;
            ExplicitOneWay = explicitOneWay;
            ExplicitOneTime = explicitOneTime;
            ExplicitOneWayToSource = explicitOneWayToSource;
            HasFromInChain = hasFromInChain;
            EndsAsStatementOrConnect = endsAsStatementOrConnect;
        }

        public bool ExplicitTwoWay { get; }
        public bool ExplicitOneWay { get; }
        public bool ExplicitOneTime { get; }
        public bool ExplicitOneWayToSource { get; }
        public bool HasFromInChain { get; }
        public bool EndsAsStatementOrConnect { get; }

        public string ModeLabel => ExplicitTwoWay ? "TwoWay()" :
            ExplicitOneWayToSource ? "OneWayToSource()" :
            ExplicitOneTime ? "OneTime()" : "OneWay()";
    }

    private sealed class ChainStep
    {
        public ChainStep(IPropertySymbol property) => Property = property;
        public IPropertySymbol Property { get; }
    }

    private sealed class PropertyChain
    {
        public PropertyChain(List<ChainStep> steps) => Steps = steps;
        public List<ChainStep> Steps { get; }
    }

    private sealed class SourceAnalysis
    {
        public SourceAnalysis(
            bool IsSinglePath,
            bool IsSingleHop,
            bool IsWritablePath,
            string? NonWritableReason,
            bool RequiresConcreteTypes,
            ITypeSymbol? InaccessibleType,
            bool ObserveWholeRoot,
            List<PropertyChain> Chains,
            NativeSourcePropertyInfo? NativeProperty)
        {
            this.IsSinglePath = IsSinglePath;
            this.IsSingleHop = IsSingleHop;
            this.IsWritablePath = IsWritablePath;
            this.NonWritableReason = NonWritableReason;
            this.RequiresConcreteTypes = RequiresConcreteTypes;
            this.InaccessibleType = InaccessibleType;
            this.ObserveWholeRoot = ObserveWholeRoot;
            this.Chains = Chains;
            this.NativeProperty = NativeProperty;
        }

        public bool IsSinglePath { get; }
        public bool IsSingleHop { get; }
        public bool IsWritablePath { get; }
        public string? NonWritableReason { get; }
        public bool RequiresConcreteTypes { get; }
        public ITypeSymbol? InaccessibleType { get; }
        public bool ObserveWholeRoot { get; }
        public List<PropertyChain> Chains { get; }
        public NativeSourcePropertyInfo? NativeProperty { get; }
    }

    private sealed class SiteItem
    {
        private SiteItem(string? codeText, DiagnosticDescriptor? descriptor, Location? location, string? errorMessage)
        {
            CodeText = codeText;
            DiagnosticDescriptor = descriptor;
            DiagnosticLocation = location;
            ErrorMessage = errorMessage;
        }

        public string? CodeText { get; }
        public DiagnosticDescriptor? DiagnosticDescriptor { get; }
        public Location? DiagnosticLocation { get; }
        public string? ErrorMessage { get; }

        public static SiteItem Code(string codeText) => new(codeText, null, null, null);
        public static SiteItem Error(DiagnosticDescriptor descriptor, Location location, string message) =>
            new(null, descriptor, location, message);
    }
}
