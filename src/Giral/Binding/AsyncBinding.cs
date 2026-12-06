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
        Action<TResult>? releaseUndelivered = null)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(execute);
        dispatcher.VerifyAccess();
        if (target.Write is null)
            throw new ArgumentException("The target endpoint must be writable.", nameof(target));

        var scope = lifetime.CreateChild();
        AsyncBindingHandle<TInput, TResult>? binding = null;
        try
        {
            binding = new AsyncBindingHandle<TInput, TResult>(scope, dispatcher, source, target, execute,
                releaseUndelivered);
            binding.Start();
            return binding;
        }
        catch
        {
            binding?.Dispose();
            if (scope.IsActive)
                _ = scope.DisposeAsync();
            throw;
        }
    }
}

internal sealed class AsyncBindingHandle<TInput, TResult> : IDisposable
{
    private readonly object gate = new();
    private readonly LifetimeScope scope;
    private readonly IUiDispatcher dispatcher;
    private readonly ScopedOperation<(TInput Input, long Revision), (TResult Result, long Revision)> operation;
    private readonly Action<TResult>? releaseUndelivered;
    private BindingEndpoint<TInput>? source;
    private BindingEndpoint<TResult>? target;
    private IDisposable? subscription;
    private IDisposable? releaseRegistration;
    private bool disposed;
    private bool queued;
    private long revision;

    internal AsyncBindingHandle(LifetimeScope scope, IUiDispatcher dispatcher,
        BindingEndpoint<TInput> source, BindingEndpoint<TResult> target,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute, Action<TResult>? releaseUndelivered)
    {
        this.scope = scope;
        this.dispatcher = dispatcher;
        this.source = source;
        this.target = target;
        this.releaseUndelivered = releaseUndelivered;
        operation = new(scope, dispatcher,
            async (request, token) => (await execute(request.Input, token), request.Revision),
            Publish, OperationPolicy.LatestWins, response => releaseUndelivered?.Invoke(response.Result));
    }

    internal void Start()
    {
        releaseRegistration = scope.OnRelease(Dispose);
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
        Refresh();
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
        catch (Exception error)
        {
            lock (gate) queued = false;
            scope.Report(error);
        }
    }

    private void DispatchRefresh()
    {
        lock (gate)
        {
            queued = false;
            if (disposed || !scope.IsActive) return;
        }
        Refresh();
    }

    private void Refresh()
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

        try
        {
            var input = current.Read();
            scope.Run(async cancellationToken =>
            {
                await operation.RunAsync((input, version), cancellationToken);
            });
        }
        catch (Exception error)
        {
            scope.Report(error);
        }
    }

    private void Publish((TResult Result, long Revision) response)
    {
        Action<TResult>? write;
        lock (gate)
            write = !disposed && revision == response.Revision ? target?.Write : null;

        if (write is not null)
            write(response.Result);
        else
        {
            try { releaseUndelivered?.Invoke(response.Result); }
            catch (Exception error) { scope.Report(error); }
        }
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        IDisposable? sourceToken;
        IDisposable? ownerToken;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            queued = false;
            source = null;
            target = null;
            sourceToken = subscription;
            ownerToken = releaseRegistration;
            subscription = null;
            releaseRegistration = null;
        }

        operation.Cancel();
        try { sourceToken?.Dispose(); }
        catch (Exception error) { scope.Report(error); }
        try { ownerToken?.Dispose(); }
        catch (Exception error) { scope.Report(error); }
        if (scope.IsActive)
            _ = CloseScopeAsync();
    }

    private async Task CloseScopeAsync()
    {
        try { await scope.DisposeAsync(); }
        catch (Exception error) { scope.Report(error); }
    }
}
