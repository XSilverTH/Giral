using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

/// <summary>Owns a lazily-created managed view mounted in a native Gtk.Box.</summary>
public sealed class ChildViewHost : IAsyncDisposable
{
    private readonly Gtk.Box slot;
    private readonly ViewContext ownerContext;
    private readonly LifetimeScope hostLifetime;
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly List<Task> retiringViews = new();
    private HostedView? hosted;
    private bool retired;
    private bool releasingHost;

    public ChildViewHost(Gtk.Box slot, ViewContext context)
    {
        this.slot = slot ?? throw new ArgumentNullException(nameof(slot));
        ownerContext = context ?? throw new ArgumentNullException(nameof(context));
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!ownerContext.Lifetime.IsActive, ownerContext.Lifetime);

        hostLifetime = ownerContext.Lifetime.CreateChild();
        hostLifetime.OnRetire(OnHostRetired);
        hostLifetime.OnReleaseAsync(OnHostReleaseAsync);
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
        ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hostLifetime.CancellationToken);
        await operations.WaitAsync(linked.Token);
        try
        {
            ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
            linked.Token.ThrowIfCancellationRequested();

            RetireCurrent();
            ownerContext.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
            linked.Token.ThrowIfCancellationRequested();

            var viewLifetime = hostLifetime.CreateChild();
            var candidate = new HostedView(viewLifetime);
            try
            {
                var view = ActivatorUtilities.CreateInstance<T>(ownerContext.Services);
                candidate.View = view;
                view.AttachContext(ownerContext.WithLifetime(viewLifetime).With(this));
                ownerContext.Dispatcher.VerifyAccess();
                linked.Token.ThrowIfCancellationRequested();

                var root = view.CreateRoot() ?? throw new InvalidOperationException("A managed view returned a null root widget.");
                if (root.Parent is not null)
                    throw new InvalidOperationException("A managed view root must be unparented before it can be mounted.");

                candidate.Root = root;
                hosted = candidate;
                slot.Append(root);
                candidate.Activated = true;
                view.Activate();
                ownerContext.Dispatcher.VerifyAccess();
                linked.Token.ThrowIfCancellationRequested();
                return view;
            }
            catch (Exception failure)
            {
                if (ReferenceEquals(hosted, candidate))
                    hosted = null;
                try
                {
                    DetachAndRetire(candidate);
                    if (!candidate.Lifetime.IsExecutingWithin())
                        await CompleteRetirementAsync(candidate);
                    else
                        TrackRetirement(candidate);
                    ownerContext.Dispatcher.VerifyAccess();
                }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException(failure, cleanupFailure);
                }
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
        ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
        await operations.WaitAsync(hostLifetime.CancellationToken);
        ownerContext.Dispatcher.VerifyAccess();
        try
        {
            ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
            RetireCurrent();
            ownerContext.Dispatcher.VerifyAccess();
        }
        finally
        {
            operations.Release();
        }
    }

    /// <summary>Synchronously retires this host and any mounted child view without blocking on outstanding work.</summary>
    public void Retire()
    {
        ownerContext.Dispatcher.VerifyAccess();
        hostLifetime.Retire();
    }

    public ValueTask DisposeAsync()
    {
        ownerContext.Dispatcher.VerifyAccess();
        return hostLifetime.DisposeAsync();
    }

    private void OnHostRetired()
    {
        retired = true;
        var previous = hosted;
        if (previous is null)
            return;
        hosted = null;
        DetachAndRetire(previous);
        TrackRetirement(previous);
    }

    private async ValueTask OnHostReleaseAsync()
    {
        List<Exception>? failures = null;
        await operations.WaitAsync();
        ownerContext.Dispatcher.VerifyAccess();
        try
        {
            releasingHost = true;
            if (hosted is { } remaining)
            {
                hosted = null;
                DetachAndRetire(remaining);
                TrackRetirement(remaining);
            }

            var pending = retiringViews.ToArray();
            retiringViews.Clear();
            foreach (var task in pending)
            {
                try
                {
                    await task;
                    ownerContext.Dispatcher.VerifyAccess();
                }
                catch (Exception ex)
                {
                    (failures ??= []).Add(ex);
                }
            }
        }
        finally
        {
            operations.Release();
        }

        if (failures is { Count: 1 })
            throw failures[0];
        if (failures is { Count: > 1 })
            throw new AggregateException(failures);
    }

    private void RetireCurrent()
    {
        var previous = hosted;
        if (previous is null)
            return;
        hosted = null;
        DetachAndRetire(previous);
        TrackRetirement(previous);
    }

    private void DetachAndRetire(HostedView previous)
    {
        if (previous.Activated && previous.View is not null)
        {
            previous.Activated = false;
            try
            {
                previous.View.Deactivate();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex)
            {
                hostLifetime.Report(ex, ErrorSubsystem.View, "Deactivate", ErrorPhase.Teardown);
            }
        }

        if (previous.Root is { } root && ReferenceEquals(root.Parent, slot))
        {
            try { slot.Remove(root); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Navigation, "DetachChildView", ErrorPhase.Teardown); }
        }

        try { previous.Lifetime.RetireSupervised(); }
        catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Lifetime, "RetireChildView", ErrorPhase.Teardown); }
    }

    private void TrackRetirement(HostedView previous)
    {
        retiringViews.RemoveAll(static task => task.IsCompletedSuccessfully);
        var task = CompleteRetirementAsync(previous);
        if (task.IsCompletedSuccessfully)
            return;
        retiringViews.Add(hostLifetime.IsActive ? ObserveRetirementAsync(task) : task);
    }

    private async Task ObserveRetirementAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            if (releasingHost)
                throw;
            hostLifetime.Report(ex, ErrorSubsystem.Navigation, "RetireChildView", ErrorPhase.Teardown);
        }
    }

    private async Task CompleteRetirementAsync(HostedView previous)
    {
        List<Exception>? failures = null;
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        try
        {
            await previous.Lifetime.WaitForCompletionAsync();
            ownerContext.Dispatcher.VerifyAccess();
        }
        catch (Exception ex)
        {
            if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                (failures ??= []).Add(novel);
        }

        if (previous.View is not null)
        {
            try
            {
                await previous.View.DisposeAsync();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex)
            {
                if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                    (failures ??= []).Add(novel);
            }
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
