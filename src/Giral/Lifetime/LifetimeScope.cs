namespace Giral;

/// <summary>Owns work and releases associated with a logical UI lifetime.</summary>
public sealed class LifetimeScope : IAsyncDisposable
{
    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private readonly LifetimeScope? parent;
    private readonly object gate = new();
    private readonly CancellationTokenSource cancellationSource;
    private readonly CancellationToken cancellationToken;
    private readonly List<LifetimeScope> children = new();
    private readonly List<ReleaseEntry> releases = new();
    private readonly HashSet<Task> work = new();
    private volatile bool active = true;
    private DisposalState? disposal;

    public LifetimeScope()
    {
        cancellationSource = new CancellationTokenSource();
        cancellationToken = cancellationSource.Token;
    }

    private LifetimeScope(LifetimeScope parent)
    {
        this.parent = parent;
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

    public CancellationToken CancellationToken => cancellationToken;

    public LifetimeScope CreateChild()
    {
        VerifyAccess();
        return new LifetimeScope(this);
    }

    public IDisposable OnRelease(Action release)
    {
        ArgumentNullException.ThrowIfNull(release);
        VerifyAccess();
        lock (gate)
        {
            if (!IsActive)
                throw new ObjectDisposedException(nameof(LifetimeScope));
            var entry = new ReleaseEntry(this, release);
            releases.Add(entry);
            return entry;
        }
    }

    public void Run(Func<CancellationToken, Task> operation)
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
        try
        {
            task = operation(cancellationToken) ?? throw new InvalidOperationException("A lifetime operation returned a null task.");
        }
        catch (OperationCanceledException ex) when (IsOwnCancellation(ex))
        {
            task = Task.CompletedTask;
        }
        catch (Exception ex)
        {
            task = Task.FromException(ex);
        }

        _ = Track(task, trackedWork);
    }

    internal void Report(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        try { Console.Error.WriteLine(error); }
        catch { }
    }

    public ValueTask DisposeAsync()
    {
        VerifyAccess();
        var state = PrepareDispose();
        if (state.Prepared)
            StartDrain(state);
        return new ValueTask(state.Completion.Task);
    }

    private DisposalState PrepareDispose()
    {
        DisposalState state;
        lock (gate)
        {
            if (disposal is not null)
                return disposal;

            active = false;
            state = new DisposalState(this, children.ToArray(), releases.ToArray(), work.ToArray());
            disposal = state;
            children.Clear();
            releases.Clear();
        }

        Cancel(state);
        state.ChildDisposals = new DisposalState[state.Children.Length];
        for (var i = 0; i < state.Children.Length; ++i)
            state.ChildDisposals[i] = state.Children[i].PrepareDispose();

        for (var i = state.Releases.Length - 1; i >= 0; --i)
        {
            try { state.Releases[i].Invoke(); }
            catch (Exception ex) { state.Failures.Add(ex); }
        }

        state.Prepared = true;
        return state;
    }

    private void StartDrain(DisposalState state)
    {
        if (state.DrainStarted)
            return;
        state.DrainStarted = true;

        foreach (var child in state.ChildDisposals)
            child.Owner.StartDrain(child);
        _ = CompleteDisposalAsync(state);
    }

    private async Task CompleteDisposalAsync(DisposalState state)
    {
        try
        {
            var pending = new Task[state.ChildDisposals.Length + state.Work.Length];
            for (var i = 0; i < state.ChildDisposals.Length; ++i)
                pending[i] = state.ChildDisposals[i].Completion.Task;
            Array.Copy(state.Work, 0, pending, state.ChildDisposals.Length, state.Work.Length);
            await Task.WhenAll(pending).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            state.Failures.Add(ex);
        }

        try { cancellationSource.Dispose(); }
        catch (Exception ex) { state.Failures.Add(ex); }

        if (parent is not null)
        {
            lock (parent.gate)
                parent.children.Remove(this);
        }

        if (state.Failures.Count > 0)
            Report(new AggregateException(state.Failures));
        state.Completion.TrySetResult(true);
    }

    private void Cancel(DisposalState state)
    {
        try { cancellationSource.Cancel(); }
        catch (Exception ex) { state.Failures.Add(ex); }
    }

    private async Task Track(Task task, TaskCompletionSource<bool> trackedWork)
    {
        try
        {
            await task.ConfigureAwait(true);
        }
        catch (OperationCanceledException ex) when (IsOwnCancellation(ex)) { }
        catch (Exception ex) { Report(ex); }
        finally
        {
            lock (gate)
                work.Remove(trackedWork.Task);
            trackedWork.TrySetResult(true);
        }
    }

    private bool IsOwnCancellation(OperationCanceledException error) =>
        cancellationToken.IsCancellationRequested && error.CancellationToken == cancellationToken;

    private void RemoveRelease(ReleaseEntry entry)
    {
        lock (gate)
            releases.Remove(entry);
    }

    internal void VerifyAccess()
    {
        if (Environment.CurrentManagedThreadId != ownerThread)
            throw new InvalidOperationException("Lifetime scopes must be used on their owning UI thread.");
    }

    private sealed class DisposalState(LifetimeScope owner, LifetimeScope[] children, ReleaseEntry[] releases, Task[] work)
    {
        public LifetimeScope[] Children { get; } = children;
        public ReleaseEntry[] Releases { get; } = releases;
        public Task[] Work { get; } = work;
        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DisposalState[] ChildDisposals { get; set; } = [];
        public List<Exception> Failures { get; } = new();
        public bool Prepared { get; set; }
        public bool DrainStarted { get; set; }
        public LifetimeScope Owner { get; } = owner;
    }

    private sealed class ReleaseEntry(LifetimeScope owner, Action action) : IDisposable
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
            owner.RemoveRelease(this);
            callback();
        }
    }
}
