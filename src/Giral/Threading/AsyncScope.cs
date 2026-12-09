using System.Runtime.CompilerServices;

namespace Giral;

/// <summary>
/// High-level facade for lifetime-scoped asynchronous operations, coalescing, timers,
/// idle callbacks, frame callbacks, and UI dispatch.
/// </summary>
public sealed class AsyncScope
{
    private readonly ErrorSubsystem subsystem;

    public AsyncScope(LifetimeScope lifetime, IUiDispatcher dispatcher)
        : this(lifetime, dispatcher, ErrorSubsystem.Lifetime)
    {
    }

    public AsyncScope(ViewContext context)
        : this(
            (context ?? throw new ArgumentNullException(nameof(context))).Lifetime,
            context.Dispatcher,
            ErrorSubsystem.View)
    {
    }

    internal AsyncScope(LifetimeScope lifetime, IUiDispatcher dispatcher, ErrorSubsystem subsystem)
    {
        Lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.subsystem = subsystem;
    }

    public LifetimeScope Lifetime { get; }
    public IUiDispatcher Dispatcher { get; }

    // --- Operations ---

    [OverloadResolutionPriority(1)]
    public ScopedOperation Operation(
        Func<CancellationToken, ValueTask> execute,
        OperationPolicy policy = OperationPolicy.LatestWins,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null) =>
        new(Lifetime, Dispatcher, execute, policy, debounce, throttle, onError, subsystem);

    public ScopedOperation Operation(
        Func<CancellationToken, Task> execute,
        OperationPolicy policy = OperationPolicy.LatestWins,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return new(Lifetime, Dispatcher, ct => new ValueTask(execute(ct)), policy, debounce, throttle, onError, subsystem);
    }

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TResult> Operation<TResult>(
        Func<CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        OperationPolicy policy = OperationPolicy.LatestWins,
        ResultOwnership ownership = ResultOwnership.Shared,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null) =>
        new(Lifetime, Dispatcher, execute, publish, policy, ownership, null, debounce, throttle, onError, subsystem);

    public ScopedOperation<TResult> Operation<TResult>(
        Func<CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        OperationPolicy policy = OperationPolicy.LatestWins,
        ResultOwnership ownership = ResultOwnership.Shared,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return new(Lifetime, Dispatcher, ct => new ValueTask<TResult>(execute(ct)), publish, policy, ownership, null, debounce, throttle, onError, subsystem);
    }

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TInput, TResult> Operation<TInput, TResult>(
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        OperationPolicy policy = OperationPolicy.LatestWins,
        ResultOwnership ownership = ResultOwnership.Shared,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null) =>
        new(Lifetime, Dispatcher, execute, publish, policy, ownership, null, debounce, throttle, onError, subsystem);

    public ScopedOperation<TInput, TResult> Operation<TInput, TResult>(
        Func<TInput, CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        OperationPolicy policy = OperationPolicy.LatestWins,
        ResultOwnership ownership = ResultOwnership.Shared,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return new(Lifetime, Dispatcher, (input, ct) => new ValueTask<TResult>(execute(input, ct)), publish, policy, ownership, null, debounce, throttle, onError, subsystem);
    }

    // --- Named policy helpers ---

    [OverloadResolutionPriority(1)]
    public ScopedOperation LatestWins(
        Func<CancellationToken, ValueTask> execute,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null) =>
        Operation(execute, OperationPolicy.LatestWins, debounce, throttle, onError);

