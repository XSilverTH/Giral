namespace Giral;

/// <summary>Coalesces state updates: debounce delivers after a quiet interval; throttle delivers the latest state at most once per interval.</summary>
public sealed class ScopedCoalescer<T> : IDisposable
{
    private LifetimeScope? lifetime;
    private readonly IUiDispatcher dispatcher;
    private readonly TimeSpan interval;
    private readonly bool debounce;
    private Action<T>? callback;
    private readonly object gate = new();
    private T? latest;
    private bool hasValue;
    private bool disposed;
    private bool refreshQueued;
    private IDisposable? registration;
    private IDisposable? timer;

    internal ScopedCoalescer(LifetimeScope lifetime, IUiDispatcher dispatcher, TimeSpan interval, bool debounce, Action<T> callback)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(callback);
        if (!lifetime.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
        dispatcher.VerifyAccess();
        this.lifetime = lifetime;
        this.dispatcher = dispatcher;
        this.interval = interval;
        this.debounce = debounce;
        this.callback = callback;
        registration = lifetime.OnRetire(Dispose);
    }

    /// <summary>Publishes a new state from any thread. Older pending state is replaced.</summary>
    public void Publish(T value)
    {
        lock (gate)
        {
            if (disposed || lifetime?.IsActive != true) return;
            latest = value;
            hasValue = true;
            if (refreshQueued) return;
            refreshQueued = true;
        }
        try { dispatcher.Post(Schedule); }
        catch
        {
            lock (gate) refreshQueued = false;
            throw;
        }
    }

    private void Schedule()
    {
        dispatcher.VerifyAccess();
        LifetimeScope? owner;
        lock (gate)
        {
            refreshQueued = false;
            if (disposed || !hasValue || (owner = lifetime)?.IsActive != true) return;
            if (debounce || timer is null)
            {
                timer?.Dispose();
                timer = ScopedScheduler.Delay(owner, interval, Deliver);
            }
        }
    }

    private void Deliver()
    {
        T value;
        LifetimeScope? owner;
        Action<T>? deliver;
        lock (gate)
        {
            if (disposed || !hasValue || (owner = lifetime)?.IsActive != true) return;
            value = latest!;
            latest = default;
            hasValue = false;
            timer = null;
            deliver = callback;
        }
        try { deliver?.Invoke(value); }
        catch (Exception ex) { owner.Report(ex, ErrorSubsystem.Dispatcher, debounce ? "Debounce" : "Throttle"); }
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        IDisposable? timerToDispose;
        IDisposable? registrationToDispose;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            lifetime = null;
            callback = null;
            hasValue = false;
            latest = default;
            refreshQueued = false;
            timerToDispose = timer; timer = null;
            registrationToDispose = registration; registration = null;
        }
        timerToDispose?.Dispose();
        registrationToDispose?.Dispose();
    }
}
