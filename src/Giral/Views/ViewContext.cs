namespace Giral;

/// <summary>Provides services, lifetime ownership, dispatch, and inherited typed features to a view.</summary>
public sealed class ViewContext
{
    private readonly object? feature;
    private readonly Type? featureType;
    private AsyncScope? asyncScope;

    public ViewContext(IServiceProvider services, LifetimeScope lifetime, IUiDispatcher dispatcher)
        : this(services, lifetime, dispatcher, null, null, null)
    {
    }

    internal ViewContext(ViewContext parent, LifetimeScope lifetime)
        : this(parent, parent.Services, lifetime)
    {
    }

    internal ViewContext(ViewContext parent, IServiceProvider services, LifetimeScope lifetime)
        : this(services, lifetime, parent.Dispatcher, parent, null, null)
    {
    }

    private ViewContext(
        IServiceProvider services,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        ViewContext? parent,
        Type? featureType,
        object? feature)
    {
        Services = services ?? throw new ArgumentNullException(nameof(services));
        Lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        Parent = parent;
        this.featureType = featureType;
        this.feature = feature;
    }

    public IServiceProvider Services { get; }
    public LifetimeScope Lifetime { get; }
    public IUiDispatcher Dispatcher { get; }
    public ViewContext? Parent { get; }
    public AsyncScope Async => asyncScope ??= new AsyncScope(Lifetime, Dispatcher, ErrorSubsystem.View);

    /// <summary>Returns a context that exposes <paramref name="value"/> as an inherited typed feature.</summary>
    public ViewContext With<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new ViewContext(Services, Lifetime, Dispatcher, this, typeof(T), value);
    }

    /// <summary>Returns a child context bound to <paramref name="lifetime"/> while preserving services, dispatch, and inherited features.</summary>
    public ViewContext WithLifetime(LifetimeScope lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        return new ViewContext(this, lifetime);
    }

    /// <summary>Creates a child context backed by a new child <see cref="LifetimeScope"/>.</summary>
    public ViewContext CreateChild() => new(this, Lifetime.CreateChild());

    /// <summary>Looks for the nearest feature assignable to <typeparamref name="T"/>.</summary>
    public bool TryGet<T>(out T value)
    {
        for (ViewContext? current = this; current is not null; current = current.Parent)
        {
            if (current.featureType is { } type && typeof(T).IsAssignableFrom(type) && current.feature is T found)
            {
                value = found;
                return true;
            }
        }

        value = default!;
        return false;
    }

    /// <summary>Gets the nearest feature assignable to <typeparamref name="T"/>.</summary>
    public T Get<T>() => TryGet<T>(out var value)
        ? value
        : throw new InvalidOperationException($"No context feature of type {typeof(T).FullName} is available.");
}

/// <summary>A managed view whose native root is owned by a logical lifetime.</summary>
public interface IManagedView : IAsyncDisposable
{
    Gtk.Widget CreateRoot();
    void Activate();
    ValueTask DeactivateAsync();
    void AttachContext(ViewContext context);

    /// <summary>Synchronously retires the current activation without blocking on outstanding operations.</summary>
    void Deactivate() => Observe(DeactivateAsync(), "Deactivate");

    /// <summary>Synchronously retires the view without blocking on outstanding operations.</summary>
    void Retire() => Observe(DisposeAsync(), "Retire");

    private static void Observe(ValueTask task, string operation)
    {
        if (task.IsCompletedSuccessfully)
            return;
        _ = ObserveAsync(task, operation);
    }

    private static async Task ObserveAsync(ValueTask task, string operation)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            ErrorReporter.ReportUnhandled(error, ErrorSubsystem.View, operation, ErrorPhase.Teardown);
        }
    }
}

/// <summary>A managed view that supports recycled item binding and unbinding.</summary>
public interface IManagedItemView<in TItem> : IManagedView
{
    void BindItem(TItem item);
    void UnbindItem();
}

internal interface IInternalViewLifetime
{
    LifetimeScope ActiveBindingLifetime { get; }
}
