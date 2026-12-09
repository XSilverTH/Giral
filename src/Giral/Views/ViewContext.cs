using Microsoft.Extensions.DependencyInjection;

namespace Giral;

/// <summary>Provides services, lifetime ownership, dispatch, and inherited typed features to a view.</summary>
public sealed class ViewContext
{
    private readonly object? feature;
    private readonly Type? featureType;
    private readonly ViewActivationCoordinator? activationCoordinator;
    private AsyncScope? asyncScope;

    public ViewContext(IServiceProvider services, LifetimeScope lifetime, IUiDispatcher dispatcher)
        : this(services, lifetime, dispatcher, null, null, null, null)
    {
    }

    internal ViewContext(ViewContext parent, LifetimeScope lifetime)
        : this(parent, parent.Services, lifetime)
    {
    }

    internal ViewContext(ViewContext parent, IServiceProvider services, LifetimeScope lifetime)
        : this(services, lifetime, parent.Dispatcher, parent, null, null, parent.activationCoordinator)
    {
    }

    private ViewContext(
        IServiceProvider services,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        ViewContext? parent,
        Type? featureType,
        object? feature,
        ViewActivationCoordinator? activationCoordinator)
    {
        Services = services ?? throw new ArgumentNullException(nameof(services));
        Lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        Parent = parent;
        this.featureType = featureType;
        this.feature = feature;
        this.activationCoordinator = activationCoordinator;
    }

    public IServiceProvider Services { get; }
    public LifetimeScope Lifetime { get; }
    public IUiDispatcher Dispatcher { get; }
    public ViewContext? Parent { get; }
    public AsyncScope Async => asyncScope ??= new AsyncScope(Lifetime, Dispatcher, ErrorSubsystem.View);
    internal ViewActivationCoordinator? ActivationCoordinator => activationCoordinator;

    /// <summary>Returns a context that exposes <paramref name="value"/> as an inherited typed feature.</summary>
    public ViewContext With<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var services = new ContextualOverlayServiceProvider(Services, typeof(T), value);
        return new ViewContext(services, Lifetime, Dispatcher, this, typeof(T), value, activationCoordinator);
    }

    internal ViewContext WithTypedOverlay(Type type, object value)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(value);
        var services = new ContextualOverlayServiceProvider(Services, type, value);
        return new ViewContext(services, Lifetime, Dispatcher, this, type, value, activationCoordinator);
    }

    internal ViewContext WithRuntimeFeature(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new ViewContext(Services, Lifetime, Dispatcher, this, value.GetType(), value, activationCoordinator);
    }

    /// <summary>Returns a child context bound to <paramref name="lifetime"/> while preserving services, dispatch, and inherited features.</summary>
    public ViewContext WithLifetime(LifetimeScope lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        return new ViewContext(this, lifetime);
    }

    /// <summary>Returns a child context using <paramref name="services"/> while preserving lifetime, dispatch, and inherited features.</summary>
    public ViewContext WithServices(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return new ViewContext(services, Lifetime, Dispatcher, this, null, null, activationCoordinator);
    }

    internal ViewContext WithActivationCoordinator(ViewActivationCoordinator coordinator) =>
        new(Services, Lifetime, Dispatcher, this, null, null, coordinator);

    /// <summary>Creates a child context backed by a new child <see cref="LifetimeScope"/>.</summary>
    public ViewContext CreateChild() => new(this, Lifetime.CreateChild());

    /// <summary>Creates an isolated feature context with feature-scoped services layered over this context.</summary>
    public ViewContext CreateFeature(Action<IServiceCollection> configureServices) =>
        FeatureScope.Create(this, configureServices);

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
    ValueTask ReplaceViewModelAsync(TItem next);
}

public interface IViewModelHost<TViewModel>
{
    TViewModel ViewModel { get; set; }
    ValueTask SetViewModelAsync(TViewModel viewModel);
}

internal interface IInternalViewLifetime
{
    LifetimeScope ActiveBindingLifetime { get; }
}

internal sealed class ViewActivationCoordinator
{
    private readonly List<Entry> entries = [];
    private bool active;

    public bool IsActive => active;

    public IDisposable Subscribe(Action onActivate, Func<ValueTask> onDeactivateAsync)
    {
        var entry = new Entry(this, onActivate, onDeactivateAsync);
        entries.Add(entry);
        return entry;
    }

    public void Activate()
    {
        if (active)
            return;
        active = true;
        foreach (var entry in entries.ToArray())
            entry.OnActivate?.Invoke();
    }

    public void Deactivate()
    {
        if (!active)
            return;
        active = false;
        var snapshot = entries.ToArray();
        for (var i = snapshot.Length - 1; i >= 0; i--)
        {
            if (snapshot[i].OnDeactivateAsync is { } deactivate)
            {
                var task = deactivate();
                if (!task.IsCompletedSuccessfully)
                    _ = ObserveAsync(task);
            }
        }
    }

    public async ValueTask DeactivateAsync()
    {
        if (!active)
            return;
        active = false;
        List<Exception>? errors = null;
        var snapshot = entries.ToArray();
        for (var i = snapshot.Length - 1; i >= 0; i--)
        {
            if (snapshot[i].OnDeactivateAsync is not { } deactivate)
                continue;
            try
            {
                await deactivate();
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is { Count: 1 })
            throw errors[0];
        if (errors is { Count: > 1 })
            throw new AggregateException(errors);
    }

    private static async Task ObserveAsync(ValueTask task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            ErrorReporter.ReportUnhandled(error, ErrorSubsystem.View, "DeactivateChild", ErrorPhase.Teardown);
        }
    }

    private sealed class Entry(
        ViewActivationCoordinator owner,
        Action onActivate,
        Func<ValueTask> onDeactivateAsync) : IDisposable
    {
        public Action? OnActivate { get; private set; } = onActivate;
        public Func<ValueTask>? OnDeactivateAsync { get; private set; } = onDeactivateAsync;

        public void Dispose()
        {
            OnActivate = null;
            OnDeactivateAsync = null;
            owner.entries.Remove(this);
        }
    }
}

internal sealed class ContextualOverlayServiceProvider(
    IServiceProvider inner,
    Type featureType,
    object featureValue) : IServiceProvider, ISupportRequiredService, IKeyedServiceProvider
{
    public object? GetService(Type serviceType)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceType == featureType)
            return featureValue;
        return inner.GetService(serviceType);
    }

    public object GetRequiredService(Type serviceType)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceType == featureType)
            return featureValue;
        return inner is ISupportRequiredService required
            ? required.GetRequiredService(serviceType)
            : inner.GetService(serviceType)
              ?? throw new InvalidOperationException($"No service for type '{serviceType}' has been registered.");
    }

    public object? GetKeyedService(Type serviceType, object? serviceKey)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return inner is IKeyedServiceProvider keyed
            ? keyed.GetKeyedService(serviceType, serviceKey)
            : null;
    }

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return inner is IKeyedServiceProvider keyed
            ? keyed.GetRequiredKeyedService(serviceType, serviceKey)
            : throw new InvalidOperationException($"No keyed service for type '{serviceType}' has been registered.");
    }
}
