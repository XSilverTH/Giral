namespace Giral;

public interface IUiDispatcher
{
    bool CheckAccess();
    void VerifyAccess();
    void Post(Action action);
    Task InvokeAsync(Action action, CancellationToken cancellationToken = default);
}

internal sealed class UiDispatcher(ErrorReporter reporter) : IUiDispatcher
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
                RunGuarded(action, "Post");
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

    internal static IUiDispatcher? TryFromCurrentSynchronizationContext() =>
        SynchronizationContext.Current is UiContext context ? context.Dispatcher : null;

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
        {
            try { work.Drop?.Invoke(); }
            catch (Exception ex) { reporter.Report(ex, ErrorSubsystem.Dispatcher, "Seal", ErrorPhase.Shutdown); }
        }
    }

    internal void Defer(Action action, string operation = "Defer")
    {
        ArgumentNullException.ThrowIfNull(action);
        Enqueue(new Work(() => RunGuarded(action, operation)), applicationWork: false);
    }

    internal bool IsAccepting()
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
        try
        {
            for (var i = 0; i < BatchSize && TryTake(out var work); i++)
            {
                try { work.Run(); }
                catch (Exception ex) { reporter.Report(ex, ErrorSubsystem.Dispatcher, "Pump", ErrorPhase.Execution); }
            }

            lock (gate)
            {
                scheduled = queue.Count > 0;
                return scheduled;
            }
        }
        catch (Exception ex)
        {
            reporter.Report(ex, ErrorSubsystem.Dispatcher, "Pump", ErrorPhase.Execution);
            lock (gate)
            {
                scheduled = queue.Count > 0;
                return scheduled;
            }
        }
    }

    private bool TryTake(out Work work)
    {
        lock (gate)
            return queue.TryDequeue(out work!);
    }

    private void RunGuarded(Action action, string operation)
    {
        try
        {
            VerifyAccess();
            action();
        }
        catch (Exception ex)
        {
            reporter.Report(ex, ErrorSubsystem.Dispatcher, operation, ErrorPhase.Execution);
        }
    }

    private static InvalidOperationException Stopping() => new("The UI dispatcher is stopping.");

    private sealed record Work(Action Run, Action? Drop = null);

    private sealed class UiContext(UiDispatcher dispatcher) : SynchronizationContext
    {
        internal IUiDispatcher Dispatcher => dispatcher;

        public override SynchronizationContext CreateCopy() => new UiContext(dispatcher);

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                dispatcher.Defer(() => d(state), "PostContinuation");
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

    private void ReportLateContinuation(Exception ex) =>
        reporter.Report(ex, ErrorSubsystem.Dispatcher, "LateContinuation", ErrorPhase.Shutdown);
}
