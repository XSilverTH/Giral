using System.ComponentModel;

namespace Giral;

public enum OperationPolicy
{
    LatestWins,
    Exclusive,
    Sequential,
    Concurrent
}

public enum OperationDisposition
{
    Completed,
    Superseded,
    Cancelled,
    Rejected
}

/// <summary>Runs UI-owned asynchronous work under a lifetime and publishes current results.</summary>
public sealed class ScopedOperation<TInput, TResult> : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs StatusChangedArgs = new(nameof(Status));
    private static readonly PropertyChangedEventArgs IsRunningChangedArgs = new(nameof(IsRunning));
    private static readonly PropertyChangedEventArgs IsSucceededChangedArgs = new(nameof(IsSucceeded));
    private static readonly PropertyChangedEventArgs HasErrorChangedArgs = new(nameof(HasError));
    private static readonly PropertyChangedEventArgs ErrorChangedArgs = new(nameof(Error));
    private static readonly PropertyChangedEventArgs ErrorMessageChangedArgs = new(nameof(ErrorMessage));
    private static readonly PropertyChangedEventArgs LastDispositionChangedArgs = new(nameof(LastDisposition));
    private static readonly PropertyChangedEventArgs ActiveCountChangedArgs = new(nameof(ActiveCount));
    private static readonly PropertyChangedEventArgs ResultChangedArgs = new(nameof(Result));
    private static readonly PropertyChangedEventArgs HasResultChangedArgs = new(nameof(HasResult));
    private static readonly PropertyChangedEventArgs SnapshotChangedArgs = new(nameof(Snapshot));

    private readonly LifetimeScope lifetime;
    private readonly IUiDispatcher dispatcher;
    private readonly Func<TInput, CancellationToken, ValueTask<TResult>> execute;
    private readonly Action<TResult>? publish;
    private readonly OperationPolicy policy;
    private readonly ResultOwnership ownership;
    private readonly Action<TResult>? releaseUndelivered;
    private readonly TimeSpan debounce;
    private readonly TimeSpan throttle;
    private readonly Action<Exception>? onError;
    private readonly ErrorSubsystem subsystem;
    private readonly Queue<Request> queue = new();
    private readonly HashSet<Request> active = new();
    private Request? latest;
    private Request? pendingDebounce;
    private Request? pendingThrottle;
    private IDisposable? debounceTimer;
    private IDisposable? throttleTimer;
    private TResult? currentResult;
    private bool hasCurrentResult;
    private bool released;
    private bool suppressAdmission;

    private AsyncOperationStatus status = AsyncOperationStatus.Idle;
    private Exception? lastError;
    private OperationDisposition? lastDisposition;
    private AsyncOperationSnapshot snapshot = new(AsyncOperationStatus.Idle);

    public ScopedOperation(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        OperationPolicy policy = OperationPolicy.LatestWins,
        Action<TResult>? releaseUndelivered = null)
        : this(lifetime, dispatcher, execute, publish, policy, ResultOwnership.Shared, releaseUndelivered,
            TimeSpan.Zero, TimeSpan.Zero, null, ErrorSubsystem.Lifetime)
    {
    }

    public ScopedOperation(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish,
        OperationPolicy policy,
        ResultOwnership ownership,
        Action<TResult>? releaseUndelivered = null,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null)
        : this(lifetime, dispatcher, execute, publish, policy, ownership, releaseUndelivered,
            debounce, throttle, onError, ErrorSubsystem.Lifetime)
    {
    }

    internal ScopedOperation(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish,
        OperationPolicy policy,
        Action<TResult>? releaseUndelivered,
        ErrorSubsystem subsystem)
        : this(lifetime, dispatcher, execute, publish, policy, ResultOwnership.Shared, releaseUndelivered,
            TimeSpan.Zero, TimeSpan.Zero, null, subsystem)
    {
    }

    internal ScopedOperation(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish,
        OperationPolicy policy,
        ResultOwnership ownership,
        Action<TResult>? releaseUndelivered,
        TimeSpan debounce,
        TimeSpan throttle,
        Action<Exception>? onError,
        ErrorSubsystem subsystem)
    {
        this.lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.publish = publish;
        this.policy = policy;
        this.ownership = ownership;
        this.releaseUndelivered = releaseUndelivered;
        if (debounce < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(debounce));
        if (throttle < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(throttle));
        if (debounce > TimeSpan.Zero && throttle > TimeSpan.Zero)
            throw new ArgumentException("Debounce and throttle cannot both be enabled on the same operation.");
        if ((debounce > TimeSpan.Zero || throttle > TimeSpan.Zero) && policy != OperationPolicy.LatestWins)
            throw new ArgumentException("Debounce and throttle require OperationPolicy.LatestWins.", nameof(policy));
        this.debounce = debounce;
        this.throttle = throttle;
        this.onError = onError;
        this.subsystem = subsystem;
        dispatcher.VerifyAccess();
        lifetime.OnRetire(Release);
        if (ownership == ResultOwnership.Owned)
            lifetime.OnRelease(ReleaseCurrentResult);
    }

    public OperationPolicy Policy => policy;
    public ResultOwnership Ownership => ownership;
    public AsyncOperationStatus Status => status;
    public bool IsRunning => status == AsyncOperationStatus.Running;
    public bool IsSucceeded => status == AsyncOperationStatus.Succeeded;
    public bool HasError => status == AsyncOperationStatus.Failed;
    public Exception? Error => lastError;
    public string? ErrorMessage => lastError?.Message;
    public OperationDisposition? LastDisposition => lastDisposition;
    public int ActiveCount => CountNonTerminalActive() + queue.Count + (pendingDebounce is { Terminal: false } ? 1 : 0) + (pendingThrottle is { Terminal: false } ? 1 : 0);
    public TResult? Result => currentResult;
    public bool HasResult => hasCurrentResult;
    public AsyncOperationSnapshot Snapshot => snapshot;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<AsyncOperationSnapshot>? StateChanged;

    public Task<OperationDisposition> RunAsync(TInput input, CancellationToken cancellationToken = default)
    {
        dispatcher.VerifyAccess();
        if (released || !lifetime.IsActive || cancellationToken.IsCancellationRequested)
            return Task.FromResult(OperationDisposition.Cancelled);
        if (policy == OperationPolicy.Exclusive && CountNonTerminalActive() != 0)
        {
            UpdateState(status, lastError, OperationDisposition.Rejected);
            return Task.FromResult(OperationDisposition.Rejected);
        }

        var request = new Request(input, cancellationToken);
        if (policy == OperationPolicy.LatestWins)
        {
            if (pendingDebounce is { } debounced && !debounced.Terminal)
            {
                pendingDebounce = null;
                debounceTimer?.Dispose();
                debounceTimer = null;
                FinishWithoutResult(debounced, OperationDisposition.Superseded);
            }
            if (pendingThrottle is { } throttled && !throttled.Terminal)
            {
                pendingThrottle = null;
                FinishWithoutResult(throttled, OperationDisposition.Superseded);
            }
            if (latest is { } previous && !previous.Terminal)
                FinishWithoutResult(previous, OperationDisposition.Superseded);
            latest = request;
        }

        if (debounce > TimeSpan.Zero)
        {
            pendingDebounce = request;
            RegisterCallerCancellation(request);
            UpdateState(AsyncOperationStatus.Running, null, lastDisposition);
            debounceTimer = ScopedScheduler.Delay(lifetime, debounce, () => FlushDebounce(request));
            return request.Completion.Task;
        }

        if (throttle > TimeSpan.Zero)
        {
            if (throttleTimer is not null)
            {
                pendingThrottle = request;
                RegisterCallerCancellation(request);
                UpdateState(AsyncOperationStatus.Running, null, lastDisposition);
                return request.Completion.Task;
            }

            throttleTimer = ScopedScheduler.Delay(lifetime, throttle, OnThrottleElapsed);
        }

        if (policy == OperationPolicy.Sequential && active.Count != 0)
        {
            queue.Enqueue(request);
            UpdateState(AsyncOperationStatus.Running, null, lastDisposition);
        }
        else
        {
            Start(request);
        }

        return request.Completion.Task;
    }

    public void Trigger(TInput input, CancellationToken cancellationToken = default)
    {
        dispatcher.VerifyAccess();
        var task = RunAsync(input, cancellationToken);
        if (!task.IsCompletedSuccessfully)
            _ = ObserveTriggerAsync(task);
    }

    public void Cancel()
    {
        dispatcher.VerifyAccess();
        if (released) return;
        CancelPendingRequests();
        UpdateState(
            ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Cancelled,
            null,
            OperationDisposition.Cancelled);
    }

    public void Reset()
    {
        dispatcher.VerifyAccess();
        if (released) return;
        CancelPendingRequests();
        ClearCurrentResult(deferRelease: false);
        UpdateState(AsyncOperationStatus.Idle, null, null);
    }

    private void CancelPendingRequests()
    {
        suppressAdmission = true;
        try
        {
            latest = null;
            debounceTimer?.Dispose();
            debounceTimer = null;
            throttleTimer?.Dispose();
            throttleTimer = null;
            if (pendingDebounce is { } debounced)
            {
                pendingDebounce = null;
                FinishWithoutResult(debounced, OperationDisposition.Cancelled);
            }
            if (pendingThrottle is { } throttled)
            {
                pendingThrottle = null;
                FinishWithoutResult(throttled, OperationDisposition.Cancelled);
            }
            while (queue.Count != 0)
                FinishWithoutResult(queue.Dequeue(), OperationDisposition.Cancelled);
            foreach (var request in active.ToArray())
                FinishWithoutResult(request, OperationDisposition.Cancelled);
        }
        finally { suppressAdmission = false; }
        AdmitNext();
    }

    private async Task ObserveTriggerAsync(Task<OperationDisposition> task)
    {
        try
        {
            await task.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (onError is not null)
            {
                try { onError(ex); }
                catch (Exception handlerError) { lifetime.Report(handlerError, subsystem, "OnError"); }
            }
            else
            {
                lifetime.Report(ex, subsystem, "Trigger");
            }
        }
    }

    private void RegisterCallerCancellation(Request request)
    {
        if (!request.CallerToken.CanBeCanceled)
            return;
        request.CallerRegistration = request.CallerToken.Register(() =>
        {
            if (dispatcher.CheckAccess())
                CancelDelayedRequest(request);
            else
            {
                try { dispatcher.Post(() => CancelDelayedRequest(request)); }
                catch (InvalidOperationException) when (released || !lifetime.IsActive) { }
                catch (Exception ex) { lifetime.Report(ex, subsystem, "Cancel", ErrorPhase.Teardown); }
            }
        });
    }

    private void CancelDelayedRequest(Request request)
    {
        if (released || request.Terminal)
            return;

        var matched = false;
        if (ReferenceEquals(pendingDebounce, request))
        {
            pendingDebounce = null;
            debounceTimer?.Dispose();
            debounceTimer = null;
            matched = true;
        }
        if (ReferenceEquals(pendingThrottle, request))
        {
            pendingThrottle = null;
            matched = true;
        }

        if (!matched)
            return;

        FinishWithoutResult(request, OperationDisposition.Cancelled);
        UpdateState(
            ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Cancelled,
            lastError,
            OperationDisposition.Cancelled);
    }

    private void FlushDebounce(Request request)
    {
        if (!ReferenceEquals(pendingDebounce, request))
            return;
        pendingDebounce = null;
        debounceTimer = null;
        if (released || request.Terminal)
            return;
        if (request.CallerToken.IsCancellationRequested || !lifetime.IsActive)
        {
            FinishWithoutResult(request, OperationDisposition.Cancelled);
            UpdateState(
                ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Cancelled,
                lastError,
                OperationDisposition.Cancelled);
            return;
        }
        Start(request);
    }

    private void OnThrottleElapsed()
    {
        throttleTimer = null;
        if (released || !lifetime.IsActive)
            return;
        if (pendingThrottle is not { } next)
            return;
        pendingThrottle = null;
        if (next.Terminal)
            return;
        if (next.CallerToken.IsCancellationRequested)
        {
            FinishWithoutResult(next, OperationDisposition.Cancelled);
            UpdateState(
                ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Cancelled,
                lastError,
                OperationDisposition.Cancelled);
            return;
        }
        throttleTimer = ScopedScheduler.Delay(lifetime, throttle, OnThrottleElapsed);
        Start(next);
    }

    private void Start(Request request)
    {
        if (released || request.Terminal) return;
        if (request.CallerToken.IsCancellationRequested || !lifetime.IsActive)
        {
            FinishWithoutResult(request, OperationDisposition.Cancelled);
            UpdateState(
                ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Cancelled,
                lastError,
                OperationDisposition.Cancelled);
            return;
        }
        active.Add(request);
        UpdateState(AsyncOperationStatus.Running, null, lastDisposition);
        try
        {
            lifetime.Run(scopeToken => Execute(request, scopeToken), subsystem, "RunAsync");
        }
        catch (Exception ex)
        {
            active.Remove(request);
            if (ReferenceEquals(latest, request)) latest = null;
            UpdateState(ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Failed, ex, lastDisposition);
            request.Fail(ex);
            request.Dispose();
            AdmitNext();
        }
    }

    private async Task Execute(Request request, CancellationToken scopeToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(scopeToken, request.CallerToken, request.Cancellation.Token);
        try
        {
            var result = await execute(request.Input!, linked.Token);
            if (dispatcher.CheckAccess())
            {
                Complete(request, result);
                return;
            }

            PostUiContinuation(
                () => Complete(request, result),
                stoppingError =>
                {
                    try { ReleaseResult(result); }
                    catch (Exception releaseError) { stoppingError = new AggregateException(stoppingError, releaseError); }
                    request.Fail(stoppingError);
                    request.Dispose();
                });
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            if (dispatcher.CheckAccess())
            {
                FinishActual(request, OperationDisposition.Cancelled);
                return;
            }

            PostUiContinuation(
                () => FinishActual(request, OperationDisposition.Cancelled),
                _ =>
                {
                    request.Finish(OperationDisposition.Cancelled);
                    request.Dispose();
                });
        }
        catch (Exception ex)
        {
            if (dispatcher.CheckAccess())
            {
                Fail(request, ex);
                return;
            }

            PostUiContinuation(
                () => Fail(request, ex),
                _ =>
                {
                    request.Fail(ex);
                    request.Dispose();
                });
        }
    }

    private void PostUiContinuation(Action onUi, Action<Exception> onRejected)
    {
        try
        {
            dispatcher.Post(onUi);
        }
        catch (Exception ex)
        {
            onRejected(ex);
        }
    }

    private void Complete(Request request, TResult result)
    {
        if (!active.Remove(request))
        {
            ReleaseResultSafely(request, result);
            return;
        }
        var wasTerminal = request.Terminal;
        var disposition = wasTerminal ? request.Disposition
            : request.CallerToken.IsCancellationRequested || !lifetime.IsActive || released
                ? OperationDisposition.Cancelled
                : policy == OperationPolicy.LatestWins && !ReferenceEquals(latest, request)
                    ? OperationDisposition.Superseded : OperationDisposition.Completed;
        if (ReferenceEquals(latest, request)) latest = null;

        if (disposition == OperationDisposition.Completed)
        {
            request.Settling = true;
            var hadPrevious = hasCurrentResult;
            var previousResult = currentResult;
            var resultChanged = !hadPrevious || !EqualityComparer<TResult>.Default.Equals(previousResult, result);
            try
            {
                publish?.Invoke(result);
                currentResult = result;
                hasCurrentResult = true;
                UpdateState(
                    ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Succeeded,
                    null,
                    OperationDisposition.Completed,
                    resultChanged,
                    !hadPrevious);
                if (hadPrevious && ownership == ResultOwnership.Owned && !ReferenceEquals(previousResult, result))
                    ReleasePreviousOwnedResult(previousResult!);
                request.Finish(OperationDisposition.Completed);
            }
            catch (Exception ex)
            {
                currentResult = previousResult;
                hasCurrentResult = hadPrevious;
                try { ReleaseResult(result); }
                catch (Exception releaseError) { ex = new AggregateException(ex, releaseError); }
                UpdateState(
                    ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Failed,
                    ex,
                    lastDisposition);
                request.Fail(ex);
            }
            finally
            {
                request.Dispose();
                AdmitNext();
            }
            return;
        }

        try
        {
            ReleaseResult(result);
            if (!wasTerminal)
                UpdateStateAfterNonSuccess(disposition);
            request.Finish(disposition);
        }
        catch (Exception ex)
        {
            if (wasTerminal) lifetime.Report(ex, subsystem, "ReleaseUndelivered", ErrorPhase.Teardown);
            else
            {
                UpdateState(ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Failed, ex, lastDisposition);
                request.Fail(ex);
            }
        }
        finally
        {
            request.Dispose();
            AdmitNext();
        }
    }

    private void Fail(Request request, Exception error)
    {
        var wasTerminal = request.Terminal;
        active.Remove(request);
        if (ReferenceEquals(latest, request)) latest = null;
        if (!wasTerminal)
        {
            UpdateState(ActiveCount > 0 ? AsyncOperationStatus.Running : AsyncOperationStatus.Failed, error, lastDisposition);
            request.Fail(error);
        }
        request.Dispose();
        AdmitNext();
    }

    private void FinishActual(Request request, OperationDisposition disposition)
    {
        var wasTerminal = request.Terminal;
        active.Remove(request);
        if (ReferenceEquals(latest, request)) latest = null;
        if (!wasTerminal)
        {
            UpdateStateAfterNonSuccess(disposition);
            request.Finish(disposition);
        }
        request.Dispose();
        AdmitNext();
    }

    private int CountNonTerminalActive()
    {
        var count = 0;
        foreach (var item in active)
        {
            if (!item.Terminal)
                count++;
        }
        return count;
    }

    private void FinishWithoutResult(Request request, OperationDisposition disposition)
    {
        if (request.Terminal || request.Settling) return;
        request.Finish(disposition);
        request.CancelSafely(lifetime, subsystem);
        if (!active.Contains(request))
        {
            request.Dispose();
            if (ReferenceEquals(latest, request)) latest = null;
        }
    }

    private void AdmitNext()
    {
        if (released || suppressAdmission || policy != OperationPolicy.Sequential || active.Count != 0) return;
        while (queue.Count != 0)
        {
            var next = queue.Dequeue();
            if (next.Terminal)
            {
                next.Dispose();
                continue;
            }
            if (next.CallerToken.IsCancellationRequested || !lifetime.IsActive)
            {
                FinishWithoutResult(next, OperationDisposition.Cancelled);
                continue;
            }
            Start(next);
            return;
        }
    }

    private void Release()
    {
        dispatcher.VerifyAccess();
        if (released) return;
        released = true;
        CancelPendingRequests();
        UpdateState(AsyncOperationStatus.Cancelled, lastError, OperationDisposition.Cancelled);
    }

    private void ReleaseCurrentResult()
    {
        dispatcher.VerifyAccess();
        ClearCurrentResult(deferRelease: false);
    }

    private void ClearCurrentResult(bool deferRelease)
    {
        if (!hasCurrentResult)
            return;
        var previous = currentResult!;
        currentResult = default;
        hasCurrentResult = false;
        NotifyResultProperties(resultChanged: true, hasResultChanged: true);
        if (ownership == ResultOwnership.Owned)
        {
            if (deferRelease)
                ReleasePreviousOwnedResult(previous);
            else
                ResultOwnershipHelper.ReleaseSafely(previous, ownership, null, lifetime, subsystem, "ReleaseResult");
        }
    }

    private void ReleasePreviousOwnedResult(TResult previous)
    {
        if (publish is not null)
        {
            ResultOwnershipHelper.ReleaseSafely(previous, ownership, null, lifetime, subsystem, "ReleaseReplacedResult");
            return;
        }

        // When consumers bind directly to op.Result via INotifyPropertyChanged, Binding applies
        // the replacement on the next dispatcher pump; defer disposal until after that pump.
        try
        {
            dispatcher.Post(() =>
                ResultOwnershipHelper.ReleaseSafely(previous, ownership, null, lifetime, subsystem, "ReleaseReplacedResult"));
        }
        catch (InvalidOperationException)
        {
            ResultOwnershipHelper.ReleaseSafely(previous, ownership, null, lifetime, subsystem, "ReleaseReplacedResult");
        }
    }

    private void ReleaseResultSafely(Request request, TResult result)
    {
        try { ReleaseResult(result); }
        catch (Exception ex)
        {
            if (request.Terminal) lifetime.Report(ex, subsystem, "ReleaseUndelivered", ErrorPhase.Teardown);
            else request.Fail(ex);
        }
        finally
        {
            request.Dispose();
            if (ReferenceEquals(latest, request)) latest = null;
            AdmitNext();
        }
    }

    private void ReleaseResult(TResult result) =>
        ResultOwnershipHelper.Release(result, ownership, releaseUndelivered, lifetime, subsystem, "ReleaseUndelivered");

    private void UpdateStateAfterNonSuccess(OperationDisposition disposition)
    {
        if (ActiveCount > 0)
        {
            UpdateState(AsyncOperationStatus.Running, lastError, disposition);
            return;
        }

        var nextStatus = disposition == OperationDisposition.Cancelled
            ? AsyncOperationStatus.Cancelled
            : status == AsyncOperationStatus.Running
                ? AsyncOperationStatus.Idle
                : status;
        UpdateState(nextStatus, lastError, disposition);
    }

    private void UpdateState(
        AsyncOperationStatus nextStatus,
        Exception? nextError,
        OperationDisposition? nextDisposition,
        bool resultChanged = false,
        bool hasResultChanged = false)
    {
        var prevStatus = status;
        var prevError = lastError;
        var prevDisposition = lastDisposition;
        var prevCount = snapshot.ActiveCount;
        var nextCount = ActiveCount;

        status = nextStatus;
        lastError = nextError;
        lastDisposition = nextDisposition;

        var nextSnapshot = new AsyncOperationSnapshot(nextStatus, nextError, nextDisposition, nextCount);
        var snapshotChanged = nextSnapshot != snapshot;
        snapshot = nextSnapshot;

        var handler = PropertyChanged;
        if (handler is not null)
        {
            if (prevStatus != nextStatus)
            {
                InvokePropertyChanged(handler, StatusChangedArgs);
                if ((prevStatus == AsyncOperationStatus.Running) != (nextStatus == AsyncOperationStatus.Running))
                    InvokePropertyChanged(handler, IsRunningChangedArgs);
                if ((prevStatus == AsyncOperationStatus.Succeeded) != (nextStatus == AsyncOperationStatus.Succeeded))
                    InvokePropertyChanged(handler, IsSucceededChangedArgs);
                if ((prevStatus == AsyncOperationStatus.Failed) != (nextStatus == AsyncOperationStatus.Failed))
                    InvokePropertyChanged(handler, HasErrorChangedArgs);
            }
            if (!ReferenceEquals(prevError, nextError))
            {
                InvokePropertyChanged(handler, ErrorChangedArgs);
                if (!string.Equals(prevError?.Message, nextError?.Message, StringComparison.Ordinal))
                    InvokePropertyChanged(handler, ErrorMessageChangedArgs);
            }
            if (prevDisposition != nextDisposition)
                InvokePropertyChanged(handler, LastDispositionChangedArgs);
            if (prevCount != nextCount)
                InvokePropertyChanged(handler, ActiveCountChangedArgs);
            if (resultChanged)
                InvokePropertyChanged(handler, ResultChangedArgs);
            if (hasResultChanged)
                InvokePropertyChanged(handler, HasResultChangedArgs);
            if (snapshotChanged)
                InvokePropertyChanged(handler, SnapshotChangedArgs);
        }
        else if (resultChanged || hasResultChanged)
        {
            NotifyResultProperties(resultChanged, hasResultChanged);
        }

        if (snapshotChanged && StateChanged is { } stateHandler)
        {
            try { stateHandler(nextSnapshot); }
            catch (Exception ex) { lifetime.Report(ex, subsystem, "StateChanged"); }
        }
    }

    private void NotifyResultProperties(bool resultChanged, bool hasResultChanged)
    {
        var handler = PropertyChanged;
        if (handler is null)
            return;
        if (resultChanged)
            InvokePropertyChanged(handler, ResultChangedArgs);
        if (hasResultChanged)
            InvokePropertyChanged(handler, HasResultChangedArgs);
    }

    private void InvokePropertyChanged(PropertyChangedEventHandler handler, PropertyChangedEventArgs args)
    {
        try { handler(this, args); }
        catch (Exception ex) { lifetime.Report(ex, subsystem, "PropertyChanged"); }
    }

    private sealed class Request(TInput input, CancellationToken callerToken)
    {
        internal readonly TaskCompletionSource<OperationDisposition> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Cancellation = new();
        internal TInput? Input = input;
        internal CancellationToken CallerToken = callerToken;
        internal CancellationTokenRegistration CallerRegistration;
        internal bool Terminal;
        internal bool Settling;
        internal OperationDisposition Disposition;
        internal bool Disposed;

        internal void Finish(OperationDisposition disposition)
        {
            if (Terminal) return;
            Terminal = true;
            Disposition = disposition;
            Input = default;
            CallerToken = default;
            CallerRegistration.Dispose();
            Completion.TrySetResult(disposition);
        }

        internal void Fail(Exception error)
        {
            if (Terminal) return;
            Terminal = true;
            Input = default;
            CallerToken = default;
            CallerRegistration.Dispose();
            Completion.TrySetException(error);
        }

        internal void CancelSafely(LifetimeScope scope, ErrorSubsystem subsystem)
        {
            try { Cancellation.Cancel(); }
            catch (Exception ex) { scope.Report(ex, subsystem, "Cancel", ErrorPhase.Teardown); }
        }

        internal void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            Input = default;
            CallerToken = default;
            CallerRegistration.Dispose();
            Cancellation.Dispose();
        }
    }
}

