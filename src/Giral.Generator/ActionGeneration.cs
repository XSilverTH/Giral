using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Giral.Generator;

internal static class ActionGeneration
{
    private const string ActionAttrName = "Giral.ActionAttribute";
    private const string ActionIgnoreAttrName = "Giral.ActionIgnoreAttribute";
    private const string ShortcutAttrName = "Giral.ShortcutAttribute";
    private const string RelayCommandAttrName = "CommunityToolkit.Mvvm.Input.RelayCommandAttribute";

    private static readonly DiagnosticDescriptor InvalidAction = new(
        "GIRAL040", "Invalid action declaration", "{0}", "Giral", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor DuplicateAction = new(
        "GIRAL041", "Duplicate action registration", "{0}", "Giral", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor InvalidShortcut = new(
        "GIRAL042", "Invalid shortcut declaration", "{0}", "Giral", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor UnsupportedActionParameter = new(
        "GIRAL043", "Unsupported native action parameter", "{0}", "Giral", DiagnosticSeverity.Error, true);

    internal sealed class Plan
    {
        public List<(string FieldName, string Id, string TypeName)> ExtraFields { get; } = [];
        public List<string> ViewBindings { get; } = [];
        public List<string> ViewModelBindings { get; } = [];
        public List<string> ItemViewBindings { get; } = [];
        public List<string> ViewShortcuts { get; } = [];
        public List<string> ActivationShortcuts { get; } = [];
        public List<string> CatalogRegistrations { get; } = [];
    }

    private sealed class BlueprintActionRef
    {
        public BlueprintActionRef(string? objectId, string? objectType, string prefix, string name, string? targetText)
        {
            ObjectId = objectId;
            ObjectType = objectType;
            Prefix = prefix;
            Name = name;
            TargetText = targetText;
        }
        public string? ObjectId { get; }
        public string? ObjectType { get; }
        public string Prefix { get; }
        public string Name { get; }
        public string? TargetText { get; }
    }

    private readonly struct RegisteredActionKey : IEquatable<RegisteredActionKey>
    {
        public RegisteredActionKey(string prefix, string name)
        {
            Prefix = prefix;
            Name = name;
        }
        public string Prefix { get; }
        public string Name { get; }
        public bool Equals(RegisteredActionKey other) =>
            string.Equals(Prefix, other.Prefix, StringComparison.Ordinal) &&
            string.Equals(Name, other.Name, StringComparison.Ordinal);
        public override bool Equals(object? obj) => obj is RegisteredActionKey other && Equals(other);
        public override int GetHashCode() => unchecked((Prefix.GetHashCode() * 397) ^ Name.GetHashCode());
    }

    public static bool TryCreate(
        SourceProductionContext context,
        INamedTypeSymbol view,
        Compilation compilation,
        NativeTypeCatalog nativeCatalog,
        XElement root,
        bool isWindow,
        ITypeSymbol? viewModelType,
        List<(string Id, string Name, string TypeFullName, ITypeSymbol? Type, NativeTypeEntry? NativeEntry)> members,
        out Plan plan)
    {
        plan = new Plan();
        var success = true;
        var defaultPrefix = isWindow ? "win" : "view";
        var refs = CollectBlueprintActionRefs(root, compilation, nativeCatalog);
        var registered = new Dictionary<RegisteredActionKey, (bool IsViewModel, string? ParamExpr)>();
        var existingMemberIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in members)
            existingMemberIds[member.Id] = "this._giral_" + member.Name;

        var viewShortcutKeys = new HashSet<string>(StringComparer.Ordinal);
        var activeShortcutKeys = new HashSet<string>(StringComparer.Ordinal);

        // Scan View members
        if (!ScanType(
                context,
                compilation,
                view,
                view,
                isViewModel: false,
                isWindow,
                defaultPrefix,
                refs,
                registered,
                plan,
                viewShortcutKeys,
                activeShortcutKeys))
        {
            success = false;
        }

        // Scan ViewModel members if View<TRoot, TViewModel>
        if (viewModelType is INamedTypeSymbol vmNamed)
        {
            if (!ScanType(
                    context,
                    compilation,
                    view,
                    vmNamed,
                    isViewModel: true,
                    isWindow,
                    defaultPrefix,
                    refs,
                    registered,
                    plan,
                    viewShortcutKeys,
                    activeShortcutKeys))
            {
                success = false;
            }
        }

        // Scan class-level [Shortcut] attributes on the view
        foreach (var attr in view.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != ShortcutAttrName)
                continue;
            if (!TryEmitClassShortcut(context, view, attr, plan, viewShortcutKeys, activeShortcutKeys))
                success = false;
        }

        // Wire automatic target sensitivity for Blueprint Gtk.Actionable widgets with action-target
        var extraIndex = 0;
        foreach (var actionRef in refs)
        {
            if (string.IsNullOrEmpty(actionRef.ObjectId) || string.IsNullOrEmpty(actionRef.TargetText))
                continue;
            if (!registered.TryGetValue(new RegisteredActionKey(actionRef.Prefix, actionRef.Name), out var reg))
                continue;
            if (reg.ParamExpr is null)
                continue;

            string widgetExpr;
            if (existingMemberIds.TryGetValue(actionRef.ObjectId!, out var memberExpr))
            {
                widgetExpr = memberExpr;
            }
            else
            {
                var fieldName = "_giral_actionable_" + (extraIndex++).ToString(CultureInfo.InvariantCulture);
                var typeName = actionRef.ObjectType ?? "global::Gtk.Widget";
                plan.ExtraFields.Add((fieldName, actionRef.ObjectId!, typeName));
                widgetExpr = "this." + fieldName;
            }

            var prefixLit = Literal(actionRef.Prefix);
            var nameLit = Literal(actionRef.Name);
            if (reg.IsViewModel)
            {
                plan.ViewModelBindings.Add(
                    $"ActionsFor({prefixLit}).BindActionableSensitivity({widgetExpr}, {nameLit}, BindingLifetime);");
            }
            else
            {
                plan.ViewBindings.Add(
                    $"ActionsFor({prefixLit}).BindActionableSensitivity({widgetExpr}, {nameLit}, Lifetime);");
            }
        }

        return success;
    }

    private static bool ScanType(
        SourceProductionContext context,
        Compilation compilation,
        INamedTypeSymbol view,
        INamedTypeSymbol owner,
        bool isViewModel,
        bool isWindow,
        string defaultPrefix,
        List<BlueprintActionRef> refs,
        Dictionary<RegisteredActionKey, (bool IsViewModel, string? ParamExpr)> registered,
        Plan plan,
        HashSet<string> viewShortcutKeys,
        HashSet<string> activeShortcutKeys)
    {
        var success = true;
        var ownerExpr = isViewModel ? "vm" : "this";
        var inpcSymbol = compilation.GetTypeByMetadataName("System.ComponentModel.INotifyPropertyChanged");
        var isInpc = inpcSymbol is not null && owner.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, inpcSymbol));
        var claimedCommandProps = new HashSet<string>(StringComparer.Ordinal);
        var iCommandSymbol = compilation.GetTypeByMetadataName("System.Windows.Input.ICommand");
        var taskSymbol = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
        var valueTaskSymbol = compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask");
        var ctSymbol = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");

        var members = GetAllHierarchyMembers(owner);

        // 1. Scan [RelayCommand] methods (without relying on CommunityToolkit.Mvvm generator output!)
        foreach (var method in members.OfType<IMethodSymbol>())
        {
            if (method.IsStatic || method.MethodKind != MethodKind.Ordinary)
                continue;
            var relayAttr = method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == RelayCommandAttrName);
            if (relayAttr is null)
                continue;
            if (HasIgnoreAttribute(method))
                continue;

