namespace Giral;

/// <summary>Creates and manages typed endpoint bindings.</summary>
public static class Binding
{
    public static BindingHandle Connect<TSource, TTarget>(LifetimeScope lifetime, IUiDispatcher dispatcher,
        BindingEndpoint<TSource> source, BindingEndpoint<TTarget> target,
        BindingOptions<TSource, TTarget> options)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);
        dispatcher.VerifyAccess();
        if (!lifetime.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
        if (options.Mode is BindingMode.TwoWay or BindingMode.OneWayToSource &&
            (source.Write is null || (options.ConvertBack is null && typeof(TSource) != typeof(TTarget))))
            throw new ArgumentException("Two-way and one-way-to-source bindings require a writable source and a reverse converter unless the endpoint types are identical.", nameof(options));
        if (options.Mode is BindingMode.OneWay or BindingMode.TwoWay or BindingMode.OneTime && target.Write is null)
            throw new ArgumentException("The selected binding mode requires a writable target.", nameof(target));

        var handle = new BindingHandle<TSource, TTarget>(lifetime, dispatcher, source, target, options);
        handle.Start();
        return handle;
    }
}

/// <summary>A disposable binding with explicit source and target update operations.</summary>
public abstract class BindingHandle : IDisposable
{
    public abstract void UpdateSource();
    public abstract void UpdateTarget();
    public abstract void Dispose();
}

internal sealed class BindingHandle<TSource, TTarget> : BindingHandle
{
    private LifetimeScope? lifetime;
    private readonly IUiDispatcher dispatcher;
    private BindingEndpoint<TSource>? source;
    private BindingEndpoint<TTarget>? target;
    private readonly BindingOptions<TSource, TTarget> options;
    private readonly object gate = new();
    private IDisposable? sourceSubscription;
    private IDisposable? targetSubscription;
    private IDisposable? lifetimeRegistration;
    private long generation = 1;
    private int updating;
    private bool sourceQueued;
    private bool targetQueued;
    private bool disposed;
    internal BindingHandle(LifetimeScope lifetime, IUiDispatcher dispatcher, BindingEndpoint<TSource> source,
        BindingEndpoint<TTarget> target, BindingOptions<TSource, TTarget> options)
    {
        this.lifetime = lifetime;
        this.dispatcher = dispatcher;
        this.source = source;
        this.target = target;
        this.options = options;
    }

    internal void Start()
    {
        try
        {
            lifetimeRegistration = lifetime!.OnRelease(Dispose);
            switch (options.Mode)
            {
                case BindingMode.OneWay:
                    sourceSubscription = source!.Subscribe?.Invoke(() => Queue(targetUpdate: true));
                    UpdateTarget();
                    break;
                case BindingMode.TwoWay:
                    sourceSubscription = source!.Subscribe?.Invoke(() => Queue(targetUpdate: true));
                    if (options.UpdateSourceTrigger == BindingUpdateSourceTrigger.Changed)
                        targetSubscription = target!.Subscribe?.Invoke(() => Queue(targetUpdate: false));
                    UpdateTarget();
                    break;
                case BindingMode.OneTime:
                    UpdateTarget();
                    break;
                case BindingMode.OneWayToSource:
                    if (options.UpdateSourceTrigger == BindingUpdateSourceTrigger.Changed)
                        targetSubscription = target!.Subscribe?.Invoke(() => Queue(targetUpdate: false));
                    UpdateSource();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(options.Mode));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public override void UpdateSource()
    {
        dispatcher.VerifyAccess();
        if (!IsActive || options.Mode is not (BindingMode.TwoWay or BindingMode.OneWayToSource)) return;
        if (Interlocked.Exchange(ref updating, 1) != 0) return;
        try
        {
            var currentTarget = target;
            var currentSource = source;
            if (currentTarget is null || currentSource is null) return;
            var read = currentTarget.Read();
            var value = (options.ConvertBack ?? BindingConversion<TSource, TTarget>.ConvertBack)(read);
            var error = options.Validate?.Invoke(value);
            options.ValidationChanged?.Invoke(error);
            if (error is null) currentSource.Write!(value);
        }
        finally { Volatile.Write(ref updating, 0); }
    }

    public override void UpdateTarget()
    {
        dispatcher.VerifyAccess();
        if (!IsActive || options.Mode == BindingMode.OneWayToSource) return;
        if (Interlocked.Exchange(ref updating, 1) != 0) return;
        try
        {
            var currentSource = source;
            var currentTarget = target;
            if (currentSource is null || currentTarget is null) return;
            var input = currentSource.Read();
            var value = options.HasFallbackValue && input is null
                ? options.FallbackValue!
                : options.Convert(input);
            currentTarget.Write!(value);
            if (options.Validate is not null)
                options.ValidationChanged?.Invoke(options.Validate(input));
        }
        finally { Volatile.Write(ref updating, 0); }
    }

    private void Queue(bool targetUpdate)
    {
        if (dispatcher.CheckAccess() && Volatile.Read(ref updating) != 0) return;
        long token;
        lock (gate)
        {
            if (disposed) return;
            if (targetUpdate ? targetQueued : sourceQueued) return;
            if (targetUpdate) targetQueued = true;
            else sourceQueued = true;
            token = generation;
        }
        try
        {
            dispatcher.Post(() =>
            {
                lock (gate)
                {
                    if (targetUpdate) targetQueued = false;
                    else sourceQueued = false;
                    if (disposed || token != generation) return;
                }
                if (lifetime?.IsActive == true)
                {
                    if (targetUpdate) UpdateTarget();
                    else UpdateSource();
                }
            });
        }
        catch
        {
            lock (gate)
            {
                if (targetUpdate) targetQueued = false;
                else sourceQueued = false;
            }
            throw;
        }
    }

    private bool IsActive
    {
        get { lock (gate) return !disposed && lifetime?.IsActive == true; }
    }

    public override void Dispose()
    {
        dispatcher.VerifyAccess();
        IDisposable? sourceToken;
        IDisposable? targetToken;
        IDisposable? ownerToken;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            generation++;
            lifetime = null;
            source = null;
            target = null;
            sourceToken = sourceSubscription;
            targetToken = targetSubscription;
            ownerToken = lifetimeRegistration;
            sourceSubscription = targetSubscription = lifetimeRegistration = null;
            sourceQueued = targetQueued = false;
        }
        List<Exception>? errors = null;
        DisposeOne(sourceToken, ref errors);
        DisposeOne(targetToken, ref errors);
        DisposeOne(ownerToken, ref errors);
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is not null) throw new AggregateException(errors);
    }

    private static void DisposeOne(IDisposable? item, ref List<Exception>? errors)
    {
        if (item is null) return;
        try { item.Dispose(); }
        catch (Exception error) { (errors ??= []).Add(error); }
    }
}
