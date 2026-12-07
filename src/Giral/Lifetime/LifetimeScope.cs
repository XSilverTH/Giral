namespace Giral;

/// <summary>
/// Owns logical work, retirement callbacks, and final resource release for a UI lifetime.
/// Retirement immediately gates new work, cancels operations, disconnects subscriptions, and
/// transitions descendants; final release runs only after all child scopes and tracked work complete.
/// </summary>
public sealed class LifetimeScope : IAsyncDisposable
{
    private static readonly AsyncLocal<ActiveExecution?> CurrentExecution = new();

    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private readonly LifetimeScope? parent;
    private readonly ErrorReporter reporter;
    private readonly object gate = new();
    private readonly CancellationTokenSource cancellationSource;
    private readonly CancellationToken cancellationToken;
    private readonly List<LifetimeScope> children = new();
    private readonly List<CallbackEntry> retires = new();
    private readonly List<ReleaseEntryBase> releases = new();
    private readonly HashSet<Task> work = new();
    private volatile bool active = true;
    private volatile bool retired;
    private volatile bool disposed;
    private DisposalState? disposal;

    public LifetimeScope()
        : this((ErrorReporter?)null)
    {
    }

    public LifetimeScope(Action<ErrorReport>? errorHandler)
        : this(errorHandler is null ? null : ErrorReporter.FromHandler(errorHandler))
    {
    }

    internal LifetimeScope(ErrorReporter? reporter)
    {
        this.reporter = reporter ?? ErrorReporter.CurrentOrFallback;
        cancellationSource = new CancellationTokenSource();
        cancellationToken = cancellationSource.Token;
    }

    private LifetimeScope(LifetimeScope parent)
    {
        this.parent = parent;
        reporter = parent.reporter;
        parent.VerifyAccess();
        lock (parent.gate)
        {
            if (!parent.IsActive)
                throw new ObjectDisposedException(nameof(LifetimeScope));
            cancellationSource = CancellationTokenSource.CreateLinkedTokenSource(parent.cancellationToken);
            cancellationToken = cancellationSource.Token;
            parent.children.Add(this);
        }
    }

    public bool IsActive => active && (parent?.IsActive ?? true);

    public bool IsRetired => retired || (parent?.IsRetired ?? false);

    public bool IsDisposed => disposed;

    public CancellationToken CancellationToken => cancellationToken;

    public LifetimeScope CreateChild()
    {
        VerifyAccess();
        return new LifetimeScope(this);
    }

    /// <summary>
    /// Registers a synchronous callback invoked when this scope enters retirement,
    /// before awaiting outstanding work or running final <see cref="OnRelease"/> callbacks.
    /// </summary>
    public IDisposable OnRetire(Action retire)
    {
        ArgumentNullException.ThrowIfNull(retire);
        VerifyAccess();
        lock (gate)
        {
            if (!IsActive)
                throw new ObjectDisposedException(nameof(LifetimeScope));
            var entry = new CallbackEntry(this, retire);
            retires.Add(entry);
            return entry;
        }
    }

    /// <summary>
    /// Registers a synchronous resource release callback invoked at final destruction,
    /// after all child scopes and tracked asynchronous work have completed.
    /// </summary>
    public IDisposable OnRelease(Action release)
    {
        ArgumentNullException.ThrowIfNull(release);
        VerifyAccess();
        lock (gate)
        {
            if (!IsActive)
                throw new ObjectDisposedException(nameof(LifetimeScope));
            var entry = new SyncReleaseEntry(this, release);
            releases.Add(entry);
            return entry;
        }
    }

    /// <summary>
    /// Registers an asynchronous resource release callback invoked at final destruction,
    /// after all child scopes and tracked asynchronous work have completed.
    /// </summary>
    public IAsyncDisposable OnReleaseAsync(Func<ValueTask> release)
    {
        ArgumentNullException.ThrowIfNull(release);
        VerifyAccess();
        lock (gate)
        {
            if (!IsActive)
                throw new ObjectDisposedException(nameof(LifetimeScope));
            var entry = new AsyncReleaseEntry(this, release);
            releases.Add(entry);
            return entry;
        }
    }

