using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Giral;

/// <summary>Coordinates typed managed views with a native navigation host.</summary>
public sealed class NavigationController : IAsyncDisposable, INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs DepthChangedArgs = new(nameof(Depth));
    private static readonly PropertyChangedEventArgs HistoryDepthChangedArgs = new(nameof(HistoryDepth));
    private static readonly PropertyChangedEventArgs CanGoBackChangedArgs = new(nameof(CanGoBack));
    private static readonly PropertyChangedEventArgs CurrentIdChangedArgs = new(nameof(CurrentId));
    private static readonly PropertyChangedEventArgs CurrentTitleChangedArgs = new(nameof(CurrentTitle));
    private static readonly PropertyChangedEventArgs CurrentPageChangedArgs = new(nameof(CurrentPage));
    private static readonly PropertyChangedEventArgs IsCurrentTransientChangedArgs = new(nameof(IsCurrentTransient));
    private static readonly PropertyChangedEventArgs PreviousIdChangedArgs = new(nameof(PreviousId));
    private static readonly PropertyChangedEventArgs PreviousTitleChangedArgs = new(nameof(PreviousTitle));
    private static readonly PropertyChangedEventArgs PreviousPageChangedArgs = new(nameof(PreviousPage));
    private static readonly PropertyChangedEventArgs HistoryChangedArgs = new(nameof(History));

    private readonly ViewContext context;
    private readonly INavigationHost host;
    private readonly LifetimeScope hostLifetime;
    private readonly int destinationCacheLimit;
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly List<Entry> entries = new();
    private readonly List<CachedView> destinationCache = new();
    private readonly List<Task> retiringWork = new();
    private readonly IDisposable? coordinatorRegistration;
    private bool hostActive = true;
    private bool retired;
    private bool releasingHost;
    private bool disposed;
    private bool changingHost;

    // Committed observable snapshot
    private int committedDepth;
    private int committedHistoryDepth;
    private bool committedCanGoBack;
    private NavigationPage? committedCurrentPage;
    private NavigationPage? committedPreviousPage;

    public NavigationController(ViewContext context, INavigationHost host, NavigationOptions? options = null)
    {
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        var limit = options?.DestinationCacheLimit ?? 16;
        if (limit < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "DestinationCacheLimit cannot be negative.");
        destinationCacheLimit = limit;

        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);
        hostLifetime = context.Lifetime.CreateChild();
        hostLifetime.OnRetire(OnHostRetired);
        hostLifetime.OnReleaseAsync(OnHostReleaseAsync);
        host.Selected += OnSelected;

        if (context.ActivationCoordinator is { } coordinator)
        {
            hostActive = coordinator.IsActive;
            coordinatorRegistration = coordinator.Subscribe(OnParentActivated, OnParentDeactivatedAsync);
        }
    }

    public INavigationHost Host => host;
    public int Depth => committedDepth;
    public int HistoryDepth => committedHistoryDepth;
    public bool CanGoBack => committedCanGoBack;
    public NavigationPage? CurrentPage => committedCurrentPage;
    public string? CurrentId => committedCurrentPage?.Id;
    public string? CurrentTitle => committedCurrentPage?.Title;
    public bool IsCurrentTransient => committedCurrentPage?.IsTransient ?? false;
    public NavigationPage? PreviousPage => committedPreviousPage;
    public string? PreviousId => committedPreviousPage?.Id;
    public string? PreviousTitle => committedPreviousPage?.Title;
    public IReadOnlyList<NavigationPage> History => entries.Select(static e => e.Page).ToArray();

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<NavigationChangedEventArgs>? Navigated;

    public ValueTask<NavigationTicket<TResult>?> PushAsync<TResult>(
        NavigationRoute<NavigationUnit, TResult> route,
        CancellationToken cancellationToken = default) =>
        PushAsync(route, NavigationUnit.Value, transient: false, cancellationToken);

    public ValueTask<NavigationTicket<NavigationUnit>?> PushAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        string title,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        PushAsync(NavigationRoute.For<TView>(title, cache), NavigationUnit.Value, transient: false, cancellationToken);

    public ValueTask<NavigationTicket<NavigationUnit>?> PushAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter>(
        string title,
        TParameter parameter,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        PushAsync(NavigationRoute.For<TView, TParameter>(title, cache), parameter, transient: false, cancellationToken);

    public ValueTask<NavigationTicket<TResult>?> PushAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter, TResult>(
        string title,
        TParameter parameter,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        PushAsync(NavigationRoute.For<TView, TParameter, TResult>(title, cache), parameter, transient: false, cancellationToken);

    public ValueTask<NavigationTicket<NavigationUnit>?> PushTransientAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        string title,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        PushAsync(NavigationRoute.For<TView>(title, NavigationCachePolicy.Recreate), NavigationUnit.Value, transient: true, cancellationToken);

    public ValueTask<NavigationTicket<NavigationUnit>?> PushTransientAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter>(
        string title,
        TParameter parameter,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        PushAsync(NavigationRoute.For<TView, TParameter>(title, NavigationCachePolicy.Recreate), parameter, transient: true, cancellationToken);

    public ValueTask<NavigationTicket<TResult>?> PushTransientAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter, TResult>(
        string title,
        TParameter parameter,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        PushAsync(NavigationRoute.For<TView, TParameter, TResult>(title, NavigationCachePolicy.Recreate), parameter, transient: true, cancellationToken);

    public ValueTask<NavigationTicket<TResult>?> PushAsync<TParameter, TResult>(
        NavigationRoute<TParameter, TResult> route,
        TParameter parameter,
        CancellationToken cancellationToken = default) =>
        PushAsync(route, parameter, transient: false, cancellationToken);

    public async ValueTask<NavigationTicket<TResult>?> PushAsync<TParameter, TResult>(
        NavigationRoute<TParameter, TResult> route,
        TParameter parameter,
        bool transient,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(route);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hostLifetime.CancellationToken);
        await operations.WaitAsync(linked.Token);
        try
        {
            EnsureUsable();
            linked.Token.ThrowIfCancellationRequested();
            var previous = Current;
            if (previous is not null && !await CanLeaveAsync(previous, linked.Token))
                return null;
            linked.Token.ThrowIfCancellationRequested();

            var id = Guid.NewGuid().ToString("N");
            var entry = new Entry<TParameter, TResult>(id, route, parameter, Gtk.Box.New(Gtk.Orientation.Vertical, 0),
                transient, (result, token) => CompleteAsync(id, result, token));
            entry.Page = new NavigationPage(id, route.Title, entry.Slot, route.IconName, CanPop: route.CanPop, IsTransient: transient);

            var replacingTransient = previous is { IsTransient: true };
            try
            {
                changingHost = true;
                try { host.Add(entry.Page); }
                finally { changingHost = false; }
                if (previous is not null)
                    DeactivateEntry(previous, saveState: !replacingTransient);
                linked.Token.ThrowIfCancellationRequested();
                ActivateEntry(entry, linked.Token);
                context.Dispatcher.VerifyAccess();

                if (replacingTransient && previous is not null)
                {
                    entries.RemoveAt(entries.Count - 1);
                    entries.Add(entry);
                    if (host is IStackNavigationHost stackHost)
                    {
                        changingHost = true;
                        try { stackHost.ReplaceStack(entries.Select(static e => e.Page).ToArray()); }
                        finally { changingHost = false; }
                    }
                    else
                    {
                        Show(entry);
                    }
                    RetireEntry(previous, completeWithoutResult: true);
                }
                else
                {
                    Show(entry);
                    entries.Add(entry);
                }

                CommitState(NavigationChangeKind.Push, previous?.Page);
                return entry.Ticket;
            }
            catch
            {
                entries.Remove(entry);
                if (replacingTransient && previous is not null && !entries.Contains(previous))
                    entries.Add(previous);
                try { RetireEntry(entry, completeWithoutResult: true); }
                catch (Exception failure) { hostLifetime.Report(failure, ErrorSubsystem.Navigation, "PushCleanup", ErrorPhase.Teardown); }
                if (previous is not null && hostLifetime.IsActive && !retired)
                    Restore(previous);
                throw;
            }
        }
        finally { operations.Release(); }
    }

    public async ValueTask<bool> BackAsync(CancellationToken cancellationToken = default)
    {
        context.Dispatcher.VerifyAccess();
        if (retired || !hostLifetime.IsActive || entries.Count < 2)
            return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hostLifetime.CancellationToken);
        await operations.WaitAsync(linked.Token);
        try
        {
            EnsureUsable();
            return entries.Count < 2 ? false : await BackCoreAsync(linked.Token, entries[^2], NavigationChangeKind.Back);
        }
        finally { operations.Release(); }
    }

    /// <summary>Pops back to the root destination, honoring the current view's <see cref="INavigationParticipant.CanLeaveAsync"/> guard.</summary>
    public async ValueTask<bool> PopToRootAsync(CancellationToken cancellationToken = default)
    {
        context.Dispatcher.VerifyAccess();
        if (retired || !hostLifetime.IsActive || entries.Count < 2)
            return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hostLifetime.CancellationToken);
        await operations.WaitAsync(linked.Token);
        try
        {
            EnsureUsable();
            return entries.Count < 2 ? false : await BackCoreAsync(linked.Token, entries[0], NavigationChangeKind.PopToRoot);
        }
        finally { operations.Release(); }
    }

    public ValueTask<NavigationTicket<NavigationUnit>?> ReplaceRootAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        string title,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain,
        bool clearCache = true,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        ReplaceRootAsync(NavigationRoute.For<TView>(title, cache), NavigationUnit.Value, clearCache, cancellationToken);

    public ValueTask<NavigationTicket<NavigationUnit>?> ReplaceRootAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter>(
        string title,
        TParameter parameter,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain,
        bool clearCache = true,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        ReplaceRootAsync(NavigationRoute.For<TView, TParameter>(title, cache), parameter, clearCache, cancellationToken);

    public ValueTask<NavigationTicket<TResult>?> ReplaceRootAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter, TResult>(
        string title,
        TParameter parameter,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain,
        bool clearCache = true,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        ReplaceRootAsync(NavigationRoute.For<TView, TParameter, TResult>(title, cache), parameter, clearCache, cancellationToken);

    /// <summary>Replaces the entire navigation stack with a new root destination, retiring obsolete history and optionally clearing cached views.</summary>
    public async ValueTask<NavigationTicket<TResult>?> ReplaceRootAsync<TParameter, TResult>(
        NavigationRoute<TParameter, TResult> route,
        TParameter parameter,
        bool clearCache = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(route);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(retired || !hostLifetime.IsActive, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hostLifetime.CancellationToken);
        await operations.WaitAsync(linked.Token);
        try
        {
            EnsureUsable();
            linked.Token.ThrowIfCancellationRequested();
            var previous = Current;
            if (previous is not null && !await CanLeaveAsync(previous, linked.Token))
                return null;
            linked.Token.ThrowIfCancellationRequested();

            var id = Guid.NewGuid().ToString("N");
            var entry = new Entry<TParameter, TResult>(id, route, parameter, Gtk.Box.New(Gtk.Orientation.Vertical, 0),
                isTransient: false, (result, token) => CompleteAsync(id, result, token));
            entry.Page = new NavigationPage(id, route.Title, entry.Slot, route.IconName, CanPop: route.CanPop, IsTransient: false);

            var oldEntries = entries.ToArray();
            try
            {
                changingHost = true;
                try { host.Add(entry.Page); }
                finally { changingHost = false; }

                if (previous is not null)
                    DeactivateEntry(previous, saveState: false);
                linked.Token.ThrowIfCancellationRequested();
                ActivateEntry(entry, linked.Token);
                context.Dispatcher.VerifyAccess();

                if (host is IStackNavigationHost stackHost)
                {
                    changingHost = true;
                    try { stackHost.ReplaceStack([entry.Page]); }
                    finally { changingHost = false; }
                }
                else
                {
                    Show(entry);
                }

                entries.Clear();
                entries.Add(entry);
            }
            catch
            {
                try { RetireEntry(entry, completeWithoutResult: true); }
                catch (Exception failure) { hostLifetime.Report(failure, ErrorSubsystem.Navigation, "ReplaceRootCleanup", ErrorPhase.Teardown); }
                if (previous is not null && hostLifetime.IsActive && !retired)
                    Restore(previous);
                throw;
            }

            for (var i = oldEntries.Length - 1; i >= 0; i--)
                RetireEntry(oldEntries[i], completeWithoutResult: true);

            if (clearCache)
                ClearCacheInternal();

            CommitState(NavigationChangeKind.ReplaceRoot, previous?.Page);
            return entry.Ticket;
        }
        finally { operations.Release(); }
    }

    /// <summary>Retires all cached <see cref="NavigationCachePolicy.PerDestination"/> views.</summary>
    public async ValueTask ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        context.Dispatcher.VerifyAccess();
        if (retired || !hostLifetime.IsActive)
            return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hostLifetime.CancellationToken);
        await operations.WaitAsync(linked.Token);
        try
        {
            if (retired || !hostLifetime.IsActive)
                return;
            ClearCacheInternal();
        }
        finally { operations.Release(); }
    }

    /// <summary>Synchronously retires this controller and all hosted pages without blocking on outstanding work.</summary>
    public void Retire()
    {
        context.Dispatcher.VerifyAccess();
        hostLifetime.Retire();
    }

    public ValueTask DisposeAsync()
    {
        context.Dispatcher.VerifyAccess();
        return hostLifetime.DisposeAsync();
    }

    private void OnParentActivated()
    {
        if (retired || !hostLifetime.IsActive)
            return;
        hostActive = true;
        if (Current is { View: not null, Activated: false } current)
        {
            current.Activated = true;
            current.View.Activate();
        }
    }

    private async ValueTask OnParentDeactivatedAsync()
    {
        hostActive = false;
        if (Current is { View: not null, Activated: true } current)
        {
            current.Activated = false;
            await current.View.DeactivateAsync();
        }
    }

    private void CommitState(NavigationChangeKind kind, NavigationPage? previousVisible)
    {
        var nextDepth = entries.Count;
        var nextHistoryDepth = entries.Count(static e => !e.IsTransient);
        var nextCanGoBack = nextDepth >= 2;
        var nextCurrent = nextDepth > 0 ? entries[^1].Page : null;
        var nextPrevious = nextDepth >= 2 ? entries[^2].Page : null;

        var oldDepth = committedDepth;
        var oldHistoryDepth = committedHistoryDepth;
        var oldCanGoBack = committedCanGoBack;
        var oldCurrent = committedCurrentPage;
        var oldPrevious = committedPreviousPage;

        committedDepth = nextDepth;
        committedHistoryDepth = nextHistoryDepth;
        committedCanGoBack = nextCanGoBack;
        committedCurrentPage = nextCurrent;
        committedPreviousPage = nextPrevious;

        if (PropertyChanged is not null)
        {
            if (oldDepth != nextDepth)
                PropertyChanged(this, DepthChangedArgs);
            if (oldHistoryDepth != nextHistoryDepth)
                PropertyChanged(this, HistoryDepthChangedArgs);
            if (oldCanGoBack != nextCanGoBack)
                PropertyChanged(this, CanGoBackChangedArgs);
            if (!ReferenceEquals(oldCurrent, nextCurrent))
            {
                PropertyChanged(this, CurrentPageChangedArgs);
                if (!string.Equals(oldCurrent?.Id, nextCurrent?.Id, StringComparison.Ordinal))
                    PropertyChanged(this, CurrentIdChangedArgs);
                if (!string.Equals(oldCurrent?.Title, nextCurrent?.Title, StringComparison.Ordinal))
                    PropertyChanged(this, CurrentTitleChangedArgs);
                if ((oldCurrent?.IsTransient ?? false) != (nextCurrent?.IsTransient ?? false))
                    PropertyChanged(this, IsCurrentTransientChangedArgs);
            }
            if (!ReferenceEquals(oldPrevious, nextPrevious))
            {
                PropertyChanged(this, PreviousPageChangedArgs);
                if (!string.Equals(oldPrevious?.Id, nextPrevious?.Id, StringComparison.Ordinal))
                    PropertyChanged(this, PreviousIdChangedArgs);
                if (!string.Equals(oldPrevious?.Title, nextPrevious?.Title, StringComparison.Ordinal))
                    PropertyChanged(this, PreviousTitleChangedArgs);
            }
            PropertyChanged(this, HistoryChangedArgs);
        }

        Navigated?.Invoke(this, new NavigationChangedEventArgs(
            kind,
            previousVisible,
            nextCurrent,
            nextDepth,
            nextCanGoBack,
            nextCurrent?.IsTransient ?? false));
    }

    private void OnHostRetired()
    {
        retired = true;
        coordinatorRegistration?.Dispose();
        host.Selected -= OnSelected;
        foreach (var entry in entries)
            entry.FinishWithoutResult();
    }

    private async ValueTask OnHostReleaseAsync()
    {
        Exception? failure = null;
        await operations.WaitAsync();
        context.Dispatcher.VerifyAccess();
        try
        {
            releasingHost = true;
            disposed = true;
            for (var i = entries.Count - 1; i >= 0; --i)
            {
                var entry = entries[i];
                entries.RemoveAt(i);
                try { await RetireAndDrainEntryAsync(entry, completeWithoutResult: true); }
                catch (Exception ex) { failure = Combine(failure, ex); }
            }
            committedDepth = 0;
            committedHistoryDepth = 0;
            committedCanGoBack = false;
            committedCurrentPage = null;
            committedPreviousPage = null;
            foreach (var cached in destinationCache)
            {
                cached.UnbindTicket();
                try { await RetireAndDrainViewAsync(cached.View, cached.Lifetime, cached.Root, false); }
                catch (Exception ex) { failure = Combine(failure, ex); }
            }
            destinationCache.Clear();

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

    private async ValueTask<bool> BackCoreAsync(
        CancellationToken cancellationToken,
        Entry target,
        NavigationChangeKind kind,
        Action? complete = null)
    {
        var targetIndex = entries.IndexOf(target);
        if (targetIndex < 0 || targetIndex >= entries.Count - 1)
            return false;

        var current = entries[^1];
        try
        {
            if (!await CanLeaveAsync(current, cancellationToken))
            {
                if (hostLifetime.IsActive && !retired)
                    Show(current);
                return false;
            }
            cancellationToken.ThrowIfCancellationRequested();
            DeactivateEntry(current, saveState: true);
            ActivateEntry(target, cancellationToken);
            Show(target);
        }
        catch
        {
            if (hostLifetime.IsActive && !retired)
            {
                try { DeactivateEntry(target, saveState: false); }
                catch (Exception failure) { hostLifetime.Report(failure, ErrorSubsystem.Navigation, "BackCleanup", ErrorPhase.Teardown); }
                Restore(current);
            }
            throw;
        }

        while (entries.Count - 1 > targetIndex)
        {
            var retiring = entries[^1];
            entries.RemoveAt(entries.Count - 1);
            var hasExplicitResult = complete is not null && ReferenceEquals(retiring, current);
            RetireEntry(retiring, completeWithoutResult: !hasExplicitResult);
            if (hasExplicitResult)
                complete!();
        }

        CommitState(kind, current.Page);
        return true;
    }

    private async ValueTask<bool> CompleteAsync<TResult>(string id, TResult result, CancellationToken cancellationToken)
    {
        context.Dispatcher.VerifyAccess();
        if (retired || !hostLifetime.IsActive || entries.Count < 2 || entries[^1].Page.Id != id)
            return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hostLifetime.CancellationToken);
        await operations.WaitAsync(linked.Token);
        try
        {
            EnsureUsable();
            if (entries.Count < 2 || entries[^1].Page.Id != id)
                return false;
            var entry = entries[^1];
            return await BackCoreAsync(linked.Token, entries[^2], NavigationChangeKind.Back, () => entry.FinishResult(result));
        }
        finally { operations.Release(); }
    }

    private void Restore(Entry entry)
    {
        try
        {
            ActivateEntry(entry, CancellationToken.None);
            Show(entry);
        }
        catch (Exception failure) { hostLifetime.Report(failure, ErrorSubsystem.Navigation, "Restore", ErrorPhase.Execution); }
    }

    private void Show(Entry entry)
    {
        context.Dispatcher.VerifyAccess();
        changingHost = true;
        try { host.Show(entry.Page); }
        finally { changingHost = false; }
    }

    private async ValueTask<bool> CanLeaveAsync(Entry entry, CancellationToken cancellationToken) =>
        entry.View is not INavigationParticipant participant || await participant.CanLeaveAsync(cancellationToken);

    private void ActivateEntry(Entry entry, CancellationToken cancellationToken)
    {
        context.Dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        if (entry.Activated)
            return;
        if (entry.View is null)
        {
            if (entry.Cache == NavigationCachePolicy.PerDestination && TakeDestination(entry) is { } cached)
            {
                entry.View = cached.View;
                entry.Lifetime = cached.Lifetime;
                entry.Root = cached.Root;
                entry.RebindProxyTicket = cached.RebindTicket;
                entry.BindProxyTicket();
            }
            else
            {
                entry.Lifetime = hostLifetime.CreateChild();
                var baseContext = context.WithLifetime(entry.Lifetime).With(this);
                var viewContext = entry.PrepareContext(baseContext);
                entry.View = entry.CreateView(viewContext);
                entry.View.AttachContext(viewContext);
                entry.Root = entry.View.CreateRoot() ?? throw new InvalidOperationException("A managed view returned a null root widget.");
                if (entry.Root.Parent is not null)
                    throw new InvalidOperationException("A managed view root must be unparented before it can be mounted.");
                if (entry.View is INavigationParticipant participant && entry.HasSavedState)
                    participant.RestoreState(entry.SavedState);
            }
            if (entry.Root is { Parent: null } root)
                entry.Slot.Append(root);
        }
        if (hostActive)
        {
            entry.Activated = true;
            entry.View!.Activate();
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void DeactivateEntry(Entry entry, bool saveState)
    {
        if (entry.View is null)
            return;
        context.Dispatcher.VerifyAccess();
        if (saveState && entry.View is INavigationParticipant participant)
        {
            entry.SavedState = participant.SaveState();
            entry.HasSavedState = true;
        }
        if (entry.Activated)
        {
            entry.Activated = false;
            try { entry.View.Deactivate(); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.View, "Deactivate", ErrorPhase.Teardown); }
            context.Dispatcher.VerifyAccess();
        }
        if (entry.View is not null && entry.Cache == NavigationCachePolicy.Recreate)
        {
            var view = entry.View;
            var viewLifetime = entry.Lifetime!;
            var root = entry.Root;
            entry.UnbindProxyTicket();
            entry.View = null;
            entry.Lifetime = null;
            entry.Root = null;
            DetachAndRetireView(view, viewLifetime, root, activated: false);
            TrackRetirement(DrainRetiredViewAsync(view, viewLifetime));
        }
        else if (entry.View is not null && entry.Cache == NavigationCachePolicy.PerDestination)
        {
            if (entry.Root is { } root && ReferenceEquals(root.Parent, entry.Slot))
                entry.Slot.Remove(root);
            entry.UnbindProxyTicket();

            if (destinationCacheLimit == 0)
            {
                var view = entry.View;
                var viewLifetime = entry.Lifetime!;
                var viewRoot = entry.Root;
                entry.View = null;
                entry.Lifetime = null;
                entry.Root = null;
                DetachAndRetireView(view, viewLifetime, viewRoot, activated: false);
                TrackRetirement(DrainRetiredViewAsync(view, viewLifetime));
                return;
            }

            if (TakeDestination(entry) is { } old)
            {
                old.UnbindTicket();
                DetachAndRetireView(old.View, old.Lifetime, old.Root, activated: false);
                TrackRetirement(DrainRetiredViewAsync(old.View, old.Lifetime));
            }
            destinationCache.Add(new CachedView(
                entry.DestinationIdentity,
                entry.Parameter,
                entry.View,
                entry.Lifetime!,
                entry.Root,
                entry.RebindProxyTicket));
            entry.View = null;
            entry.Lifetime = null;
            entry.Root = null;
            entry.RebindProxyTicket = null;
            EnforceCacheLimit();
        }
    }

    private void EnforceCacheLimit()
    {
        while (destinationCache.Count > destinationCacheLimit)
        {
            var oldest = destinationCache[0];
            destinationCache.RemoveAt(0);
            oldest.UnbindTicket();
            DetachAndRetireView(oldest.View, oldest.Lifetime, oldest.Root, activated: false);
            TrackRetirement(DrainRetiredViewAsync(oldest.View, oldest.Lifetime));
        }
    }

    private void ClearCacheInternal()
    {
        if (destinationCache.Count == 0)
            return;
        var items = destinationCache.ToArray();
        destinationCache.Clear();
        foreach (var cached in items)
        {
            cached.UnbindTicket();
            DetachAndRetireView(cached.View, cached.Lifetime, cached.Root, activated: false);
            TrackRetirement(DrainRetiredViewAsync(cached.View, cached.Lifetime));
        }
    }

    private void RetireEntry(Entry entry, bool completeWithoutResult)
    {
        if (entry.View is not null)
        {
            try { DeactivateEntry(entry, saveState: false); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Navigation, "DeactivatePage", ErrorPhase.Teardown); }
        }
        if (entry.Root is { } root && ReferenceEquals(root.Parent, entry.Slot))
        {
            try { entry.Slot.Remove(root); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Navigation, "DetachPage", ErrorPhase.Teardown); }
        }
        try { host.Remove(entry.Page); }
        catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Navigation, "RemovePage", ErrorPhase.Teardown); }

        if (entry.View is not null)
        {
            var view = entry.View;
            var viewLifetime = entry.Lifetime!;
            var viewRoot = entry.Root;
            entry.UnbindProxyTicket();
            entry.View = null;
            entry.Lifetime = null;
            entry.Root = null;
            DetachAndRetireView(view, viewLifetime, viewRoot, activated: false);
            TrackRetirement(DrainRetiredViewAsync(view, viewLifetime));
        }
        else if (entry.Lifetime is { } unusedLifetime)
        {
            entry.Lifetime = null;
            unusedLifetime.RetireSupervised();
            TrackRetirement(unusedLifetime.WaitForCompletionAsync().AsTask());
        }

        if (completeWithoutResult)
            entry.FinishWithoutResult();
    }

    private async ValueTask RetireAndDrainEntryAsync(Entry entry, bool completeWithoutResult)
    {
        Exception? failure = null;
        if (entry.View is not null)
        {
            try { DeactivateEntry(entry, saveState: false); }
            catch (Exception ex) { failure = ex; }
        }
        if (entry.Root is { } root && ReferenceEquals(root.Parent, entry.Slot))
        {
            try { entry.Slot.Remove(root); }
            catch (Exception ex) { failure = Combine(failure, ex); }
        }
        try { host.Remove(entry.Page); }
        catch (Exception ex) { failure = Combine(failure, ex); }

        if (entry.View is not null)
        {
            entry.UnbindProxyTicket();
            try { await RetireAndDrainViewAsync(entry.View, entry.Lifetime!, entry.Root, false); }
            catch (Exception ex) { failure = Combine(failure, ex); }
            entry.View = null;
            entry.Lifetime = null;
            entry.Root = null;
        }
        else if (entry.Lifetime is { } unusedLifetime)
        {
            try { await unusedLifetime.DisposeAsync(); }
            catch (Exception ex) { failure = Combine(failure, ex); }
            entry.Lifetime = null;
        }
        if (completeWithoutResult)
            entry.FinishWithoutResult();
        if (failure is not null)
            throw failure;
    }

    private async ValueTask RetireAndDrainViewAsync(IManagedView view, LifetimeScope viewLifetime, Gtk.Widget? root, bool activated)
    {
        DetachAndRetireView(view, viewLifetime, root, activated);
        await DrainRetiredViewAsync(view, viewLifetime);
    }

    private void DetachAndRetireView(IManagedView view, LifetimeScope viewLifetime, Gtk.Widget? root, bool activated)
    {
        if (activated)
        {
            try { view.Deactivate(); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.View, "Deactivate", ErrorPhase.Teardown); }
        }
        if (root?.Parent is Gtk.Box parent)
        {
            try { parent.Remove(root); }
            catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Navigation, "DetachPage", ErrorPhase.Teardown); }
        }
        try { viewLifetime.RetireSupervised(); }
        catch (Exception ex) { hostLifetime.Report(ex, ErrorSubsystem.Lifetime, "RetirePage", ErrorPhase.Teardown); }
    }

    private async Task DrainRetiredViewAsync(IManagedView view, LifetimeScope viewLifetime)
    {
        Exception? failure = null;
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        try
        {
            await viewLifetime.WaitForCompletionAsync();
            context.Dispatcher.VerifyAccess();
        }
        catch (Exception ex)
        {
            if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                failure = novel;
        }

        try
        {
            await view.DisposeAsync();
            context.Dispatcher.VerifyAccess();
        }
        catch (Exception ex)
        {
            if (RunningApplication.FilterNovelExceptions(ex, seen) is { } novel)
                failure = Combine(failure, novel);
        }

        if (failure is not null)
            throw failure;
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
            hostLifetime.Report(ex, ErrorSubsystem.Navigation, "RetirePage", ErrorPhase.Teardown);
        }
    }

    private CachedView? TakeDestination(Entry entry)
    {
        var index = destinationCache.FindIndex(cached =>
            Equals(cached.DestinationIdentity, entry.DestinationIdentity) &&
            Equals(cached.Parameter, entry.Parameter));
        if (index < 0) return null;
        var result = destinationCache[index];
        destinationCache.RemoveAt(index);
        return result;
    }

    private void OnSelected(string id)
    {
        if (changingHost || retired || !hostLifetime.IsActive)
            return;
        hostLifetime.Run(async token =>
        {
            await Task.Yield();
            try { await SelectAsync(id, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }, ErrorSubsystem.Navigation, "NativeSelect");
    }

    private async Task SelectAsync(string id, CancellationToken cancellationToken)
    {
        context.Dispatcher.VerifyAccess();
        await operations.WaitAsync(cancellationToken);
        try
        {
            if (retired || !hostLifetime.IsActive)
                return;
            var index = entries.FindIndex(entry => entry.Page.Id == id);
            if (index < 0 || index == entries.Count - 1)
                return;
            await BackCoreAsync(cancellationToken, entries[index], NavigationChangeKind.NativePop);
        }
        finally { operations.Release(); }
    }

    private Entry? Current => entries.Count == 0 ? null : entries[^1];
    private void EnsureUsable() => ObjectDisposedException.ThrowIf(retired || disposed || !hostLifetime.IsActive, this);
    private static Exception Combine(Exception? first, Exception next) => first is null ? next : new AggregateException(first, next);

    private abstract class Entry(object destinationIdentity, object? parameter, Gtk.Box slot, bool isTransient)
    {
        public NavigationPage Page { get; set; } = null!;
        public object DestinationIdentity { get; } = destinationIdentity;
        public object? Parameter { get; } = parameter;
        public Gtk.Box Slot { get; } = slot;
        public bool IsTransient { get; } = isTransient;
        public abstract NavigationCachePolicy Cache { get; }
        public virtual ViewContext PrepareContext(ViewContext baseContext) => baseContext;
        public abstract Func<ViewContext, IManagedView> CreateView { get; }
        public IManagedView? View { get; set; }
        public LifetimeScope? Lifetime { get; set; }
        public Gtk.Widget? Root { get; set; }
        public bool Activated { get; set; }
        public object? SavedState { get; set; }
        public bool HasSavedState { get; set; }
        public Action<object?>? RebindProxyTicket { get; set; }
        public abstract void BindProxyTicket();
        public void UnbindProxyTicket() => RebindProxyTicket?.Invoke(null);
        public abstract void FinishResult<TResult>(TResult result);
        public abstract void FinishWithoutResult();
    }

    private sealed class Entry<TParameter, TResult>(
        string id,
        NavigationRoute<TParameter, TResult> route,
        TParameter parameter,
        Gtk.Box slot,
        bool isTransient,
        Func<TResult, CancellationToken, ValueTask<bool>> complete)
        : Entry(route.DestinationIdentity, parameter, slot, isTransient)
    {
        public NavigationTicket<TResult> Ticket { get; } = new(id, complete);
        public override NavigationCachePolicy Cache => route.Cache;

        public override ViewContext PrepareContext(ViewContext baseContext)
        {
            NavigationTicket<TResult> injectedTicket;
            if (route.Cache == NavigationCachePolicy.PerDestination)
            {
                var proxy = NavigationTicket<TResult>.CreateProxy(Ticket);
                RebindProxyTicket = target => proxy.RebindProxy(target as NavigationTicket<TResult>);
                injectedTicket = proxy;
            }
            else
            {
                injectedTicket = Ticket;
            }

            var effective = baseContext.With(injectedTicket);
            if (route.InjectParameter && parameter is not null)
                effective = effective.With(parameter);
            if (route.ViewType is { } viewType)
                effective = FeatureScopeRegistry.PrepareViewContext(effective, viewType);
            return effective;
        }

        public override void BindProxyTicket() => RebindProxyTicket?.Invoke(Ticket);
        public override Func<ViewContext, IManagedView> CreateView => viewContext => route.Create(viewContext, parameter);

        public override void FinishResult<TValue>(TValue result)
        {
            if (typeof(TValue) != typeof(TResult))
                throw new InvalidOperationException("A navigation result did not match its ticket type.");
            Ticket.Finish(new NavigationResult<TResult>(true, (TResult?)(object?)result));
        }

        public override void FinishWithoutResult() => Ticket.Finish(new NavigationResult<TResult>(false, default));
    }

    private sealed record CachedView(
        object DestinationIdentity,
        object? Parameter,
        IManagedView View,
        LifetimeScope Lifetime,
        Gtk.Widget? Root,
        Action<object?>? RebindTicket)
    {
        public void UnbindTicket() => RebindTicket?.Invoke(null);
    }
}
