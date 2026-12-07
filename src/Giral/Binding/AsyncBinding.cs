using System.Runtime.CompilerServices;

namespace Giral;

/// <summary>Connects an observable input to an asynchronously computed writable target.</summary>
public static class AsyncBinding
{
    /// <summary>
    /// Runs the computation for the current source value and publishes only its latest result.
    /// The target must be writable. Notifications raised off the UI thread are coalesced and
    /// dispatched before the source is read.
    /// </summary>
    public static IDisposable Connect<TInput, TResult>(LifetimeScope lifetime, IUiDispatcher dispatcher,
        BindingEndpoint<TInput> source, BindingEndpoint<TResult> target,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? releaseUndelivered = null) =>
        Connect(lifetime, dispatcher, source, target, execute, new AsyncBindingOptions<TInput, TResult, TResult>
        {
            ReleaseUndelivered = releaseUndelivered
        });

    /// <summary>
    /// Connects an observable input to a writable target using full asynchronous policy,
    /// coalescing, ownership, conversion, and presentation state options.
    /// </summary>
    public static IDisposable Connect<TInput, TResult, TTarget>(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        BindingEndpoint<TInput> source,
        BindingEndpoint<TTarget> target,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        AsyncBindingOptions<TInput, TResult, TTarget> options)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(execute);
        ArgumentNullException.ThrowIfNull(options);
        dispatcher.VerifyAccess();
        if (target.Write is null)
            throw new ArgumentException("The target endpoint must be writable.", nameof(target));
        if (options.Debounce < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Debounce cannot be negative.");
        if (options.Throttle < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Throttle cannot be negative.");
        if (options.Debounce > TimeSpan.Zero && options.Throttle > TimeSpan.Zero)
            throw new ArgumentException("Debounce and throttle cannot both be enabled on an async binding.", nameof(options));
        if (options.Convert is null &&
            typeof(TResult) != typeof(TTarget) &&
            !typeof(TTarget).IsAssignableFrom(typeof(TResult)))
        {
            throw new InvalidOperationException(
                $"A converter is required to convert async result {typeof(TResult)} to target {typeof(TTarget)}.");
        }

        var scope = lifetime.CreateChild();
        AsyncBindingHandle<TInput, TResult, TTarget>? binding = null;
        try
        {
            binding = new AsyncBindingHandle<TInput, TResult, TTarget>(scope, dispatcher, source, target, execute, options);
            binding.Start();
            return binding;
        }
        catch
        {
            try { binding?.Dispose(); }
            catch (Exception cleanupError)
            {
                scope.Report(cleanupError, ErrorSubsystem.Binding, "Cleanup", ErrorPhase.Teardown);
            }
            if (scope.IsActive)
                scope.Retire();
            throw;
        }
    }
}

/// <summary>Configuration options for an asynchronous binding.</summary>
public sealed class AsyncBindingOptions<TInput, TResult, TTarget>
{
    public OperationPolicy Policy { get; set; } = OperationPolicy.LatestWins;
    public ResultOwnership Ownership { get; set; } = ResultOwnership.Shared;
    public TimeSpan Debounce { get; set; }
    public TimeSpan Throttle { get; set; }
    public bool CoalesceInitial { get; set; }
    public bool HasPendingValue { get; set; }
    public TTarget? PendingValue { get; set; }
    public bool HasFallbackValue { get; set; }
    public TTarget? FallbackValue { get; set; }
    public Func<TResult, TTarget>? Convert { get; set; }
    public Action<TResult>? ReleaseUndelivered { get; set; }
    public Action<TResult>? ReleaseResult { get; set; }
    public Action<bool>? LoadingChanged { get; set; }
    public Action<TResult>? Succeeded { get; set; }
    public Action<Exception?>? ErrorChanged { get; set; }
    public Action<AsyncOperationSnapshot>? StateChanged { get; set; }
}

internal sealed class AsyncBindingHandle<TInput, TResult, TTarget> : IDisposable
{
    private readonly object gate = new();
    private readonly LifetimeScope scope;
    private readonly IUiDispatcher dispatcher;
    private readonly Func<TInput, CancellationToken, ValueTask<TResult>> execute;
    private readonly AsyncBindingOptions<TInput, TResult, TTarget> options;
    private readonly ScopedOperation<(TInput Input, long Revision), AsyncOutcome> operation;
    private readonly bool hasErrorObserver;
    private BindingEndpoint<TInput>? source;
    private BindingEndpoint<TTarget>? target;
    private IDisposable? subscription;
    private IDisposable? releaseRegistration;
    private IDisposable? ownedReleaseRegistration;
    private ScopedDelay? debounceTimer;
    private ScopedDelay? throttleTimer;
    private (TInput Input, long Revision)? pendingThrottle;
    private bool hasDeliveredOwned;
    private TResult? deliveredOwned;
    private AsyncOperationSnapshot currentState = new(AsyncOperationStatus.Idle);
    private bool disposed;
    private bool queued;
    private long revision;

