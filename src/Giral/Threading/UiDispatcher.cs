namespace Giral;

public interface IUiDispatcher
{
    bool CheckAccess();
    void VerifyAccess();
    void Post(Action action);
    Task InvokeAsync(Action action, CancellationToken cancellationToken = default);
}

internal sealed class UiDispatcher(Action<Exception> report) : IUiDispatcher
{
    private const int BatchSize = 64;
    private readonly Thread uiThread = Thread.CurrentThread;
    private readonly object gate = new();
    private readonly Queue<Work> queue = new();
    private bool scheduled;
    private bool accepting = true;
    private bool sealedDispatcher;

    public bool CheckAccess() => Thread.CurrentThread == uiThread;

    public void VerifyAccess()
    {
        if (!CheckAccess())
            throw new InvalidOperationException("GTK access requires the application thread.");
    }

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Enqueue(new Work(() =>
        {
            if (IsAccepting())
                RunGuarded(action);
        }), applicationWork: true);
    }

    public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        var registrationDisposed = 0;
        void DisposeRegistration()
        {
            if (Interlocked.Exchange(ref registrationDisposed, 1) == 0)
                registration.Dispose();
        }

        var work = new Work(() =>
        {
            DisposeRegistration();
            if (completion.Task.IsCompleted)
                return;
            if (!IsAccepting())
            {
                completion.TrySetException(Stopping());
                return;
            }
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }, () =>
        {
            DisposeRegistration();
            completion.TrySetException(Stopping());
        });

        try
        {
            Enqueue(work, applicationWork: true);
        }
        catch (InvalidOperationException ex)
        {
            DisposeRegistration();
            completion.TrySetException(ex);
        }
        return completion.Task;
    }

    // Internal continuations remain dispatchable while asynchronous cleanup drains.
    internal SynchronizationContext CreateContext() => new UiContext(this);

    internal void BeginStop()
    {
        VerifyAccess();
        lock (gate)
            accepting = false;
    }

    internal void Seal()
    {
        VerifyAccess();
        lock (gate)
        {
            accepting = false;
            sealedDispatcher = true;
        }

        while (TryTake(out var work))
            work.Drop?.Invoke();

    }

    internal void Defer(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Enqueue(new Work(() => RunGuarded(action)), applicationWork: false);
    }

    private bool IsAccepting()
    {
        lock (gate)
            return accepting;
    }

    private void Enqueue(Work work, bool applicationWork)
    {
        lock (gate)
        {
            if (sealedDispatcher || (applicationWork && !accepting))
                throw Stopping();

            if (!scheduled)
            {
                using (ExecutionContext.SuppressFlow())
                    GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, Pump);
                scheduled = true;
            }
            queue.Enqueue(work);
        }
    }

    private bool Pump()
    {
        for (var i = 0; i < BatchSize && TryTake(out var work); i++)
            work.Run();

        lock (gate)
        {
            scheduled = queue.Count > 0;
            return scheduled;
        }
    }

    private bool TryTake(out Work work)
    {
        lock (gate)
            return queue.TryDequeue(out work!);
    }

    private void RunGuarded(Action action)
    {
        try
        {
            VerifyAccess();
            action();
        }
        catch (Exception ex)
        {
            try { report(ex); }
            catch { }
        }
    }

    private static InvalidOperationException Stopping() => new("The UI dispatcher is stopping.");

    private sealed record Work(Action Run, Action? Drop = null);

    private sealed class UiContext(UiDispatcher dispatcher) : SynchronizationContext
    {
        public override SynchronizationContext CreateCopy() => new UiContext(dispatcher);

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                dispatcher.Defer(() => d(state));
            }
            catch (InvalidOperationException ex)
            {
                dispatcher.ReportLateContinuation(ex);
            }
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            dispatcher.VerifyAccess();
            d(state);
        }
    }

    private void ReportLateContinuation(Exception ex)
    {
        try { report(ex); }
        catch { }
    }
}
