namespace Giral;

/// <summary>Owns independent, lazily-created primary destination views.</summary>
public sealed class DestinationSelector : IAsyncDisposable
{
    private readonly ViewContext ownerContext;
    private readonly INavigationHost host;
    private readonly Dictionary<string, Destination> destinations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly TaskCompletionSource ownerDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stop;
    private readonly IDisposable ownerRelease;
    private Destination? current;
    private string? selectedId;
    private bool disposeRequested;
    private bool changingHost;
    private bool registering;

    public DestinationSelector(ViewContext context, INavigationHost host)
    {
        ownerContext = context ?? throw new ArgumentNullException(nameof(context));
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!ownerContext.Lifetime.IsActive, ownerContext.Lifetime);
        stop = CancellationTokenSource.CreateLinkedTokenSource(ownerContext.Lifetime.CancellationToken);

        host.Selected += OnHostSelected;
        ownerContext.Lifetime.Run(_ => ownerDrain.Task);
        ownerRelease = ownerContext.Lifetime.OnRelease(() => _ = DisposeAsync());
    }

    public string? SelectedId => selectedId;

    /// <summary>Registers a native destination without constructing its managed view.</summary>
    public void Register<T>(string id, string title, T parameter, Func<ViewContext, T, IManagedView> factory, bool retain = true)
    {
        ownerContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposeRequested, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(factory);
        if (destinations.ContainsKey(id))
            throw new ArgumentException($"A destination with id '{id}' is already registered.", nameof(id));

        var page = new NavigationPage(id, title, Gtk.Box.New(Gtk.Orientation.Vertical, 0));
        var destination = new Destination(page, context => factory(context, parameter), retain);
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
        ObjectDisposedException.ThrowIf(disposeRequested, this);
        if (!destinations.TryGetValue(id, out var target))
            throw new KeyNotFoundException($"No destination with id '{id}' is registered.");

        using var linked = token.CanBeCanceled && token != stop.Token
            ? CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token)
            : null;
        token = linked?.Token ?? stop.Token;

        await operations.WaitAsync(token);
        try
        {
            ownerContext.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(disposeRequested, this);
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
                        await ReleaseViewAsync(previous);
                    else if (previous.Activated)
                    {
                        previous.Activated = false;
                        await previous.View!.DeactivateAsync();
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
                            await target.View.DeactivateAsync();
                            ownerContext.Dispatcher.VerifyAccess();
                        }
                    }
                    else
                    {
                        await ReleaseViewAsync(target);
                        ownerContext.Dispatcher.VerifyAccess();
                    }
                }
                catch (Exception cleanupFailure) { ownerContext.Lifetime.Report(cleanupFailure); }
                if (previous is not null && !disposeRequested && ownerContext.Lifetime.IsActive)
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
                        ownerContext.Lifetime.Report(restoreFailure);
                    }
                }
                current = previous;
                selectedId = previous?.Page.Id;
                throw;
            }
        }
        finally { operations.Release(); }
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
        Exception? failure = null;
        try { stop.Cancel(); }
        catch (Exception ex) { failure = ex; }
        try
        {
            await operations.WaitAsync();
            ownerContext.Dispatcher.VerifyAccess();
            try
            {
                foreach (var destination in destinations.Values)
                {
                    try { await ReleaseViewAsync(destination); }
                    catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
                    try { host.Remove(destination.Page); }
                    catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
                }
                destinations.Clear();
                current = null;
                selectedId = null;
                try { host.Dispose(); }
                catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
            }
            finally { operations.Release(); }
        }
        catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
        finally
        {
            host.Selected -= OnHostSelected;
            stop.Dispose();
            try { ownerRelease.Dispose(); }
            catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
        }

        if (failure is null) ownerDrain.TrySetResult();
        else ownerDrain.TrySetException(failure);
    }

    private async Task CreateViewAsync(Destination destination)
    {
        var lifetime = ownerContext.Lifetime.CreateChild();
        IManagedView? view = null;
        Gtk.Widget? root = null;
        var activationAttempted = false;
        try
        {
            var context = new ViewContext(ownerContext, lifetime).With(this);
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
                try { await view.DeactivateAsync(); }
                catch (Exception cleanupFailure) { ownerContext.Lifetime.Report(cleanupFailure); }
            }
            if (root is not null && ReferenceEquals(root.Parent, destination.Page.Slot))
                destination.Page.Slot.Remove(root);
            try { await lifetime.DisposeAsync(); }
            finally
            {
                if (view is not null)
                    await view.DisposeAsync();
            }
            throw;
        }
    }

    private async Task ReleaseViewAsync(Destination destination)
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
        if (destination.Activated)
        {
            destination.Activated = false;
            try
            {
                await view.DeactivateAsync();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        if (root is not null && ReferenceEquals(root.Parent, destination.Page.Slot))
        {
            try { destination.Page.Slot.Remove(root); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        if (lifetime is not null)
        {
            try
            {
                await lifetime.DisposeAsync();
                ownerContext.Dispatcher.VerifyAccess();
            }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        try
        {
            await view.DisposeAsync();
            ownerContext.Dispatcher.VerifyAccess();
        }
        catch (Exception ex) { (failures ??= []).Add(ex); }
        if (failures is { Count: 1 }) throw failures[0];
        if (failures is { Count: > 1 }) throw new AggregateException(failures);
    }

    private void OnHostSelected(string id)
    {
        if (changingHost || registering || disposeRequested || !destinations.ContainsKey(id))
            return;
        ownerContext.Lifetime.Run(async cancellationToken =>
        {
            await Task.Yield();
            if (disposeRequested)
                return;
            try { await SelectAsync(id, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex) { ownerContext.Lifetime.Report(ex); }
        });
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

    private sealed class Destination(NavigationPage page, Func<ViewContext, IManagedView> factory, bool retain)
    {
        public NavigationPage Page { get; } = page;
        public Func<ViewContext, IManagedView> Factory { get; } = factory;
        public bool Retain { get; } = retain;
        public IManagedView? View { get; set; }
        public Gtk.Widget? Root { get; set; }
        public LifetimeScope? Lifetime { get; set; }
        public bool Activated { get; set; }
        public object? SavedState { get; set; }
        public bool HasSavedState { get; set; }
    }
}
