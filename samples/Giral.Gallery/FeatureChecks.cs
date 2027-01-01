using Giral;
using Microsoft.Extensions.DependencyInjection;

internal static class FeatureChecks
{
    internal static void Start(RunningApplication app) => _ = RunGuardedAsync(app);

    private static async Task RunGuardedAsync(RunningApplication app)
    {
        try
        {
            await RunAsync(app.Dispatcher);
            Console.WriteLine("feature-checks: passed");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
        finally
        {
            app.RequestStop();
        }
    }

    internal static async Task RunAsync(IUiDispatcher dispatcher)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var owner = new LifetimeScope();
        var context = new ViewContext(services, owner, dispatcher).With(new ParentValue("window"));
        var created = 0;
        var feature = new ViewFeature<FeatureState>(context, _ =>
        {
            created++;
            return new FeatureState();
        });
        if (created != 0)
            throw new InvalidOperationException("Registering a feature eagerly constructed its state.");

        var first = feature.Context;
        var state = first.Get<FeatureState>();
        if (!ReferenceEquals(first, feature.Context) || created != 1 || first.Get<ParentValue>().Name != "window")
            throw new InvalidOperationException("A feature did not share one state and inherit its window context.");

        var finishWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Lifetime.Run(_ => finishWork.Task);
        var stop = owner.DisposeAsync();
        if (state.Disposed || stop.IsCompleted || !first.Lifetime.CancellationToken.IsCancellationRequested)
            throw new InvalidOperationException("Stopping a window did not cancel and wait for the feature's work before disposing its state.");
        finishWork.SetResult();
        await stop;
        if (!state.Disposed)
            throw new InvalidOperationException("Feature state survived its owning window after the work drained.");

        await VerifyFeatureScopeOwnershipAsync(dispatcher);
    }

