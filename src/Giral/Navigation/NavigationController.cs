namespace Giral;

/// <summary>Coordinates typed managed views with a native navigation host.</summary>
public sealed class NavigationController : IAsyncDisposable
{
    private readonly ViewContext context;
    private readonly INavigationHost host;
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly TaskCompletionSource ownerDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stop;
    private readonly IDisposable ownerRelease;
    private readonly List<Entry> entries = new();
    private readonly List<CachedView> destinationCache = new();
    private bool disposeRequested;
    private bool disposed;
    private bool changingHost;

    public NavigationController(ViewContext context, INavigationHost host)
    {
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);
        stop = CancellationTokenSource.CreateLinkedTokenSource(context.Lifetime.CancellationToken);
        host.Selected += OnSelected;
        context.Lifetime.Run(_ => ownerDrain.Task);
        ownerRelease = context.Lifetime.OnRelease(() => _ = DisposeAsync());
    }

    public int Depth => entries.Count;
    public string? CurrentId => entries.Count == 0 ? null : entries[^1].Page.Id;

    public async ValueTask<NavigationTicket<TResult>?> PushAsync<TParameter, TResult>(
        NavigationRoute<TParameter, TResult> route,
        TParameter parameter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(route);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposeRequested, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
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
                    await DeactivateAsync(previous, saveState: true);
                linked.Token.ThrowIfCancellationRequested();
                await ActivateAsync(entry, linked.Token);
                context.Dispatcher.VerifyAccess();
                Show(entry);
                entries.Add(entry);
                return entry.Ticket;
            }
            catch
            {
                try { await ReleaseEntryAsync(entry, completeWithoutResult: true); }
                catch (Exception failure) { context.Lifetime.Report(failure); }
                if (previous is not null && context.Lifetime.IsActive && !disposeRequested)
                    await RestoreAsync(previous);
                throw;
            }
        }
        finally { operations.Release(); }
    }

    public async ValueTask<bool> BackAsync(CancellationToken cancellationToken = default)
    {
        context.Dispatcher.VerifyAccess();
        if (disposeRequested || entries.Count < 2)
            return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
        await operations.WaitAsync(linked.Token);
        try
        {
            EnsureUsable();
            return entries.Count < 2 ? false : await BackCoreAsync(linked.Token, entries[^2]);
        }
        finally { operations.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        context.Dispatcher.VerifyAccess();
        if (!disposeRequested)
        {
            disposeRequested = true;
            _ = DisposeCoreAsync();
        }
        return new ValueTask(ownerDrain.Task);
    }

    private async Task DisposeCoreAsync()
    {
        Exception? failure = null;
        try { stop.Cancel(); }
        catch (Exception ex) { failure = ex; }
        try
        {
            await operations.WaitAsync();
            context.Dispatcher.VerifyAccess();
            try
            {
                disposed = true;
                host.Selected -= OnSelected;
                for (var i = entries.Count - 1; i >= 0; --i)
                {
                    var entry = entries[i];
                    entries.RemoveAt(i);
                    try { await ReleaseEntryAsync(entry, completeWithoutResult: true); }
                    catch (Exception ex) { failure = Combine(failure, ex); }
                }
                foreach (var cached in destinationCache)
                {
                    try { await ReleaseViewAsync(cached.View, cached.Lifetime, cached.Root, false); }
                    catch (Exception ex) { failure = Combine(failure, ex); }
                }
                destinationCache.Clear();
                try { host.Dispose(); }
                catch (Exception ex) { failure = Combine(failure, ex); }
            }
            finally { operations.Release(); }
        }
        catch (Exception ex) { failure = Combine(failure, ex); }
        finally
        {
            stop.Dispose();
            try { ownerRelease.Dispose(); }
            catch (Exception ex) { failure = Combine(failure, ex); }
            if (failure is null) ownerDrain.TrySetResult();
            else ownerDrain.TrySetException(failure);
        }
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
                if (context.Lifetime.IsActive && !disposeRequested)
                    Show(current);
                return false;
            }
            cancellationToken.ThrowIfCancellationRequested();
            await DeactivateAsync(current, saveState: true);
            await ActivateAsync(target, cancellationToken);
            Show(target);
        }
        catch
        {
            if (context.Lifetime.IsActive && !disposeRequested)
            {
                try { await DeactivateAsync(target, saveState: false); }
                catch (Exception failure) { context.Lifetime.Report(failure); }
                await RestoreAsync(current);
            }
            throw;
        }

        while (entries.Count - 1 > targetIndex)
        {
            var retiring = entries[^1];
            entries.RemoveAt(entries.Count - 1);
            var hasExplicitResult = complete is not null && ReferenceEquals(retiring, current);
            try { await ReleaseEntryAsync(retiring, completeWithoutResult: !hasExplicitResult); }
            catch (Exception failure) { context.Lifetime.Report(failure); }
            if (hasExplicitResult)
                complete!();
        }
        return true;
    }

    private async ValueTask<bool> CompleteAsync<TResult>(string id, TResult result, CancellationToken cancellationToken)
    {
        context.Dispatcher.VerifyAccess();
        if (disposeRequested || entries.Count < 2 || entries[^1].Page.Id != id)
            return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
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

    private async ValueTask RestoreAsync(Entry entry)
    {
        try
        {
            await ActivateAsync(entry, CancellationToken.None);
            Show(entry);
        }
        catch (Exception failure) { context.Lifetime.Report(failure); }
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

    private ValueTask ActivateAsync(Entry entry, CancellationToken cancellationToken)
    {
        context.Dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        if (entry.Activated)
            return ValueTask.CompletedTask;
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
                entry.Lifetime = context.Lifetime.CreateChild();
                var viewContext = new ViewContext(context, entry.Lifetime);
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
        return ValueTask.CompletedTask;
    }

    private async ValueTask DeactivateAsync(Entry entry, bool saveState)
    {
        if (entry.View is null)
            return;
        context.Dispatcher.VerifyAccess();
        if (saveState && entry.View is INavigationParticipant participant)
        {
            entry.SavedState = participant.SaveState();
            entry.HasSavedState = true;
        }
        Exception? failure = null;
        if (entry.Activated)
        {
            entry.Activated = false;
            try { await entry.View.DeactivateAsync(); }
            catch (Exception ex) { failure = ex; }
            context.Dispatcher.VerifyAccess();
        }
        if (entry.View is not null && entry.Cache == NavigationCachePolicy.Recreate)
        {
            try { await ReleaseViewAsync(entry.View, entry.Lifetime!, entry.Root, false); }
            catch (Exception ex) { failure = Combine(failure, ex); }
            entry.View = null;
            entry.Lifetime = null;
            entry.Root = null;
        }
        else if (entry.View is not null && entry.Cache == NavigationCachePolicy.PerDestination)
        {
            if (entry.Root is { } root && ReferenceEquals(root.Parent, entry.Slot))
                entry.Slot.Remove(root);
            if (TakeDestination(entry) is { } old)
            {
                try { await ReleaseViewAsync(old.View, old.Lifetime, old.Root, false); }
                catch (Exception ex) { failure = Combine(failure, ex); }
            }
            destinationCache.Add(new CachedView(entry.RouteIdentity, entry.Parameter, entry.View, entry.Lifetime!, entry.Root));
            entry.View = null;
            entry.Lifetime = null;
            entry.Root = null;
        }
        if (failure is not null) throw failure;
    }

    private async ValueTask ReleaseEntryAsync(Entry entry, bool completeWithoutResult)
    {
        Exception? failure = null;
        if (entry.View is not null)
        {
            try { await DeactivateAsync(entry, saveState: false); }
            catch (Exception ex) { failure = ex; }
        }
        if (entry.Root is { } root && ReferenceEquals(root.Parent, entry.Slot))
            entry.Slot.Remove(root);
        try { host.Remove(entry.Page); }
        catch (Exception ex) { failure = Combine(failure, ex); }
        if (entry.View is not null)
        {
            try { await ReleaseViewAsync(entry.View, entry.Lifetime!, entry.Root, false); }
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
        if (failure is not null) throw failure;
    }

    private async ValueTask ReleaseViewAsync(IManagedView view, LifetimeScope lifetime, Gtk.Widget? root, bool activated)
    {
        Exception? failure = null;
        if (activated)
        {
            try { await view.DeactivateAsync(); }
            catch (Exception ex) { failure = ex; }
        }
        if (root?.Parent is Gtk.Box parent)
            parent.Remove(root);
        try { await lifetime.DisposeAsync(); }
        catch (Exception ex) { failure = Combine(failure, ex); }
        try { await view.DisposeAsync(); }
        catch (Exception ex) { failure = Combine(failure, ex); }
        if (failure is not null) throw failure;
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
        if (changingHost || disposeRequested || !context.Lifetime.IsActive)
            return;
        context.Lifetime.Run(async token =>
        {
            await Task.Yield();
            try { await SelectAsync(id, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    private async Task SelectAsync(string id, CancellationToken cancellationToken)
    {
        context.Dispatcher.VerifyAccess();
        await operations.WaitAsync(cancellationToken);
        try
        {
            if (disposeRequested)
                return;
            var index = entries.FindIndex(entry => entry.Page.Id == id);
            if (index < 0 || index == entries.Count - 1)
                return;
            await BackCoreAsync(cancellationToken, entries[index]);
        }
        finally { operations.Release(); }
    }

    private Entry? Current => entries.Count == 0 ? null : entries[^1];
    private void EnsureUsable() => ObjectDisposedException.ThrowIf(disposeRequested || disposed, this);
    private static Exception Combine(Exception? first, Exception next) => first is null ? next : new AggregateException(first, next);

    private abstract class Entry(object routeIdentity, object? parameter, Gtk.Box slot)
    {
        public NavigationPage Page { get; set; } = null!;
        public object RouteIdentity { get; } = routeIdentity;
        public object? Parameter { get; } = parameter;
        public Gtk.Box Slot { get; } = slot;
        public abstract NavigationCachePolicy Cache { get; }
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
