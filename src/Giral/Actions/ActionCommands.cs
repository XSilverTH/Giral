using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Giral;

/// <summary>Identifies the logical activation scope of a command or shortcut.</summary>
public enum CommandScopeKind
{
    Application,
    Window,
    View,
    Activation,
    Item,
    Custom
}

/// <summary>Optional presentation, discovery, and shortcut metadata for a command or action.</summary>
public sealed record CommandMetadata
{
    public string? Id { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? Category { get; init; }
    public int CategoryOrder { get; init; }
    public int Order { get; init; }
    public string? DefaultShortcut { get; init; }
    public bool Remappable { get; init; } = true;
    public bool VisibleInOverview { get; init; } = true;
    public bool AllowBareKeys { get; init; }
    public ShortcutEditingPolicy EditingPolicy { get; init; } = ShortcutEditingPolicy.Auto;
    public Gtk.ShortcutScope ShortcutScope { get; init; } = Gtk.ShortcutScope.Local;
    public Gtk.PropagationPhase PropagationPhase { get; init; } = Gtk.PropagationPhase.Bubble;
    public bool ActiveOnly { get; init; }
    public string? ContextGroup { get; init; }
    public bool SyncMenuAccelerator { get; init; } = true;
}

/// <summary>Declares a method or <see cref="ICommand"/> property as a native Gio action on a view or view model.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
public sealed class ActionAttribute : Attribute
{
    public ActionAttribute() { }

    public ActionAttribute(string name) => Name = name;

    /// <summary>Optional action name (<c>"refresh"</c>) or detailed prefix.name (<c>"view.refresh"</c>, <c>"win.save"</c>, <c>"app.quit"</c>).</summary>
    public string? Name { get; }

    /// <summary>Name of a boolean property or method evaluating execution availability.</summary>
    public string? CanExecute { get; set; }

    /// <summary>Name of a parameterless boolean property or method evaluating global availability for parameterized actions.</summary>
    public string? GlobalCanExecute { get; set; }

    /// <summary>Name of a backing state property for stateful toggle or choice actions.</summary>
    public string? State { get; set; }

    /// <summary>Marks a parameterless boolean action as a stateful toggle.</summary>
    public bool IsToggle { get; set; }

    /// <summary>Execution policy for asynchronous action methods.</summary>
    public OperationPolicy Policy { get; set; } = OperationPolicy.Exclusive;

    /// <summary>Disables the native action while an exclusive async execution is running.</summary>
    public bool DisableWhileRunning { get; set; } = true;

    /// <summary>Explicit parameter CLR type when binding a non-generic <see cref="ICommand"/> property.</summary>
    public Type? ParameterType { get; set; }

    /// <summary>Optional GTK accelerator trigger bound to this action (for example <c>&lt;Control&gt;r</c> or <c>space|k</c>).</summary>
    public string? Shortcut { get; set; }

    /// <summary>Optional stable command/shortcut identifier for remapping and discovery. Defaults to the qualified action name.</summary>
    public string? ShortcutId { get; set; }

    /// <summary>Human-readable command title for shortcut overviews and keybinding UIs.</summary>
    public string? Title { get; set; }

    /// <summary>Optional human-readable subtitle or description.</summary>
    public string? Description { get; set; }

    /// <summary>Optional category/section title for grouping in shortcut overviews.</summary>
    public string? Category { get; set; }

    /// <summary>Display ordering hint for the category (lower values appear first).</summary>
    public int CategoryOrder { get; set; }

    /// <summary>Display ordering hint within the category (lower values appear first).</summary>
    public int Order { get; set; }

    /// <summary>Whether users may remap or clear this command's shortcut at runtime.</summary>
    public bool Remappable { get; set; } = true;

    /// <summary>Whether this command is eligible to appear in shortcut overview dialogs.</summary>
    public bool VisibleInOverview { get; set; } = true;

    /// <summary>Optional logical context group used to distinguish mutually exclusive views during conflict detection.</summary>
    public string? ContextGroup { get; set; }

    /// <summary>When <see langword="true"/>, binds the shortcut only while the owning view is logically active.</summary>
    public bool ActiveOnly { get; set; }

    /// <summary>When <see langword="true"/>, allows the shortcut to trigger even when a text input widget has focus.</summary>
    public bool AllowWhenEditing { get; set; }

    /// <summary>Controls how this shortcut interacts with focused text inputs. Overridden to <see cref="ShortcutEditingPolicy.AllowWhenEditing"/> when <see cref="AllowWhenEditing"/> is <see langword="true"/>.</summary>
    public ShortcutEditingPolicy EditingPolicy { get; set; } = ShortcutEditingPolicy.Auto;

    /// <summary>When <see langword="true"/>, allows unmodified or Shift-only printable triggers such as <c>k</c> or <c>space|k</c>.</summary>
    public bool AllowBareKeys { get; set; }

