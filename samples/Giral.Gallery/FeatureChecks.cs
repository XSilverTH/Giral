using Giral;
using Microsoft.Extensions.DependencyInjection;

internal static class FeatureChecks
{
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
    }

    private sealed record ParentValue(string Name);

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