    private static async Task VerifyFeatureScopeOwnershipAsync(IUiDispatcher dispatcher)
    {
        var disposalOrder = new List<string>();
        var externalSync = new ExternalSyncService("external", disposalOrder);

        var parentCollection = new ServiceCollection();
        parentCollection.AddSingleton(_ => new TrackedSyncService("parent-sync", disposalOrder));
        parentCollection.AddSingleton(_ => new TrackedAsyncService("parent-async", disposalOrder));
        parentCollection.AddKeyedSingleton("parent-sync-key", (_, _) => new TrackedSyncService("parent-keyed-sync", disposalOrder));
        parentCollection.AddKeyedSingleton("parent-async-key", (_, _) => new TrackedAsyncService("parent-keyed-async", disposalOrder));
        parentCollection.AddSingleton<IParentItem>(_ => new TrackedSyncService("parent-enumerable", disposalOrder));

        await using var parentServices = parentCollection.BuildServiceProvider();
        await using var parentLifetime = new LifetimeScope();
        var parentContext = new ViewContext(parentServices, parentLifetime, dispatcher);

        var featureContext = FeatureScope.Create(parentContext, services =>
        {
            // Forwarding parent services via scoped, transient, unkeyed, keyed, and enumerable factories
            services.AddScoped<ISyncForward>(static sp => sp.GetRequiredService<TrackedSyncService>());
            services.AddScoped<IAsyncForward>(static sp => sp.GetRequiredService<TrackedAsyncService>());
            services.AddTransient<ITransientSyncForward>(static sp => sp.GetService<TrackedSyncService>()!);
            services.AddTransient<ITransientAsyncForward>(static sp => sp.GetRequiredService<TrackedAsyncService>());
            services.AddKeyedScoped<ISyncForward>("child-sync-key", static (sp, _) => sp.GetRequiredKeyedService<TrackedSyncService>("parent-sync-key"));
            services.AddKeyedTransient<IAsyncForward>("child-async-key", static (sp, _) => sp.GetKeyedService<TrackedAsyncService>("parent-async-key")!);
            services.AddScoped<IParentItemForward>(static sp => sp.GetRequiredService<IEnumerable<IParentItem>>().First());

            // Forwarding an externally-owned instance registered via AddSingleton(instance)
            services.AddSingleton(externalSync);
            services.AddScoped<IExternalForward>(static sp => sp.GetRequiredService<ExternalSyncService>());
            services.AddKeyedSingleton("external-instance", externalSync);
            services.AddKeyedScoped<IExternalForward>("external-forward", static (sp, _) => sp.GetRequiredKeyedService<ExternalSyncService>("external-instance"));

            // Feature-owned services forwarded through interfaces (both concrete-first and interface-first resolution)
            services.AddScoped(_ => new LocalSyncService("local-sync", disposalOrder));
            services.AddScoped<ILocalSyncForward>(static sp => sp.GetRequiredService<LocalSyncService>());
            services.AddScoped(_ => new LocalAsyncService("local-async", disposalOrder));
            services.AddScoped<ILocalAsyncForward>(static sp => sp.GetRequiredService<LocalAsyncService>());

            // Standalone feature-owned services (scoped & transient)
            services.AddScoped(_ => new LocalOwnedService("local-owned-scoped", disposalOrder));
            services.AddTransient(_ => new LocalTransientService("local-owned-transient", disposalOrder));
        });

        var parentSync = parentServices.GetRequiredService<TrackedSyncService>();
        var parentAsync = parentServices.GetRequiredService<TrackedAsyncService>();
        var parentKeyedSync = parentServices.GetRequiredKeyedService<TrackedSyncService>("parent-sync-key");
        var parentKeyedAsync = parentServices.GetRequiredKeyedService<TrackedAsyncService>("parent-async-key");
        var parentEnumerableItem = (TrackedSyncService)parentServices.GetRequiredService<IEnumerable<IParentItem>>().Single();

        // Resolve all parent-forwarding registrations from the child FeatureScope
        if (!ReferenceEquals(featureContext.Services.GetRequiredService<ISyncForward>(), parentSync))
            throw new InvalidOperationException("Scoped forwarding factory did not return parent IDisposable instance.");
        if (!ReferenceEquals(featureContext.Services.GetRequiredService<IAsyncForward>(), parentAsync))
            throw new InvalidOperationException("Scoped forwarding factory did not return parent IAsyncDisposable instance.");
        if (!ReferenceEquals(featureContext.Services.GetRequiredService<ITransientSyncForward>(), parentSync))
            throw new InvalidOperationException("Transient forwarding factory did not return parent IDisposable instance.");
        if (!ReferenceEquals(featureContext.Services.GetRequiredService<ITransientAsyncForward>(), parentAsync))
            throw new InvalidOperationException("Transient forwarding factory did not return parent IAsyncDisposable instance.");
        if (!ReferenceEquals(featureContext.Services.GetRequiredKeyedService<ISyncForward>("child-sync-key"), parentKeyedSync))
            throw new InvalidOperationException("Keyed scoped forwarding factory did not return parent keyed IDisposable instance.");
        if (!ReferenceEquals(featureContext.Services.GetRequiredKeyedService<IAsyncForward>("child-async-key"), parentKeyedAsync))
            throw new InvalidOperationException("Keyed transient forwarding factory did not return parent keyed IAsyncDisposable instance.");
        if (!ReferenceEquals(featureContext.Services.GetRequiredService<IParentItemForward>(), parentEnumerableItem))
            throw new InvalidOperationException("Enumerable forwarding factory did not return parent IEnumerable item.");
        if (!ReferenceEquals(featureContext.Services.GetRequiredService<IExternalForward>(), externalSync))
            throw new InvalidOperationException("External instance forwarding factory did not return the external instance.");
        if (!ReferenceEquals(featureContext.Services.GetRequiredKeyedService<IExternalForward>("external-forward"), externalSync))
            throw new InvalidOperationException("Keyed external instance forwarding factory did not return the external instance.");

        // Resolve feature-owned services: concrete first for LocalSyncService, interface first for LocalAsyncService
        var localSync = featureContext.Services.GetRequiredService<LocalSyncService>();
        var localSyncForward = featureContext.Services.GetRequiredService<ILocalSyncForward>();
        if (!ReferenceEquals(localSync, localSyncForward))
            throw new InvalidOperationException("Local sync forwarding factory did not return the same scoped instance.");

        var localAsyncForward = featureContext.Services.GetRequiredService<ILocalAsyncForward>();
        var localAsync = featureContext.Services.GetRequiredService<LocalAsyncService>();
        if (!ReferenceEquals(localAsync, localAsyncForward))
            throw new InvalidOperationException("Local async forwarding factory did not return the same scoped instance.");

        var localOwned = featureContext.Services.GetRequiredService<LocalOwnedService>();
        var localTransient = featureContext.Services.GetRequiredService<LocalTransientService>();

        // Dispose only the child FeatureScope
        await featureContext.Lifetime.DisposeAsync();

        // Parent services and externally-supplied instances must NOT be disposed
        if (parentSync.DisposeCount != 0)
            throw new InvalidOperationException($"Child FeatureScope disposed parent IDisposable service ({parentSync.DisposeCount} times).");
        if (parentAsync.DisposeCount != 0)
            throw new InvalidOperationException($"Child FeatureScope disposed parent IAsyncDisposable service ({parentAsync.DisposeCount} times).");
        if (parentKeyedSync.DisposeCount != 0)
            throw new InvalidOperationException($"Child FeatureScope disposed parent keyed IDisposable service ({parentKeyedSync.DisposeCount} times).");
        if (parentKeyedAsync.DisposeCount != 0)
            throw new InvalidOperationException($"Child FeatureScope disposed parent keyed IAsyncDisposable service ({parentKeyedAsync.DisposeCount} times).");
        if (parentEnumerableItem.DisposeCount != 0)
            throw new InvalidOperationException($"Child FeatureScope disposed parent IEnumerable item ({parentEnumerableItem.DisposeCount} times).");
        if (externalSync.DisposeCount != 0)
            throw new InvalidOperationException($"Child FeatureScope disposed externally-owned singleton instance ({externalSync.DisposeCount} times).");

        // Feature-owned services must each be disposed exactly once, in reverse creation order
        if (localSync.DisposeCount != 1)
            throw new InvalidOperationException($"Forwarded feature-owned IDisposable was disposed {localSync.DisposeCount} times instead of once.");
        if (localAsync.DisposeCount != 1)
            throw new InvalidOperationException($"Forwarded feature-owned IAsyncDisposable was disposed {localAsync.DisposeCount} times instead of once.");
        if (localOwned.DisposeCount != 1)
            throw new InvalidOperationException($"Feature-owned scoped service was disposed {localOwned.DisposeCount} times instead of once.");
        if (localTransient.DisposeCount != 1)
            throw new InvalidOperationException($"Feature-owned transient service was disposed {localTransient.DisposeCount} times instead of once.");

        string[] expectedOrder = ["local-owned-transient", "local-owned-scoped", "local-async", "local-sync"];
        if (!disposalOrder.SequenceEqual(expectedOrder))
            throw new InvalidOperationException($"Unexpected FeatureScope disposal order: [{string.Join(", ", disposalOrder)}].");

        // Disposing the parent ServiceProvider still disposes the parent-owned services
        await parentServices.DisposeAsync();
        if (parentSync.DisposeCount != 1 || parentAsync.DisposeCount != 1 ||
            parentKeyedSync.DisposeCount != 1 || parentKeyedAsync.DisposeCount != 1 ||
            parentEnumerableItem.DisposeCount != 1)
            throw new InvalidOperationException("Parent ServiceProvider did not dispose its own services after child FeatureScope release.");
    }