    /// <summary>Event propagation phase for this action's shortcut controller. Use <see cref="Gtk.PropagationPhase.Capture"/> for playback or canvas shortcuts that should intercept keys such as arrow keys or Space before child widgets or window focus navigation.</summary>
    public Gtk.PropagationPhase PropagationPhase { get; set; } = Gtk.PropagationPhase.Bubble;

    /// <summary>Excludes this member from convention-based action registration.</summary>
    public bool Ignore { get; set; }
}

/// <summary>Excludes a command property or method from convention-based action discovery.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
public sealed class ActionIgnoreAttribute : Attribute;

/// <summary>Declares a local or active-view keyboard shortcut for a view or action member.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Property, Inherited = true, AllowMultiple = true)]
public sealed class ShortcutAttribute : Attribute
{
    public ShortcutAttribute(string trigger, string? action = null)
    {
        Trigger = trigger;
        Action = action;
    }

    public string Trigger { get; }
    public string? Action { get; }
    public string? Key { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Category { get; set; }
    public int CategoryOrder { get; set; }
    public int Order { get; set; }
    public bool Remappable { get; set; } = true;
    public bool VisibleInOverview { get; set; } = true;
    public string? ContextGroup { get; set; }
    public bool ActiveOnly { get; set; }
    public bool AllowWhenEditing { get; set; }
    public ShortcutEditingPolicy EditingPolicy { get; set; } = ShortcutEditingPolicy.Auto;
    public bool AllowBareKeys { get; set; }
    public Gtk.ShortcutScope Scope { get; set; } = Gtk.ShortcutScope.Local;
    public Gtk.PropagationPhase PropagationPhase { get; set; } = Gtk.PropagationPhase.Bubble;
}

/// <summary>Simple synchronous <see cref="ICommand"/> implementation without external MVVM dependencies.</summary>
public sealed class ActionCommand : ICommand
{
    private readonly Action execute;
    private readonly Func<bool>? canExecute;

    public ActionCommand(Action execute, Func<bool>? canExecute = null)
    {
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter = null) => canExecute?.Invoke() ?? true;

