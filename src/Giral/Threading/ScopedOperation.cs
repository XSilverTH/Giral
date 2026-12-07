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
public sealed class ScopedOperation<TInput, TResult>
{
    private readonly LifetimeScope lifetime;
    private readonly IUiDispatcher dispatcher;
    private readonly Func<TInput, CancellationToken, ValueTask<TResult>> execute;
    private readonly Action<TResult> publish;
    private readonly OperationPolicy policy;
    private readonly Action<TResult>? releaseUndelivered;
    private readonly ErrorSubsystem subsystem;
    private readonly Queue<Request> queue = new();
    private readonly HashSet<Request> active = new();
    private Request? latest;
    private bool released;
    private bool suppressAdmission;

    public ScopedOperation(LifetimeScope lifetime, IUiDispatcher dispatcher,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute, Action<TResult> publish,
        OperationPolicy policy = OperationPolicy.LatestWins, Action<TResult>? releaseUndelivered = null)
        : this(lifetime, dispatcher, execute, publish, policy, releaseUndelivered, ErrorSubsystem.Lifetime)
    {
    }

    internal ScopedOperation(LifetimeScope lifetime, IUiDispatcher dispatcher,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute, Action<TResult> publish,
        OperationPolicy policy, Action<TResult>? releaseUndelivered, ErrorSubsystem subsystem)
    {
        this.lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.publish = publish ?? throw new ArgumentNullException(nameof(publish));
        this.policy = policy;
        this.releaseUndelivered = releaseUndelivered;
        this.subsystem = subsystem;
        dispatcher.VerifyAccess();
        lifetime.OnRetire(Release);
    }

    public Task<OperationDisposition> RunAsync(TInput input, CancellationToken cancellationToken = default)
    {
        dispatcher.VerifyAccess();
        if (SynchronizationContext.Current is null)
            throw new InvalidOperationException("Scoped asynchronous operations require a UI synchronization context.");
        if (released || !lifetime.IsActive || cancellationToken.IsCancellationRequested)
            return Task.FromResult(OperationDisposition.Cancelled);
        if (policy == OperationPolicy.Exclusive && active.Count != 0)
            return Task.FromResult(OperationDisposition.Rejected);

        var request = new Request(input, cancellationToken);
        if (policy == OperationPolicy.LatestWins)
        {
            if (latest is { } previous && !previous.Terminal)
                FinishWithoutResult(previous, OperationDisposition.Superseded);
            latest = request;
        }

        if (policy == OperationPolicy.Sequential && active.Count != 0)
            queue.Enqueue(request);
        else
            Start(request);
        return request.Completion.Task;
    }

    public void Cancel()
    {
        dispatcher.VerifyAccess();
        if (released) return;
        suppressAdmission = true;
        try
        {
            latest = null;
            while (queue.Count != 0)
                FinishWithoutResult(queue.Dequeue(), OperationDisposition.Cancelled);
            foreach (var request in active.ToArray())
                FinishWithoutResult(request, OperationDisposition.Cancelled);
        }
        finally { suppressAdmission = false; }
        AdmitNext();
    }

    private void Start(Request request)
    {
        if (released || request.Terminal) return;
        if (request.CallerToken.IsCancellationRequested || !lifetime.IsActive)
        {
            FinishWithoutResult(request, OperationDisposition.Cancelled);
            return;
        }
        active.Add(request);
        try
        {
            lifetime.Run(scopeToken => Execute(request, scopeToken), subsystem, "RunAsync");
        }
        catch (Exception ex)
        {
            active.Remove(request);
            request.Fail(ex);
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
                _ => request.Finish(OperationDisposition.Cancelled));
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
                _ => request.Fail(ex));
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
        var disposition = request.Terminal ? request.Disposition
            : request.CallerToken.IsCancellationRequested || !lifetime.IsActive || released
                ? OperationDisposition.Cancelled
                : policy == OperationPolicy.LatestWins && !ReferenceEquals(latest, request)
                    ? OperationDisposition.Superseded : OperationDisposition.Completed;
        if (ReferenceEquals(latest, request)) latest = null;

        if (disposition == OperationDisposition.Completed)
        {
            request.Settling = true;
            try
            {
                publish(result);
                request.Finish(OperationDisposition.Completed);
            }
            catch (Exception ex)
            {
                try { ReleaseResult(result); }
                catch (Exception releaseError) { ex = new AggregateException(ex, releaseError); }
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
            request.Finish(disposition);
        }
        catch (Exception ex)
        {
            if (request.Terminal) lifetime.Report(ex, subsystem, "ReleaseUndelivered", ErrorPhase.Teardown);
            else request.Fail(ex);
        }
        finally
        {
            request.Dispose();
            AdmitNext();
        }
    }

    private void Fail(Request request, Exception error)
    {
        active.Remove(request);
        request.Fail(error);
        request.Dispose();
        if (ReferenceEquals(latest, request)) latest = null;
        AdmitNext();
    }

    private void FinishActual(Request request, OperationDisposition disposition)
    {
        active.Remove(request);
        if (!request.Terminal) request.Finish(disposition);
        request.Dispose();
        if (ReferenceEquals(latest, request)) latest = null;
        AdmitNext();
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
        suppressAdmission = true;
        try
        {
            while (queue.Count != 0)
                FinishWithoutResult(queue.Dequeue(), OperationDisposition.Cancelled);
            foreach (var request in active.ToArray())
                FinishWithoutResult(request, OperationDisposition.Cancelled);
            latest = null;
        }
        finally { suppressAdmission = false; }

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

    private void ReleaseResult(TResult result) => releaseUndelivered?.Invoke(result);

    private sealed class Request(TInput input, CancellationToken callerToken)
    {
        internal readonly TaskCompletionSource<OperationDisposition> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Cancellation = new();
        internal TInput? Input = input;
        internal CancellationToken CallerToken = callerToken;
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
            Completion.TrySetResult(disposition);
        }
        internal void Fail(Exception error)
        {
            if (Terminal) return;
            Terminal = true;
            Input = default;
            CallerToken = default;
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
            Cancellation.Dispose();
        }
    }

}