    private sealed record ParentValue(string Name);

    private interface ISyncForward;
    private interface IAsyncForward;
    private interface ITransientSyncForward;
    private interface ITransientAsyncForward;
    private interface IParentItem : IParentItemForward;
    private interface IParentItemForward;
    private interface IExternalForward;
    private interface ILocalSyncForward;
    private interface ILocalAsyncForward;

    private sealed class TrackedSyncService(string name, List<string> log) :
        ISyncForward, ITransientSyncForward, IParentItem, IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose()
        {
            DisposeCount++;
            log.Add(name);
        }
    }

    private sealed class ExternalSyncService(string name, List<string> log) : IExternalForward, IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose()
        {
            DisposeCount++;
            log.Add(name);
        }
    }

    private sealed class TrackedAsyncService(string name, List<string> log) :
        IAsyncForward, ITransientAsyncForward, IAsyncDisposable
    {
        public int DisposeCount { get; private set; }
        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            DisposeCount++;
            log.Add(name);
        }
    }

    private sealed class LocalSyncService(string name, List<string> log) : ILocalSyncForward, IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose()
        {
            DisposeCount++;
            log.Add(name);
        }
    }

    private sealed class LocalAsyncService(string name, List<string> log) : ILocalAsyncForward, IAsyncDisposable
    {
        public int DisposeCount { get; private set; }
        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            DisposeCount++;
            log.Add(name);
        }
    }

    private sealed class LocalOwnedService(string name, List<string> log) : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose()
        {
            DisposeCount++;
            log.Add(name);
        }
    }

    private sealed class LocalTransientService(string name, List<string> log) : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose()
        {
            DisposeCount++;
            log.Add(name);
        }
    }

    private sealed class FeatureState : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Disposed = true;
        }
    }
}