    public void Execute(object? parameter = null)
    {
        if (CanExecute(parameter))
            execute();
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Typed synchronous <see cref="ICommand"/> implementation with strict argument validation.</summary>
public sealed class ActionCommand<T> : ICommand
{
    private readonly Action<T> execute;
    private readonly Func<T, bool>? canExecute;
    private readonly Func<bool>? globalCanExecute;

    public ActionCommand(
        Action<T> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null)
    {
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.canExecute = canExecute;
        this.globalCanExecute = globalCanExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecuteGlobally() => globalCanExecute?.Invoke() ?? true;

    public bool CanExecute(T parameter) =>
        CanExecuteGlobally() && (canExecute?.Invoke(parameter) ?? true);

    public bool CanExecute(object? parameter) =>
        TryConvertParameter(parameter, out var typed) && CanExecute(typed);

    public void Execute(T parameter)
    {
        if (CanExecute(parameter))
            execute(parameter);
    }

    public void Execute(object? parameter)
    {
        if (TryConvertParameter(parameter, out var typed) && CanExecute(typed))
            execute(typed);
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);

    private static bool TryConvertParameter(object? parameter, out T value)
    {
        if (parameter is T typed)
        {
            value = typed;
            return true;
        }
        if (parameter is null && default(T) is null)
        {
            value = default!;
            return true;
        }
        value = default!;
        return false;
    }
}

/// <summary>Lifetime-scoped asynchronous <see cref="ICommand"/> backed by <see cref="ScopedOperation"/>.</summary>
public sealed class AsyncActionCommand : ICommand, INotifyPropertyChanged, IDisposable
{
    private static readonly PropertyChangedEventArgs IsRunningChangedArgs = new(nameof(IsRunning));
    private static readonly PropertyChangedEventArgs HasErrorChangedArgs = new(nameof(HasError));
    private static readonly PropertyChangedEventArgs ErrorChangedArgs = new(nameof(Error));
    private static readonly PropertyChangedEventArgs ErrorMessageChangedArgs = new(nameof(ErrorMessage));
    private static readonly PropertyChangedEventArgs StatusChangedArgs = new(nameof(Status));
    private static readonly PropertyChangedEventArgs CanBeCanceledChangedArgs = new(nameof(CanBeCanceled));

    private readonly ScopedOperation operation;
    private readonly Func<bool>? canExecute;
    private readonly bool disableWhileRunning;
    private bool wasRunning;
    private bool disposed;

    [OverloadResolutionPriority(1)]
    public AsyncActionCommand(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<CancellationToken, ValueTask> execute,
        Func<bool>? canExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(execute);

        this.canExecute = canExecute;
        this.disableWhileRunning = disableWhileRunning;
        operation = new ScopedOperation(lifetime, dispatcher, execute, policy, default, default, onError, ErrorSubsystem.Action);
        operation.PropertyChanged += OnOperationPropertyChanged;
    }

    public AsyncActionCommand(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<CancellationToken, Task> execute,
        Func<bool>? canExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null)
        : this(
            lifetime,
            dispatcher,
            ct => new ValueTask(execute(ct)),
            canExecute,
            policy,
            disableWhileRunning,
            onError)
    {
    }

    public AsyncActionCommand(
        ViewContext context,
        Func<CancellationToken, Task> execute,
        Func<bool>? canExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null)
        : this(
            (context ?? throw new ArgumentNullException(nameof(context))).Lifetime,
            context.Dispatcher,
            execute,
            canExecute,
            policy,
            disableWhileRunning,
            onError)
    {
    }

    [OverloadResolutionPriority(1)]
    public AsyncActionCommand(
        ViewContext context,
        Func<CancellationToken, ValueTask> execute,
        Func<bool>? canExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null)
        : this(
            (context ?? throw new ArgumentNullException(nameof(context))).Lifetime,
            context.Dispatcher,
            execute,
            canExecute,
            policy,
            disableWhileRunning,
            onError)
    {
    }

    public bool IsRunning => operation.IsRunning;
    public bool HasError => operation.HasError;
    public Exception? Error => operation.Error;
    public string? ErrorMessage => operation.ErrorMessage;
    public AsyncOperationStatus Status => operation.Status;
    public OperationDisposition? LastDisposition => operation.LastDisposition;
    public bool CanBeCanceled => operation.IsRunning;
    public OperationPolicy Policy => operation.Policy;
    public bool DisableWhileRunning => disableWhileRunning;

    public event EventHandler? CanExecuteChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool CanExecute(object? parameter = null) =>
        !disposed &&
        (!disableWhileRunning || !operation.IsRunning) &&
        (canExecute?.Invoke() ?? true);

    public void Execute(object? parameter = null)
    {
        if (!CanExecute(parameter))
            return;
        operation.Trigger();
    }

    public Task<OperationDisposition> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        if (!CanExecute(null))
            return Task.FromResult(OperationDisposition.Rejected);
        return operation.RunAsync(cancellationToken);
    }

    public void Cancel() => operation.Cancel();

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        operation.PropertyChanged -= OnOperationPropertyChanged;
        operation.Cancel();
        RaiseCanExecuteChanged();
    }

    private void OnOperationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ScopedOperation.IsRunning):
                PropertyChanged?.Invoke(this, IsRunningChangedArgs);
                PropertyChanged?.Invoke(this, CanBeCanceledChangedArgs);
                var running = operation.IsRunning;
                if (wasRunning != running)
                {
                    wasRunning = running;
                    if (disableWhileRunning)
                        RaiseCanExecuteChanged();
                }
                break;
            case nameof(ScopedOperation.HasError):
                PropertyChanged?.Invoke(this, HasErrorChangedArgs);
                break;
            case nameof(ScopedOperation.Error):
                PropertyChanged?.Invoke(this, ErrorChangedArgs);
                break;
            case nameof(ScopedOperation.ErrorMessage):
                PropertyChanged?.Invoke(this, ErrorMessageChangedArgs);
                break;
            case nameof(ScopedOperation.Status):
                PropertyChanged?.Invoke(this, StatusChangedArgs);
                break;
        }
    }
}

/// <summary>Typed lifetime-scoped asynchronous <see cref="ICommand"/> backed by <see cref="ScopedOperation{TInput, TResult}"/>.</summary>
public sealed class AsyncActionCommand<T> : ICommand, INotifyPropertyChanged, IDisposable
{
    private static readonly PropertyChangedEventArgs IsRunningChangedArgs = new(nameof(IsRunning));
    private static readonly PropertyChangedEventArgs HasErrorChangedArgs = new(nameof(HasError));
    private static readonly PropertyChangedEventArgs ErrorChangedArgs = new(nameof(Error));
    private static readonly PropertyChangedEventArgs ErrorMessageChangedArgs = new(nameof(ErrorMessage));
    private static readonly PropertyChangedEventArgs StatusChangedArgs = new(nameof(Status));
    private static readonly PropertyChangedEventArgs CanBeCanceledChangedArgs = new(nameof(CanBeCanceled));

    private readonly ScopedOperation<T, bool> operation;
    private readonly Func<T, bool>? canExecute;
    private readonly Func<bool>? globalCanExecute;
    private readonly bool disableWhileRunning;
    private bool wasRunning;
    private bool disposed;

