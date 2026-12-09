using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

/// <summary>Owns independent, lazily-created primary destination views with observable selection state.</summary>
public sealed class DestinationSelector : IAsyncDisposable, INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs SelectedIdChangedArgs = new(nameof(SelectedId));
    private static readonly PropertyChangedEventArgs SelectedTitleChangedArgs = new(nameof(SelectedTitle));
    private static readonly PropertyChangedEventArgs SelectedIconNameChangedArgs = new(nameof(SelectedIconName));
    private static readonly PropertyChangedEventArgs SelectedPageChangedArgs = new(nameof(SelectedPage));

    private readonly ViewContext ownerContext;
    private readonly INavigationHost host;
    private readonly LifetimeScope hostLifetime;
    private readonly Dictionary<string, Destination> destinations = new(StringComparer.Ordinal);
    private readonly List<NavigationPage> orderedPages = [];
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly List<Task> retiringWork = new();
    private readonly IDisposable? coordinatorRegistration;
    private bool hostActive = true;
    private Destination? current;
    private NavigationPage? selectedPage;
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

        if (ownerContext.ActivationCoordinator is { } coordinator)
        {
            hostActive = coordinator.IsActive;
            coordinatorRegistration = coordinator.Subscribe(OnParentActivated, OnParentDeactivatedAsync);
        }
    }

    public INavigationHost Host => host;
    public NavigationPage? SelectedPage => selectedPage;
    public string? SelectedId => selectedPage?.Id;
    public string? SelectedTitle => selectedPage?.Title;
    public string? SelectedIconName => selectedPage?.IconName;
    public IReadOnlyList<NavigationPage> Destinations => orderedPages;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<DestinationSelectionChangedEventArgs>? SelectionChanged;

    /// <summary>Registers a DI-activated view type as a lazy navigation destination.</summary>
    public void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        string id,
        string title,
        bool retain = true)
        where TView : class, IManagedView =>
        Register<TView>(id, title, new NavigationDestinationOptions(Retain: retain));

    /// <summary>Registers a DI-activated view type with optional icon and switcher visibility metadata.</summary>
    public void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        string id,
        string title,
        string? iconName,
        bool visibleInSwitcher = true,
        bool retain = true)
        where TView : class, IManagedView =>
        Register<TView>(id, title, new NavigationDestinationOptions(iconName, visibleInSwitcher, Retain: retain));

    /// <summary>Registers a DI-activated view type with full native destination metadata.</summary>
    public void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        string id,
        string title,
        NavigationDestinationOptions options)
        where TView : class, IManagedView
    {
        ArgumentNullException.ThrowIfNull(options);
        RegisterCore(
            id,
            title,
            options,
            ctx => FeatureScopeRegistry.PrepareViewContext(ctx, typeof(TView)),
            ctx => ActivatorUtilities.CreateInstance<TView>(ctx.Services));
    }

    /// <summary>Registers a DI-activated view type with a contextual parameter as a lazy navigation destination.</summary>
    public void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter>(
        string id,
        string title,
        TParameter parameter,
        bool retain = true)
        where TView : class, IManagedView =>
        Register<TView, TParameter>(id, title, parameter, new NavigationDestinationOptions(Retain: retain));

    /// <summary>Registers a DI-activated view type with a contextual parameter, optional icon, and switcher visibility metadata.</summary>
    public void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter>(
        string id,
        string title,
        TParameter parameter,
        string? iconName,
        bool visibleInSwitcher = true,
        bool retain = true)
        where TView : class, IManagedView =>
        Register<TView, TParameter>(id, title, parameter, new NavigationDestinationOptions(iconName, visibleInSwitcher, Retain: retain));

    /// <summary>Registers a DI-activated view type with a contextual parameter and full native destination metadata.</summary>
    public void Register<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter>(
        string id,
        string title,
        TParameter parameter,
        NavigationDestinationOptions options)
        where TView : class, IManagedView
    {
        ArgumentNullException.ThrowIfNull(options);
        RegisterCore(
            id,
            title,
            options,
            ctx =>
            {
                var withParam = parameter is not null ? ctx.With(parameter) : ctx;
                return FeatureScopeRegistry.PrepareViewContext(withParam, typeof(TView));
            },
            ctx => ActivatorUtilities.CreateInstance<TView>(ctx.Services));
    }

    /// <summary>Registers a native destination without constructing its managed view.</summary>
    public void Register<T>(
        string id,
        string title,
        T parameter,
        Func<ViewContext, T, IManagedView> factory,
        bool retain = true) =>
        Register(id, title, parameter, factory, new NavigationDestinationOptions(Retain: retain));

    /// <summary>Registers a custom-factory destination with full native destination metadata.</summary>
    public void Register<T>(
        string id,
        string title,
        T parameter,
        Func<ViewContext, T, IManagedView> factory,
        NavigationDestinationOptions options)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(options);
        RegisterCore(id, title, options, null, context => factory(context, parameter));
    }

    private void RegisterCore(
        string id,
        string title,
        NavigationDestinationOptions options,
        Func<ViewContext, ViewContext>? prepareContext,
        Func<ViewContext, IManagedView> factory)
    {
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(factory);
        if (destinations.ContainsKey(id))
            throw new ArgumentException($"A destination with id '{id}' is already registered.", nameof(id));

        var page = new NavigationPage(
            id,
            title,
            Gtk.Box.New(Gtk.Orientation.Vertical, 0),
            options.IconName,
            options.VisibleInSwitcher,
            options.UseUnderline,
            CanPop: true,
            IsTransient: false,
            options.BadgeNumber,
            options.NeedsAttention);
        var destination = new Destination(page, factory, options.Retain) { PrepareContext = prepareContext };
        registering = true;
        try
        {
            host.Add(page);
            destinations.Add(id, destination);
            orderedPages.Add(page);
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
                else if (hostActive)
                {
                    target.Activated = true;
                    target.View.Activate();
                }
                ownerContext.Dispatcher.VerifyAccess();
                token.ThrowIfCancellationRequested();
                SetHostPage(target.Page);
                current = target;
                CommitSelection(target.Page);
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
                        else if (hostActive && !previous.Activated)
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
                selectedPage = previous?.Page;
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

    private void OnParentActivated()
    {
        if (retired || !hostLifetime.IsActive)
            return;
        hostActive = true;
        if (current is { View: not null, Activated: false })
        {
            current.Activated = true;
            current.View.Activate();
        }
    }

    private async ValueTask OnParentDeactivatedAsync()
    {
        hostActive = false;
        if (current is { View: not null, Activated: true })
        {
            current.Activated = false;
            await current.View.DeactivateAsync();
        }
    }

    private void CommitSelection(NavigationPage? next)
    {
        var previous = selectedPage;
        if (ReferenceEquals(previous, next))
            return;
        selectedPage = next;

        if (PropertyChanged is not null)
        {
            PropertyChanged(this, SelectedPageChangedArgs);
            if (!string.Equals(previous?.Id, next?.Id, StringComparison.Ordinal))
                PropertyChanged(this, SelectedIdChangedArgs);
            if (!string.Equals(previous?.Title, next?.Title, StringComparison.Ordinal))
                PropertyChanged(this, SelectedTitleChangedArgs);
            if (!string.Equals(previous?.IconName, next?.IconName, StringComparison.Ordinal))
                PropertyChanged(this, SelectedIconNameChangedArgs);
        }

        SelectionChanged?.Invoke(this, new DestinationSelectionChangedEventArgs(previous, next));
    }

    private void OnHostRetired()
    {
        retired = true;
        coordinatorRegistration?.Dispose();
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
            orderedPages.Clear();
            current = null;
            selectedPage = null;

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
            if (hostActive)
            {
                activationAttempted = true;
                view.Activate();
                ownerContext.Dispatcher.VerifyAccess();
            }
            destination.View = view;
            destination.Root = root;
            destination.Lifetime = lifetime;
            destination.Activated = hostActive;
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
        selectedPage = previous.Page;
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
