using System.Windows.Input;
using Gio;
using GLib;
using Gtk;

namespace Giral;

/// <summary>Owns native actions and their routes for a UI lifetime.</summary>
public sealed class ActionScope : IDisposable
{
    private readonly LifetimeScope lifetime;
    private readonly IUiDispatcher dispatcher;
    private readonly ActionMap actionMap;
    private readonly System.Action? detach;
    private readonly Dictionary<string, Route> routes = new(StringComparer.Ordinal);
    private readonly IDisposable lifetimeRegistration;
    private bool disposed;

    private ActionScope(LifetimeScope lifetime, IUiDispatcher dispatcher, ActionMap actionMap, System.Action? detach = null)
    {
        this.lifetime = lifetime;
        this.dispatcher = dispatcher;
        this.actionMap = actionMap;
        this.detach = detach;
        lifetimeRegistration = lifetime.OnRetire(Dispose);
    }

    public ActionMap Group => actionMap;

    public static ActionScope ForWidget(Widget widget, string prefix, LifetimeScope lifetime, IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        dispatcher.VerifyAccess();
        var group = SimpleActionGroup.New();
        var scope = new ActionScope(lifetime, dispatcher, group, () => widget.InsertActionGroup(prefix, null));
        widget.InsertActionGroup(prefix, group);
        return scope;
    }

    public static ActionScope ForActionMap(ActionMap map, LifetimeScope lifetime, IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(map);
        dispatcher.VerifyAccess();
        return new ActionScope(lifetime, dispatcher, map);
    }

    public SimpleAction Add(string name, ICommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Register(name, null, (_, _) => ExecuteCommand(command, null), () => command.CanExecute(null), command);
    }