    public void Run(Func<CancellationToken, Task> operation) =>
        Run(operation, ErrorSubsystem.Lifetime, "Run");

    internal void Run(
        Func<CancellationToken, Task> operation,
        ErrorSubsystem subsystem,
        string operationName,
        string? context = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        VerifyAccess();

        TaskCompletionSource<bool> trackedWork;
        lock (gate)
        {
            if (!IsActive)
                return;
            trackedWork = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            work.Add(trackedWork.Task);
        }

        Task task;
        var previousExecution = CurrentExecution.Value;
        CurrentExecution.Value = new ActiveExecution(this, previousExecution);
        try
        {
            task = operation(cancellationToken) ?? throw new InvalidOperationException("A lifetime operation returned a null task.");
        }
        catch (OperationCanceledException ex) when (IsExpectedCancellation(ex))
        {
            task = Task.CompletedTask;
        }
        catch (Exception ex)
        {
            task = Task.FromException(ex);
        }
        finally
        {
            CurrentExecution.Value = previousExecution;
        }

        _ = Track(task, trackedWork, subsystem, operationName, context);
    }

    internal void Report(
        Exception error,
        ErrorSubsystem subsystem = ErrorSubsystem.Lifetime,
        string operation = "Operation",
        ErrorPhase phase = ErrorPhase.Execution,
        string? context = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        reporter.Report(error, subsystem, operation, phase, context);
    }

    /// <summary>
    /// Synchronously retires this scope and its active descendants: gates new work,
    /// requests cancellation, runs <see cref="OnRetire"/> callbacks, and begins supervised
    /// draining toward final destruction without blocking on outstanding operations.
    /// </summary>
    public void Retire()
    {
        VerifyAccess();
        var plan = PrepareRetire(awaitedByCaller: false);
        if (plan is not null)
            StartDrain(plan);
    }

    internal void RetireSupervised()
    {
        VerifyAccess();
        var plan = PrepareRetire(awaitedByCaller: true);
        if (plan is not null)
            StartDrain(plan);
    }

    public ValueTask DisposeAsync()
    {
        VerifyAccess();
        if (disposed && disposal is { } completed)
            return new ValueTask(completed.Completion.Task);
        if (IsExecutingWithin())
            throw new InvalidOperationException(
                "Cannot await disposal of a LifetimeScope from within an operation it tracks; call Retire() instead.");

        var plan = PrepareRetire(awaitedByCaller: true);
        var state = disposal!;
        state.AwaitedByCaller = true;
        if (plan is not null)
            StartDrain(plan);
        return new ValueTask(state.Completion.Task);
    }

    internal ValueTask WaitForCompletionAsync()
    {
        VerifyAccess();
        var plan = PrepareRetire(awaitedByCaller: true);
        var state = disposal!;
        state.AwaitedByCaller = true;
        if (plan is not null)
            StartDrain(plan);
        return new ValueTask(state.Completion.Task);
    }

    internal bool IsExecutingWithin()
    {
        for (var current = CurrentExecution.Value; current is not null; current = current.Parent)
        {
            if (current.Scope.IsSelfOrDescendantOf(this))
                return true;
        }
        return false;
    }