/// <summary>Runs UI-owned inputless asynchronous work under a lifetime and publishes current results.</summary>
public sealed class ScopedOperation<TResult> : INotifyPropertyChanged
{
    private readonly ScopedOperation<bool, TResult> inner;

    public ScopedOperation(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish = null,
        OperationPolicy policy = OperationPolicy.LatestWins,
        ResultOwnership ownership = ResultOwnership.Shared,
        Action<TResult>? releaseUndelivered = null,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null)
        : this(lifetime, dispatcher, execute, publish, policy, ownership, releaseUndelivered,
            debounce, throttle, onError, ErrorSubsystem.Lifetime)
    {
    }

    internal ScopedOperation(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<CancellationToken, ValueTask<TResult>> execute,
        Action<TResult>? publish,
        OperationPolicy policy,
        ResultOwnership ownership,
        Action<TResult>? releaseUndelivered,
        TimeSpan debounce,
        TimeSpan throttle,
        Action<Exception>? onError,
        ErrorSubsystem subsystem)
    {
        ArgumentNullException.ThrowIfNull(execute);
        inner = new ScopedOperation<bool, TResult>(
            lifetime,
            dispatcher,
            (_, token) => execute(token),
            publish,
            policy,
            ownership,
            releaseUndelivered,
            debounce,
            throttle,
            onError,
            subsystem);
    }