    internal AsyncBindingHandle(
        LifetimeScope scope,
        IUiDispatcher dispatcher,
        BindingEndpoint<TInput> source,
        BindingEndpoint<TTarget> target,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        AsyncBindingOptions<TInput, TResult, TTarget> options)
    {
        this.scope = scope;
        this.dispatcher = dispatcher;
        this.source = source;
        this.target = target;
        this.execute = execute;
        this.options = options;
        hasErrorObserver = options.HasFallbackValue ||
                           options.ErrorChanged is not null ||
                           options.StateChanged is not null;

        operation = new ScopedOperation<(TInput Input, long Revision), AsyncOutcome>(
            scope,
            dispatcher,
            ExecuteRequestAsync,
            Publish,
            options.Policy,
            ResultOwnership.Shared,
            ReleaseOutcome,
            TimeSpan.Zero,
            TimeSpan.Zero,
            null,
            ErrorSubsystem.Binding);
    }

    internal void Start()
    {
        releaseRegistration = scope.OnRetire(Dispose);
        if (options.Ownership == ResultOwnership.Owned || options.ReleaseResult is not null)
            ownedReleaseRegistration = scope.OnRelease(ReleaseOwnedOnTeardown);

        var token = source!.Subscribe?.Invoke(QueueRefresh);
        lock (gate)
        {
            if (disposed)
            {
                token?.Dispose();
                return;
            }
            subscription = token;
        }
        Refresh(throwOnReadError: true, isInitial: true);
    }

    private void QueueRefresh()
    {
        lock (gate)
        {
            if (disposed || !scope.IsActive) return;
            revision++;
            if (queued) return;
            queued = true;
        }

        try
        {
            dispatcher.Post(DispatchRefresh);
        }
        catch (InvalidOperationException) when (disposed || !scope.IsActive)
        {
            lock (gate) queued = false;
        }
        catch (Exception error)
        {
            var shouldReport = false;
            lock (gate)
            {
                queued = false;
                shouldReport = !disposed && scope.IsActive;
            }
            if (shouldReport)
                scope.Report(error, ErrorSubsystem.Binding, "QueueRefresh");
        }
    }

    private void DispatchRefresh()
    {
        lock (gate)
        {
            queued = false;
            if (disposed || !scope.IsActive) return;
        }
        Refresh(throwOnReadError: false, isInitial: false);
    }

    private void Refresh(bool throwOnReadError, bool isInitial)
    {
        if (!dispatcher.CheckAccess())
        {
            QueueRefresh();
            return;
        }

        BindingEndpoint<TInput>? current;
        long version;
        lock (gate)
        {
            if (disposed || !scope.IsActive) return;
            current = source;
            version = revision;
        }
        if (current is null) return;

        TInput input;
        try
        {
            input = current.Read();
        }
        catch (Exception error)
        {
            if (throwOnReadError) throw;
            scope.Report(error, ErrorSubsystem.Binding, "Read");
            return;
        }

        var shouldCoalesce = !isInitial || options.CoalesceInitial;
        if (shouldCoalesce && options.Debounce > TimeSpan.Zero)
        {
            if (options.Policy == OperationPolicy.LatestWins)
                operation.Cancel();
            debounceTimer?.Dispose();
            debounceTimer = ScopedScheduler.Delay(scope, options.Debounce, () =>
            {
                debounceTimer = null;
                if (IsCurrentRevision(version))
                    StartOperation(input, version, throwOnError: false);
            });
            return;
        }

        if (shouldCoalesce && options.Throttle > TimeSpan.Zero)
        {
            if (throttleTimer is not null)
            {
                pendingThrottle = (input, version);
                return;
            }
            throttleTimer = ScopedScheduler.Delay(scope, options.Throttle, OnThrottleElapsed);
        }

        StartOperation(input, version, throwOnError: throwOnReadError);
    }

    private void OnThrottleElapsed()
    {
        throttleTimer = null;
        if (disposed || !scope.IsActive) return;
        if (pendingThrottle is not { } next) return;
        pendingThrottle = null;
        if (!IsCurrentRevision(next.Revision)) return;
        throttleTimer = ScopedScheduler.Delay(scope, options.Throttle, OnThrottleElapsed);
        StartOperation(next.Input, next.Revision, throwOnError: false);
    }