    private bool IsSelfOrDescendantOf(LifetimeScope ancestor)
    {
        for (var current = this; current is not null; current = current.parent)
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    private List<RetireNode>? PrepareRetire(bool awaitedByCaller)
    {
        if (disposal is not null)
            return null;

        var plan = new List<RetireNode>();
        var rootState = CollectActiveSubtree(this, plan, hasParentInPlan: false);
        if (awaitedByCaller)
            rootState.AwaitedByCaller = true;

        // Cancel descendants before ancestors while the entire subtree is already marked retired.
        for (var i = 0; i < plan.Count; i++)
            plan[i].Scope.Cancel(plan[i].State);

        // Run OnRetire callbacks bottom-up (children first, LIFO within each scope).
        for (var i = 0; i < plan.Count; i++)
            plan[i].Scope.InvokeRetires(plan[i].State);

        for (var i = 0; i < plan.Count; i++)
            plan[i].State.Prepared = true;

        return plan;
    }

    private static DisposalState CollectActiveSubtree(LifetimeScope scope, List<RetireNode> plan, bool hasParentInPlan)
    {
        LifetimeScope[] snapshotChildren;
        DisposalState state;
        lock (scope.gate)
        {
            if (scope.disposal is not null)
            {
                if (hasParentInPlan)
                    scope.disposal.AwaitedByParent = true;
                return scope.disposal;
            }

            scope.active = false;
            scope.retired = true;
            snapshotChildren = scope.children.ToArray();
            state = new DisposalState(
                scope,
                scope.retires.ToArray(),
                scope.releases.ToArray(),
                scope.work.ToArray());
            if (hasParentInPlan)
                state.AwaitedByParent = true;
            scope.disposal = state;
            scope.retires.Clear();
            scope.releases.Clear();
        }

        var childDisposals = new DisposalState[snapshotChildren.Length];
        for (var i = 0; i < snapshotChildren.Length; i++)
            childDisposals[i] = CollectActiveSubtree(snapshotChildren[i], plan, hasParentInPlan: true);
        state.ChildDisposals = childDisposals;

        plan.Add(new RetireNode(scope, state));
        return state;
    }

    private static void StartDrain(List<RetireNode> plan)
    {
        // Start children before parent; synchronous scopes complete bottom-up immediately.
        for (var i = 0; i < plan.Count; i++)
        {
            var node = plan[i];
            if (node.State.DrainStarted)
                continue;
            node.State.DrainStarted = true;
            _ = node.Scope.CompleteDisposalAsync(node.State);
        }
    }

    private async Task CompleteDisposalAsync(DisposalState state)
    {
        var pendingCount = state.ChildDisposals.Length + state.Work.Length;
        if (pendingCount > 0)
        {
            var pending = new Task[pendingCount];
            for (var i = 0; i < state.ChildDisposals.Length; i++)
            {
                state.ChildDisposals[i].AwaitedByParent = true;
                pending[i] = state.ChildDisposals[i].Completion.Task;
            }
            Array.Copy(state.Work, 0, pending, state.ChildDisposals.Length, state.Work.Length);

            for (var i = 0; i < pending.Length; i++)
            {
                try
                {
                    await pending[i].ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    state.Failures.Add(ex);
                }
            }
        }

        for (var i = state.Releases.Length - 1; i >= 0; i--)
        {
            try
            {
                await state.Releases[i].InvokeAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                state.Failures.Add(ex);
            }
        }

        state.Releases = [];
        state.ChildDisposals = [];
        state.Work = [];

        try
        {
            cancellationSource.Dispose();
        }
        catch (Exception ex)
        {
            state.Failures.Add(ex);
        }

        if (parent is not null)
        {
            lock (parent.gate)
                parent.children.Remove(this);
        }

        disposed = true;

        if (state.Failures.Count > 0)
        {
            var error = state.Failures.Count == 1
                ? state.Failures[0]
                : new AggregateException(state.Failures);
            state.Failures.Clear();
            state.Completion.TrySetException(error);
            if (!state.AwaitedByCaller && !state.AwaitedByParent && !state.Reported)
            {
                state.Reported = true;
                _ = state.Completion.Task.Exception;
                Report(error, ErrorSubsystem.Lifetime, "Retire", ErrorPhase.Teardown);
            }
        }
        else
        {
            state.Completion.TrySetResult(true);
        }
    }

    private void Cancel(DisposalState state)
    {
        try
        {
            cancellationSource.Cancel();
        }
        catch (Exception ex)
        {
            state.Failures.Add(ex);
        }
    }

    private void InvokeRetires(DisposalState state)
    {
        for (var i = state.Retires.Length - 1; i >= 0; i--)
        {
            try
            {
                state.Retires[i].Invoke();
            }
            catch (Exception ex)
            {
                state.Failures.Add(ex);
            }
        }
        state.Retires = [];
    }

    private async Task Track(
        Task task,
        TaskCompletionSource<bool> trackedWork,
        ErrorSubsystem subsystem,
        string operationName,
        string? context)
    {
        try
        {
            await task.ConfigureAwait(true);
        }
        catch (OperationCanceledException ex) when (IsExpectedCancellation(ex)) { }
        catch (Exception ex) { Report(ex, subsystem, operationName, ErrorPhase.Execution, context); }
        finally
        {
            lock (gate)
                work.Remove(trackedWork.Task);
            trackedWork.TrySetResult(true);
        }
    }

    private bool IsExpectedCancellation(OperationCanceledException error) =>
        cancellationToken.IsCancellationRequested &&
        (error.CancellationToken == cancellationToken ||
         !error.CancellationToken.CanBeCanceled ||
         error.CancellationToken.IsCancellationRequested);

    private void RemoveRetire(CallbackEntry entry)
    {
        lock (gate)
            retires.Remove(entry);
    }

    private void RemoveRelease(ReleaseEntryBase entry)
    {
        lock (gate)
            releases.Remove(entry);
    }

    internal void VerifyAccess()
    {
        if (Environment.CurrentManagedThreadId != ownerThread)
            throw new InvalidOperationException("Lifetime scopes must be used on their owning UI thread.");
    }

    private readonly record struct RetireNode(LifetimeScope Scope, DisposalState State);

    private sealed class ActiveExecution(LifetimeScope scope, ActiveExecution? parent)
    {
        public LifetimeScope Scope { get; } = scope;
        public ActiveExecution? Parent { get; } = parent;
    }

    private sealed class DisposalState(
        LifetimeScope owner,
        CallbackEntry[] retires,
        ReleaseEntryBase[] releases,
        Task[] work)
    {
        public LifetimeScope Owner { get; } = owner;
        public CallbackEntry[] Retires { get; set; } = retires;
        public ReleaseEntryBase[] Releases { get; set; } = releases;
        public Task[] Work { get; set; } = work;
        public DisposalState[] ChildDisposals { get; set; } = [];
        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<Exception> Failures { get; } = new();
        public bool Prepared { get; set; }
        public bool DrainStarted { get; set; }
        public bool AwaitedByCaller { get; set; }
        public bool AwaitedByParent { get; set; }
        public bool Reported { get; set; }
    }

    private sealed class CallbackEntry(LifetimeScope owner, Action action) : IDisposable
    {
        private Action? action = action;

        public void Invoke()
        {
            owner.VerifyAccess();
            Interlocked.Exchange(ref action, null)?.Invoke();
        }

        public void Dispose()
        {
            owner.VerifyAccess();
            var callback = Interlocked.Exchange(ref action, null);
            if (callback is null)
                return;
            owner.RemoveRetire(this);
            callback();
        }
    }

    private abstract class ReleaseEntryBase
    {
        public abstract ValueTask InvokeAsync();
    }

    private sealed class SyncReleaseEntry(LifetimeScope owner, Action action) : ReleaseEntryBase, IDisposable
    {
        private Action? action = action;

        public override ValueTask InvokeAsync()
        {
            owner.VerifyAccess();
            Interlocked.Exchange(ref action, null)?.Invoke();
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            owner.VerifyAccess();
            var callback = Interlocked.Exchange(ref action, null);
            if (callback is null)
                return;
            owner.RemoveRelease(this);
            callback();
        }
    }

    private sealed class AsyncReleaseEntry(LifetimeScope owner, Func<ValueTask> action) : ReleaseEntryBase, IAsyncDisposable
    {
        private Func<ValueTask>? action = action;

        public override ValueTask InvokeAsync()
        {
            owner.VerifyAccess();
            var callback = Interlocked.Exchange(ref action, null);
            return callback is null ? ValueTask.CompletedTask : callback();
        }

        public ValueTask DisposeAsync()
        {
            owner.VerifyAccess();
            var callback = Interlocked.Exchange(ref action, null);
            if (callback is null)
                return ValueTask.CompletedTask;
            owner.RemoveRelease(this);
            return callback();
        }
    }
}
