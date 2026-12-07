using System.Diagnostics.CodeAnalysis;

namespace Giral;

/// <summary>Coordinates typed managed views with a native navigation host.</summary>
public sealed class NavigationController : IAsyncDisposable
{
    private readonly ViewContext context;
    private readonly INavigationHost host;
    private readonly LifetimeScope hostLifetime;
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly List<Entry> entries = new();
    private readonly List<CachedView> destinationCache = new();
    private readonly List<Task> retiringWork = new();
    private bool retired;
    private bool releasingHost;
    private bool disposed;
    private bool changingHost;

    public NavigationController(ViewContext context, INavigationHost host)
    {
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);
        hostLifetime = context.Lifetime.CreateChild();
        hostLifetime.OnRetire(OnHostRetired);
        hostLifetime.OnReleaseAsync(OnHostReleaseAsync);
        host.Selected += OnSelected;
    }

    public int Depth => entries.Count;
    public string? CurrentId => entries.Count == 0 ? null : entries[^1].Page.Id;

    public ValueTask<NavigationTicket<TResult>?> PushAsync<TResult>(
        NavigationRoute<NavigationUnit, TResult> route,
        CancellationToken cancellationToken = default) =>
        PushAsync(route, NavigationUnit.Value, cancellationToken);

    public ValueTask<NavigationTicket<NavigationUnit>?> PushAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        string title,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        PushAsync(NavigationRoute.For<TView>(title, cache), NavigationUnit.Value, cancellationToken);

    public ValueTask<NavigationTicket<TResult>?> PushAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter, TResult>(
        string title,
        TParameter parameter,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain,
        CancellationToken cancellationToken = default)
        where TView : class, IManagedView =>
        PushAsync(NavigationRoute.For<TView, TParameter, TResult>(title, cache), parameter, cancellationToken);

    public async ValueTask<NavigationTicket<TResult>?> PushAsync<TParameter, TResult>(
        NavigationRoute<TParameter, TResult> route,
        TParameter parameter,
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
                (result, token) => CompleteAsync(id, result, token));
            entry.Page = new NavigationPage(id, route.Title, entry.Slot);
            try
            {
                changingHost = true;
                try { host.Add(entry.Page); }
                finally { changingHost = false; }
                if (previous is not null)
                    DeactivateEntry(previous, saveState: true);
                linked.Token.ThrowIfCancellationRequested();
                ActivateEntry(entry, linked.Token);
                context.Dispatcher.VerifyAccess();
                Show(entry);
                entries.Add(entry);
                return entry.Ticket;
            }
            catch
            {
                try { RetireEntry(entry, completeWithoutResult: true, awaitImmediateIfExternal: true); }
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
            return entries.Count < 2 ? false : await BackCoreAsync(linked.Token, entries[^2]);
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

    private void OnHostRetired()
    {
        retired = true;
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
            foreach (var cached in destinationCache)
            {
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

    private async ValueTask<bool> BackCoreAsync(CancellationToken cancellationToken, Entry target, Action? complete = null)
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
            return await BackCoreAsync(linked.Token, entries[^2], () => entry.FinishResult(result));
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
        entry.Activated = true;
        entry.View!.Activate();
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
            if (TakeDestination(entry) is { } old)
            {
                DetachAndRetireView(old.View, old.Lifetime, old.Root, activated: false);
                TrackRetirement(DrainRetiredViewAsync(old.View, old.Lifetime));
            }
            destinationCache.Add(new CachedView(entry.RouteIdentity, entry.Parameter, entry.View, entry.Lifetime!, entry.Root));
            entry.View = null;
            entry.Lifetime = null;
            entry.Root = null;
        }
    }

    private void RetireEntry(Entry entry, bool completeWithoutResult, bool awaitImmediateIfExternal = false)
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
        _ = awaitImmediateIfExternal;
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
        var index = destinationCache.FindIndex(cached => ReferenceEquals(cached.Route, entry.RouteIdentity) && Equals(cached.Parameter, entry.Parameter));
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
            await BackCoreAsync(cancellationToken, entries[index]);
        }
        finally { operations.Release(); }
    }

    private Entry? Current => entries.Count == 0 ? null : entries[^1];
    private void EnsureUsable() => ObjectDisposedException.ThrowIf(retired || disposed || !hostLifetime.IsActive, this);
    private static Exception Combine(Exception? first, Exception next) => first is null ? next : new AggregateException(first, next);

    private abstract class Entry(object routeIdentity, object? parameter, Gtk.Box slot)
    {
        public NavigationPage Page { get; set; } = null!;
        public object RouteIdentity { get; } = routeIdentity;
        public object? Parameter { get; } = parameter;
        public Gtk.Box Slot { get; } = slot;
        public abstract NavigationCachePolicy Cache { get; }
        public virtual ViewContext PrepareContext(ViewContext baseContext) => baseContext;
        public abstract Func<ViewContext, IManagedView> CreateView { get; }
        public IManagedView? View { get; set; }
        public LifetimeScope? Lifetime { get; set; }
        public Gtk.Widget? Root { get; set; }
        public bool Activated { get; set; }
        public object? SavedState { get; set; }
        public bool HasSavedState { get; set; }
        public abstract void FinishResult<TResult>(TResult result);
        public abstract void FinishWithoutResult();
    }

    private sealed class Entry<TParameter, TResult>(string id, NavigationRoute<TParameter, TResult> route,
        TParameter parameter, Gtk.Box slot, Func<TResult, CancellationToken, ValueTask<bool>> complete)
        : Entry(route, parameter, slot)
    {
        public NavigationTicket<TResult> Ticket { get; } = new(id, complete);
        public override NavigationCachePolicy Cache => route.Cache;
        public override ViewContext PrepareContext(ViewContext baseContext)
        {
            var effective = baseContext.With(Ticket);
            if (route.InjectParameter && parameter is not null)
                effective = effective.With(parameter);
            if (route.ViewType is { } viewType)
                effective = FeatureScopeRegistry.PrepareViewContext(effective, viewType);
            return effective;
        }
        public override Func<ViewContext, IManagedView> CreateView => viewContext => route.Create(viewContext, parameter);
        public override void FinishResult<TValue>(TValue result)
        {
            if (typeof(TValue) != typeof(TResult))
                throw new InvalidOperationException("A navigation result did not match its ticket type.");
            Ticket.Finish(new NavigationResult<TResult>(true, (TResult?)(object?)result));
        }
        public override void FinishWithoutResult() => Ticket.Finish(new NavigationResult<TResult>(false, default));
    }

    private sealed record CachedView(object Route, object? Parameter, IManagedView View, LifetimeScope Lifetime, Gtk.Widget? Root);
}