    private void StartOperation(TInput input, long version, bool throwOnError)
    {
        try
        {
            scope.Run(async cancellationToken =>
            {
                try
                {
                    var disposition = await operation.RunAsync((input, version), cancellationToken);
                    if (disposition == OperationDisposition.Cancelled &&
                        !disposed &&
                        scope.IsActive &&
                        IsCurrentRevision(version) &&
                        operation.ActiveCount == 0 &&
                        currentState.Status == AsyncOperationStatus.Running)
                    {
                        UpdateState(AsyncOperationStatus.Cancelled, null, OperationDisposition.Cancelled);
                    }
                }
                catch (Exception error)
                {
                    if (hasErrorObserver)
                    {
                        if (!disposed && scope.IsActive && IsCurrentRevision(version))
                        {
                            if (options.HasFallbackValue)
                                WriteTargetAndReleasePrevious(options.FallbackValue!, hasNewOwned: false, default);
                            UpdateState(AsyncOperationStatus.Failed, error, null);
                        }
                        return;
                    }
                    throw;
                }
            }, ErrorSubsystem.Binding, "Refresh");
        }
        catch (Exception error)
        {
            if (throwOnError) throw;
            scope.Report(error, ErrorSubsystem.Binding, "Refresh");
        }
    }

    private async ValueTask<AsyncOutcome> ExecuteRequestAsync((TInput Input, long Revision) request, CancellationToken token)
    {
        try
        {
            var task = execute(request.Input, token);
            if (task.IsCompleted)
            {
                var completed = await task;
                return new AsyncOutcome(true, completed, request.Revision, null);
            }

            if (!disposed && scope.IsActive && IsCurrentRevision(request.Revision))
            {
                if (options.HasPendingValue)
                    WriteTargetAndReleasePrevious(options.PendingValue!, hasNewOwned: false, default);
                UpdateState(AsyncOperationStatus.Running, null, null);
            }

            var result = await task;
            return new AsyncOutcome(true, result, request.Revision, null);
        }
        catch (Exception error) when (hasErrorObserver && error is not OperationCanceledException && !token.IsCancellationRequested)
        {
            return new AsyncOutcome(false, default!, request.Revision, error);
        }
    }

    private void Publish(AsyncOutcome outcome)
    {
        bool current;
        lock (gate)
            current = !disposed && scope.IsActive && (options.Policy == OperationPolicy.Concurrent || revision == outcome.Revision);

        if (!current)
        {
            ReleaseOutcome(outcome);
            return;
        }

        if (!outcome.Succeeded)
        {
            if (options.HasFallbackValue)
                WriteTargetAndReleasePrevious(options.FallbackValue!, hasNewOwned: false, default);
            UpdateState(AsyncOperationStatus.Failed, outcome.Error, OperationDisposition.Completed);
            return;
        }

        var result = outcome.Value;
        if (options.HasFallbackValue && result is null)
        {
            WriteTargetAndReleasePrevious(options.FallbackValue!, hasNewOwned: false, default);
            UpdateState(AsyncOperationStatus.Succeeded, null, OperationDisposition.Completed);
            InvokeSuccess(result);
            return;
        }

        TTarget finalValue;
        if (options.Convert is not null)
        {
            try
            {
                finalValue = options.Convert(result);
            }
            catch (Exception convError)
            {
                ReleaseResultValue(result);
                if (hasErrorObserver)
                {
                    if (options.HasFallbackValue)
                        WriteTargetAndReleasePrevious(options.FallbackValue!, hasNewOwned: false, default);
                    UpdateState(AsyncOperationStatus.Failed, convError, OperationDisposition.Completed);
                    return;
                }
                throw;
            }
        }
        else if (typeof(TResult) == typeof(TTarget))
        {
            finalValue = Unsafe.As<TResult, TTarget>(ref result);
        }
        else if (typeof(TTarget).IsAssignableFrom(typeof(TResult)))
        {
            finalValue = result is null ? default! : (TTarget)(object)result;
        }
        else
        {
            ReleaseResultValue(result);
            throw new InvalidOperationException(
                $"A converter is required to convert async result {typeof(TResult)} to target {typeof(TTarget)}.");
        }

        WriteTargetAndReleasePrevious(finalValue, hasNewOwned: true, result);
        UpdateState(AsyncOperationStatus.Succeeded, null, OperationDisposition.Completed);
        InvokeSuccess(result);
    }

