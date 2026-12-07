using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

/// <summary>Owns independent, lazily-created primary destination views.</summary>
public sealed class DestinationSelector : IAsyncDisposable
{
    private readonly ViewContext ownerContext;
    private readonly INavigationHost host;
    private readonly LifetimeScope hostLifetime;
    private readonly Dictionary<string, Destination> destinations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly List<Task> retiringWork = new();
    private Destination? current;
    private string? selectedId;
    private bool retired;
    private bool releasingHost;
    private bool changingHost;
    private bool registering;

    public DestinationSelector(ViewContext context, INavigationHost host)
    {
        ownerContext = context ?? throw new ArgumentNullException(nameof(context));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!ownerContext.Lifetime.IsActive, ownerContext.Lifetime);

        hostLifetime = ownerContext.Lifetime.CreateChild();
        hostLifetime.OnRetire(OnHostRetired);
        hostLifetime.OnReleaseAsync(OnHostReleaseAsync);
        host.Selected += OnHostSelected;
    }

    public string? SelectedId => selectedId;

    /// <summary>Registers a DI-activated view type as a lazy navigation destination.</summary>
    public void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        string id,
        string title,
        bool retain = true)
        where TView : class, IManagedView
    {
        RegisterCore(
            id,
            title,
            ctx => FeatureScopeRegistry.PrepareViewContext(ctx, typeof(TView)),
            ctx => ActivatorUtilities.CreateInstance<TView>(ctx.Services),
            retain);
    }

    /// <summary>Registers a DI-activated view type with a contextual parameter as a lazy navigation destination.</summary>
    public void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter>(
        string id,
        string title,
        TParameter parameter,
        bool retain = true)
        where TView : class, IManagedView
    {
        RegisterCore(
            id,
            title,
            ctx =>
            {
                var withParam = parameter is not null ? ctx.With(parameter) : ctx;
                return FeatureScopeRegistry.PrepareViewContext(withParam, typeof(TView));
            },
            ctx => ActivatorUtilities.CreateInstance<TView>(ctx.Services),
            retain);
    }

    /// <summary>Registers a native destination without constructing its managed view.</summary>
    public void Register<T>(string id, string title, T parameter, Func<ViewContext, T, IManagedView> factory, bool retain = true)
    {
        ArgumentNullException.ThrowIfNull(factory);
        RegisterCore(id, title, null, context => factory(context, parameter), retain);
    }

    private void RegisterCore(
        string id,
        string title,
        Func<ViewContext, ViewContext>? prepareContext,
        Func<ViewContext, IManagedView> factory,
        bool retain)
    {
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(factory);
        if (destinations.ContainsKey(id))
            throw new ArgumentException($"A destination with id '{id}' is already registered.", nameof(id));

        var page = new NavigationPage(id, title, Gtk.Box.New(Gtk.Orientation.Vertical, 0));
        var destination = new Destination(page, factory, retain) { PrepareContext = prepareContext };
        registering = true;
        try
        {
            host.Add(page);
            destinations.Add(id, destination);
        }
        catch
        {
            host.Remove(page);
            throw;
        }
        finally { registering = false; }
    }

    public async ValueTask<bool> SelectAsync(string id, CancellationToken token = default)
    {
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
        if (!destinations.TryGetValue(id, out var target))
            throw new KeyNotFoundException($"No destination with id '{id}' is registered.");

        using var linked = token.CanBeCanceled && token != hostLifetime.CancellationToken
            ? CancellationTokenSource.CreateLinkedTokenSource(token, hostLifetime.CancellationToken)
            : null;
        token = linked?.Token ?? hostLifetime.CancellationToken;

        await operations.WaitAsync(token);
        try
        {
            ownerContext.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
            token.ThrowIfCancellationRequested();
            if (ReferenceEquals(current, target))
                return true;

            var previous = current;
            if (previous?.View is INavigationParticipant participant)
            {
                bool canLeave;
                try { canLeave = await participant.CanLeaveAsync(token); }
                catch
                {
                    ownerContext.Dispatcher.VerifyAccess();
                    RestoreCurrentPage(previous);
                    throw;
                }
                ownerContext.Dispatcher.VerifyAccess();
                if (!canLeave)
                {
                    RestoreCurrentPage(previous);
                    return false;
                }
            }

            try
            {
                ownerContext.Dispatcher.VerifyAccess();
                token.ThrowIfCancellationRequested();
                if (previous is not null)
                {
                    if (previous.View is INavigationParticipant stateful && !previous.Retain)
                    {
                        previous.SavedState = stateful.SaveState();
                        previous.HasSavedState = true;
                    }
                    if (!previous.Retain)
                        RetireView(previous);
                    else if (previous.Activated)
                    {
                        previous.Activated = false;
                        previous.View!.Deactivate();
                    }
                    ownerContext.Dispatcher.VerifyAccess();
                }

                token.ThrowIfCancellationRequested();
                if (target.View is null)
                    await CreateViewAsync(target);
                else
                {
                    target.Activated = true;
                    target.View.Activate();
                }
                ownerContext.Dispatcher.VerifyAccess();
                token.ThrowIfCancellationRequested();
                SetHostPage(target.Page);
                current = target;
                selectedId = target.Page.Id;
                return true;
            }
            catch
            {
                try
                {
                    if (target.Retain)
                    {
                        if (target.Activated && target.View is not null)
                        {
                            target.Activated = false;
                            target.View.Deactivate();
                            ownerContext.Dispatcher.VerifyAccess();
                        }
                    }
                    else
                    {
                        RetireView(target);
                        ownerContext.Dispatcher.VerifyAccess();
                    }
                }
                catch (Exception cleanupFailure) { hostLifetime.Report(cleanupFailure, ErrorSubsystem.Navigation, "SelectCleanup", ErrorPhase.Teardown); }
                if (previous is not null && !retired && hostLifetime.IsActive)
                {
                    try
                    {
                        if (previous.View is null)
                            await CreateViewAsync(previous);
                        else if (!previous.Activated)
                        {
                            previous.Activated = true;
                            previous.View.Activate();
                        }
                        ownerContext.Dispatcher.VerifyAccess();
                        SetHostPage(previous.Page);
                    }
                    catch (Exception restoreFailure)
                    {
                        hostLifetime.Report(restoreFailure, ErrorSubsystem.Navigation, "Restore", ErrorPhase.Execution);
                    }
                }
                current = previous;
                selectedId = previous?.Page.Id;
                throw;
            }
        }
        finally { operations.Release(); }
    }

    /// <summary>Synchronously retires this selector and its mounted views without blocking on outstanding work.</summary>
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
        host.Selected -= OnHostSelected;
    }

    private async ValueTask OnHostReleaseAsync()
    {
        Exception? failure = null;
        await operations.WaitAsync();
        ownerContext.Dispatcher.VerifyAccess();
        try
        {
            releasingHost = true;
            foreach (var destination in destinations.Values)
            {
                try { await RetireAndDrainViewAsync(destination); }
                catch (Exception ex) { failure = Combine(failure, ex); }
                try { host.Remove(destination.Page); }
                catch (Exception ex) { failure = Combine(failure, ex); }
            }
            destinations.Clear();
            current = null;
            selectedId = null;

            var pending = retiringWork.ToArray();
            retiringWork.Clear();
            foreach (var task in pending)
            {
                try { await task; }
                catch (Exception ex) { failure = Combine(failure, ex); }
            }

            try { host.Dispose(); }
            catch (Exception ex) { failure = Combine(failure, ex); }
        }
        finally
        {
            operations.Release();
        }

        if (failure is not null)
            throw failure;
    }

    private async Task CreateViewAsync(Destination destination)
    {
        var lifetime = hostLifetime.CreateChild();
        IManagedView? view = null;
        Gtk.Widget? root = null;
        var activationAttempted = false;
        try
        {
            var baseContext = ownerContext.WithLifetime(lifetime).With(this);
            var context = destination.PrepareContext is { } prepare ? prepare(baseContext) : baseContext;
            view = destination.Factory(context)
                ?? throw new InvalidOperationException("A destination factory returned a null managed view.");
            view.AttachContext(context);
            ownerContext.Dispatcher.VerifyAccess();
            root = view.CreateRoot() ?? throw new InvalidOperationException("A managed view returned a null root widget.");
            if (root.Parent is not null)
                throw new InvalidOperationException("A managed view root must be unparented before it can be mounted.");
            destination.Page.Slot.Append(root);
            if (destination.HasSavedState && view is INavigationParticipant participant)
                participant.RestoreState(destination.SavedState);
            activationAttempted = true;
            view.Activate();
            ownerContext.Dispatcher.VerifyAccess();
            destination.View = view;
            destination.Root = root;
            destination.Lifetime = lifetime;
            destination.Activated = true;
        }
        catch
        {
            if (activationAttempted && view is not null)
            {
                try { view.Deactivate(); }
                catch (Exception cleanupFailure) { hostLifetime.Report(cleanupFailure, ErrorSubsystem.View, "Deactivate", ErrorPhase.Teardown); }
            }
            if (root is not null && ReferenceEquals(root.Parent, destination.Page.Slot))
                destination.Page.Slot.Remove(root);
            lifetime.RetireSupervised();
            if (!lifetime.IsExecutingWithin())
            {
                await DrainRetiredViewAsync(view, lifetime);
            }
            else
            {
                TrackRetirement(DrainRetiredViewAsync(view, lifetime));
            }
            throw;
        }
    }

    private void RetireView(Destination destination)
    {
        var view = destination.View;
        if (view is null)
            return;
        destination.View = null;
        var root = destination.Root;
        destination.Root = null;
        var lifetime = destination.Lifetime;
        destination.Lifetime = null;

        if (destination.Activated)
        {
            destination.Activated = false;
            try { view.Deactivate(); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.View, "Deactivate", ErrorPhase.Teardown); }
        }
        if (root is not null && ReferenceEquals(root.Parent, destination.Page.Slot))
        {
            try { destination.Page.Slot.Remove(root); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Navigation, "DetachDestination", ErrorPhase.Teardown); }
        }
        if (lifetime is not null)
        {
            try { lifetime.RetireSupervised(); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Lifetime, "RetireDestination", ErrorPhase.Teardown); }
        }

        TrackRetirement(DrainRetiredViewAsync(view, lifetime));
    }

    private async Task RetireAndDrainViewAsync(Destination destination)
    {
        var view = destination.View;
        if (view is null)
            return;
        destination.View = null;
        var root = destination.Root;
        destination.Root = null;
        var lifetime = destination.Lifetime;
        destination.Lifetime = null;
        List<Exception>? failures = null;
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        if (destination.Activated)
        {
            destination.Activated = false;
            try
            {
                view.Deactivate();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex)
            {
                if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                    (failures ??= []).Add(novel);
            }
        }
        if (root is not null && ReferenceEquals(root.Parent, destination.Page.Slot))
        {
            try { destination.Page.Slot.Remove(root); }
            catch (Exception ex)
            {
                if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                    (failures ??= []).Add(novel);
            }
        }
        if (lifetime is not null)
        {
            try
            {
                await lifetime.WaitForCompletionAsync();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex)
            {
                if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                    (failures ??= []).Add(novel);
            }
        }
        try
        {
            await view.DisposeAsync();
            ownerContext.Dispatcher.VerifyAccess();
        }
        catch (Exception ex)
        {
            if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                (failures ??= []).Add(novel);
        }
        if (failures is { Count: 1 }) throw failures[0];
        if (failures is { Count: > 1 }) throw new AggregateException(failures);
    }

    private async Task DrainRetiredViewAsync(IManagedView? view, LifetimeScope? lifetime)
    {
        List<Exception>? failures = null;
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        if (lifetime is not null)
        {
            try
            {
                await lifetime.WaitForCompletionAsync();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex)
            {
                if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                    (failures ??= []).Add(novel);
            }
        }
        if (view is not null)
        {
            try
            {
                await view.DisposeAsync();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex)
            {
                if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                    (failures ??= []).Add(novel);
            }
        }
        if (failures is { Count: 1 }) throw failures[0];
        if (failures is { Count: > 1 }) throw new AggregateException(failures);
    }

    private void TrackRetirement(Task task)
    {
        retiringWork.RemoveAll(static t => t.IsCompletedSuccessfully);
        if (task.IsCompletedSuccessfully)
            return;
        retiringWork.Add(hostLifetime.IsActive ? ObserveRetirementAsync(task) : task);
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
            hostLifetime.Report(ex, ErrorSubsystem.Navigation, "RetireDestination", ErrorPhase.Teardown);
        }
    }

    private void OnHostSelected(string id)
    {
        if (changingHost || registering || retired || !hostLifetime.IsActive || !destinations.ContainsKey(id))
            return;
        hostLifetime.Run(async cancellationToken =>
        {
            await Task.Yield();
            if (retired || !hostLifetime.IsActive)
                return;
            try { await SelectAsync(id, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }, ErrorSubsystem.Navigation, "NativeSelect");
    }

    private void RestoreCurrentPage(Destination previous)
    {
        SetHostPage(previous.Page);
        current = previous;
        selectedId = previous.Page.Id;
    }

    private void SetHostPage(NavigationPage page)
    {
        changingHost = true;
        try { host.Show(page); }
        finally { changingHost = false; }
    }

    private static Exception Combine(Exception? first, Exception next) => first is null ? next : new AggregateException(first, next);

    private sealed class Destination(NavigationPage page, Func<ViewContext, IManagedView> factory, bool retain)
    {
        public NavigationPage Page { get; } = page;
        public Func<ViewContext, IManagedView> Factory { get; } = factory;
        public bool Retain { get; } = retain;
        public Func<ViewContext, ViewContext>? PrepareContext { get; init; }
        public IManagedView? View { get; set; }
        public Gtk.Widget? Root { get; set; }
        public LifetimeScope? Lifetime { get; set; }
        public bool Activated { get; set; }
        public object? SavedState { get; set; }
        public bool HasSavedState { get; set; }
    }
}
