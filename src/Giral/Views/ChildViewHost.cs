using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

/// <summary>Owns a lazily-created managed view mounted in a native Gtk.Box.</summary>
public sealed class ChildViewHost : IAsyncDisposable
{
    private readonly Gtk.Box slot;
    private readonly ViewContext ownerContext;
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly TaskCompletionSource ownerDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IDisposable ownerRelease;
    private HostedView? hosted;
    private bool disposeRequested;

    public ChildViewHost(Gtk.Box slot, ViewContext context)
    {
        this.slot = slot ?? throw new ArgumentNullException(nameof(slot));
        ownerContext = context ?? throw new ArgumentNullException(nameof(context));
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!ownerContext.Lifetime.IsActive, ownerContext.Lifetime);

        // LifetimeScope's work tracking makes the owner's drain include this host's async cleanup.
        ownerContext.Lifetime.Run(_ => ownerDrain.Task);
        ownerRelease = ownerContext.Lifetime.OnRelease(() => _ = DisposeAsync());
    }

    /// <summary>
    /// Replaces the current child and returns the newly activated view. Operations are serialized;
    /// callers must not rely on a particular order between overlapping requests.
    /// </summary>
    public async ValueTask<T> ShowAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(
        CancellationToken cancellationToken = default)
        where T : class, IManagedView
    {
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposeRequested, this);
        await operations.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposeRequested, this);
            cancellationToken.ThrowIfCancellationRequested();

            await ClearCoreAsync();
            ownerContext.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(disposeRequested, this);
            cancellationToken.ThrowIfCancellationRequested();

            var lifetime = ownerContext.Lifetime.CreateChild();
            var candidate = new HostedView(lifetime);
            try
            {
                var view = ActivatorUtilities.CreateInstance<T>(ownerContext.Services);
                candidate.View = view;
                view.AttachContext(new ViewContext(ownerContext, lifetime));
                ownerContext.Dispatcher.VerifyAccess();
                cancellationToken.ThrowIfCancellationRequested();

                var root = view.CreateRoot() ?? throw new InvalidOperationException("A managed view returned a null root widget.");
                if (root.Parent is not null)
                    throw new InvalidOperationException("A managed view root must be unparented before it can be mounted.");

                candidate.Root = root;
                hosted = candidate;
                slot.Append(root);
                candidate.Activated = true;
                view.Activate();
                ownerContext.Dispatcher.VerifyAccess();
                cancellationToken.ThrowIfCancellationRequested();
                return view;
            }
            catch (Exception failure)
            {
                if (ReferenceEquals(hosted, candidate))
                    hosted = null;
                try
                {
                    await ReleaseAsync(candidate);
                    ownerContext.Dispatcher.VerifyAccess();
                }
                catch (Exception cleanupFailure) { throw new AggregateException(failure, cleanupFailure); }
                throw;
            }
        }
        finally
        {
            operations.Release();
        }
    }

    public async ValueTask ClearAsync()
    {
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposeRequested, this);
        await operations.WaitAsync();
        ownerContext.Dispatcher.VerifyAccess();
        try
        {
            ObjectDisposedException.ThrowIf(disposeRequested, this);
            await ClearCoreAsync();
            ownerContext.Dispatcher.VerifyAccess();
        }
        finally
        {
            operations.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        ownerContext.Dispatcher.VerifyAccess();
        if (disposeRequested)
            return new ValueTask(ownerDrain.Task);

        disposeRequested = true;
        _ = CompleteDisposeAsync();
        return new ValueTask(ownerDrain.Task);
    }

    private async Task CompleteDisposeAsync()
    {
        try
        {
            await DisposeCoreAsync();
            ownerDrain.TrySetResult();
        }
        catch (Exception ex)
        {
            ownerDrain.TrySetException(ex);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Exception? failure = null;
        try
        {
            await operations.WaitAsync();
            ownerContext.Dispatcher.VerifyAccess();
            try
            {
                await ClearCoreAsync();
                ownerContext.Dispatcher.VerifyAccess();
            }
            finally { operations.Release(); }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            try { ownerRelease.Dispose(); }
            catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
        }

        if (failure is not null)
            throw failure;
    }

    private async ValueTask ClearCoreAsync()
    {
        var previous = hosted;
        if (previous is null)
            return;
        hosted = null;
        await ReleaseAsync(previous);
        ownerContext.Dispatcher.VerifyAccess();
    }

    private async ValueTask ReleaseAsync(HostedView previous)
    {
        List<Exception>? failures = null;
        if (previous.Activated && previous.View is not null)
        {
            previous.Activated = false;
            try
            {
                await previous.View.DeactivateAsync();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }

        if (previous.Root is { } root && ReferenceEquals(root.Parent, slot))
        {
            try { slot.Remove(root); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }

        try
        {
            await previous.Lifetime.DisposeAsync();
            ownerContext.Dispatcher.VerifyAccess();
        }
        catch (Exception ex) { (failures ??= []).Add(ex); }

        if (previous.View is not null)
        {
            try
            {
                await previous.View.DisposeAsync();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }

        if (failures is { Count: 1 })
            throw failures[0];
        if (failures is { Count: > 1 })
            throw new AggregateException(failures);
    }

    private sealed class HostedView(LifetimeScope lifetime)
    {
        public IManagedView? View { get; set; }
        public LifetimeScope Lifetime { get; } = lifetime;
        public Gtk.Widget? Root { get; set; }
        public bool Activated { get; set; }
    }
}
