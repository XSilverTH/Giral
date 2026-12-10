using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Gio;
using GLib;
using Gtk;
using Task = System.Threading.Tasks.Task;

namespace Giral;

/// <summary>Owns native Gio actions, parameter validation, command bindings, and target sensitivity for a UI lifetime.</summary>
public sealed class ActionScope : IDisposable
{
    private readonly LifetimeScope lifetime;
    private readonly IUiDispatcher dispatcher;
    private readonly ActionMap actionMap;
    private readonly System.Action? detach;
    private readonly Func<string, string, CommandMetadata?, System.Action?>? attachShortcut;
    private readonly CommandRegistry? registry;
    private readonly CommandScopeKind scopeKind;
    private readonly Type? ownerType;
    private readonly Dictionary<string, Route> routes = new(StringComparer.Ordinal);
    private readonly IDisposable lifetimeRegistration;
    private bool disposed;

    private ActionScope(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        ActionMap actionMap,
        string? prefix,
        System.Action? detach = null,
        Func<string, string, CommandMetadata?, System.Action?>? attachShortcut = null,
        CommandRegistry? registry = null,
        CommandScopeKind? scopeKind = null,
        Type? ownerType = null)
    {
        this.lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.actionMap = actionMap ?? throw new ArgumentNullException(nameof(actionMap));
        Prefix = prefix;
        this.detach = detach;
        this.attachShortcut = attachShortcut;
        this.registry = registry;
        this.scopeKind = scopeKind ?? (prefix is null ? CommandScopeKind.Custom : CommandRegistry.InferScopeKind($"{prefix}.action", activeOnly: false));
        this.ownerType = ownerType;
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);
        lifetimeRegistration = lifetime.OnRetire(Dispose);
    }

    public ActionMap Group => actionMap;

    public string? Prefix { get; }

    public LifetimeScope Lifetime => lifetime;

    public IUiDispatcher Dispatcher => dispatcher;

    public static ActionScope ForApplication(
        Gtk.Application application,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        CommandRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        return new ActionScope(
            lifetime,
            dispatcher,
            application,
            "app",
            attachShortcut: (actionName, trigger, metadata) =>
            {
                var detailedAction = $"app.{actionName}";
                var allowBareKeys = metadata?.AllowBareKeys ?? false;
                var leaves = Shortcuts.ParseLeaves(trigger);
                Shortcuts.ValidateLeavesForBareKeys(leaves, allowBareKeys);

                void ApplyTrigger(string? nextTrigger)
                {
                    if (!lifetime.IsActive)
                        return;
                    if (string.IsNullOrWhiteSpace(nextTrigger))
                    {
                        application.SetAccelsForAction(detailedAction, []);
                        return;
                    }
                    var nextLeaves = Shortcuts.ParseLeaves(nextTrigger);
                    Shortcuts.ValidateLeavesForBareKeys(nextLeaves, allowBareKeys);
                    var accels = nextLeaves
                        .Where(static l => !l.IsNever && !string.IsNullOrEmpty(l.DisplayText))
                        .Select(static l => l.DisplayText!)
                        .ToArray();
                    application.SetAccelsForAction(detailedAction, accels);
                }

                var commandId = string.IsNullOrWhiteSpace(metadata?.Id) ? detailedAction : metadata!.Id!.Trim();
                var effectiveTrigger = trigger;
                IDisposable? regHandle = null;
                if (registry is not null)
                {
                    var effectiveMeta = (metadata ?? new CommandMetadata()) with
                    {
                        Id = commandId,
                        DefaultShortcut = metadata?.DefaultShortcut ?? trigger,
                        AllowBareKeys = allowBareKeys
                    };
                    var def = registry.RegisterDefinition(detailedAction, effectiveMeta, CommandScopeKind.Application, ownerType: null);
                    effectiveTrigger = def.EffectiveShortcut;
                    regHandle = registry.RegisterLiveAppAccelerator(commandId, ApplyTrigger);
                }

                ApplyTrigger(effectiveTrigger);
                return () =>
                {
                    regHandle?.Dispose();
                    if (lifetime.IsActive)
                        application.SetAccelsForAction(detailedAction, []);
                };
            },
            registry: registry,
            scopeKind: CommandScopeKind.Application);
    }

    public static ActionScope ForWindow(
        Gtk.Window window,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        CommandRegistry? registry = null) =>
        ForWindow(window, lifetime, dispatcher, registry, ownerType: null);

    internal static ActionScope ForWindow(
        Gtk.Window window,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        CommandRegistry? registry,
        Type? ownerType)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window is ActionMap map)
        {
            return new ActionScope(
                lifetime,
                dispatcher,
                map,
                "win",
                attachShortcut: CreateWidgetShortcutAttacher(window, "win", lifetime, registry, CommandScopeKind.Window, ownerType),
                registry: registry,
                scopeKind: CommandScopeKind.Window,
                ownerType: ownerType);
        }
        return ForWidget(window, "win", lifetime, dispatcher, registry, ownerType);
    }

    public static ActionScope ForWidget(
        Widget widget,
        string prefix,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        CommandRegistry? registry = null) =>
        ForWidget(widget, prefix, lifetime, dispatcher, registry, ownerType: null);

    internal static ActionScope ForWidget(
        Widget widget,
        string prefix,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        CommandRegistry? registry,
        Type? ownerType)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);
        var group = SimpleActionGroup.New();
        var scopeKind = CommandRegistry.InferScopeKind($"{prefix}.action", activeOnly: false);
        var scope = new ActionScope(
            lifetime,
            dispatcher,
            group,
            prefix,
            () => widget.InsertActionGroup(prefix, null),
            CreateWidgetShortcutAttacher(widget, prefix, lifetime, registry, scopeKind, ownerType),
            registry,
            scopeKind,
            ownerType);
        widget.InsertActionGroup(prefix, group);
        return scope;
    }

    private static Func<string, string, CommandMetadata?, System.Action?> CreateWidgetShortcutAttacher(
        Widget widget,
        string prefix,
        LifetimeScope lifetime,
        CommandRegistry? registry,
        CommandScopeKind scopeKind,
        Type? ownerType)
    {
        Shortcuts? shortcuts = null;
        return (actionName, trigger, metadata) =>
        {
            shortcuts ??= new Shortcuts(widget, lifetime, Gtk.ShortcutScope.Local, registry, scopeKind, ownerType);
            var detailedAction = $"{prefix}.{actionName}";
            var key = string.IsNullOrWhiteSpace(metadata?.Id) ? detailedAction : metadata!.Id!.Trim();
            var options = metadata is null
                ? ShortcutOptions.Default
                : new ShortcutOptions(metadata.ShortcutScope, metadata.AllowBareKeys, metadata.EditingPolicy, metadata.PropagationPhase);
            shortcuts.Set(key, trigger, detailedAction, options, metadata);
            return () =>
            {
                if (!shortcuts.IsDisposed)
                    shortcuts.Remove(key);
            };
        };
    }

    public static ActionScope ForActionMap(ActionMap map, LifetimeScope lifetime, IUiDispatcher dispatcher, string? prefix = null, CommandRegistry? registry = null) =>
        new(lifetime, dispatcher, map, prefix, registry: registry);

    public bool Contains(string name)
    {
        dispatcher.VerifyAccess();
        return !disposed && routes.ContainsKey(name);
    }

    public bool TryGetAction(string name, out SimpleAction? action)
    {
        dispatcher.VerifyAccess();
        if (!disposed && routes.TryGetValue(name, out var route) && route.Action is { } native)
        {
            action = native;
            return true;
        }
        action = null;
        return false;
    }

    public string QualifyName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return string.IsNullOrEmpty(Prefix) ? name : $"{Prefix}.{name}";
    }

    public SimpleAction Add(
        string name,
        System.Action execute,
        Func<bool>? canExecute = null,
        LifetimeScope? routeLifetime = null,
        string? shortcut = null,
        CommandMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return Register(
            name,
            parameterType: null,
            execute: (_, args) =>
            {
                RejectUnexpectedParameter(args, name);
                if (canExecute?.Invoke() ?? true)
                    execute();
            },
            canExecuteGlobally: canExecute ?? (static () => true),
            command: null,
            routeLifetime: routeLifetime,
            shortcut: shortcut,
            metadata: metadata);
    }

    public SimpleAction Add(
        string name,
        ICommand command,
        LifetimeScope? routeLifetime = null,
        string? shortcut = null,
        CommandMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Register(
            name,
            parameterType: null,
            execute: (route, args) =>
            {
                RejectUnexpectedParameter(args, name);
                if (route.CurrentCommand is { } current && current.CanExecute(null))
                    current.Execute(null);
            },
            canExecuteGlobally: null,
            command: command,
            routeLifetime: routeLifetime,
            globalCanExecuteFromCommand: cmd => cmd?.CanExecute(null) ?? false,
            targetValidator: (cmd, _) => cmd?.CanExecute(null) ?? false,
            shortcut: shortcut,
            metadata: metadata);
    }

    /// <summary>
    /// Registers a parameterized <see cref="ICommand"/> without evaluating <c>CanExecute(default(T))</c>.
    /// Global availability defaults to <see langword="true"/> (or <paramref name="globalCanExecute"/>),
    /// while each supplied argument is validated via <c>command.CanExecute(arg)</c> at activation time.
    /// </summary>
    public SimpleAction Add<T>(
        string name,
        ActionParameter<T> parameter,
        ICommand command,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(command);

        var effectiveGlobal = globalCanExecute ?? ExtractGlobalPredicate<T>(command);
        return Register(
            name,
            parameter.VariantType,
            execute: (route, args) =>
            {
                var value = parameter.Decode(RequireParameter(args, name));
                if (!route.IsGloballyExecutable())
                    return;
                if (route.CurrentCommand is { } current && current.CanExecute(value))
                    current.Execute(value);
            },
            canExecuteGlobally: effectiveGlobal,
            command: command,
            routeLifetime: routeLifetime,
            globalCanExecuteFromCommand: cmd => cmd is not null && (effectiveGlobal?.Invoke() ?? true),
            targetValidator: (cmd, arg) => cmd is not null && TryDecodeObject(parameter, arg, out var typed) && cmd.CanExecute(typed),
            parameterDecoder: variant => parameter.TryDecode(variant, out var decoded) ? (true, decoded) : (false, null));
    }

    /// <summary>
    /// Registers a parameterized action delegate without evaluating <paramref name="canExecute"/> on <c>default(T)</c>.
    /// Each supplied argument is validated via <paramref name="canExecute"/> before execution.
    /// </summary>
    public SimpleAction Add<T>(
        string name,
        ActionParameter<T> parameter,
        System.Action<T> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(execute);
        return Register(
            name,
            parameter.VariantType,
            execute: (route, args) =>
            {
                var value = parameter.Decode(RequireParameter(args, name));
                if (!route.IsGloballyExecutable())
                    return;
                if (canExecute?.Invoke(value) ?? true)
                    execute(value);
            },
            canExecuteGlobally: globalCanExecute ?? (static () => true),
            command: null,
            routeLifetime: routeLifetime,
            targetValidator: (_, arg) =>
                TryDecodeObject(parameter, arg, out var typed) && (canExecute?.Invoke(typed) ?? true),
            parameterDecoder: variant => parameter.TryDecode(variant, out var decoded) ? (true, decoded) : (false, null));
    }

    /// <summary>Registers a parameterless command bound to a replaceable <see cref="BindingEndpoint{T}"/>.</summary>
    public SimpleAction Add(
        string name,
        System.Action<string> execute,
        Func<string, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null) =>
        Add(name, ActionParameter.String, execute, canExecute, globalCanExecute, routeLifetime);

    public SimpleAction Add(
        string name,
        System.Action<bool> execute,
        Func<bool, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null) =>
        Add(name, ActionParameter.Boolean, execute, canExecute, globalCanExecute, routeLifetime);

    public SimpleAction Add(
        string name,
        System.Action<int> execute,
        Func<int, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null) =>
        Add(name, ActionParameter.Int32, execute, canExecute, globalCanExecute, routeLifetime);

    public SimpleAction Add(
        string name,
        System.Action<long> execute,
        Func<long, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null) =>
        Add(name, ActionParameter.Int64, execute, canExecute, globalCanExecute, routeLifetime);

    public SimpleAction Add(
        string name,
        System.Action<uint> execute,
        Func<uint, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null) =>
        Add(name, ActionParameter.UInt32, execute, canExecute, globalCanExecute, routeLifetime);

    public SimpleAction Add(
        string name,
        System.Action<double> execute,
        Func<double, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null) =>
        Add(name, ActionParameter.Double, execute, canExecute, globalCanExecute, routeLifetime);

    public SimpleAction Add<TEnum>(
        string name,
        System.Action<TEnum> execute,
        Func<TEnum, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null)
        where TEnum : struct, Enum =>
        Add(name, ActionParameter.Enum<TEnum>(), execute, canExecute, globalCanExecute, routeLifetime);

    public SimpleAction AddCommand(
        string name,
        BindingEndpoint<ICommand?> commandEndpoint,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(commandEndpoint);
        var effectiveLifetime = ResolveRouteLifetime(routeLifetime);
        var initial = commandEndpoint.Read();
        var action = Register(
            name,
            parameterType: null,
            execute: (route, args) =>
            {
                RejectUnexpectedParameter(args, name);
                if (route.CurrentCommand is { } current && current.CanExecute(null))
                    current.Execute(null);
            },
            canExecuteGlobally: null,
            command: initial,
            routeLifetime: effectiveLifetime,
            globalCanExecuteFromCommand: cmd => cmd?.CanExecute(null) ?? false,
            targetValidator: (cmd, _) => cmd?.CanExecute(null) ?? false);

        var route = routes[name];
        var sub = Binding.Connect(
            effectiveLifetime,
            dispatcher,
            commandEndpoint,
            BindingEndpoint<ICommand?>.WriteOnly(next => route.ReplaceCommand(next)),
            new BindingOptions<ICommand?, ICommand?>());
        route.AddCleanup(sub.Dispose);
        return action;
    }

    /// <summary>Registers a parameterized command bound to a replaceable <see cref="BindingEndpoint{T}"/>.</summary>
    public SimpleAction AddCommand<T>(
        string name,
        ActionParameter<T> parameter,
        BindingEndpoint<ICommand?> commandEndpoint,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(commandEndpoint);
        var effectiveLifetime = ResolveRouteLifetime(routeLifetime);
        var initial = commandEndpoint.Read();
        var action = Register(
            name,
            parameter.VariantType,
            execute: (route, args) =>
            {
                var value = parameter.Decode(RequireParameter(args, name));
                if (!route.IsGloballyExecutable())
                    return;
                if (route.CurrentCommand is { } current && current.CanExecute(value))
                    current.Execute(value);
            },
            canExecuteGlobally: globalCanExecute,
            command: initial,
            routeLifetime: effectiveLifetime,
            globalCanExecuteFromCommand: cmd =>
            {
                if (cmd is null)
                    return false;
                if (globalCanExecute is not null)
                    return globalCanExecute();
                return ExtractGlobalPredicate<T>(cmd)?.Invoke() ?? true;
            },
            targetValidator: (cmd, arg) => cmd is not null && TryDecodeObject(parameter, arg, out var typed) && cmd.CanExecute(typed),
            parameterDecoder: variant => parameter.TryDecode(variant, out var decoded) ? (true, decoded) : (false, null));

        var route = routes[name];
        var sub = Binding.Connect(
            effectiveLifetime,
            dispatcher,
            commandEndpoint,
            BindingEndpoint<ICommand?>.WriteOnly(next => route.ReplaceCommand(next)),
            new BindingOptions<ICommand?, ICommand?>());
        route.AddCleanup(sub.Dispose);
        return action;
    }

    /// <summary>Atomically swaps the <see cref="ICommand"/> backing an existing registered action.</summary>
    public void ReplaceCommand(string name, ICommand? command)
    {
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed || !lifetime.IsActive, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!routes.TryGetValue(name, out var route))
            throw new KeyNotFoundException($"No action named '{name}' is registered in this ActionScope.");
        route.ReplaceCommand(command);
    }

    /// <summary>Registers a parameterless stateful boolean toggle action suitable for check buttons and toggle menu items.</summary>
    public SimpleAction AddToggle(
        string name,
        bool initialState,
        System.Action<bool> execute,
        Func<bool>? canExecute = null,
        LifetimeScope? routeLifetime = null,
        string? shortcut = null,
        CommandMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        using var initial = Variant.NewBoolean(initialState);
        void Change(SimpleAction native, Variant value)
        {
            if (canExecute?.Invoke() == false)
                return;
            var next = ActionParameter<bool>.Boolean.Decode(value);
            using var currentVariant = native.GetState();
            var current = currentVariant is not null && ActionParameter<bool>.Boolean.TryDecode(currentVariant, out var parsed)
                ? parsed
                : initialState;
            if (next == current)
                return;
            execute(next);
            native.SetState(value);
        }

        return Register(
            name,
            parameterType: null,
            execute: (route, args) =>
            {
                RejectUnexpectedParameter(args, name);
                if (!route.IsGloballyExecutable() || route.Action is not { } native)
                    return;
                using var currentVariant = native.GetState();
                var current = currentVariant is not null && ActionParameter<bool>.Boolean.TryDecode(currentVariant, out var parsed)
                    ? parsed
                    : initialState;
                using var toggled = Variant.NewBoolean(!current);
                Change(native, toggled);
            },
            canExecuteGlobally: canExecute ?? (static () => true),
            command: null,
            routeLifetime: routeLifetime,
            state: initial,
            changeState: Change,
            shortcut: shortcut,
            metadata: metadata);
    }

    /// <summary>Registers a parameterless stateful boolean toggle synchronized two-way with a <see cref="BindingEndpoint{T}"/>.</summary>
    public SimpleAction AddToggle(
        string name,
        BindingEndpoint<bool> stateEndpoint,
        Func<bool>? canExecute = null,
        LifetimeScope? routeLifetime = null,
        string? shortcut = null,
        CommandMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(stateEndpoint);
        var writeState = stateEndpoint.Write
            ?? throw new ArgumentException("Toggle state endpoint must be writable.", nameof(stateEndpoint));
        var effectiveLifetime = ResolveRouteLifetime(routeLifetime);
        var initialState = stateEndpoint.Read();
        var syncing = false;
        SimpleAction? actionRef = null;

        var action = AddToggle(
            name,
            initialState,
            next =>
            {
                if (syncing)
                    return;
                syncing = true;
                try
                {
                    writeState(next);
                }
                finally
                {
                    syncing = false;
                }
            },
            canExecute,
            effectiveLifetime,
            shortcut,
            metadata);
        actionRef = action;

        var sub = Binding.Connect(
            effectiveLifetime,
            dispatcher,
            stateEndpoint,
            BindingEndpoint<bool>.WriteOnly(value =>
            {
                if (syncing || actionRef is null)
                    return;
                using var currentVariant = actionRef.GetState();
                if (currentVariant is not null && ActionParameter<bool>.Boolean.TryDecode(currentVariant, out var current) && current == value)
                    return;
                using var encoded = Variant.NewBoolean(value);
                actionRef.SetState(encoded);
            }),
            new BindingOptions<bool, bool>());
        routes[name].AddCleanup(sub.Dispose);
        return action;
    }

    public SimpleAction AddToggle<TSource>(
        string name,
        TSource source,
        Func<TSource, bool> property,
        Func<bool>? canExecute = null,
        LifetimeScope? routeLifetime = null,
        string? shortcut = null)
        where TSource : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(property);
        throw new NotSupportedException(
            $"Toggle property selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda (for example s => s.Enabled) with Giral.Generator enabled, or pass BindingEndpoint<bool>.");
    }

    public SimpleAction AddStateful<T>(
        string name,
        ActionParameter<T> parameter,
        T initialState,
        System.Action<T> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(execute);
        return AddStateful(name, parameter, initialState, (value, _) => execute(value), canExecute, globalCanExecute, routeLifetime);
    }

    public SimpleAction AddStateful<T>(
        string name,
        ActionParameter<T> parameter,
        T initialState,
        System.Action<T, T> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(execute);
        using var initial = parameter.Encode(initialState);
        if (canExecute?.Invoke(initialState) == false)
            throw new ArgumentException("The initial state must satisfy the action state predicate.", nameof(initialState));

        void Change(SimpleAction native, Variant value)
        {
            var proposed = parameter.Decode(value);
            if (globalCanExecute?.Invoke() == false)
                return;
            if (canExecute?.Invoke(proposed) == false)
                return;
            using var current = native.GetState()!;
            execute(proposed, parameter.Decode(current));
            native.SetState(value);
        }

        return Register(
            name,
            parameter.VariantType,
            execute: (route, args) =>
            {
                var parameterVariant = RequireParameter(args, name);
                if (!route.IsGloballyExecutable() || route.Action is not { } native)
                    return;
                Change(native, parameterVariant);
            },
            canExecuteGlobally: globalCanExecute ?? (static () => true),
            command: null,
            routeLifetime: routeLifetime,
            state: initial,
            changeState: Change,
            targetValidator: (_, arg) =>
                TryDecodeObject(parameter, arg, out var typed) && (canExecute?.Invoke(typed) ?? true),
            parameterDecoder: variant => parameter.TryDecode(variant, out var decoded) ? (true, decoded) : (false, null));
    }

    /// <summary>Registers a typed stateful action synchronized two-way with a <see cref="BindingEndpoint{T}"/>.</summary>
    public SimpleAction AddStateful<T>(
        string name,
        ActionParameter<T> parameter,
        BindingEndpoint<T> stateEndpoint,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(stateEndpoint);
        var writeState = stateEndpoint.Write
            ?? throw new ArgumentException("Stateful action endpoint must be writable.", nameof(stateEndpoint));
        var effectiveLifetime = ResolveRouteLifetime(routeLifetime);
        var initialState = stateEndpoint.Read();
        var syncing = false;
        SimpleAction? actionRef = null;

        var action = AddStateful(
            name,
            parameter,
            initialState,
            (next, _) =>
            {
                if (syncing)
                    return;
                syncing = true;
                try
                {
                    writeState(next);
                }
                finally
                {
                    syncing = false;
                }
            },
            canExecute,
            globalCanExecute,
            effectiveLifetime);
        actionRef = action;

        var sub = Binding.Connect(
            effectiveLifetime,
            dispatcher,
            stateEndpoint,
            BindingEndpoint<T>.WriteOnly(value =>
            {
                if (syncing || actionRef is null)
                    return;
                using var currentVariant = actionRef.GetState();
                if (currentVariant is not null && parameter.TryDecode(currentVariant, out var current) &&
                    EqualityComparer<T>.Default.Equals(current, value))
                    return;
                using var encoded = parameter.Encode(value);
                actionRef.SetState(encoded);
            }),
            new BindingOptions<T, T>());
        routes[name].AddCleanup(sub.Dispose);
        return action;
    }

    [OverloadResolutionPriority(1)]
    public SimpleAction AddAsync<T>(
        string name,
        ActionParameter<T> parameter,
        Func<T, CancellationToken, ValueTask> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(execute);
        var parentLifetime = ResolveRouteLifetime(routeLifetime);
        var child = parentLifetime.CreateChild();
        var operation = CreateOperation(child, execute, policy);
        var gateWhileRunning = disableWhileRunning && policy == OperationPolicy.Exclusive;
        try
        {
            var action = Register(
                name,
                parameter.VariantType,
                execute: (route, args) =>
                {
                    var decoded = parameter.Decode(RequireParameter(args, name));
                    if (!route.IsGloballyExecutable())
                        return;
                    if (canExecute?.Invoke(decoded) == false)
                        return;
                    Observe(operation.RunAsync(decoded), child, name);
                },
                canExecuteGlobally: () =>
                    (!gateWhileRunning || !operation.IsRunning) &&
                    (globalCanExecute?.Invoke() ?? true),
                command: null,
                routeLifetime: parentLifetime,
                targetValidator: (_, arg) =>
                    (!gateWhileRunning || !operation.IsRunning) &&
                    TryDecodeObject(parameter, arg, out var typed) &&
                    (canExecute?.Invoke(typed) ?? true),
                parameterDecoder: variant => parameter.TryDecode(variant, out var decoded) ? (true, decoded) : (false, null));

            var route = routes[name];
            if (gateWhileRunning)
            {
                PropertyChangedEventHandler runningChanged = (_, e) =>
                {
                    if (e.PropertyName == nameof(ScopedOperation<T, bool>.IsRunning))
                        route.UpdateEnabled();
                };
                operation.PropertyChanged += runningChanged;
                route.AddCleanup(() => operation.PropertyChanged -= runningChanged);
            }
            route.AddCleanup(() => { operation.Cancel(); child.Retire(); });
            return action;
        }
        catch { operation.Cancel(); child.Retire(); throw; }
    }

    public SimpleAction AddAsync<T>(
        string name,
        ActionParameter<T> parameter,
        Func<T, CancellationToken, Task> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return AddAsync(
            name,
            parameter,
            (arg, ct) => new ValueTask(execute(arg, ct)),
            policy,
            canExecute,
            globalCanExecute,
            disableWhileRunning,
            routeLifetime);
    }

    [OverloadResolutionPriority(1)]
    public SimpleAction AddAsync(
        string name,
        Func<CancellationToken, ValueTask> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<bool>? canExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null,
        string? shortcut = null,
        CommandMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        var parentLifetime = ResolveRouteLifetime(routeLifetime);
        var child = parentLifetime.CreateChild();
        var operation = new ScopedOperation(child, dispatcher, execute, policy, default, default, null, ErrorSubsystem.Action);
        var gateWhileRunning = disableWhileRunning && policy == OperationPolicy.Exclusive;
        try
        {
            var action = Register(
                name,
                parameterType: null,
                execute: (route, args) =>
                {
                    RejectUnexpectedParameter(args, name);
                    if (!route.IsGloballyExecutable())
                        return;
                    Observe(operation.RunAsync(), child, name);
                },
                canExecuteGlobally: () =>
                    (!gateWhileRunning || !operation.IsRunning) &&
                    (canExecute?.Invoke() ?? true),
                command: null,
                routeLifetime: parentLifetime,
                shortcut: shortcut,
                metadata: metadata);

            var route = routes[name];
            if (gateWhileRunning)
            {
                PropertyChangedEventHandler runningChanged = (_, e) =>
                {
                    if (e.PropertyName == nameof(ScopedOperation.IsRunning))
                        route.UpdateEnabled();
                };
                operation.PropertyChanged += runningChanged;
                route.AddCleanup(() => operation.PropertyChanged -= runningChanged);
            }
            route.AddCleanup(() => { operation.Cancel(); child.Retire(); });
            return action;
        }
        catch { operation.Cancel(); child.Retire(); throw; }
    }

    public SimpleAction AddAsync(
        string name,
        Func<CancellationToken, Task> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<bool>? canExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null,
        string? shortcut = null,
        CommandMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return AddAsync(
            name,
            ct => new ValueTask(execute(ct)),
            policy,
            canExecute,
            disableWhileRunning,
            routeLifetime,
            shortcut,
            metadata);
    }

    [OverloadResolutionPriority(1)]
    public SimpleAction AddAsync(
        string name,
        Func<string, CancellationToken, ValueTask> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<string, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null) =>
        AddAsync(name, ActionParameter.String, execute, policy, canExecute, globalCanExecute, disableWhileRunning, routeLifetime);

    public SimpleAction AddAsync(
        string name,
        Func<string, CancellationToken, Task> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<string, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null) =>
        AddAsync(name, ActionParameter.String, execute, policy, canExecute, globalCanExecute, disableWhileRunning, routeLifetime);

    [OverloadResolutionPriority(1)]
    public SimpleAction AddAsync(
        string name,
        Func<int, CancellationToken, ValueTask> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<int, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null) =>
        AddAsync(name, ActionParameter.Int32, execute, policy, canExecute, globalCanExecute, disableWhileRunning, routeLifetime);

    public SimpleAction AddAsync(
        string name,
        Func<int, CancellationToken, Task> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<int, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null) =>
        AddAsync(name, ActionParameter.Int32, execute, policy, canExecute, globalCanExecute, disableWhileRunning, routeLifetime);

    [OverloadResolutionPriority(1)]
    public SimpleAction AddAsync<TEnum>(
        string name,
        Func<TEnum, CancellationToken, ValueTask> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<TEnum, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null)
        where TEnum : struct, Enum =>
        AddAsync(name, ActionParameter.Enum<TEnum>(), execute, policy, canExecute, globalCanExecute, disableWhileRunning, routeLifetime);

    public SimpleAction AddAsync<TEnum>(
        string name,
        Func<TEnum, CancellationToken, Task> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<TEnum, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        bool disableWhileRunning = true,
        LifetimeScope? routeLifetime = null)
        where TEnum : struct, Enum =>
        AddAsync(name, ActionParameter.Enum<TEnum>(), execute, policy, canExecute, globalCanExecute, disableWhileRunning, routeLifetime);

    /// <summary>
    /// Integrates an external async <see cref="ICommand"/> (such as an <c>IAsyncRelayCommand</c> or <see cref="AsyncActionCommand"/>)
    /// while tracking its async completion, cancellation on teardown, and unhandled error reporting via <see cref="ErrorSubsystem.Action"/>.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SimpleAction AddExternalAsyncCommand(
        string name,
        ICommand command,
        Func<Task> executeAsync,
        System.Action? cancel = null,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(executeAsync);
        var parentLifetime = ResolveRouteLifetime(routeLifetime);
        var child = parentLifetime.CreateChild();
        var action = Register(
            name,
            parameterType: null,
            execute: (route, args) =>
            {
                RejectUnexpectedParameter(args, name);
                if (route.CurrentCommand is { } current && current.CanExecute(null))
                {
                    child.Run(
                        async _ => await executeAsync().ConfigureAwait(false),
                        ErrorSubsystem.Action,
                        "ExecuteAsync",
                        name);
                }
            },
            canExecuteGlobally: null,
            command: command,
            routeLifetime: parentLifetime,
            globalCanExecuteFromCommand: cmd => cmd?.CanExecute(null) ?? false,
            targetValidator: (cmd, _) => cmd?.CanExecute(null) ?? false);
        routes[name].AddCleanup(() =>
        {
            if (cancel is not null)
            {
                try { cancel(); }
                catch (Exception ex) { parentLifetime.Report(ex, ErrorSubsystem.Action, "Cancel", ErrorPhase.Teardown, name); }
            }
            child.Retire();
        });
        return action;
    }

    /// <summary>
    /// Integrates a parameterized external async <see cref="ICommand"/> (such as <c>IAsyncRelayCommand&lt;T&gt;</c>)
    /// with honest global availability and activation-time argument validation.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SimpleAction AddExternalAsyncCommand<T>(
        string name,
        ActionParameter<T> parameter,
        ICommand command,
        Func<T, Task> executeAsync,
        System.Action? cancel = null,
        Func<bool>? globalCanExecute = null,
        LifetimeScope? routeLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(executeAsync);
        var parentLifetime = ResolveRouteLifetime(routeLifetime);
        var child = parentLifetime.CreateChild();
        var action = Register(
            name,
            parameter.VariantType,
            execute: (route, args) =>
            {
                var value = parameter.Decode(RequireParameter(args, name));
                if (!route.IsGloballyExecutable())
                    return;
                if (route.CurrentCommand is { } current && current.CanExecute(value))
                {
                    child.Run(
                        async _ => await executeAsync(value).ConfigureAwait(false),
                        ErrorSubsystem.Action,
                        "ExecuteAsync",
                        name);
                }
            },
            canExecuteGlobally: globalCanExecute,
            command: command,
            routeLifetime: parentLifetime,
            globalCanExecuteFromCommand: cmd => cmd is not null && (globalCanExecute?.Invoke() ?? true),
            targetValidator: (cmd, arg) => cmd is not null && TryDecodeObject(parameter, arg, out var typed) && cmd.CanExecute(typed),
            parameterDecoder: variant => parameter.TryDecode(variant, out var decoded) ? (true, decoded) : (false, null));
        routes[name].AddCleanup(() =>
        {
            if (cancel is not null)
            {
                try { cancel(); }
                catch (Exception ex) { parentLifetime.Report(ex, ErrorSubsystem.Action, "Cancel", ErrorPhase.Teardown, name); }
            }
            child.Retire();
        });
        return action;
    }

    /// <summary>Evaluates whether the named action can execute for <paramref name="target"/> right now.</summary>
    public bool CanExecuteTarget<T>(string name, T target)
    {
        dispatcher.VerifyAccess();
        if (disposed || !lifetime.IsActive || !routes.TryGetValue(name, out var route))
            return false;
        return route.CanExecuteTarget(target);
    }

    /// <summary>Validates <paramref name="target"/> and activates the named parameterized action only if executable.</summary>
    public bool TryActivate<T>(string name, ActionParameter<T> parameter, T target)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        dispatcher.VerifyAccess();
        if (disposed || !lifetime.IsActive || !routes.TryGetValue(name, out var route))
            return false;
        if (!route.IsParameterTypeCompatible(parameter.VariantType) || !route.CanExecuteTarget(target) || route.Action is not { } native)
            return false;
        using var variant = parameter.Encode(target);
        native.Activate(variant);
        return true;
    }

    /// <summary>
    /// Safely validates <paramref name="parameter"/> against the action's declared GVariant type before activating,
    /// returning <see langword="false"/> if the action is unavailable or invalid.
    /// </summary>
    public bool TryActivate(string name, Variant? parameter = null)
    {
        dispatcher.VerifyAccess();
        if (disposed || !lifetime.IsActive || !routes.TryGetValue(name, out var route))
            return false;
        if (!route.IsParameterCompatible(parameter) || !route.IsGloballyExecutable() || route.Action is not { } native)
            return false;
        if (!route.TryDecodeVariant(parameter, out var decoded) || !route.CanExecuteTarget(decoded))
            return false;
        native.Activate(parameter);
        return true;
    }

    /// <summary>
    /// Validates <paramref name="parameter"/> and activates the named action, reporting malformed or mismatched
    /// native parameters to <see cref="ErrorSubsystem.Action"/> without triggering GLib assertion criticals.
    /// </summary>
    public void Activate(string name, Variant? parameter = null)
    {
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed || !lifetime.IsActive, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!routes.TryGetValue(name, out var route) || !route.IsActive)
            return;
        if (!route.IsParameterCompatible(parameter))
        {
            var msg = route.ExpectedSignature is { } sig
                ? $"Action '{name}' requires GVariant type '{sig}', but received '{parameter?.GetTypeString() ?? "null"}'."
                : $"Action '{name}' does not accept parameters.";
            lifetime.Report(new ArgumentException(msg, nameof(parameter)), ErrorSubsystem.Action, "Activate", ErrorPhase.Execution, name);
            return;
        }
        route.Action?.Activate(parameter);
    }

    /// <summary>Manually refreshes enabled states and target sensitivity bindings for the named action.</summary>
    public void Refresh(string name)
    {
        dispatcher.VerifyAccess();
        if (!disposed && routes.TryGetValue(name, out var route))
            route.UpdateEnabled();
    }

    /// <summary>Manually refreshes enabled states and target sensitivity bindings for all registered actions.</summary>
    public void RefreshAll()
    {
        dispatcher.VerifyAccess();
        if (disposed)
            return;
        foreach (var route in routes.Values.ToArray())
            route.UpdateEnabled();
    }

    /// <summary>
    /// Binds a widget's <see cref="Widget.Sensitive"/> property to a specific target argument of a parameterized action,
    /// overriding GTK's single global action enabled state when per-target availability varies.
    /// </summary>
    public IDisposable BindSensitivity<T>(
        Widget widget,
        string actionName,
        ActionParameter<T> parameter,
        T target,
        LifetimeScope? bindingLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionName);
        ArgumentNullException.ThrowIfNull(parameter);
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed || !lifetime.IsActive, this);
        if (!routes.TryGetValue(actionName, out var route))
            throw new KeyNotFoundException($"No action named '{actionName}' is registered in this ActionScope.");

        var effectiveLifetime = ResolveRouteLifetime(bindingLifetime);
        return route.BindTargetSensitivity(widget, () => (true, target), effectiveLifetime);
    }

    /// <summary>
    /// Binds a <see cref="Gtk.Actionable"/> widget's <see cref="Widget.Sensitive"/> property to its current
    /// <c>action-target</c> value on the named parameterized action.
    /// </summary>
    public IDisposable BindActionableSensitivity(
        Widget widget,
        string actionName,
        LifetimeScope? bindingLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionName);
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed || !lifetime.IsActive, this);
        if (widget is not Actionable actionable)
            throw new ArgumentException($"Widget '{widget.GetType().Name}' does not implement Gtk.Actionable.", nameof(widget));
        if (!routes.TryGetValue(actionName, out var route))
            throw new KeyNotFoundException($"No action named '{actionName}' is registered in this ActionScope.");

        var effectiveLifetime = ResolveRouteLifetime(bindingLifetime);
        return route.BindActionableSensitivity(widget, actionable, effectiveLifetime);
    }

    /// <summary>
    /// Binds any widget's <see cref="Widget.Sensitive"/> property directly to an <see cref="ICommand"/> evaluated with <paramref name="target"/>.
    /// </summary>
    public static IDisposable BindSensitivity<T>(
        Widget widget,
        ICommand command,
        T target,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);
        return new StandaloneSensitivityBinding<T>(widget, command, target, lifetime, dispatcher);
    }

    public bool Remove(string name)
    {
        dispatcher.VerifyAccess();
        if (!routes.Remove(name, out var route))
            return false;
        route.Dispose();
        actionMap.RemoveAction(name);
        return true;
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (disposed)
            return;
        disposed = true;
        List<Exception>? errors = null;
        try { lifetimeRegistration.Dispose(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }

        foreach (var route in routes.Values.ToArray())
        {
            try { route.Dispose(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        foreach (var name in routes.Keys.ToArray())
        {
            try { actionMap.RemoveAction(name); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        routes.Clear();
        try { detach?.Invoke(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }

        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private LifetimeScope ResolveRouteLifetime(LifetimeScope? routeLifetime)
    {
        var effective = routeLifetime ?? lifetime;
        ObjectDisposedException.ThrowIf(!effective.IsActive, effective);
        return effective;
    }

    private void RemoveOwnedRoute(string name, Route expected)
    {
        if (disposed)
            return;
        if (routes.TryGetValue(name, out var existing) && ReferenceEquals(existing, expected))
        {
            routes.Remove(name);
            existing.Dispose();
            actionMap.RemoveAction(name);
        }
    }

    private ScopedOperation<T, bool> CreateOperation<T>(
        LifetimeScope scope,
        Func<T, CancellationToken, ValueTask> execute,
        OperationPolicy policy) =>
        new(
            scope,
            dispatcher,
            async (value, token) =>
            {
                await execute(value, token).ConfigureAwait(false);
                return true;
            },
            _ => { },
            policy,
            releaseUndelivered: null,
            ErrorSubsystem.Action);

    private static Variant RequireParameter(SimpleAction.ActivateSignalArgs args, string name) =>
        args.Parameter ?? throw new ArgumentException($"Action '{name}' requires a typed parameter.");

    private static void RejectUnexpectedParameter(SimpleAction.ActivateSignalArgs args, string name)
    {
        if (args.Parameter is not null)
            throw new ArgumentException($"Action '{name}' does not accept a parameter.");
    }

    private static Func<bool>? ExtractGlobalPredicate<T>(ICommand command) => command switch
    {
        ActionCommand<T> typed => typed.CanExecuteGlobally,
        AsyncActionCommand<T> typedAsync => typedAsync.CanExecuteGlobally,
        _ => null
    };

    private static bool TryDecodeObject<T>(ActionParameter<T> parameter, object? arg, out T value)
    {
        if (arg is T typed)
        {
            if (parameter.IsValidValueOrDefault(typed))
            {
                value = typed;
                return true;
            }
        }
        else if (arg is null && default(T) is null)
        {
            value = default!;
            return parameter.IsValidValueOrDefault(value);
        }
        value = default!;
        return false;
    }

    private static void Observe(Task<OperationDisposition> task, LifetimeScope scope, string name) =>
        _ = ObserveAsync(task, scope, name);

    private static async Task ObserveAsync(Task<OperationDisposition> task, LifetimeScope scope, string name)
    {
        try { await task; }
        catch (Exception ex) { scope.Report(ex, ErrorSubsystem.Action, "ExecuteAsync", ErrorPhase.Execution, name); }
    }

    private SimpleAction Register(
        string name,
        VariantType? parameterType,
        System.Action<Route, SimpleAction.ActivateSignalArgs> execute,
        Func<bool>? canExecuteGlobally,
        ICommand? command,
        LifetimeScope? routeLifetime = null,
        Variant? state = null,
        System.Action<SimpleAction, Variant>? changeState = null,
        Func<ICommand?, bool>? globalCanExecuteFromCommand = null,
        Func<ICommand?, object?, bool>? targetValidator = null,
        Func<Variant?, (bool Ok, object? Value)>? parameterDecoder = null,
        string? shortcut = null,
        CommandMetadata? metadata = null)
    {
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed || !lifetime.IsActive, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Gio.Functions.ActionNameIsValid(name))
            throw new ArgumentException($"Invalid Gio action name '{name}'. Action names may contain ASCII letters, digits, '.', and '-'.", nameof(name));
        if (routes.ContainsKey(name) || actionMap.LookupAction(name) is not null)
            throw new ArgumentException($"An action named '{name}' already exists.", nameof(name));

        var effectiveLifetime = ResolveRouteLifetime(routeLifetime);
        var native = state is null
            ? SimpleAction.New(name, parameterType)
            : SimpleAction.NewStateful(name, parameterType, state);
        var route = new Route(
            this,
            name,
            native,
            execute,
            canExecuteGlobally,
            command,
            effectiveLifetime,
            changeState,
            globalCanExecuteFromCommand,
            targetValidator,
            parameterDecoder);

        var added = false;
        try
        {
            native.OnActivate += route.Activate;
            if (changeState is not null)
                native.OnChangeState += route.ChangeState;
            actionMap.AddAction(native);
            added = true;
            routes.Add(name, route);
            route.Subscribe();

            if (registry is not null && Prefix is not null)
            {
                var detailedAction = QualifyName(name);
                var commandId = !string.IsNullOrWhiteSpace(metadata?.Id)
                    ? metadata!.Id!.Trim()
                    : registry.FindByAction(detailedAction)?.Id ?? detailedAction;
                var regHandle = registry.RegisterLiveActionScope(commandId, detailedAction, scopeKind, metadata, ownerType);
                route.AddCleanup(regHandle.Dispose);
            }

            var effectiveShortcut = shortcut ?? metadata?.DefaultShortcut;
            if (effectiveShortcut is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(effectiveShortcut);
                if (Prefix is null)
                    throw new InvalidOperationException("Cannot register a keyboard shortcut on an ActionScope without a prefix.");
                if (attachShortcut is null)
                    throw new NotSupportedException("This ActionScope is not bound to a Gtk.Application or Gtk.Widget for shortcut registration.");
                var shortcutCleanup = attachShortcut(name, effectiveShortcut, metadata);
                if (shortcutCleanup is not null)
                    route.AddCleanup(shortcutCleanup);
            }
            if (!ReferenceEquals(effectiveLifetime, lifetime))
            {
                var reg = effectiveLifetime.OnRetire(() => RemoveOwnedRoute(name, route));
                route.AddCleanup(reg.Dispose);
            }
            route.UpdateEnabled();
            return native;
        }
        catch
        {
            routes.Remove(name);
            route.Dispose();
            if (added)
                actionMap.RemoveAction(name);
            native.Dispose();
            throw;
        }
    }

    private sealed class Route : IDisposable
    {
        private ActionScope? owner;
        private readonly string name;
        private SimpleAction? action;
        private System.Action<Route, SimpleAction.ActivateSignalArgs>? execute;
        private Func<bool>? canExecuteGlobally;
        private ICommand? command;
        private LifetimeScope? routeLifetime;
        private System.Action<SimpleAction, Variant>? changeState;
        private Func<ICommand?, bool>? globalCanExecuteFromCommand;
        private Func<ICommand?, object?, bool>? targetValidator;
        private Func<Variant?, (bool Ok, object? Value)>? parameterDecoder;
        private bool active = true;
        private EventHandler? canExecuteChanged;
        private readonly List<System.Action> cleanups = [];
        private readonly List<System.Action> enabledObservers = [];

        public Route(
            ActionScope owner,
            string name,
            SimpleAction action,
            System.Action<Route, SimpleAction.ActivateSignalArgs> execute,
            Func<bool>? canExecuteGlobally,
            ICommand? command,
            LifetimeScope routeLifetime,
            System.Action<SimpleAction, Variant>? changeState,
            Func<ICommand?, bool>? globalCanExecuteFromCommand,
            Func<ICommand?, object?, bool>? targetValidator,
            Func<Variant?, (bool Ok, object? Value)>? parameterDecoder)
        {
            this.owner = owner;
            this.name = name;
            this.action = action;
            this.execute = execute;
            this.canExecuteGlobally = canExecuteGlobally;
            this.command = command;
            this.routeLifetime = routeLifetime;
            this.changeState = changeState;
            this.globalCanExecuteFromCommand = globalCanExecuteFromCommand;
            this.targetValidator = targetValidator;
            this.parameterDecoder = parameterDecoder;
            expectedVariantType = action.GetParameterType();
            expectedSignature = expectedVariantType?.PeekString();
        }

        private readonly VariantType? expectedVariantType;
        private readonly string? expectedSignature;

        public SimpleAction? Action => action;
        public ICommand? CurrentCommand => command;
        public string? ExpectedSignature => expectedSignature;
        public bool IsActive => active && owner is { lifetime.IsActive: true } && routeLifetime is { IsActive: true };

        public bool IsParameterTypeCompatible(VariantType? actualType) =>
            expectedVariantType is null ? actualType is null : actualType is not null && actualType.Equal(expectedVariantType);

        public bool IsParameterCompatible(Variant? value) =>
            expectedVariantType is null ? value is null : value is not null && value.IsOfType(expectedVariantType);

        public bool IsGloballyExecutable()
        {
            if (!IsActive)
                return false;
            if (globalCanExecuteFromCommand is not null)
                return globalCanExecuteFromCommand(command);
            return canExecuteGlobally?.Invoke() ?? true;
        }

        public bool CanExecuteTarget(object? target)
        {
            if (!IsGloballyExecutable())
                return false;
            if (targetValidator is not null)
                return targetValidator(command, target);
            return command is null || command.CanExecute(target);
        }

        public bool TryDecodeVariant(Variant? variant, out object? value)
        {
            if (parameterDecoder is null)
            {
                value = null;
                return variant is null;
            }
            var (ok, decoded) = parameterDecoder(variant);
            value = decoded;
            return ok;
        }

        public void Activate(SimpleAction sender, SimpleAction.ActivateSignalArgs args)
        {
            var currentOwner = owner;
            var currentExecute = execute;
            if (!IsActive || currentOwner is null || currentExecute is null)
                return;
            try { currentExecute(this, args); }
            catch (Exception ex) { currentOwner.lifetime.Report(ex, ErrorSubsystem.Action, "Activate", ErrorPhase.Execution, name); }
        }

        public void ChangeState(SimpleAction sender, SimpleAction.ChangeStateSignalArgs args)
        {
            var currentOwner = owner;
            var change = changeState;
            if (!IsActive || currentOwner is null || change is null || args.Value is not { } value)
                return;
            try { change(sender, value); }
            catch (Exception ex) { currentOwner.lifetime.Report(ex, ErrorSubsystem.Action, "ChangeState", ErrorPhase.Execution, name); }
        }

        public void ReplaceCommand(ICommand? next)
        {
            if (!active)
                return;
            if (ReferenceEquals(command, next))
            {
                UpdateEnabled();
                return;
            }
            if (command is not null && canExecuteChanged is not null)
            {
                try { command.CanExecuteChanged -= canExecuteChanged; }
                catch { }
            }
            command = next;
            if (command is not null && canExecuteChanged is not null)
                command.CanExecuteChanged += canExecuteChanged;
            UpdateEnabled();
        }

        public void UpdateEnabled()
        {
            var currentAction = action;
            var currentOwner = owner;
            if (!active || currentAction is null || currentOwner is null)
                return;
            try
            {
                currentAction.Enabled = IsGloballyExecutable();
            }
            catch (Exception ex)
            {
                currentOwner.lifetime.Report(ex, ErrorSubsystem.Action, "CanExecute", ErrorPhase.Execution, name);
            }
            NotifyEnabledObservers();
        }

        public IDisposable BindTargetSensitivity(Widget widget, Func<(bool HasValue, object? Value)> getTarget, LifetimeScope bindingLifetime)
        {
            var updating = false;
            var disposedHandle = false;
            void Refresh()
            {
                if (disposedHandle || updating || !active || !bindingLifetime.IsActive)
                    return;
                var (hasValue, target) = getTarget();
                var sensitive = hasValue && IsGloballyExecutable() && CanExecuteTarget(target);
                if (widget.GetSensitive() == sensitive)
                    return;
                updating = true;
                try { widget.SetSensitive(sensitive); }
                finally { updating = false; }
            }

            GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> notifySensitive = (_, _) => Refresh();
            GObject.Object.NotifySignal.Connect(widget, notifySensitive, detail: "sensitive");
            enabledObservers.Add(Refresh);
            void Cleanup()
            {
                if (disposedHandle)
                    return;
                disposedHandle = true;
                enabledObservers.Remove(Refresh);
                try { GObject.Object.NotifySignal.Disconnect(widget, notifySensitive); }
                catch { }
            }
            var retireReg = bindingLifetime.OnRetire(Cleanup);
            Refresh();
            return new SensitivityHandle(() =>
            {
                Cleanup();
                retireReg.Dispose();
            });
        }

        public IDisposable BindActionableSensitivity(Widget widget, Actionable actionable, LifetimeScope bindingLifetime)
        {
            var updating = false;
            var disposedHandle = false;
            void Refresh()
            {
                if (disposedHandle || updating || !active || !bindingLifetime.IsActive)
                    return;
                using var targetVariant = actionable.GetActionTargetValue();
                var sensitive = TryDecodeVariant(targetVariant, out var decoded) &&
                                IsGloballyExecutable() &&
                                CanExecuteTarget(decoded);
                if (widget.GetSensitive() == sensitive)
                    return;
                updating = true;
                try { widget.SetSensitive(sensitive); }
                finally { updating = false; }
            }

            GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> notifyTarget = (_, _) => Refresh();
            GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> notifySensitive = (_, _) => Refresh();
            GObject.Object.NotifySignal.Connect(widget, notifyTarget, detail: "action-target");
            GObject.Object.NotifySignal.Connect(widget, notifySensitive, detail: "sensitive");
            enabledObservers.Add(Refresh);
            void Cleanup()
            {
                if (disposedHandle)
                    return;
                disposedHandle = true;
                enabledObservers.Remove(Refresh);
                try { GObject.Object.NotifySignal.Disconnect(widget, notifyTarget); }
                catch { }
                try { GObject.Object.NotifySignal.Disconnect(widget, notifySensitive); }
                catch { }
            }
            var retireReg = bindingLifetime.OnRetire(Cleanup);
            Refresh();
            return new SensitivityHandle(() =>
            {
                Cleanup();
                retireReg.Dispose();
            });
        }

        private void NotifyEnabledObservers()
        {
            if (enabledObservers.Count == 0)
                return;
            foreach (var observer in enabledObservers.ToArray())
            {
                try { observer(); }
                catch (Exception ex) { owner?.lifetime.Report(ex, ErrorSubsystem.Action, "Sensitivity", ErrorPhase.Execution, name); }
            }
        }

        public void AddCleanup(System.Action cleanup) => cleanups.Add(cleanup);

        public void Dispose()
        {
            if (!active)
                return;
            active = false;
            var currentAction = action;
            var currentCommand = command;
            var changed = canExecuteChanged;
            var hadChangeState = changeState is not null;
            owner = null;
            command = null;
            routeLifetime = null;
            execute = null;
            changeState = null;
            canExecuteGlobally = null;
            globalCanExecuteFromCommand = null;
            targetValidator = null;
            parameterDecoder = null;
            action = null;
            canExecuteChanged = null;
            enabledObservers.Clear();

            List<Exception>? errors = null;
            if (currentAction is not null)
            {
                try { currentAction.Enabled = false; }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            foreach (var cleanup in cleanups.ToArray())
            {
                try { cleanup(); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            cleanups.Clear();
            if (currentCommand is not null && changed is not null)
            {
                try { currentCommand.CanExecuteChanged -= changed; }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            if (currentAction is not null)
            {
                try { currentAction.OnActivate -= Activate; }
                catch (Exception ex) { (errors ??= []).Add(ex); }
                if (hadChangeState)
                {
                    try { currentAction.OnChangeState -= ChangeState; }
                    catch (Exception ex) { (errors ??= []).Add(ex); }
                }
            }
            if (errors is { Count: 1 }) throw errors[0];
            if (errors is { Count: > 1 }) throw new AggregateException(errors);
        }

        public void Subscribe()
        {
            var weak = new WeakReference<Route>(this);
            canExecuteChanged = (_, _) =>
            {
                if (!weak.TryGetTarget(out var route))
                    return;
                var currentOwner = route.owner;
                if (currentOwner is null || !route.active)
                    return;
                if (currentOwner.dispatcher.CheckAccess())
                    route.UpdateEnabled();
                else
                {
                    try { currentOwner.dispatcher.Post(route.UpdateEnabled); }
                    catch (InvalidOperationException) when (!currentOwner.lifetime.IsActive) { }
                    catch (Exception ex) { currentOwner.lifetime.Report(ex, ErrorSubsystem.Action, "CanExecuteChanged", ErrorPhase.Execution, route.name); }
                }
            };
            if (command is not null)
                command.CanExecuteChanged += canExecuteChanged;
        }
    }

    private sealed class StandaloneSensitivityBinding<T> : IDisposable
    {
        private Widget? widget;
        private ICommand? command;
        private readonly T target;
        private readonly LifetimeScope lifetime;
        private readonly IUiDispatcher dispatcher;
        private readonly IDisposable retireReg;
        private EventHandler? handler;
        private bool disposed;

        public StandaloneSensitivityBinding(Widget widget, ICommand command, T target, LifetimeScope lifetime, IUiDispatcher dispatcher)
        {
            this.widget = widget;
            this.command = command;
            this.target = target;
            this.lifetime = lifetime;
            this.dispatcher = dispatcher;
            var weak = new WeakReference<StandaloneSensitivityBinding<T>>(this);
            handler = (_, _) =>
            {
                if (!weak.TryGetTarget(out var self) || self.disposed)
                    return;
                if (self.dispatcher.CheckAccess())
                    self.Update();
                else
                {
                    try { self.dispatcher.Post(self.Update); }
                    catch (InvalidOperationException) when (!self.lifetime.IsActive) { }
                }
            };
            command.CanExecuteChanged += handler;
            retireReg = lifetime.OnRetire(Dispose);
            Update();
        }

        private void Update()
        {
            if (disposed || widget is null || command is null || !lifetime.IsActive)
                return;
            widget.SetSensitive(command.CanExecute(target));
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (command is not null && handler is not null)
            {
                try { command.CanExecuteChanged -= handler; }
                catch { }
            }
            command = null;
            widget = null;
            handler = null;
            retireReg.Dispose();
        }
    }

    private sealed class SensitivityHandle(System.Action release) : IDisposable
    {
        private System.Action? release = release;
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }
}

internal static class ActionParameterValidationExtensions
{
    public static bool IsValidValueOrDefault<T>(this ActionParameter<T> parameter, T value)
    {
        try
        {
            using var encoded = parameter.Encode(value);
            return parameter.TryDecode(encoded, out _);
        }
        catch
        {
            return false;
        }
    }
}