    [OverloadResolutionPriority(1)]
    public AsyncActionCommand(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<T, CancellationToken, ValueTask> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(execute);

        this.canExecute = canExecute;
        this.globalCanExecute = globalCanExecute;
        this.disableWhileRunning = disableWhileRunning;
        operation = new ScopedOperation<T, bool>(
            lifetime,
            dispatcher,
            async (arg, ct) =>
            {
                await execute(arg, ct).ConfigureAwait(false);
                return true;
            },
            publish: null,
            policy,
            ResultOwnership.Shared,
            releaseUndelivered: null,
            debounce: default,
            throttle: default,
            onError,
            ErrorSubsystem.Action);
        operation.PropertyChanged += OnOperationPropertyChanged;
    }

    public AsyncActionCommand(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<T, CancellationToken, Task> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null)
        : this(
            lifetime,
            dispatcher,
            (arg, ct) => new ValueTask(execute(arg, ct)),
            canExecute,
            globalCanExecute,
            policy,
            disableWhileRunning,
            onError)
    {
    }

    [OverloadResolutionPriority(1)]
    public AsyncActionCommand(
        ViewContext context,
        Func<T, CancellationToken, ValueTask> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null)
        : this(
            (context ?? throw new ArgumentNullException(nameof(context))).Lifetime,
            context.Dispatcher,
            execute,
            canExecute,
            globalCanExecute,
            policy,
            disableWhileRunning,
            onError)
    {
    }

    public AsyncActionCommand(
        ViewContext context,
        Func<T, CancellationToken, Task> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null)
        : this(
            (context ?? throw new ArgumentNullException(nameof(context))).Lifetime,
            context.Dispatcher,
            execute,
            canExecute,
            globalCanExecute,
            policy,
            disableWhileRunning,
            onError)
    {
    }

    public bool IsRunning => operation.IsRunning;
    public bool HasError => operation.HasError;
    public Exception? Error => operation.Error;
    public string? ErrorMessage => operation.ErrorMessage;
    public AsyncOperationStatus Status => operation.Status;
    public OperationDisposition? LastDisposition => operation.LastDisposition;
    public bool CanBeCanceled => operation.IsRunning;
    public OperationPolicy Policy => operation.Policy;
    public bool DisableWhileRunning => disableWhileRunning;

    public event EventHandler? CanExecuteChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool CanExecuteGlobally() =>
        !disposed &&
        (!disableWhileRunning || !operation.IsRunning) &&
        (globalCanExecute?.Invoke() ?? true);

    public bool CanExecute(T parameter) =>
        CanExecuteGlobally() && (canExecute?.Invoke(parameter) ?? true);

    public bool CanExecute(object? parameter) =>
        TryConvertParameter(parameter, out var typed) && CanExecute(typed);

    public void Execute(T parameter)
    {
        if (!CanExecute(parameter))
            return;
        operation.Trigger(parameter);
    }

    public void Execute(object? parameter)
    {
        if (TryConvertParameter(parameter, out var typed) && CanExecute(typed))
            operation.Trigger(typed);
    }

    public Task<OperationDisposition> ExecuteAsync(T parameter, CancellationToken cancellationToken = default)
    {
        if (!CanExecute(parameter))
            return Task.FromResult(OperationDisposition.Rejected);
        return operation.RunAsync(parameter, cancellationToken);
    }

    public void Cancel() => operation.Cancel();

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        operation.PropertyChanged -= OnOperationPropertyChanged;
        operation.Cancel();
        RaiseCanExecuteChanged();
    }

    private static bool TryConvertParameter(object? parameter, out T value)
    {
        if (parameter is T typed)
        {
            value = typed;
            return true;
        }
        if (parameter is null && default(T) is null)
        {
            value = default!;
            return true;
        }
        value = default!;
        return false;
    }

    private void OnOperationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ScopedOperation<T, bool>.IsRunning):
                PropertyChanged?.Invoke(this, IsRunningChangedArgs);
                PropertyChanged?.Invoke(this, CanBeCanceledChangedArgs);
                var running = operation.IsRunning;
                if (wasRunning != running)
                {
                    wasRunning = running;
                    if (disableWhileRunning)
                        RaiseCanExecuteChanged();
                }
                break;
            case nameof(ScopedOperation<T, bool>.HasError):
                PropertyChanged?.Invoke(this, HasErrorChangedArgs);
                break;
            case nameof(ScopedOperation<T, bool>.Error):
                PropertyChanged?.Invoke(this, ErrorChangedArgs);
                break;
            case nameof(ScopedOperation<T, bool>.ErrorMessage):
                PropertyChanged?.Invoke(this, ErrorMessageChangedArgs);
                break;
            case nameof(ScopedOperation<T, bool>.Status):
                PropertyChanged?.Invoke(this, StatusChangedArgs);
                break;
        }
    }
}
