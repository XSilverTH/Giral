namespace Giral;

/// <summary>A page entry managed by a navigation host.</summary>
public sealed record NavigationPage(string Id, string Title, Gtk.Box Slot);

/// <summary>Hosts navigation pages in a native navigation control.</summary>
public interface INavigationHost : IDisposable
{
    void Add(NavigationPage page);
    void Show(NavigationPage page);
    void Remove(NavigationPage page);

    /// <summary>Raised when the user selects a page, with its stable page id.</summary>
    event Action<string>? Selected;
}

/// <summary>Controls how a route's view is cached between visits.</summary>
public enum NavigationCachePolicy
{
    Recreate,
    Retain,
    PerDestination
}

/// <summary>Optional navigation guard and state persistence implemented by a managed view.</summary>
public interface INavigationParticipant
{
    ValueTask<bool> CanLeaveAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);
    object? SaveState() => null;
    void RestoreState(object? state) { }
}

/// <summary>A typed, immutable route description.</summary>
public sealed class NavigationRoute<TParameter, TResult>
{
    internal Func<ViewContext, TParameter, IManagedView> Create { get; }
    internal NavigationCachePolicy Cache { get; }

    public string Title { get; }

    public NavigationRoute(
        string title,
        Func<ViewContext, TParameter, IManagedView> create,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(create);
        if (!Enum.IsDefined(cache))
        {
            throw new ArgumentOutOfRangeException(nameof(cache), cache, "Unknown navigation cache policy.");
        }

        Title = title;
        Create = create;
        Cache = cache;
    }
}

/// <summary>The result of a navigation entry, distinguishing no result from a default value.</summary>
public readonly record struct NavigationResult<TResult>(bool HasResult, TResult? Value);

/// <summary>A handle for completing a pushed navigation entry and observing its result.</summary>
public sealed class NavigationTicket<TResult>
{
    private readonly object gate = new();
    private readonly TaskCompletionSource<NavigationResult<TResult>> result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<TResult, CancellationToken, ValueTask<bool>>? complete;

    public string Id { get; }
    public Task<NavigationResult<TResult>> Result => result.Task;

    internal NavigationTicket(
        string id,
        Func<TResult, CancellationToken, ValueTask<bool>> complete)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(complete);
        Id = id;
        this.complete = complete;
    }

    public ValueTask<bool> CompleteAsync(TResult value, CancellationToken cancellationToken = default)
    {
        Func<TResult, CancellationToken, ValueTask<bool>>? callback;
        lock (gate)
        {
            callback = complete;
        }

        return callback is null
            ? ValueTask.FromResult(false)
            : callback(value, cancellationToken);
    }

    internal void Finish(NavigationResult<TResult> result)
    {
        lock (gate)
        {
            complete = null;
        }

        this.result.TrySetResult(result);
    }
}