    private void WriteTargetAndReleasePrevious(TTarget value, bool hasNewOwned, TResult? newOwned)
    {
        Action<TTarget>? write;
        lock (gate)
            write = !disposed ? target?.Write : null;
        if (write is null)
        {
            if (hasNewOwned)
                ReleaseResultValue(newOwned!);
            return;
        }

        var hadPrevious = hasDeliveredOwned;
        var previous = deliveredOwned;

        write(value);

        if (hasNewOwned && (options.Ownership == ResultOwnership.Owned || options.ReleaseResult is not null))
        {
            hasDeliveredOwned = true;
            deliveredOwned = newOwned;
        }
        else
        {
            hasDeliveredOwned = false;
            deliveredOwned = default;
        }

        if (hadPrevious && (!hasNewOwned || !ReferenceEquals(previous, newOwned)))
            ReleaseDeliveredValueSafely(previous!);
    }

    private void InvokeSuccess(TResult result)
    {
        if (options.Succeeded is not { } succeeded)
            return;
        try { succeeded(result); }
        catch (Exception ex) { scope.Report(ex, ErrorSubsystem.Binding, "Succeeded"); }
    }

    private void UpdateState(AsyncOperationStatus status, Exception? error, OperationDisposition? disposition)
    {
        var activeCount = status == AsyncOperationStatus.Running ? Math.Max(1, operation.ActiveCount) : operation.ActiveCount;
        var next = new AsyncOperationSnapshot(status, error, disposition, activeCount);
        var prev = currentState;
        if (next == prev)
            return;
        currentState = next;

        if (prev.IsLoading != next.IsLoading && options.LoadingChanged is { } loadingChanged)
        {
            try { loadingChanged(next.IsLoading); }
            catch (Exception ex) { scope.Report(ex, ErrorSubsystem.Binding, "LoadingChanged"); }
        }

        if (!ReferenceEquals(prev.Error, next.Error) && options.ErrorChanged is { } errorChanged)
        {
            try { errorChanged(next.Error); }
            catch (Exception ex) { scope.Report(ex, ErrorSubsystem.Binding, "ErrorChanged"); }
        }

        if (options.StateChanged is { } stateChanged)
        {
            try { stateChanged(next); }
            catch (Exception ex) { scope.Report(ex, ErrorSubsystem.Binding, "StateChanged"); }
        }
    }

    private bool IsCurrentRevision(long version)
    {
        lock (gate)
            return !disposed && scope.IsActive && (options.Policy == OperationPolicy.Concurrent || revision == version);
    }

    private void ReleaseOutcome(AsyncOutcome outcome)
    {
        if (outcome.Succeeded)
            ReleaseResultValue(outcome.Value);
    }

    private void ReleaseResultValue(TResult result)
    {
        var release = options.ReleaseResult ?? options.ReleaseUndelivered;
        ResultOwnershipHelper.Release(result, options.Ownership, release, scope, ErrorSubsystem.Binding, "ReleaseUndelivered");
    }

    private void ReleaseDeliveredValueSafely(TResult result)
    {
        var release = options.ReleaseResult;
        ResultOwnershipHelper.ReleaseSafely(result, options.Ownership, release, scope, ErrorSubsystem.Binding, "ReleaseReplacedResult");
    }

    private void ReleaseOwnedOnTeardown()
    {
        dispatcher.VerifyAccess();
        if (!hasDeliveredOwned)
            return;
        var previous = deliveredOwned!;
        hasDeliveredOwned = false;
        deliveredOwned = default;
        ReleaseDeliveredValueSafely(previous);
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        IDisposable? sourceToken;
        IDisposable? ownerToken;
        ScopedDelay? debounceToDispose;
        ScopedDelay? throttleToDispose;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            queued = false;
            pendingThrottle = null;
            source = null;
            target = null;
            sourceToken = subscription;
            ownerToken = releaseRegistration;
            debounceToDispose = debounceTimer;
            throttleToDispose = throttleTimer;
            subscription = null;
            releaseRegistration = null;
            debounceTimer = null;
            throttleTimer = null;
        }

        List<Exception>? errors = null;
        try { debounceToDispose?.Dispose(); }
        catch (Exception error) { (errors ??= []).Add(error); }
        try { throttleToDispose?.Dispose(); }
        catch (Exception error) { (errors ??= []).Add(error); }
        try { operation.Cancel(); }
        catch (Exception error) { (errors ??= []).Add(error); }
        try { sourceToken?.Dispose(); }
        catch (Exception error) { (errors ??= []).Add(error); }
        try { ownerToken?.Dispose(); }
        catch (Exception error) { (errors ??= []).Add(error); }
        if (scope.IsActive)
        {
            try { scope.Retire(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private readonly struct AsyncOutcome(bool succeeded, TResult value, long revision, Exception? error)
    {
        public bool Succeeded { get; } = succeeded;
        public TResult Value { get; } = value;
        public long Revision { get; } = revision;
        public Exception? Error { get; } = error;
    }
}