    public OperationPolicy Policy => inner.Policy;
    public ResultOwnership Ownership => inner.Ownership;
    public AsyncOperationStatus Status => inner.Status;
    public bool IsRunning => inner.IsRunning;
    public bool IsSucceeded => inner.IsSucceeded;
    public bool HasError => inner.HasError;
    public Exception? Error => inner.Error;
    public string? ErrorMessage => inner.ErrorMessage;
    public OperationDisposition? LastDisposition => inner.LastDisposition;
    public int ActiveCount => inner.ActiveCount;
    public TResult? Result => inner.Result;
    public bool HasResult => inner.HasResult;
    public AsyncOperationSnapshot Snapshot => inner.Snapshot;

    public event PropertyChangedEventHandler? PropertyChanged
    {
        add => inner.PropertyChanged += value;
        remove => inner.PropertyChanged -= value;
    }

    public event Action<AsyncOperationSnapshot>? StateChanged
    {
        add => inner.StateChanged += value;
        remove => inner.StateChanged -= value;
    }

    public Task<OperationDisposition> RunAsync(CancellationToken cancellationToken = default) =>
        inner.RunAsync(true, cancellationToken);

    public void Trigger(CancellationToken cancellationToken = default) =>
        inner.Trigger(true, cancellationToken);

    public void Cancel() => inner.Cancel();