    public SimpleAction Add<T>(string name, ActionParameter<T> parameter, ICommand command)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(command);
        return Register(name, VariantType.New(parameter.Signature), (_, args) =>
            ExecuteCommand(command, parameter.Decode(RequireParameter(args))), () => command.CanExecute(default(T)), command);
    }

    public SimpleAction Add<T>(string name, ActionParameter<T> parameter, System.Action<T> execute, Func<T, bool>? canExecute = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(execute);
        return Register(name, VariantType.New(parameter.Signature), (_, args) => execute(parameter.Decode(RequireParameter(args))),
            () => canExecute?.Invoke(default!) ?? true, null);
    }

    public SimpleAction AddStateful<T>(string name, ActionParameter<T> parameter, T initialState, System.Action<T> execute,
        Func<T, bool>? canExecute = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(execute);
        return AddStateful(name, parameter, initialState, (value, _) => execute(value), canExecute);
    }

    public SimpleAction AddStateful<T>(string name, ActionParameter<T> parameter, T initialState,
        System.Action<T, T> execute, Func<T, bool>? canExecute = null)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(execute);
        using var initial = parameter.Encode(initialState);
        if (canExecute?.Invoke(initialState) == false)
            throw new ArgumentException("The initial state must satisfy the action state predicate.", nameof(initialState));
        void Change(SimpleAction native, Variant value)
        {
            var proposed = parameter.Decode(value);
            if (canExecute?.Invoke(proposed) == false)
                return;
            using var current = native.GetState()!;
            execute(proposed, parameter.Decode(current));
            native.SetState(value);
        }
        return Register(name, VariantType.New(parameter.Signature), (native, args) =>
            Change(native, RequireParameter(args)), static () => true, null, initial, Change);
    }

    public SimpleAction AddAsync<T>(string name, ActionParameter<T> parameter,
        Func<T, CancellationToken, ValueTask> execute, OperationPolicy policy = OperationPolicy.Exclusive)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(execute);
        var child = lifetime.CreateChild();
        var operation = CreateOperation(child, execute, policy);
        try
        {
            var action = Register(name, VariantType.New(parameter.Signature), (sender, args) =>
                Observe(operation.RunAsync(parameter.Decode(RequireParameter(args))), child, name), () => true, null);
            routes[name].AddCleanup(() => { operation.Cancel(); child.Retire(); });
            return action;
        }
        catch { operation.Cancel(); child.Retire(); throw; }
    }

    public SimpleAction AddAsync(string name, Func<CancellationToken, ValueTask> execute,
        OperationPolicy policy = OperationPolicy.Exclusive)
    {
        ArgumentNullException.ThrowIfNull(execute);
        var child = lifetime.CreateChild();
        var operation = new ScopedOperation(child, dispatcher, execute, policy, default, default, null, ErrorSubsystem.Action);
        try
        {
            var action = Register(name, null, (_, _) => Observe(operation.RunAsync(), child, name), () => true, null);
            routes[name].AddCleanup(() => { operation.Cancel(); child.Retire(); });
            return action;
        }
        catch { operation.Cancel(); child.Retire(); throw; }
    }

    public bool Remove(string name)
    {
        dispatcher.VerifyAccess();
        if (!routes.Remove(name, out var route)) return false;
        route.Dispose();
        actionMap.RemoveAction(name);
        return true;
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (disposed) return;
        disposed = true;
        List<Exception>? errors = null;
        try { lifetimeRegistration.Dispose(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }

        foreach (var route in routes.Values)
        {
            try { route.Dispose(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        foreach (var name in routes.Keys)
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

    private ScopedOperation<T, bool> CreateOperation<T>(LifetimeScope scope, Func<T, CancellationToken, ValueTask> execute, OperationPolicy policy) =>
        new(scope, dispatcher, async (value, token) =>
        {
            await execute(value, token).ConfigureAwait(false);
            return true;
        }, _ => { }, policy, releaseUndelivered: null, ErrorSubsystem.Action);

    private static Variant RequireParameter(SimpleAction.ActivateSignalArgs args) =>
        args.Parameter ?? throw new ArgumentException("The action requires a typed parameter.");

    private static void Observe(Task<OperationDisposition> task, LifetimeScope scope, string name) =>
        _ = ObserveAsync(task, scope, name);

    private static async System.Threading.Tasks.Task ObserveAsync(Task<OperationDisposition> task, LifetimeScope scope, string name)
    {
        try { await task; }
        catch (Exception ex) { scope.Report(ex, ErrorSubsystem.Action, "ExecuteAsync", ErrorPhase.Execution, name); }
    }

    private SimpleAction Register(string name, VariantType? parameterType, System.Action<SimpleAction, SimpleAction.ActivateSignalArgs> execute,
        Func<bool> canExecute, ICommand? command, Variant? state = null, System.Action<SimpleAction, Variant>? changeState = null)
    {
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed || !lifetime.IsActive, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (routes.ContainsKey(name) || actionMap.LookupAction(name) is not null)
            throw new ArgumentException($"An action named '{name}' already exists.", nameof(name));
        var native = state is null ? SimpleAction.New(name, parameterType) : SimpleAction.NewStateful(name, parameterType, state);
        var route = new Route(this, name, native, execute, canExecute, command, changeState);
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
            route.UpdateEnabled();
            return native;
        }
        catch
        {
            routes.Remove(name);
            route.Dispose();
            if (added) actionMap.RemoveAction(name);
            native.Dispose();
            throw;
        }
    }

    private void ExecuteCommand(ICommand command, object? parameter)
    {
        if (command.CanExecute(parameter)) command.Execute(parameter);
    }

    private sealed class Route(ActionScope owner, string name, SimpleAction action,
        System.Action<SimpleAction, SimpleAction.ActivateSignalArgs> execute, Func<bool> canExecute, ICommand? command,
        System.Action<SimpleAction, Variant>? changeState) : IDisposable
    {
        private ActionScope? owner = owner;
        private readonly string name = name;
        private SimpleAction? action = action;
        private System.Action<SimpleAction, SimpleAction.ActivateSignalArgs>? execute = execute;
        private Func<bool>? canExecute = canExecute;
        private ICommand? command = command;
        private System.Action<SimpleAction, Variant>? changeState = changeState;
        private bool active = true;
        private EventHandler? canExecuteChanged;
        private readonly List<System.Action> cleanups = [];

        public void Activate(SimpleAction sender, SimpleAction.ActivateSignalArgs args)
        {
            var currentOwner = owner;
            var currentExecute = execute;
            if (!active || currentOwner is null || currentExecute is null || !currentOwner.lifetime.IsActive) return;
            try { currentExecute(sender, args); }
            catch (Exception ex) { currentOwner.lifetime.Report(ex, ErrorSubsystem.Action, "Activate", ErrorPhase.Execution, name); }
        }

        public void ChangeState(SimpleAction sender, SimpleAction.ChangeStateSignalArgs args)
        {
            var currentOwner = owner;
            var change = changeState;
            if (currentOwner?.lifetime.IsActive != true || change is null || args.Value is not { } value)
                return;
            try { change(sender, value); }
            catch (Exception ex) { currentOwner.lifetime.Report(ex, ErrorSubsystem.Action, "ChangeState", ErrorPhase.Execution, name); }
        }

        public void UpdateEnabled()
        {
            var currentAction = action;
            var currentOwner = owner;
            if (!active || currentAction is null || currentOwner is null) return;
            try { currentAction.Enabled = currentOwner.lifetime.IsActive && (canExecute?.Invoke() ?? false); }
            catch (Exception ex) { currentOwner.lifetime.Report(ex, ErrorSubsystem.Action, "CanExecute", ErrorPhase.Execution, name); }
        }

        public void AddCleanup(System.Action cleanup) => cleanups.Add(cleanup);

        public void Dispose()
        {
            if (!active) return;
            active = false;
            var currentAction = action;
            var currentCommand = command;
            var changed = canExecuteChanged;
            var hadChangeState = changeState is not null;
            owner = null;
            command = null;
            execute = null;
            changeState = null;
            canExecute = null;
            action = null;
            canExecuteChanged = null;

            List<Exception>? errors = null;
            if (currentAction is not null)
            {
                try { currentAction.Enabled = false; }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            foreach (var cleanup in cleanups)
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
            var currentCommand = command;
            if (currentCommand is null) return;
            var weak = new WeakReference<Route>(this);
            canExecuteChanged = (_, _) =>
            {
                if (!weak.TryGetTarget(out var route)) return;
                var currentOwner = route.owner;
                if (currentOwner is null) return;
                if (currentOwner.dispatcher.CheckAccess()) route.UpdateEnabled();
                else
                {
                    try { currentOwner.dispatcher.Post(route.UpdateEnabled); }
                    catch (InvalidOperationException) when (!currentOwner.lifetime.IsActive) { }
                    catch (Exception ex) { currentOwner.lifetime.Report(ex, ErrorSubsystem.Action, "CanExecuteChanged", ErrorPhase.Execution, route.name); }
                }
            };
            currentCommand.CanExecuteChanged += canExecuteChanged;
        }
    }
}
