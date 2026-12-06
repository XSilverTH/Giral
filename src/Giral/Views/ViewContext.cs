namespace Giral;

/// <summary>Provides services, lifetime ownership, dispatch, and inherited typed features to a view.</summary>
public sealed class ViewContext
{
    private readonly object? feature;
    private readonly Type? featureType;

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

    /// <summary>Returns a context that exposes <paramref name="value"/> as an inherited typed feature.</summary>
    public ViewContext With<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new ViewContext(Services, Lifetime, Dispatcher, this, typeof(T), value);
    }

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
}
