using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

internal sealed class ManagedViewSlot
{
    private readonly ViewContext ownerContext;
    private readonly LifetimeScope hostLifetime;
    private readonly Action<Gtk.Widget> attachRoot;
    private readonly Action<Gtk.Widget> detachRoot;
    private readonly Func<Gtk.Widget, bool> isOwnedRoot;
    private readonly object hostMarker;
    private readonly bool activateOnMountWhenUnbound;
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly List<Task> retiringViews = [];
    private IDisposable? activationSubscription;
    private HostedView? hosted;
    private bool retired;
    private bool releasingHost;

    public ManagedViewSlot(
        ViewContext ownerContext,
        object hostMarker,
        Action<Gtk.Widget> attachRoot,
        Action<Gtk.Widget> detachRoot,
        Func<Gtk.Widget, bool> isOwnedRoot,
        bool activateOnMountWhenUnbound)
    {
        this.ownerContext = ownerContext ?? throw new ArgumentNullException(nameof(ownerContext));
        this.hostMarker = hostMarker ?? throw new ArgumentNullException(nameof(hostMarker));
        this.attachRoot = attachRoot ?? throw new ArgumentNullException(nameof(attachRoot));
        this.detachRoot = detachRoot ?? throw new ArgumentNullException(nameof(detachRoot));
        this.isOwnedRoot = isOwnedRoot ?? throw new ArgumentNullException(nameof(isOwnedRoot));
        this.activateOnMountWhenUnbound = activateOnMountWhenUnbound;

        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!ownerContext.Lifetime.IsActive, ownerContext.Lifetime);

        hostLifetime = ownerContext.Lifetime.CreateChild();
        hostLifetime.OnRetire(OnHostRetired);
        hostLifetime.OnReleaseAsync(OnHostReleaseAsync);

        if (ownerContext.ActivationCoordinator is { } coordinator)
            activationSubscription = coordinator.Subscribe(OnParentActivated, OnParentDeactivatingAsync);
    }

    public IManagedView? MountedView => hosted?.View;

    public Gtk.Widget? MountedRoot => hosted?.Root;

    public bool IsRetired => retired || !hostLifetime.IsActive;

    public IManagedView MountSync(
        Func<IServiceProvider, IManagedView> factory,
        Type? viewType,
        Action<IServiceCollection>? directFeatureConfigurator = null)
    {
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
        if (hosted is not null)
            throw new InvalidOperationException("Cannot synchronously mount while a child view is already mounted.");

        var slotLifetime = hostLifetime.CreateChild();
        var candidate = new HostedView(slotLifetime);
        try
        {
            var slotContext = ownerContext.WithLifetime(slotLifetime).WithRuntimeFeature(hostMarker);
            var effectiveContext = viewType is not null
                ? FeatureScopeRegistry.PrepareViewContext(slotContext, viewType, directFeatureConfigurator)
                : directFeatureConfigurator is not null
                    ? FeatureScope.Create(slotContext, directFeatureConfigurator)
                    : slotContext;
            var view = factory(effectiveContext.Services)
                ?? throw new InvalidOperationException("A managed view factory returned null.");
            candidate.View = view;
            view.AttachContext(effectiveContext);
            ownerContext.Dispatcher.VerifyAccess();

            var root = view.CreateRoot()
                ?? throw new InvalidOperationException("A managed view returned a null root widget.");
            if (root.Parent is not null)
                throw new InvalidOperationException("A managed view root must be unparented before it can be mounted.");

            candidate.Root = root;
            hosted = candidate;
            attachRoot(root);

            if (ShouldActivateOnMount())
            {
                candidate.Activated = true;
                view.Activate();
                ownerContext.Dispatcher.VerifyAccess();
            }

            return view;
        }
        catch (Exception failure)
        {
            if (ReferenceEquals(hosted, candidate))
                hosted = null;
            try
            {
                DetachAndRetire(candidate);
                var retirement = CompleteRetirementAsync(candidate);
                if (!retirement.IsCompleted)
                {
                    TrackRetirementTask(retirement);
                }
                else if (retirement.IsFaulted)
                {
                    retirement.GetAwaiter().GetResult();
                }
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(failure, cleanupFailure);
            }
            throw;
        }
    }

    public async ValueTask<T> ShowAsync<T>(
        Func<IServiceProvider, T> factory,
        Action<IServiceCollection>? directFeatureConfigurator = null,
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

            var slotLifetime = hostLifetime.CreateChild();
            var candidate = new HostedView(slotLifetime);
            try
            {
                var slotContext = ownerContext.WithLifetime(slotLifetime).WithRuntimeFeature(hostMarker);
                var effectiveContext = FeatureScopeRegistry.PrepareViewContext(slotContext, typeof(T), directFeatureConfigurator);
                var view = factory(effectiveContext.Services)
                    ?? throw new InvalidOperationException("A managed view factory returned null.");
                candidate.View = view;
                view.AttachContext(effectiveContext);
                ownerContext.Dispatcher.VerifyAccess();
                linked.Token.ThrowIfCancellationRequested();

                var root = view.CreateRoot()
                    ?? throw new InvalidOperationException("A managed view returned a null root widget.");
                if (root.Parent is not null)
                    throw new InvalidOperationException("A managed view root must be unparented before it can be mounted.");

                candidate.Root = root;
                hosted = candidate;
                attachRoot(root);

                if (ShouldActivateOnMount())
                {
                    candidate.Activated = true;
                    view.Activate();
                    ownerContext.Dispatcher.VerifyAccess();
                }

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

    private bool ShouldActivateOnMount() =>
        ownerContext.ActivationCoordinator is { } coordinator
            ? coordinator.IsActive
            : activateOnMountWhenUnbound;

    private void OnParentActivated()
    {
        if (retired || !hostLifetime.IsActive)
            return;
        if (hosted is { Activated: false, View: { } view } current)
        {
            current.Activated = true;
            view.Activate();
        }
    }

    private ValueTask OnParentDeactivatingAsync()
    {
        if (hosted is { Activated: true, View: { } view } current)
        {
            current.Activated = false;
            return view.DeactivateAsync();
        }
        return ValueTask.CompletedTask;
    }

    private void OnHostRetired()
    {
        retired = true;
        activationSubscription?.Dispose();
        activationSubscription = null;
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

        if (previous.Root is { } root && isOwnedRoot(root))
        {
            try { detachRoot(root); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Navigation, "DetachChildView", ErrorPhase.Teardown); }
        }

        try { previous.Lifetime.RetireSupervised(); }
        catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Lifetime, "RetireChildView", ErrorPhase.Teardown); }
    }

    private void TrackRetirement(HostedView previous) =>
        TrackRetirementTask(CompleteRetirementAsync(previous));

    private void TrackRetirementTask(Task task)
    {
        retiringViews.RemoveAll(static existing => existing.IsCompletedSuccessfully);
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