            var actionAttr = method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ActionAttrName);
            var isAsyncTask = IsTaskOrGenericTask(method.ReturnType, taskSymbol);
            var baseName = isAsyncTask && method.Name.EndsWith("Async", StringComparison.Ordinal) && method.Name.Length > 5
                ? method.Name.Substring(0, method.Name.Length - 5)
                : method.Name;
            var cmdPropName = baseName + "Command";
            claimedCommandProps.Add(cmdPropName);

            var includeCancel = GetNamedBool(relayAttr, "IncludeCancelCommand") == true;
            if (includeCancel)
                claimedCommandProps.Add(baseName + "CancelCommand");

            var (prefix, actionName, nameValid) = ResolvePrefixAndName(
                GetActionNameArg(actionAttr),
                baseName,
                defaultPrefix,
                isWindow,
                refs);
            if (!nameValid)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(method, view),
                    $"Action name '{actionName}' on '{owner.Name}.{method.Name}' is not a valid Gio action name."));
                success = false;
                continue;
            }

            if (isViewModel && owner.ContainingAssembly is not null &&
                !SymbolEqualityComparer.Default.Equals(owner.ContainingAssembly, compilation.Assembly) &&
                !IsPubliclyAccessibleType(owner, compilation))
            {
                continue;
            }

            // Inspect parameters (excluding trailing CancellationToken)
            var parameters = method.Parameters;
            var hasCt = ctSymbol is not null && parameters.Length > 0 &&
                        SymbolEqualityComparer.Default.Equals(parameters[parameters.Length - 1].Type, ctSymbol);
            var payloadCount = parameters.Length - (hasCt ? 1 : 0);
            if (payloadCount > 1)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(method, view),
                    $"[RelayCommand] method '{owner.Name}.{method.Name}' has more than one command parameter."));
                success = false;
                continue;
            }

            string? paramExpr = null;
            string? paramTypeFull = null;
            if (payloadCount == 1)
            {
                var pType = parameters[0].Type;
                if (!TryMapActionParameter(pType, compilation, out paramExpr, out paramTypeFull))
                {
                    if (refs.Any(r => r.Prefix == prefix && r.Name == actionName))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(UnsupportedActionParameter, GetLocation(method, view),
                            $"Action '{prefix}.{actionName}' uses parameter type '{pType.ToDisplayString()}', which is not convertible to a native GVariant."));
                        success = false;
                    }
                    continue;
                }
            }

            if (!TryClaimAction(context, GetLocation(method, view), registered, prefix, actionName, isViewModel, paramExpr))
            {
                success = false;
                continue;
            }

            var globalCanExpr = ResolveBoolMemberExpr(context, view, owner, ownerExpr, GetNamedString(actionAttr, "GlobalCanExecute"), GetLocation(method, view), ref success);
            var routeLifetimeExpr = (isViewModel || prefix == "item") ? "BindingLifetime" : "Lifetime";
            var actionScopeExpr = GetScopeExpr(prefix, defaultPrefix);

            string registration;
            if (isAsyncTask)
            {
                if (paramExpr is not null)
                {
                    registration =
                        $"{actionScopeExpr}.AddExternalAsyncCommand<{paramTypeFull}>({Literal(actionName)}, {paramExpr}, {ownerExpr}.{Escape(cmdPropName)}, " +
                        $"arg => {ownerExpr}.{Escape(cmdPropName)}.ExecuteAsync(arg), () => {ownerExpr}.{Escape(cmdPropName)}.Cancel(), {globalCanExpr ?? "null"}, {routeLifetimeExpr});";
                }
                else
                {
                    registration =
                        $"{actionScopeExpr}.AddExternalAsyncCommand({Literal(actionName)}, {ownerExpr}.{Escape(cmdPropName)}, " +
                        $"() => {ownerExpr}.{Escape(cmdPropName)}.ExecuteAsync(null), () => {ownerExpr}.{Escape(cmdPropName)}.Cancel(), {routeLifetimeExpr});";
                }
            }
            else
            {
                if (paramExpr is not null)
                {
                    registration =
                        $"{actionScopeExpr}.Add({Literal(actionName)}, {paramExpr}, {ownerExpr}.{Escape(cmdPropName)}, {globalCanExpr ?? "null"}, {routeLifetimeExpr});";
                }
                else
                {
                    registration =
                        $"{actionScopeExpr}.Add({Literal(actionName)}, {ownerExpr}.{Escape(cmdPropName)}, {routeLifetimeExpr});";
                }
            }

            AddRegistration(plan, isViewModel, prefix, registration);

            if (isAsyncTask && includeCancel)
            {
                var cancelName = actionName + "-cancel";
                if (TryClaimAction(context, GetLocation(method, view), registered, prefix, cancelName, isViewModel, null))
                {
                    AddRegistration(plan, isViewModel, prefix,
                        $"{actionScopeExpr}.Add({Literal(cancelName)}, {ownerExpr}.{Escape(baseName + "CancelCommand")}, {routeLifetimeExpr});");
                }
            }

            // Optional shortcut on [Action(Shortcut = ...)] or [Shortcut(...)]
            if (!TryEmitMemberShortcuts(context, view, method, prefix, actionName, paramExpr is not null, plan, viewShortcutKeys, activeShortcutKeys))
                success = false;
        }

        // 2. Scan [Action] methods (non-RelayCommand)
        foreach (var method in members.OfType<IMethodSymbol>())
        {
            if (method.IsStatic || method.MethodKind != MethodKind.Ordinary)
                continue;
            if (method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == RelayCommandAttrName))
                continue;
            var actionAttr = method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ActionAttrName);
            if (actionAttr is null || HasIgnoreAttribute(method))
                continue;

            if (isViewModel && !IsAccessibleFromView(method, owner, view, compilation))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(method, view),
                    $"[Action] method '{owner.Name}.{method.Name}' is not accessible from view '{view.Name}'. Make it public or internal."));
                success = false;
                continue;
            }
            if (method.IsGenericMethod || method.ReturnsByRef || method.ReturnsByRefReadonly || method.Parameters.Any(p => p.RefKind != RefKind.None))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(method, view),
                    $"[Action] method '{owner.Name}.{method.Name}' cannot be generic or use ref/out parameters."));
                success = false;
                continue;
            }

            var isTask = taskSymbol is not null && SymbolEqualityComparer.Default.Equals(method.ReturnType, taskSymbol);
            var isValueTask = valueTaskSymbol is not null && SymbolEqualityComparer.Default.Equals(method.ReturnType, valueTaskSymbol);
            var isAsync = isTask || isValueTask;
            if (!method.ReturnsVoid && !isAsync)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(method, view),
                    $"[Action] method '{owner.Name}.{method.Name}' must return void, Task, or ValueTask."));
                success = false;
                continue;
            }

            var baseName = isAsync && method.Name.EndsWith("Async", StringComparison.Ordinal) && method.Name.Length > 5
                ? method.Name.Substring(0, method.Name.Length - 5)
                : method.Name;

            var (prefix, actionName, nameValid) = ResolvePrefixAndName(
                GetActionNameArg(actionAttr),
                baseName,
                defaultPrefix,
                isWindow,
                refs);
            if (!nameValid)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(method, view),
                    $"Action name '{actionName}' on '{owner.Name}.{method.Name}' is not a valid Gio action name."));
                success = false;
                continue;
            }

            var parameters = method.Parameters;
            var hasCt = ctSymbol is not null && parameters.Length > 0 &&
                        SymbolEqualityComparer.Default.Equals(parameters[parameters.Length - 1].Type, ctSymbol);
            var payloadCount = parameters.Length - (hasCt ? 1 : 0);
            if (payloadCount > 1)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(method, view),
                    $"[Action] method '{owner.Name}.{method.Name}' accepts at most one payload parameter (plus optional CancellationToken)."));
                success = false;
                continue;
            }

            var isToggle = GetNamedBool(actionAttr, "IsToggle") == true;
            if (isToggle && (isAsync || payloadCount > 1 || (payloadCount == 1 && parameters[0].Type.SpecialType != SpecialType.System_Boolean)))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(method, view),
                    $"[Action(IsToggle = true)] on '{owner.Name}.{method.Name}' must be synchronous and take zero parameters or a single bool parameter."));
                success = false;
                continue;
            }

            string? paramExpr = null;
            string? paramTypeFull = null;
            if (payloadCount == 1 && !isToggle)
            {
                var pType = parameters[0].Type;
                if (!TryMapActionParameter(pType, compilation, out paramExpr, out paramTypeFull))
                {
                    context.ReportDiagnostic(Diagnostic.Create(UnsupportedActionParameter, GetLocation(method, view),
                        $"[Action] method '{owner.Name}.{method.Name}' parameter type '{pType.ToDisplayString()}' cannot be converted to a native GVariant."));
                    success = false;
                    continue;
                }
            }

            if (!TryClaimAction(context, GetLocation(method, view), registered, prefix, actionName, isViewModel, paramExpr))
            {
                success = false;
                continue;
            }

            var canExecName = GetNamedString(actionAttr, "CanExecute");
            var globalCanName = GetNamedString(actionAttr, "GlobalCanExecute");
            var canExecNotifyProp = (string?)null;
            string? canExecExpr;
            if (payloadCount == 1 && !isToggle)
                canExecExpr = ResolveTypedBoolMemberExpr(context, view, owner, ownerExpr, canExecName, parameters[0].Type, GetLocation(method, view), ref success);
            else
            {
                canExecExpr = ResolveBoolMemberExpr(context, view, owner, ownerExpr, canExecName, GetLocation(method, view), ref success, out canExecNotifyProp);
            }

            var globalCanExpr = ResolveBoolMemberExpr(context, view, owner, ownerExpr, globalCanName, GetLocation(method, view), ref success, out var globalNotifyProp);
            var routeLifetimeExpr = (isViewModel || prefix == "item") ? "BindingLifetime" : "Lifetime";
            var actionScopeExpr = GetScopeExpr(prefix, defaultPrefix);

            if (isToggle)
            {
                var statePropName = GetNamedString(actionAttr, "State");
                if (!string.IsNullOrEmpty(statePropName))
                {
                    var stateProp = FindProperty(owner, statePropName!);
                    if (stateProp is null || stateProp.Type.SpecialType != SpecialType.System_Boolean ||
                        !IsAccessibleFromView(stateProp, owner, view, compilation))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(method, view),
                            $"State property '{statePropName}' on '{owner.Name}' was not found or is not an accessible bool property."));
                        success = false;
                        continue;
                    }
                    var call = payloadCount == 1
                        ? $"{ownerExpr}.{Escape(method.Name)}(next)"
                        : $"{ownerExpr}.{Escape(method.Name)}()";
                    AddRegistration(plan, isViewModel, prefix,
                        $"{actionScopeExpr}.AddToggle({Literal(actionName)}, {ownerExpr}.{Escape(stateProp.Name)}, next => {call}, {canExecExpr ?? "null"}, {routeLifetimeExpr});");
                }
                else
                {
                    var call = payloadCount == 1
                        ? $"{ownerExpr}.{Escape(method.Name)}(next)"
                        : $"{ownerExpr}.{Escape(method.Name)}()";
                    AddRegistration(plan, isViewModel, prefix,
                        $"{actionScopeExpr}.AddToggle({Literal(actionName)}, false, next => {call}, {canExecExpr ?? "null"}, {routeLifetimeExpr});");
                }
            }
            else if (isAsync)
            {
                var policyInt = GetNamedInt(actionAttr, "Policy") ?? 1; // OperationPolicy.Exclusive == 1
                var policyExpr = $"(global::Giral.OperationPolicy){policyInt.ToString(CultureInfo.InvariantCulture)}";
                var disableWhileRunning = GetNamedBool(actionAttr, "DisableWhileRunning") ?? true;
                var disableLit = disableWhileRunning ? "true" : "false";

                if (paramExpr is not null)
                {
                    var invoke = hasCt
                        ? $"{ownerExpr}.{Escape(method.Name)}(arg, ct)"
                        : $"{ownerExpr}.{Escape(method.Name)}(arg)";
                    var lambda = isValueTask ? $"(arg, ct) => {invoke}" : $"(arg, ct) => new global::System.Threading.Tasks.ValueTask({invoke})";
                    AddRegistration(plan, isViewModel, prefix,
                        $"{actionScopeExpr}.AddAsync({Literal(actionName)}, {paramExpr}, {lambda}, {policyExpr}, {canExecExpr ?? "null"}, {globalCanExpr ?? "null"}, {disableLit}, {routeLifetimeExpr});");
                }
                else
                {
                    var invoke = hasCt
                        ? $"{ownerExpr}.{Escape(method.Name)}(ct)"
                        : $"{ownerExpr}.{Escape(method.Name)}()";
                    var lambda = isValueTask ? $"ct => {invoke}" : $"ct => new global::System.Threading.Tasks.ValueTask({invoke})";
                    AddRegistration(plan, isViewModel, prefix,
                        $"{actionScopeExpr}.AddAsync({Literal(actionName)}, {lambda}, {policyExpr}, {canExecExpr ?? "null"}, {disableLit}, {routeLifetimeExpr});");
                }
            }
            else
            {
                if (paramExpr is not null)
                {
                    AddRegistration(plan, isViewModel, prefix,
                        $"{actionScopeExpr}.Add({Literal(actionName)}, {paramExpr}, ({paramTypeFull} arg) => {ownerExpr}.{Escape(method.Name)}(arg), {canExecExpr ?? "null"}, {globalCanExpr ?? "null"}, {routeLifetimeExpr});");
                }
                else
                {
                    AddRegistration(plan, isViewModel, prefix,
                        $"{actionScopeExpr}.Add({Literal(actionName)}, () => {ownerExpr}.{Escape(method.Name)}(), {canExecExpr ?? "null"}, {routeLifetimeExpr});");
                }
            }

            if (isInpc && (canExecNotifyProp is not null || globalNotifyProp is not null))
            {
                var watchedProps = new List<string>();
                if (canExecNotifyProp is not null) watchedProps.Add(canExecNotifyProp);
                if (globalNotifyProp is not null && globalNotifyProp != canExecNotifyProp) watchedProps.Add(globalNotifyProp);
                EmitPropertyRefreshListener(plan, isViewModel, prefix, ownerExpr, actionScopeExpr, actionName, watchedProps, routeLifetimeExpr);
            }

            if (!TryEmitMemberShortcuts(context, view, method, prefix, actionName, paramExpr is not null, plan, viewShortcutKeys, activeShortcutKeys))
                success = false;
        }

        // 3. Scan properties: [Action(IsToggle/State)] bool/stateful properties & ICommand properties
        foreach (var prop in members.OfType<IPropertySymbol>())
        {
            if (prop.IsStatic || prop.IsIndexer || claimedCommandProps.Contains(prop.Name))
                continue;
            if (HasIgnoreAttribute(prop))
                continue;

            var actionAttr = prop.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ActionAttrName);
            var isCommandProp = iCommandSymbol is not null && ImplementsInterface(prop.Type, iCommandSymbol);

            if (!isCommandProp)
            {
                if (actionAttr is null)
                    continue;

                // Stateful toggle property e.g. [Action(IsToggle = true)] public bool ShowGrid { get; set; }
                var isToggle = GetNamedBool(actionAttr, "IsToggle") == true || prop.Type.SpecialType == SpecialType.System_Boolean;
                if (!IsAccessibleFromView(prop, owner, view, compilation) || prop.GetMethod is null || prop.SetMethod is null ||
                    !IsAccessibleMethodFromView(prop.SetMethod, owner, view, compilation))
                {
                    context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(prop, view),
                        $"[Action] state property '{owner.Name}.{prop.Name}' must have accessible getter and setter."));
                    success = false;
                    continue;
                }

                var (prefix, actionName, nameValid) = ResolvePrefixAndName(GetActionNameArg(actionAttr), prop.Name, defaultPrefix, isWindow, refs);
                if (!nameValid)
                {
                    context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(prop, view),
                        $"Action name '{actionName}' on '{owner.Name}.{prop.Name}' is not a valid Gio action name."));
                    success = false;
                    continue;
                }

                var canExecExpr = ResolveBoolMemberExpr(context, view, owner, ownerExpr, GetNamedString(actionAttr, "CanExecute"), GetLocation(prop, view), ref success);
                var routeLifetimeExpr = (isViewModel || prefix == "item") ? "BindingLifetime" : "Lifetime";
                var actionScopeExpr = GetScopeExpr(prefix, defaultPrefix);

                if (prop.Type.SpecialType == SpecialType.System_Boolean && isToggle)
                {
                    if (!TryClaimAction(context, GetLocation(prop, view), registered, prefix, actionName, isViewModel, null))
                    {
                        success = false;
                        continue;
                    }
                    var endpointExpr = isInpc
                        ? $"global::Giral.BindingEndpoint<bool>.ForProperty({ownerExpr}, static s => s.{Escape(prop.Name)}, static (s, v) => s.{Escape(prop.Name)} = v, {Literal(prop.Name)})"
                        : $"new global::Giral.BindingEndpoint<bool>(() => {ownerExpr}.{Escape(prop.Name)}, v => {ownerExpr}.{Escape(prop.Name)} = v)";
                    AddRegistration(plan, isViewModel, prefix,
                        $"{actionScopeExpr}.AddToggle({Literal(actionName)}, {endpointExpr}, {canExecExpr ?? "null"}, {routeLifetimeExpr});");
                }
                else
                {
                    if (!TryMapActionParameter(prop.Type, compilation, out var stateParamExpr, out var stateTypeFull))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(UnsupportedActionParameter, GetLocation(prop, view),
                            $"[Action] property '{owner.Name}.{prop.Name}' of type '{prop.Type.ToDisplayString()}' is not supported as a native state type."));
                        success = false;
                        continue;
                    }
                    if (!TryClaimAction(context, GetLocation(prop, view), registered, prefix, actionName, isViewModel, stateParamExpr))
                    {
                        success = false;
                        continue;
                    }
                    var endpointExpr = isInpc
                        ? $"global::Giral.BindingEndpoint<{stateTypeFull}>.ForProperty({ownerExpr}, static s => s.{Escape(prop.Name)}, static (s, v) => s.{Escape(prop.Name)} = v, {Literal(prop.Name)})"
                        : $"new global::Giral.BindingEndpoint<{stateTypeFull}>(() => {ownerExpr}.{Escape(prop.Name)}, v => {ownerExpr}.{Escape(prop.Name)} = v)";
                    AddRegistration(plan, isViewModel, prefix,
                        $"{actionScopeExpr}.AddStateful({Literal(actionName)}, {stateParamExpr}, {endpointExpr}, null, {canExecExpr ?? "null"}, {routeLifetimeExpr});");
                }

                if (!TryEmitMemberShortcuts(context, view, prop, prefix, actionName, hasParam: prop.Type.SpecialType != SpecialType.System_Boolean, plan, viewShortcutKeys, activeShortcutKeys))
                    success = false;
                continue;
            }

            // Ordinary ICommand property
            if (!IsAccessibleFromView(prop, owner, view, compilation) || prop.GetMethod is null)
            {
                if (actionAttr is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(prop, view),
                        $"[Action] property '{owner.Name}.{prop.Name}' is not accessible from view '{view.Name}'."));
                    success = false;
                }
                continue;
            }

            var cmdBaseName = prop.Name.EndsWith("Command", StringComparison.Ordinal) && prop.Name.Length > 7
                ? prop.Name.Substring(0, prop.Name.Length - 7)
                : prop.Name;
            var (cmdPrefix, cmdActionName, cmdNameValid) = ResolvePrefixAndName(GetActionNameArg(actionAttr), cmdBaseName, defaultPrefix, isWindow, refs);
            if (!cmdNameValid)
            {
                if (actionAttr is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(InvalidAction, GetLocation(prop, view),
                        $"Action name '{cmdActionName}' on '{owner.Name}.{prop.Name}' is not a valid Gio action name."));
                    success = false;
                }
                continue;
            }

            // Resolve parameter type for ICommand property
            ITypeSymbol? explicitParamType = GetNamedType(actionAttr, "ParameterType");
            ITypeSymbol? inferredGenericParam = TryGetCommandGenericParameter(prop.Type);
            ITypeSymbol? paramClrType = explicitParamType ?? inferredGenericParam;

            string? cmdParamExpr = null;
            string? cmdParamTypeFull = null;
            if (paramClrType is not null)
            {
                if (!TryMapActionParameter(paramClrType, compilation, out cmdParamExpr, out cmdParamTypeFull))
                {
                    if (actionAttr is not null || refs.Any(r => r.Prefix == cmdPrefix && r.Name == cmdActionName))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(UnsupportedActionParameter, GetLocation(prop, view),
                            $"Command '{owner.Name}.{prop.Name}' uses parameter type '{paramClrType.ToDisplayString()}', which is not convertible to a native GVariant."));
                        success = false;
                    }
                    continue;
                }
            }
            else
            {
                // Check if Blueprint provides an unambiguous target type hint for non-generic ICommand
                cmdParamExpr = InferBlueprintParameterExpr(refs, cmdPrefix, cmdActionName);
            }

            if (!TryClaimAction(context, GetLocation(prop, view), registered, cmdPrefix, cmdActionName, isViewModel, cmdParamExpr))
            {
                success = false;
                continue;
            }

            var cmdGlobalCanExpr = ResolveBoolMemberExpr(context, view, owner, ownerExpr, GetNamedString(actionAttr, "GlobalCanExecute"), GetLocation(prop, view), ref success);
            var cmdLifetimeExpr = (isViewModel || cmdPrefix == "item") ? "BindingLifetime" : "Lifetime";
            var cmdScopeExpr = GetScopeExpr(cmdPrefix, defaultPrefix);
            var isReplaceable = isInpc && prop.SetMethod is not null && !prop.SetMethod.IsInitOnly &&
                                IsAccessibleMethodFromView(prop.SetMethod, owner, view, compilation);

            if (isReplaceable)
            {
                var endpoint = $"global::Giral.BindingEndpoint<global::System.Windows.Input.ICommand?>.ForProperty({ownerExpr}, static s => s.{Escape(prop.Name)}, null, {Literal(prop.Name)})";
                if (cmdParamExpr is not null)
                {
                    AddRegistration(plan, isViewModel, cmdPrefix,
                        $"{cmdScopeExpr}.AddCommand({Literal(cmdActionName)}, {cmdParamExpr}, {endpoint}, {cmdGlobalCanExpr ?? "null"}, {cmdLifetimeExpr});");
                }
                else
                {
                    AddRegistration(plan, isViewModel, cmdPrefix,
                        $"{cmdScopeExpr}.AddCommand({Literal(cmdActionName)}, {endpoint}, {cmdLifetimeExpr});");
                }
            }
            else
            {
                if (cmdParamExpr is not null)
                {
                    AddRegistration(plan, isViewModel, cmdPrefix,
                        $"if ({ownerExpr}.{Escape(prop.Name)} is {{ }} _cmd_{Escape(prop.Name)}) {cmdScopeExpr}.Add({Literal(cmdActionName)}, {cmdParamExpr}, _cmd_{Escape(prop.Name)}, {cmdGlobalCanExpr ?? "null"}, {cmdLifetimeExpr});");
                }
                else
                {
                    AddRegistration(plan, isViewModel, cmdPrefix,
                        $"if ({ownerExpr}.{Escape(prop.Name)} is {{ }} _cmd_{Escape(prop.Name)}) {cmdScopeExpr}.Add({Literal(cmdActionName)}, _cmd_{Escape(prop.Name)}, {cmdLifetimeExpr});");
                }
            }

            if (!TryEmitMemberShortcuts(context, view, prop, cmdPrefix, cmdActionName, cmdParamExpr is not null, plan, viewShortcutKeys, activeShortcutKeys))
                success = false;
        }

        return success;
    }

    private static bool TryEmitMemberShortcuts(
        SourceProductionContext context,
        INamedTypeSymbol view,
        ISymbol member,
        string prefix,
        string actionName,
        bool hasParam,
        Plan plan,
        HashSet<string> viewShortcutKeys,
        HashSet<string> activeShortcutKeys)
    {
        var success = true;
        var detailed = $"{prefix}.{actionName}";

        var actionAttr = member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ActionAttrName);
        var actionShortcut = GetNamedString(actionAttr, "Shortcut");
        var actionTitle = GetNamedString(actionAttr, "Title");
        var actionDesc = GetNamedString(actionAttr, "Description");
        var actionCat = GetNamedString(actionAttr, "Category");
        var actionCatOrder = GetNamedInt(actionAttr, "CategoryOrder") ?? 0;
        var actionOrder = GetNamedInt(actionAttr, "Order") ?? 0;
        var actionShortcutId = GetNamedString(actionAttr, "ShortcutId");
        var actionRemappable = GetNamedBool(actionAttr, "Remappable") ?? true;
        var actionVisible = GetNamedBool(actionAttr, "VisibleInOverview") ?? true;
        var actionContextGroup = GetNamedString(actionAttr, "ContextGroup");
        var actionActiveOnly = GetNamedBool(actionAttr, "ActiveOnly") == true;
        var actionAllowWhenEditing = GetNamedBool(actionAttr, "AllowWhenEditing") == true;
        var actionAllowBareKeys = GetNamedBool(actionAttr, "AllowBareKeys") == true;
        var actionEditingPolicyInt = actionAllowWhenEditing ? 2 : (GetNamedInt(actionAttr, "EditingPolicy") ?? 0);
        var actionPhaseInt = GetNamedInt(actionAttr, "PropagationPhase") ?? 2; // Bubble = 2

        if (actionShortcut is { Length: > 0 } trigger)
        {
            var key = string.IsNullOrWhiteSpace(actionShortcutId) ? detailed : actionShortcutId!.Trim();
            var scopeInt = actionActiveOnly ? 1 : 0; // Managed = 1, Local = 0
            var metaExpr = BuildMetadataExpr(
                key, actionTitle, actionDesc, actionCat, actionCatOrder, actionOrder,
                trigger, actionRemappable, actionVisible, actionAllowBareKeys,
                actionEditingPolicyInt, scopeInt, actionPhaseInt, actionActiveOnly, actionContextGroup);
            if (!TryAddShortcut(context, view, GetLocation(member, view), trigger, detailed, key, actionActiveOnly, actionAllowBareKeys, actionEditingPolicyInt, scopeInt, actionPhaseInt, metaExpr, plan, viewShortcutKeys, activeShortcutKeys))
                success = false;
        }
        else if (actionAttr is not null && (actionTitle is not null || actionDesc is not null || actionCat is not null || actionShortcutId is not null || !actionVisible || !actionRemappable || actionContextGroup is not null))
        {
            var key = string.IsNullOrWhiteSpace(actionShortcutId) ? detailed : actionShortcutId!.Trim();
            var scopeInt = actionActiveOnly ? 1 : 0;
            var metaExpr = BuildMetadataExpr(
                key, actionTitle, actionDesc, actionCat, actionCatOrder, actionOrder,
                defaultShortcut: null, actionRemappable, actionVisible, actionAllowBareKeys,
                actionEditingPolicyInt, scopeInt, actionPhaseInt, actionActiveOnly, actionContextGroup);
            EmitCatalogRegistration(plan, view, detailed, prefix, actionActiveOnly, metaExpr);
        }

        foreach (var attr in member.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == ShortcutAttrName))
        {
            var scTrigger = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string : null;
            var scAction = attr.ConstructorArguments.Length > 1 ? attr.ConstructorArguments[1].Value as string : null;
            var targetAction = string.IsNullOrWhiteSpace(scAction) ? detailed : scAction!;
            var key = GetNamedString(attr, "Key") ?? $"{targetAction}:{scTrigger}";
            var activeOnly = GetNamedBool(attr, "ActiveOnly") == true;
            var allowWhenEditing = GetNamedBool(attr, "AllowWhenEditing") == true;
            var allowBareKeys = GetNamedBool(attr, "AllowBareKeys") == true;
            var editingPolicyInt = allowWhenEditing ? 2 : (GetNamedInt(attr, "EditingPolicy") ?? 0);
            var scopeInt = GetNamedInt(attr, "Scope") ?? (activeOnly ? 1 : 0);
            var phaseInt = GetNamedInt(attr, "PropagationPhase") ?? actionPhaseInt;
            if (string.IsNullOrWhiteSpace(scTrigger))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidShortcut, GetLocation(member, view),
                    $"Shortcut trigger on '{member.Name}' cannot be empty."));
                success = false;
                continue;
            }
            var metaExpr = BuildMetadataExpr(
                key,
                GetNamedString(attr, "Title") ?? actionTitle,
                GetNamedString(attr, "Description") ?? actionDesc,
                GetNamedString(attr, "Category") ?? actionCat,
                GetNamedInt(attr, "CategoryOrder") ?? actionCatOrder,
                GetNamedInt(attr, "Order") ?? actionOrder,
                scTrigger!,
                GetNamedBool(attr, "Remappable") ?? actionRemappable,
                GetNamedBool(attr, "VisibleInOverview") ?? actionVisible,
                allowBareKeys,
                editingPolicyInt,
                scopeInt,
                phaseInt,
                activeOnly,
                GetNamedString(attr, "ContextGroup") ?? actionContextGroup);
            if (!TryAddShortcut(context, view, GetLocation(member, view), scTrigger!, targetAction, key, activeOnly, allowBareKeys, editingPolicyInt, scopeInt, phaseInt, metaExpr, plan, viewShortcutKeys, activeShortcutKeys))
                success = false;
        }

        _ = hasParam;
        return success;
    }

    private static bool TryEmitClassShortcut(
        SourceProductionContext context,
        INamedTypeSymbol view,
        AttributeData attr,
        Plan plan,
        HashSet<string> viewShortcutKeys,
        HashSet<string> activeShortcutKeys)
    {
        var trigger = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string : null;
        var action = attr.ConstructorArguments.Length > 1 ? attr.ConstructorArguments[1].Value as string : null;
        var location = view.Locations.FirstOrDefault() ?? Location.None;
        if (string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(action))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidShortcut, location,
                $"Class-level [Shortcut] on '{view.Name}' must specify both trigger and action name."));
            return false;
        }

        var key = GetNamedString(attr, "Key") ?? $"{action}:{trigger}";
        var activeOnly = GetNamedBool(attr, "ActiveOnly") == true;
        var allowWhenEditing = GetNamedBool(attr, "AllowWhenEditing") == true;
        var allowBareKeys = GetNamedBool(attr, "AllowBareKeys") == true;
        var editingPolicyInt = allowWhenEditing ? 2 : (GetNamedInt(attr, "EditingPolicy") ?? 0);
        var scopeInt = GetNamedInt(attr, "Scope") ?? (activeOnly ? 1 : 0);
        var phaseInt = GetNamedInt(attr, "PropagationPhase") ?? 2;
        var metaExpr = BuildMetadataExpr(
            key,
            GetNamedString(attr, "Title"),
            GetNamedString(attr, "Description"),
            GetNamedString(attr, "Category"),
            GetNamedInt(attr, "CategoryOrder") ?? 0,
            GetNamedInt(attr, "Order") ?? 0,
            trigger!,
            GetNamedBool(attr, "Remappable") ?? true,
            GetNamedBool(attr, "VisibleInOverview") ?? true,
            allowBareKeys,
            editingPolicyInt,
            scopeInt,
            phaseInt,
            activeOnly,
            GetNamedString(attr, "ContextGroup"));
        return TryAddShortcut(context, view, location, trigger!, action!, key, activeOnly, allowBareKeys, editingPolicyInt, scopeInt, phaseInt, metaExpr, plan, viewShortcutKeys, activeShortcutKeys);
    }

    private static bool TryAddShortcut(
        SourceProductionContext context,
        INamedTypeSymbol view,
        Location location,
        string trigger,
        string detailedAction,
        string key,
        bool activeOnly,
        bool allowBareKeys,
        int editingPolicyInt,
        int scopeInt,
        int phaseInt,
        string metadataExpr,
        Plan plan,
        HashSet<string> viewKeys,
        HashSet<string> activeKeys)
    {
        if (HasMalformedTriggerSegment(trigger))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidShortcut, location,
                $"Shortcut trigger '{trigger}' contains an empty or malformed alternative segment."));
            return false;
        }

        if (!allowBareKeys && HasDisallowedBareAlternative(trigger))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidShortcut, location,
                $"Shortcut trigger '{trigger}' must include a non-Shift modifier on every printable alternative (or set AllowBareKeys = true for playback shortcuts)."));
            return false;
        }

        var usedKeys = activeOnly ? activeKeys : viewKeys;
        if (!usedKeys.Add(key))
            key = $"{key}#{usedKeys.Count.ToString(CultureInfo.InvariantCulture)}";

        var editingPolicy = $"(global::Giral.ShortcutEditingPolicy){editingPolicyInt.ToString(CultureInfo.InvariantCulture)}";
        var scopeExpr = $"(global::Gtk.ShortcutScope){scopeInt.ToString(CultureInfo.InvariantCulture)}";
        var phaseExpr = $"(global::Gtk.PropagationPhase){phaseInt.ToString(CultureInfo.InvariantCulture)}";
        var optionsExpr = $"new global::Giral.ShortcutOptions({scopeExpr}, {(allowBareKeys ? "true" : "false")}, {editingPolicy}, {phaseExpr})";
        var targetList = activeOnly ? plan.ActivationShortcuts : plan.ViewShortcuts;
        var hostExpr = activeOnly ? "ActivationShortcuts" : "ViewShortcuts";
        targetList.Add($"{hostExpr}.Set({Literal(key)}, {Literal(trigger)}, {Literal(detailedAction)}, {optionsExpr}, {metadataExpr});");

        var dot = detailedAction.IndexOf('.');
        var actionPrefix = dot > 0 ? detailedAction.Substring(0, dot) : "view";
        EmitCatalogRegistration(plan, view, detailedAction, actionPrefix, activeOnly, metadataExpr);
        return true;
    }

    private static void EmitCatalogRegistration(
        Plan plan,
        INamedTypeSymbol view,
        string detailedAction,
        string prefix,
        bool activeOnly,
        string metadataExpr)
    {
        if (view.IsAbstract || view.IsStatic)
            return;
        var scopeKindExpr = activeOnly
            ? "global::Giral.CommandScopeKind.Activation"
            : prefix switch
            {
                "app" => "global::Giral.CommandScopeKind.Application",
                "win" => "global::Giral.CommandScopeKind.Window",
                "view" => "global::Giral.CommandScopeKind.View",
                "item" => "global::Giral.CommandScopeKind.Item",
                _ => "global::Giral.CommandScopeKind.Custom"
            };
        var ownerTypeExpr = $"typeof({view.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})";
        plan.CatalogRegistrations.Add(
            $"global::Giral.CommandCatalog.Register({Literal(detailedAction)}, {metadataExpr}, {scopeKindExpr}, {ownerTypeExpr});");
    }

    private static string BuildMetadataExpr(
        string id,
        string? title,
        string? description,
        string? category,
        int categoryOrder,
        int order,
        string? defaultShortcut,
        bool remappable,
        bool visibleInOverview,
        bool allowBareKeys,
        int editingPolicyInt,
        int scopeInt,
        int phaseInt,
        bool activeOnly,
        string? contextGroup)
    {
        var sb = new StringBuilder();
        sb.Append("new global::Giral.CommandMetadata { Id = ").Append(Literal(id));
        if (title is not null) sb.Append(", Title = ").Append(Literal(title));
        if (description is not null) sb.Append(", Description = ").Append(Literal(description));
        if (category is not null) sb.Append(", Category = ").Append(Literal(category));
        if (categoryOrder != 0) sb.Append(", CategoryOrder = ").Append(categoryOrder.ToString(CultureInfo.InvariantCulture));
        if (order != 0) sb.Append(", Order = ").Append(order.ToString(CultureInfo.InvariantCulture));
        if (defaultShortcut is not null) sb.Append(", DefaultShortcut = ").Append(Literal(defaultShortcut));
        if (!remappable) sb.Append(", Remappable = false");
        if (!visibleInOverview) sb.Append(", VisibleInOverview = false");
        if (allowBareKeys) sb.Append(", AllowBareKeys = true");
        if (editingPolicyInt != 0) sb.Append(", EditingPolicy = (global::Giral.ShortcutEditingPolicy)").Append(editingPolicyInt.ToString(CultureInfo.InvariantCulture));
        if (scopeInt != 0) sb.Append(", ShortcutScope = (global::Gtk.ShortcutScope)").Append(scopeInt.ToString(CultureInfo.InvariantCulture));
        if (phaseInt != 2) sb.Append(", PropagationPhase = (global::Gtk.PropagationPhase)").Append(phaseInt.ToString(CultureInfo.InvariantCulture));
        if (activeOnly) sb.Append(", ActiveOnly = true");
        if (contextGroup is not null) sb.Append(", ContextGroup = ").Append(Literal(contextGroup));
        sb.Append(" }");
        return sb.ToString();
    }

    private static void AddRegistration(Plan plan, bool isViewModel, string prefix, string statement)
    {
        if (isViewModel)
        {
            plan.ViewModelBindings.Add(statement);
        }
        else if (prefix == "item")
        {
            plan.ItemViewBindings.Add(statement);
        }
        else
        {
            plan.ViewBindings.Add(statement);
        }
    }

    private static void EmitPropertyRefreshListener(
        Plan plan,
        bool isViewModel,
        string prefix,
        string ownerExpr,
        string actionScopeExpr,
        string actionName,
        List<string> props,
        string lifetimeExpr)
    {
        var conditions = string.Join(" || ", props.Select(p => $"e.PropertyName == {Literal(p)}"));
        var listener =
            $"{{ global::System.ComponentModel.PropertyChangedEventHandler _h = (_, e) => {{ if (string.IsNullOrEmpty(e.PropertyName) || {conditions}) {actionScopeExpr}.Refresh({Literal(actionName)}); }}; " +
            $"{ownerExpr}.PropertyChanged += _h; {lifetimeExpr}.OnRetire(() => {ownerExpr}.PropertyChanged -= _h); }}";
        AddRegistration(plan, isViewModel, prefix, listener);
    }

    private static string GetScopeExpr(string prefix, string defaultPrefix) =>
        prefix == defaultPrefix ? "Actions" : $"ActionsFor({Literal(prefix)})";

    private static bool TryClaimAction(
        SourceProductionContext context,
        Location location,
        Dictionary<RegisteredActionKey, (bool IsViewModel, string? ParamExpr)> registered,
        string prefix,
        string name,
        bool isViewModel,
        string? paramExpr)
    {
        var key = new RegisteredActionKey(prefix, name);
        if (registered.ContainsKey(key))
        {
            context.ReportDiagnostic(Diagnostic.Create(DuplicateAction, location,
                $"Duplicate action '{prefix}.{name}' declared on this view/view-model."));
            return false;
        }
        registered.Add(key, (isViewModel, paramExpr));
        return true;
    }

    private static List<BlueprintActionRef> CollectBlueprintActionRefs(XElement root, Compilation compilation, NativeTypeCatalog nativeCatalog)
    {
        var result = new List<BlueprintActionRef>();
        foreach (var obj in root.Descendants("object"))
        {
            var id = (string?)obj.Attribute("id");
            var className = (string?)obj.Attribute("class");
            var actionNameProp = obj.Elements("property").FirstOrDefault(p => (string?)p.Attribute("name") == "action-name");
            var actionName = actionNameProp?.Value?.Trim();
            if (string.IsNullOrEmpty(actionName))
                continue;
            var dot = actionName!.IndexOf('.');
            if (dot <= 0 || dot >= actionName.Length - 1)
                continue;
            var targetProp = obj.Elements("property").FirstOrDefault(p => (string?)p.Attribute("name") == "action-target");
            var targetText = targetProp?.Value?.Trim();
            var prefix = actionName.Substring(0, dot);
            var name = actionName.Substring(dot + 1);
            var resolvedType = ResolveObjectTypeName(obj, className, compilation, nativeCatalog);
            result.Add(new BlueprintActionRef(id, resolvedType, prefix, name, targetText));
        }

        foreach (var attr in root.Descendants("menu").Descendants("attribute"))
        {
            if ((string?)attr.Attribute("name") != "action")
                continue;
            var raw = attr.Value?.Trim();
            if (string.IsNullOrEmpty(raw))
                continue;
            var openParen = raw!.IndexOf('(');
            var actionPart = openParen > 0 ? raw.Substring(0, openParen) : raw;
            string? targetText = null;
            if (openParen > 0 && raw.EndsWith(")", StringComparison.Ordinal))
                targetText = raw.Substring(openParen + 1, raw.Length - openParen - 2);
            else
                targetText = attr.Parent?.Elements("attribute").FirstOrDefault(a => (string?)a.Attribute("name") == "target")?.Value?.Trim();

            var dot = actionPart.IndexOf('.');
            if (dot <= 0 || dot >= actionPart.Length - 1)
                continue;
            result.Add(new BlueprintActionRef(null, null, actionPart.Substring(0, dot), actionPart.Substring(dot + 1), targetText));
        }

        return result;
    }

    private static string? ResolveObjectTypeName(XElement element, string? nativeName, Compilation compilation, NativeTypeCatalog nativeCatalog)
    {
        var mapped = (string?)element.Attribute("giral-managed");
        if (!string.IsNullOrEmpty(mapped))
        {
            var normalized = mapped!.StartsWith("global::", StringComparison.Ordinal)
                ? mapped.Substring("global::".Length)
                : mapped;
            if (compilation.GetTypeByMetadataName(normalized) is { } mappedSym)
                return mappedSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (nativeCatalog.TryGetByManagedType(normalized, out var entry))
                return entry!.FullyQualifiedManagedType;
        }
        if (string.IsNullOrEmpty(nativeName))
            return null;
        foreach (var ns in new[] { "Gtk", "Adw", "Gio" })
        {
            if (nativeName!.StartsWith(ns, StringComparison.Ordinal) && nativeName.Length > ns.Length)
            {
                var idx = nativeName[ns.Length] == '.' ? ns.Length + 1 : ns.Length;
                if (compilation.GetTypeByMetadataName(ns + "." + nativeName.Substring(idx)) is { } sym)
                    return sym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            }
        }
        if (nativeCatalog.TryGetByNativeType(nativeName!, out var byNative))
            return byNative!.FullyQualifiedManagedType;
        return null;
    }

    private static string? InferBlueprintParameterExpr(List<BlueprintActionRef> refs, string prefix, string name)
    {
        string? inferred = null;
        foreach (var r in refs)
        {
            if (r.Prefix != prefix || r.Name != name || string.IsNullOrEmpty(r.TargetText))
                continue;
            var t = r.TargetText!;
            string? kind = null;
            if ((t.StartsWith("'", StringComparison.Ordinal) && t.EndsWith("'", StringComparison.Ordinal)) ||
                (t.StartsWith("\"", StringComparison.Ordinal) && t.EndsWith("\"", StringComparison.Ordinal)))
                kind = "global::Giral.ActionParameter.String";
            else if (t is "true" or "false")
                kind = "global::Giral.ActionParameter.Boolean";
            else if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                kind = "global::Giral.ActionParameter.Int32";
            else if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                kind = "global::Giral.ActionParameter.Double";

            if (kind is null)
                return null;
            if (inferred is null)
                inferred = kind;
            else if (inferred != kind)
                return null;
        }
        return inferred;
    }

    private static (string Prefix, string Name, bool Valid) ResolvePrefixAndName(
        string? explicitName,
        string baseName,
        string defaultPrefix,
        bool isWindow,
        List<BlueprintActionRef> refs)
    {
        string prefix;
        string name;
        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            var trimmed = explicitName!.Trim();
            var dot = trimmed.IndexOf('.');
            if (dot > 0 && dot < trimmed.Length - 1)
            {
                prefix = trimmed.Substring(0, dot);
                name = trimmed.Substring(dot + 1);
            }
            else
            {
                prefix = defaultPrefix;
                name = trimmed;
            }
        }
        else
        {
            name = ToKebabCase(baseName);
            if (isWindow &&
                refs.Any(r => r.Prefix == "view" && r.Name == name) &&
                !refs.Any(r => r.Prefix == "win" && r.Name == name))
            {
                prefix = "view";
            }
            else
            {
                prefix = defaultPrefix;
            }
        }

        return (prefix, name, IsValidGioName(prefix) && IsValidGioName(name));
    }

    private static bool IsValidGioName(string value)
    {
        if (string.IsNullOrEmpty(value))
            return false;
        foreach (var c in value)
        {
            var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '.';
            if (!ok)
                return false;
        }
        return true;
    }

    private static bool TryMapActionParameter(ITypeSymbol type, Compilation compilation, out string paramExpr, out string clrTypeFull)
    {
        clrTypeFull = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                paramExpr = "global::Giral.ActionParameter.String";
                return true;
            case SpecialType.System_Boolean:
                paramExpr = "global::Giral.ActionParameter.Boolean";
                return true;
            case SpecialType.System_Int32:
                paramExpr = "global::Giral.ActionParameter.Int32";
                return true;
            case SpecialType.System_Int64:
                paramExpr = "global::Giral.ActionParameter.Int64";
                return true;
            case SpecialType.System_UInt32:
                paramExpr = "global::Giral.ActionParameter.UInt32";
                return true;
            case SpecialType.System_Double:
                paramExpr = "global::Giral.ActionParameter.Double";
                return true;
        }

        if (type.TypeKind == TypeKind.Enum && IsPubliclyAccessibleType(type, compilation))
        {
            paramExpr = $"global::Giral.ActionParameter.Enum<{clrTypeFull}>()";
            return true;
        }

        paramExpr = "";
        return false;
    }

    private static ITypeSymbol? TryGetCommandGenericParameter(ITypeSymbol type)
    {
        var candidates = new List<INamedTypeSymbol>();
        if (type is INamedTypeSymbol selfNamed)
            candidates.Add(selfNamed);
        candidates.AddRange(type.AllInterfaces);

        foreach (var candidate in candidates)
        {
            if (candidate.TypeArguments.Length != 1)
                continue;
            var ns = candidate.ContainingNamespace?.ToDisplayString();
            if (ns is "Giral" or "CommunityToolkit.Mvvm.Input" &&
                (candidate.Name.Contains("Command") || candidate.Name.Contains("RelayCommand")))
            {
                return candidate.TypeArguments[0];
            }
        }
        return null;
    }

    private static string? ResolveBoolMemberExpr(
        SourceProductionContext context,
        INamedTypeSymbol view,
        INamedTypeSymbol owner,
        string ownerExpr,
        string? memberName,
        Location location,
        ref bool success) =>
        ResolveBoolMemberExpr(context, view, owner, ownerExpr, memberName, location, ref success, out _);

    private static string? ResolveBoolMemberExpr(
        SourceProductionContext context,
        INamedTypeSymbol view,
        INamedTypeSymbol owner,
        string ownerExpr,
        string? memberName,
        Location location,
        ref bool success,
        out string? notifyPropertyName)
    {
        notifyPropertyName = null;
        if (string.IsNullOrWhiteSpace(memberName))
            return null;

        var prop = FindProperty(owner, memberName!);
        if (prop is not null)
        {
            if (prop.Type.SpecialType != SpecialType.System_Boolean || !IsAccessibleFromView(prop, owner, view, null))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidAction, location,
                    $"Member '{memberName}' on '{owner.Name}' must be an accessible bool property or parameterless bool method."));
                success = false;
                return null;
            }
            if (!prop.IsStatic)
                notifyPropertyName = prop.Name;
            var targetExpr = prop.IsStatic ? owner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : ownerExpr;
            return $"() => {targetExpr}.{Escape(prop.Name)}";
        }

        var method = GetAllHierarchyMembers(owner).OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.Name == memberName && m.Parameters.Length == 0);
        if (method is not null && method.ReturnType.SpecialType == SpecialType.System_Boolean && IsAccessibleFromView(method, owner, view, null))
        {
            var targetExpr = method.IsStatic ? owner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : ownerExpr;
            return $"() => {targetExpr}.{Escape(method.Name)}()";
        }

        context.ReportDiagnostic(Diagnostic.Create(InvalidAction, location,
            $"CanExecute member '{memberName}' on '{owner.Name}' was not found or is not an accessible bool property/method."));
        success = false;
        return null;
    }

    private static string? ResolveTypedBoolMemberExpr(
        SourceProductionContext context,
        INamedTypeSymbol view,
        INamedTypeSymbol owner,
        string ownerExpr,
        string? memberName,
        ITypeSymbol paramType,
        Location location,
        ref bool success)
    {
        if (string.IsNullOrWhiteSpace(memberName))
            return null;

        var method = GetAllHierarchyMembers(owner).OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.Name == memberName && m.Parameters.Length == 1 &&
                                 SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, paramType));
        if (method is not null && method.ReturnType.SpecialType == SpecialType.System_Boolean && IsAccessibleFromView(method, owner, view, null))
        {
            var targetExpr = method.IsStatic ? owner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : ownerExpr;
            return $"arg => {targetExpr}.{Escape(method.Name)}(arg)";
        }

        var zeroMethod = GetAllHierarchyMembers(owner).OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.Name == memberName && m.Parameters.Length == 0);
        if (zeroMethod is not null && zeroMethod.ReturnType.SpecialType == SpecialType.System_Boolean && IsAccessibleFromView(zeroMethod, owner, view, null))
        {
            var targetExpr = zeroMethod.IsStatic ? owner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : ownerExpr;
            return $"_ => {targetExpr}.{Escape(zeroMethod.Name)}()";
        }

        var prop = FindProperty(owner, memberName!);
        if (prop is not null && prop.Type.SpecialType == SpecialType.System_Boolean && IsAccessibleFromView(prop, owner, view, null))
        {
            var targetExpr = prop.IsStatic ? owner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : ownerExpr;
            return $"_ => {targetExpr}.{Escape(prop.Name)}";
        }

        context.ReportDiagnostic(Diagnostic.Create(InvalidAction, location,
            $"CanExecute member '{memberName}' on '{owner.Name}' was not found or has an incompatible signature for '{paramType.ToDisplayString()}'."));
        success = false;
        return null;
    }

    private static IEnumerable<ISymbol> GetAllHierarchyMembers(INamedTypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (seen.Add(member.Kind + ":" + member.Name))
                    yield return member;
            }
        }
    }

    private static IPropertySymbol? FindProperty(INamedTypeSymbol owner, string name) =>
        GetAllHierarchyMembers(owner).OfType<IPropertySymbol>().FirstOrDefault(p => p.Name == name);

    private static bool ImplementsInterface(ITypeSymbol type, INamedTypeSymbol iface) =>
        SymbolEqualityComparer.Default.Equals(type, iface) ||
        type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, iface));

    private static bool IsTaskOrGenericTask(ITypeSymbol returnType, INamedTypeSymbol? taskSymbol)
    {
        if (taskSymbol is null)
            return false;
        return SymbolEqualityComparer.Default.Equals(returnType, taskSymbol) ||
               (returnType is INamedTypeSymbol named && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, taskSymbol));
    }

    private static bool HasIgnoreAttribute(ISymbol symbol)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            var name = attr.AttributeClass?.ToDisplayString();
            if (name == ActionIgnoreAttrName)
                return true;
            if (name == ActionAttrName && GetNamedBool(attr, "Ignore") == true)
                return true;
        }
        return false;
    }

    private static bool IsAccessibleFromView(ISymbol member, INamedTypeSymbol owner, INamedTypeSymbol view, Compilation? _)
    {
        if (SymbolEqualityComparer.Default.Equals(owner, view))
            return true;
        return member.DeclaredAccessibility switch
        {
            Microsoft.CodeAnalysis.Accessibility.Public => true,
            Microsoft.CodeAnalysis.Accessibility.Internal or Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal =>
                SymbolEqualityComparer.Default.Equals(owner.ContainingAssembly, view.ContainingAssembly),
            _ => false
        };
    }

    private static bool IsAccessibleMethodFromView(IMethodSymbol method, INamedTypeSymbol owner, INamedTypeSymbol view, Compilation? _)
    {
        if (SymbolEqualityComparer.Default.Equals(owner, view))
            return true;
        return method.DeclaredAccessibility switch
        {
            Microsoft.CodeAnalysis.Accessibility.Public => true,
            Microsoft.CodeAnalysis.Accessibility.Internal or Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal =>
                SymbolEqualityComparer.Default.Equals(owner.ContainingAssembly, view.ContainingAssembly),
            _ => false
        };
    }

    private static bool IsPubliclyAccessibleType(ITypeSymbol type, Compilation compilation) =>
        type.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public ||
        (type.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Internal &&
         SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly));

    private static string? GetActionNameArg(AttributeData? attr) =>
        attr is not null && attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string : null;

    private static string? GetNamedString(AttributeData? attr, string key) =>
        attr?.NamedArguments.FirstOrDefault(p => p.Key == key).Value.Value as string;

    private static bool? GetNamedBool(AttributeData? attr, string key) =>
        attr?.NamedArguments.FirstOrDefault(p => p.Key == key).Value.Value as bool?;

    private static int? GetNamedInt(AttributeData? attr, string key) =>
        attr?.NamedArguments.FirstOrDefault(p => p.Key == key).Value.Value as int?;

    private static ITypeSymbol? GetNamedType(AttributeData? attr, string key) =>
        attr?.NamedArguments.FirstOrDefault(p => p.Key == key).Value.Value as ITypeSymbol;

    private static Location GetLocation(ISymbol symbol, INamedTypeSymbol fallback) =>
        symbol.Locations.FirstOrDefault(l => l.IsInSource) ?? fallback.Locations.FirstOrDefault() ?? Location.None;

    private static bool HasMalformedTriggerSegment(string trigger)
    {
        if (string.IsNullOrWhiteSpace(trigger))
            return true;
        foreach (var part in trigger.Trim().Split('|'))
        {
            if (string.IsNullOrWhiteSpace(part))
                return true;
        }
        return false;
    }

    private static bool HasDisallowedBareAlternative(string trigger)
    {
        foreach (var rawPart in trigger.Trim().Split('|'))
        {
            var part = rawPart.Trim();
            if (part.Length == 0 || string.Equals(part, "never", StringComparison.OrdinalIgnoreCase))
                continue;

            var hasNonShiftMod = false;
            var pos = 0;
            while (pos < part.Length && part[pos] == '<')
            {
                var close = part.IndexOf('>', pos + 1);
                if (close < 0)
                    break;
                var mod = part.Substring(pos + 1, close - pos - 1);
                if (!string.Equals(mod, "Shift", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(mod, "Release", StringComparison.OrdinalIgnoreCase))
                {
                    hasNonShiftMod = true;
                }
                pos = close + 1;
            }

            if (hasNonShiftMod)
                continue;

            var keyToken = part.Substring(pos).Trim();
            if (keyToken.Length == 0)
                continue;
            if (IsFunctionKeyToken(keyToken) || IsNonPrintableNavigationOrMediaKey(keyToken))
                continue;

            // Single character alphanumeric, space, or printable punctuation without non-Shift modifier
            if (keyToken.Length == 1 && !char.IsControl(keyToken[0]))
                return true;
            if (string.Equals(keyToken, "space", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "plus", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "minus", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "equal", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "slash", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "backslash", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "question", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "comma", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "period", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "bracketleft", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "bracketright", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "less", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "greater", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "exclam", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "colon", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "semicolon", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "apostrophe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "quotedbl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "grave", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(keyToken, "asciitilde", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsFunctionKeyToken(string token) =>
        (token[0] == 'F' || token[0] == 'f') &&
        token.Length is >= 2 and <= 3 &&
        int.TryParse(token.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) &&
        num is >= 1 and <= 35;

    private static bool IsNonPrintableNavigationOrMediaKey(string token) =>
        token.StartsWith("XF86", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("Audio", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("KP_", StringComparison.OrdinalIgnoreCase) ||
        token is "Left" or "Right" or "Up" or "Down" or
            "Home" or "End" or "Page_Up" or "Page_Down" or "Prior" or "Next" or
            "Escape" or "Return" or "Tab" or "ISO_Left_Tab" or "BackSpace" or "Delete" or "Insert" or
            "Menu" or "Pause" or "Print" or "Help";

    private static string ToKebabCase(string name)
    {
        if (string.IsNullOrEmpty(name))
            return name;
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                    sb.Append('-');
                sb.Append(char.ToLowerInvariant(c));
            }
            else if (c == '_')
            {
                if (sb.Length > 0 && sb[sb.Length - 1] != '-')
                    sb.Append('-');
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static string Literal(string value) =>
        Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, true);

    private static string Escape(string name) =>
        Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(name) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None ||
        Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetContextualKeywordKind(name) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
            ? "@" + name
            : name;
}
