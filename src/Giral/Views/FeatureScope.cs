using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

/// <summary>
/// Marks a view that establishes an isolated feature DI scope for itself and its descendants.
/// </summary>
public interface IFeatureScope
{
    static abstract void ConfigureServices(IServiceCollection services);
}

/// <summary>Creates isolated, hierarchically owned contextual service scopes integrated with Microsoft DI.</summary>
public static class FeatureScope
{
    /// <summary>
    /// Creates a child <see cref="ViewContext"/> with a feature-scoped <see cref="IServiceProvider"/>
    /// layered over <paramref name="parent"/>. Feature-owned services are disposed when the returned
    /// context's <see cref="LifetimeScope"/> is released after all child views and operations drain.
    /// Inherited services from <paramref name="parent"/> are never disposed by this scope.
    /// </summary>
    public static ViewContext Create(ViewContext parent, Action<IServiceCollection> configureServices)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(configureServices);
        parent.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!parent.Lifetime.IsActive, parent.Lifetime);

        var featureLifetime = parent.Lifetime.CreateChild();
        try
        {
            var services = new ServiceCollection();
            configureServices(services);
            var provider = new ContextualServiceProvider(parent.Services, services);
            featureLifetime.OnReleaseAsync(() => provider.DisposeAsync());
            return new ViewContext(parent, provider, featureLifetime);
        }
        catch
        {
            featureLifetime.Retire();
            throw;
        }
    }
}

[EditorBrowsable(EditorBrowsableState.Never)]
public static class FeatureScopeRegistry
{
    private static readonly ConcurrentDictionary<Type, Action<IServiceCollection>> Configurators = new();

    public static void Register<TView>(Action<IServiceCollection> configure)
        where TView : class =>
        Configurators[typeof(TView)] = configure;

    internal static bool TryGetConfigurator(Type viewType, [NotNullWhen(true)] out Action<IServiceCollection>? configure) =>
        Configurators.TryGetValue(viewType, out configure);

    internal static ViewContext PrepareViewContext(
        ViewContext parent,
        Type viewType,
        Action<IServiceCollection>? directConfigurator = null)
    {
        var configure = directConfigurator ?? (TryGetConfigurator(viewType, out var registered) ? registered : null);
        return configure is null ? parent : FeatureScope.Create(parent, configure);
    }
}