    public void Reset() => inner.Reset();
}

/// <summary>Runs UI-owned asynchronous actions without a result value under a lifetime.</summary>
public sealed class ScopedOperation : INotifyPropertyChanged
{
    private readonly ScopedOperation<bool, bool> inner;

    public ScopedOperation(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<CancellationToken, ValueTask> execute,
        OperationPolicy policy = OperationPolicy.LatestWins,
        TimeSpan debounce = default,
        TimeSpan throttle = default,
        Action<Exception>? onError = null)
        : this(lifetime, dispatcher, execute, policy, debounce, throttle, onError, ErrorSubsystem.Lifetime)
    {
    }

    internal ScopedOperation(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        Func<CancellationToken, ValueTask> execute,
        OperationPolicy policy,
        TimeSpan debounce,
        TimeSpan throttle,
        Action<Exception>? onError,
        ErrorSubsystem subsystem)
    {
        ArgumentNullException.ThrowIfNull(execute);
        inner = new ScopedOperation<bool, bool>(
            lifetime,
            dispatcher,
            async (_, token) =>
            {
                await execute(token);
                return true;
            },
            null,
            policy,
            ResultOwnership.Shared,
            null,
            debounce,
            throttle,
            onError,
            subsystem);
    }

    public OperationPolicy Policy => inner.Policy;
    public AsyncOperationStatus Status => inner.Status;
    public bool IsRunning => inner.IsRunning;
    public bool IsSucceeded => inner.IsSucceeded;
    public bool HasError => inner.HasError;
    public Exception? Error => inner.Error;
    public string? ErrorMessage => inner.ErrorMessage;
    public OperationDisposition? LastDisposition => inner.LastDisposition;
    public int ActiveCount => inner.ActiveCount;
    public AsyncOperationSnapshot Snapshot => inner.Snapshot;

    public event PropertyChangedEventHandler? PropertyChanged
    {
        add => inner.PropertyChanged += value;
        remove => inner.PropertyChanged -= value;
    }

    public event Action<AsyncOperationSnapshot>? StateChanged
    {
        add => inner.StateChanged += value;
        remove => inner.StateChanged -= value;
    }

    public Task<OperationDisposition> RunAsync(CancellationToken cancellationToken = default) =>
        inner.RunAsync(true, cancellationToken);

    public void Trigger(CancellationToken cancellationToken = default) =>
        inner.Trigger(true, cancellationToken);

    public void Cancel() => inner.Cancel();

    public void Reset() => inner.Reset();
}