    public ScopedOperation LatestWins(
        Func<CancellationToken, Task> execute,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null) =>
        Operation(execute, OperationPolicy.LatestWins, debounce, throttle, onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TResult> LatestWins<TResult>(
        Func<CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.LatestWins, ownership, debounce, throttle, onError);

    public ScopedOperation<TResult> LatestWins<TResult>(
        Func<CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.LatestWins, ownership, debounce, throttle, onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TInput, TResult> LatestWins<TInput, TResult>(
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.LatestWins, ownership, debounce, throttle, onError);

    public ScopedOperation<TInput, TResult> LatestWins<TInput, TResult>(
        Func<TInput, CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.LatestWins, ownership, debounce, throttle, onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation Exclusive(
        Func<CancellationToken, ValueTask> execute,
        Action<Exception>? onError = null) =>
        Operation(execute, OperationPolicy.Exclusive, onError: onError);

    public ScopedOperation Exclusive(
        Func<CancellationToken, Task> execute,
        Action<Exception>? onError = null) =>
        Operation(execute, OperationPolicy.Exclusive, onError: onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TResult> Exclusive<TResult>(
        Func<CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Exclusive, ownership, onError: onError);

    public ScopedOperation<TResult> Exclusive<TResult>(
        Func<CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Exclusive, ownership, onError: onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TInput, TResult> Exclusive<TInput, TResult>(
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Exclusive, ownership, onError: onError);

    public ScopedOperation<TInput, TResult> Exclusive<TInput, TResult>(
        Func<TInput, CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Exclusive, ownership, onError: onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation Sequential(
        Func<CancellationToken, ValueTask> execute,
        Action<Exception>? onError = null) =>
        Operation(execute, OperationPolicy.Sequential, onError: onError);

    public ScopedOperation Sequential(
        Func<CancellationToken, Task> execute,
        Action<Exception>? onError = null) =>
        Operation(execute, OperationPolicy.Sequential, onError: onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TResult> Sequential<TResult>(
        Func<CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Sequential, ownership, onError: onError);

    public ScopedOperation<TResult> Sequential<TResult>(
        Func<CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Sequential, ownership, onError: onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TInput, TResult> Sequential<TInput, TResult>(
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Sequential, ownership, onError: onError);

    public ScopedOperation<TInput, TResult> Sequential<TInput, TResult>(
        Func<TInput, CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Sequential, ownership, onError: onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation Concurrent(
        Func<CancellationToken, ValueTask> execute,
        Action<Exception>? onError = null) =>
        Operation(execute, OperationPolicy.Concurrent, onError: onError);

    public ScopedOperation Concurrent(
        Func<CancellationToken, Task> execute,
        Action<Exception>? onError = null) =>
        Operation(execute, OperationPolicy.Concurrent, onError: onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TResult> Concurrent<TResult>(
        Func<CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Concurrent, ownership, onError: onError);

    public ScopedOperation<TResult> Concurrent<TResult>(
        Func<CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Concurrent, ownership, onError: onError);

    [OverloadResolutionPriority(1)]
    public ScopedOperation<TInput, TResult> Concurrent<TInput, TResult>(
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Concurrent, ownership, onError: onError);

    public ScopedOperation<TInput, TResult> Concurrent<TInput, TResult>(
        Func<TInput, CancellationToken, Task<TResult>> execute,
        Action<TResult>? publish = null,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<Exception>? onError = null) =>
        Operation(execute, publish, OperationPolicy.Concurrent, ownership, onError: onError);

    [OverloadResolutionPriority(1)]
    public AsyncActionCommand Command(
        Func<CancellationToken, ValueTask> execute,
        Func<bool>? canExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null) =>
        new(Lifetime, Dispatcher, execute, canExecute, policy, disableWhileRunning, onError);

    public AsyncActionCommand Command(
        Func<CancellationToken, Task> execute,
        Func<bool>? canExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null) =>
        new(Lifetime, Dispatcher, execute, canExecute, policy, disableWhileRunning, onError);

    [OverloadResolutionPriority(1)]
    public AsyncActionCommand<T> Command<T>(
        Func<T, CancellationToken, ValueTask> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null) =>
        new(Lifetime, Dispatcher, execute, canExecute, globalCanExecute, policy, disableWhileRunning, onError);

    public AsyncActionCommand<T> Command<T>(
        Func<T, CancellationToken, Task> execute,
        Func<T, bool>? canExecute = null,
        Func<bool>? globalCanExecute = null,
        OperationPolicy policy = OperationPolicy.Exclusive,
        bool disableWhileRunning = true,
        Action<Exception>? onError = null) =>
        new(Lifetime, Dispatcher, execute, canExecute, globalCanExecute, policy, disableWhileRunning, onError);

    // --- Fire-and-forget tracked work & guarded dispatch ---

    [OverloadResolutionPriority(1)]
    public void Run(Func<CancellationToken, Task> work) =>
        Lifetime.Run(work, subsystem, "Run");

    public void Run(Func<CancellationToken, ValueTask> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        Lifetime.Run(ct => work(ct).AsTask(), subsystem, "Run");
    }

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!Lifetime.IsActive)
            return;
        try
        {
            Dispatcher.Post(() =>
            {
                if (Lifetime.IsActive)
                    action();
            });
        }
        catch (InvalidOperationException) when (!Lifetime.IsActive || (Dispatcher is UiDispatcher ui && !ui.IsAccepting()))
        {
        }
    }

    public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!Lifetime.IsActive || cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken.IsCancellationRequested ? cancellationToken : Lifetime.CancellationToken);
        if (!cancellationToken.CanBeCanceled)
        {
            return Dispatcher.InvokeAsync(() =>
            {
                if (Lifetime.IsActive)
                    action();
            }, Lifetime.CancellationToken);
        }

        return InvokeLinkedAsync(action, cancellationToken);
    }

    private async Task InvokeLinkedAsync(Action action, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.CancellationToken, cancellationToken);
        await Dispatcher.InvokeAsync(() =>
        {
            if (Lifetime.IsActive)
                action();
        }, linked.Token);
    }

    // --- Coalescing & scheduling ---

    public ScopedCoalescer<T> Debounce<T>(TimeSpan delay, Action<T> callback) =>
        ScopedScheduler.Debounce(Lifetime, Dispatcher, delay, callback);

    public ScopedCoalescer Debounce(TimeSpan delay, Action callback) =>
        ScopedScheduler.Debounce(Lifetime, Dispatcher, delay, callback);

    public ScopedCoalescer<T> Throttle<T>(TimeSpan interval, Action<T> callback) =>
        ScopedScheduler.Throttle(Lifetime, Dispatcher, interval, callback);

    public ScopedCoalescer Throttle(TimeSpan interval, Action callback) =>
        ScopedScheduler.Throttle(Lifetime, Dispatcher, interval, callback);

    public ScopedDelay Delay(TimeSpan delay, Action callback) =>
        ScopedScheduler.Delay(Lifetime, delay, callback);

    public ScopedDelay CreateDelay(TimeSpan delay, Action callback) =>
        ScopedScheduler.CreateDelay(Lifetime, delay, callback);

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default) =>
        ScopedScheduler.DelayAsync(Lifetime, delay, cancellationToken);

    public IDisposable Repeat(TimeSpan interval, Func<bool> callback) =>
        ScopedScheduler.Repeat(Lifetime, interval, callback);

    public IDisposable Repeat(TimeSpan interval, Action callback) =>
        ScopedScheduler.Repeat(Lifetime, interval, callback);

    [OverloadResolutionPriority(1)]
    public IDisposable RepeatAsync(TimeSpan interval, Func<CancellationToken, ValueTask<bool>> callback) =>
        ScopedScheduler.RepeatAsync(Lifetime, interval, callback);

    public IDisposable RepeatAsync(TimeSpan interval, Func<CancellationToken, Task<bool>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return ScopedScheduler.RepeatAsync(Lifetime, interval, ct => new ValueTask<bool>(callback(ct)));
    }

    public IDisposable Idle(Action callback) =>
        ScopedScheduler.Idle(Lifetime, callback);

    public IDisposable Frames(Gtk.Widget widget, Func<Gdk.FrameClock, bool> callback) =>
        ScopedScheduler.Frames(Lifetime, widget, callback);
}