internal sealed class ContextualServiceProvider :
    IServiceProvider,
    ISupportRequiredService,
    IKeyedServiceProvider,
    IAsyncDisposable,
    IDisposable
{
    private static readonly object UnkeyedSentinel = new();

    private readonly IServiceProvider parent;
    private readonly Dictionary<ServiceKey, List<ServiceDescriptor>> descriptors = new();
    private readonly Dictionary<ServiceDescriptor, object?> scopedInstances = new(ReferenceEqualityComparer.Instance);
    private readonly List<object> ownedDisposables = [];
    private readonly HashSet<object> ownedDisposableSet = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> nonOwnedDisposables = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ServiceDescriptor> resolving = new(ReferenceEqualityComparer.Instance);
    private readonly Lock gate = new();
    private int disposed;

    internal ContextualServiceProvider(IServiceProvider parent, IServiceCollection featureServices)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        ArgumentNullException.ThrowIfNull(featureServices);

        foreach (var descriptor in featureServices)
        {
            var key = new ServiceKey(descriptor.ServiceType, descriptor.IsKeyedService ? descriptor.ServiceKey : UnkeyedSentinel);
            if (!descriptors.TryGetValue(key, out var list))
            {
                list = [];
                descriptors.Add(key, list);
            }
            list.Add(descriptor);
        }
    }

    public object? GetService(Type serviceType) =>
        Resolve(serviceType, UnkeyedSentinel, required: false);

    public object GetRequiredService(Type serviceType) =>
        Resolve(serviceType, UnkeyedSentinel, required: true)!;

    public object? GetKeyedService(Type serviceType, object? serviceKey) =>
        Resolve(serviceType, serviceKey, required: false);

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey) =>
        Resolve(serviceType, serviceKey, required: true)!;

    private object? Resolve(Type serviceType, object? serviceKey, bool required)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        if (ReferenceEquals(serviceKey, UnkeyedSentinel) &&
            (serviceType == typeof(IServiceProvider) ||
             serviceType == typeof(ISupportRequiredService) ||
             serviceType == typeof(IKeyedServiceProvider)))
            return this;

        if (descriptors.TryGetValue(new ServiceKey(serviceType, serviceKey), out var list))
            return ResolveDescriptor(list[^1]);

        if (ReferenceEquals(serviceKey, UnkeyedSentinel) &&
            serviceType.IsGenericType &&
            serviceType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            var elementType = serviceType.GetGenericArguments()[0];
            if (descriptors.TryGetValue(new ServiceKey(elementType, UnkeyedSentinel), out var localList) && localList.Count > 0)
                return ResolveEnumerable(serviceType, elementType, localList);
        }

        if (ReferenceEquals(serviceKey, UnkeyedSentinel))
        {
            var resolved = required
                ? (parent is ISupportRequiredService support
                    ? support.GetRequiredService(serviceType)
                    : parent.GetService(serviceType) ?? throw new InvalidOperationException($"No service for type '{serviceType}' has been registered."))
                : parent.GetService(serviceType);
            RecordInherited(serviceType, resolved);
            return resolved;
        }

        if (parent is IKeyedServiceProvider keyedParent)
        {
            var resolved = required
                ? keyedParent.GetRequiredKeyedService(serviceType, serviceKey)
                : keyedParent.GetKeyedService(serviceType, serviceKey);
            RecordInherited(serviceType, resolved);
            return resolved;
        }

        if (required)
            throw new InvalidOperationException($"No keyed service for type '{serviceType}' has been registered.");
        return null;
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Array element types come from statically referenced DI service types.")]
    private object ResolveEnumerable(Type enumerableType, Type elementType, List<ServiceDescriptor> localList)
    {
        var items = new List<object?>();
        if (parent.GetService(enumerableType) is IEnumerable parentItems)
        {
            foreach (var item in parentItems)
            {
                RecordNonOwned(item);
                items.Add(item);
            }
        }
        foreach (var descriptor in localList)
            items.Add(ResolveDescriptor(descriptor));

        var array = Array.CreateInstance(elementType, items.Count);
        for (var i = 0; i < items.Count; i++)
            array.SetValue(items[i], i);
        return array;
    }

    private object? ResolveDescriptor(ServiceDescriptor descriptor)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);

            if (!descriptor.IsKeyedService && descriptor.ImplementationInstance is { } unkeyedInstance)
            {
                RecordNonOwnedLocked(unkeyedInstance);
                return unkeyedInstance;
            }
            if (descriptor.IsKeyedService && descriptor.KeyedImplementationInstance is { } keyedInstance)
            {
                RecordNonOwnedLocked(keyedInstance);
                return keyedInstance;
            }

            if (descriptor.Lifetime is ServiceLifetime.Scoped or ServiceLifetime.Singleton)
            {
                if (scopedInstances.TryGetValue(descriptor, out var cached))
                    return cached;

                if (!resolving.Add(descriptor))
                    throw new InvalidOperationException($"A circular dependency was detected for service '{descriptor.ServiceType.FullName}'.");
                try
                {
                    var created = CreateFromDescriptor(descriptor);
                    scopedInstances[descriptor] = created;
                    TrackDisposable(created);
                    return created;
                }
                finally
                {
                    resolving.Remove(descriptor);
                }
            }

            if (!resolving.Add(descriptor))
                throw new InvalidOperationException($"A circular dependency was detected for service '{descriptor.ServiceType.FullName}'.");
            try
            {
                var created = CreateFromDescriptor(descriptor);
                TrackDisposable(created);
                return created;
            }
            finally
            {
                resolving.Remove(descriptor);
            }
        }
    }

    private object CreateFromDescriptor(ServiceDescriptor descriptor)
    {
        if (descriptor.IsKeyedService)
        {
            if (descriptor.KeyedImplementationFactory is { } keyedFactory)
                return keyedFactory(this, descriptor.ServiceKey);
            if (descriptor.KeyedImplementationType is { } keyedType)
                return ActivatorUtilities.CreateInstance(this, keyedType);
        }
        else
        {
            if (descriptor.ImplementationFactory is { } factory)
                return factory(this);
            if (descriptor.ImplementationType is { } implementationType)
                return ActivatorUtilities.CreateInstance(this, implementationType);
        }

        throw new InvalidOperationException($"Service descriptor for '{descriptor.ServiceType.FullName}' has no implementation.");
    }

    private void RecordInherited(Type serviceType, object? instance)
    {
        if (instance is null)
            return;

        var isDisposable = instance is IAsyncDisposable or IDisposable && !ReferenceEquals(instance, this);
        var collection = serviceType.IsGenericType &&
                         serviceType.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            ? instance as ICollection
            : null;

        if (!isDisposable && collection is null)
            return;

        lock (gate)
        {
            if (disposed != 0)
                return;

            if (isDisposable)
                nonOwnedDisposables.Add(instance);

            if (collection is not null)
            {
                foreach (var item in collection)
                {
                    if (item is IAsyncDisposable or IDisposable && !ReferenceEquals(item, this))
                        nonOwnedDisposables.Add(item);
                }
            }
        }
    }

    private void RecordNonOwned(object? instance)
    {
        if (instance is not (IAsyncDisposable or IDisposable) || ReferenceEquals(instance, this))
            return;

        lock (gate)
        {
            if (disposed == 0)
                nonOwnedDisposables.Add(instance);
        }
    }

    private void RecordNonOwnedLocked(object? instance)
    {
        if (instance is not (IAsyncDisposable or IDisposable) || ReferenceEquals(instance, this))
            return;

        if (disposed == 0)
            nonOwnedDisposables.Add(instance);
    }

    private void TrackDisposable(object? instance)
    {
        if (instance is not (IAsyncDisposable or IDisposable) || ReferenceEquals(instance, this))
            return;

        if (nonOwnedDisposables.Contains(instance))
            return;

        if (ownedDisposableSet.Add(instance))
            ownedDisposables.Add(instance);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        object[] toDispose;
        lock (gate)
        {
            toDispose = [.. ownedDisposables];
            ownedDisposables.Clear();
            ownedDisposableSet.Clear();
            nonOwnedDisposables.Clear();
            scopedInstances.Clear();
        }

        List<Exception>? errors = null;
        for (var i = toDispose.Length - 1; i >= 0; i--)
        {
            try
            {
                switch (toDispose[i])
                {
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync();
                        break;
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        object[] toDispose;
        lock (gate)
        {
            toDispose = [.. ownedDisposables];
            ownedDisposables.Clear();
            ownedDisposableSet.Clear();
            nonOwnedDisposables.Clear();
            scopedInstances.Clear();
        }

        List<Exception>? errors = null;
        for (var i = toDispose.Length - 1; i >= 0; i--)
        {
            try
            {
                if (toDispose[i] is IDisposable disposable)
                    disposable.Dispose();
                else if (toDispose[i] is IAsyncDisposable asyncDisposable)
                    asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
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

    private readonly record struct ServiceKey(Type ServiceType, object? Key);
}
