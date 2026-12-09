using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

/// <summary>Sentinel type representing no navigation parameter or result.</summary>
public readonly record struct NavigationUnit
{
    public static NavigationUnit Value => default;
}

/// <summary>A page entry managed by a navigation host.</summary>
public sealed record NavigationPage(
    string Id,
    string Title,
    Gtk.Box Slot,
    string? IconName = null,
    bool VisibleInSwitcher = true,
    bool UseUnderline = false,
    bool CanPop = true,
    bool IsTransient = false,
    uint BadgeNumber = 0,
    bool NeedsAttention = false);

/// <summary>Configuration options for a primary destination registered in a <see cref="DestinationSelector"/>.</summary>
public sealed record NavigationDestinationOptions(
    string? IconName = null,
    bool VisibleInSwitcher = true,
    bool UseUnderline = false,
    bool Retain = true,
    uint BadgeNumber = 0,
    bool NeedsAttention = false);

/// <summary>Configuration options for a <see cref="NavigationController"/>.</summary>
public sealed record NavigationOptions(
    int DestinationCacheLimit = 16);

/// <summary>Describes the type of committed navigation change raised by <see cref="NavigationController.Navigated"/>.</summary>
public enum NavigationChangeKind
{
    Push,
    Back,
    PopToRoot,
    ReplaceRoot,
    NativePop
}

/// <summary>Event arguments describing a committed navigation state change.</summary>
public sealed class NavigationChangedEventArgs(
    NavigationChangeKind kind,
    NavigationPage? previousPage,
    NavigationPage? currentPage,
    int depth,
    bool canGoBack,
    bool isCurrentTransient) : EventArgs
{
    public NavigationChangeKind Kind { get; } = kind;
    public NavigationPage? PreviousPage { get; } = previousPage;
    public NavigationPage? CurrentPage { get; } = currentPage;
    public int Depth { get; } = depth;
    public bool CanGoBack { get; } = canGoBack;
    public bool IsCurrentTransient { get; } = isCurrentTransient;
}

/// <summary>Event arguments describing a committed primary destination selection change.</summary>
public sealed class DestinationSelectionChangedEventArgs(
    NavigationPage? previousPage,
    NavigationPage? currentPage) : EventArgs
{
    public NavigationPage? PreviousPage { get; } = previousPage;
    public NavigationPage? CurrentPage { get; } = currentPage;
    public string? PreviousId => PreviousPage?.Id;
    public string? CurrentId => CurrentPage?.Id;
}

/// <summary>Hosts navigation pages in a native navigation control.</summary>
public interface INavigationHost : IDisposable
{
    void Add(NavigationPage page);
    void Show(NavigationPage page);
    void Remove(NavigationPage page);

    /// <summary>Raised when the user selects a page, with its stable page id.</summary>
    event Action<string>? Selected;
}

/// <summary>Optional capability implemented by stack-oriented navigation hosts (such as <c>Adw.NavigationView</c>) supporting atomic root/stack replacement.</summary>
public interface IStackNavigationHost : INavigationHost
{
    /// <summary>Atomically replaces the host's active navigation stack with <paramref name="pages"/>.</summary>
    void ReplaceStack(IReadOnlyList<NavigationPage> pages);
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

internal readonly record struct TypedDestinationKey(Type ViewType, Type ParameterType, Type ResultType);

/// <summary>A typed, immutable route description.</summary>
public sealed class NavigationRoute<TParameter, TResult>
{
    internal Func<ViewContext, TParameter, IManagedView> Create { get; }
    internal NavigationCachePolicy Cache { get; }
    internal Type? ViewType { get; init; }
    internal bool InjectParameter { get; init; }
    internal object DestinationIdentity { get; init; }

    public string Title { get; }
    public string? IconName { get; init; }
    public bool CanPop { get; init; } = true;

    public NavigationRoute(
        string title,
        Func<ViewContext, TParameter, IManagedView> create,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain,
        object? destinationKey = null)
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
        DestinationIdentity = destinationKey ?? this;
    }
}

/// <summary>Factory helpers for creating typed DI-backed navigation routes.</summary>
public static class NavigationRoute
{
    public static NavigationRoute<NavigationUnit, NavigationUnit> For<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        string title,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain)
        where TView : class, IManagedView =>
        new(title, static (ctx, _) => ActivatorUtilities.CreateInstance<TView>(ctx.Services), cache,
            new TypedDestinationKey(typeof(TView), typeof(NavigationUnit), typeof(NavigationUnit)))
        {
            ViewType = typeof(TView)
        };

    public static NavigationRoute<TParameter, NavigationUnit> For<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter>(
        string title,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain)
        where TView : class, IManagedView =>
        new(title, static (ctx, _) => ActivatorUtilities.CreateInstance<TView>(ctx.Services), cache,
            new TypedDestinationKey(typeof(TView), typeof(TParameter), typeof(NavigationUnit)))
        {
            ViewType = typeof(TView),
            InjectParameter = true
        };

    public static NavigationRoute<NavigationUnit, TResult> ForResult<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TResult>(
        string title,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain)
        where TView : class, IManagedView =>
        new(title, static (ctx, _) => ActivatorUtilities.CreateInstance<TView>(ctx.Services), cache,
            new TypedDestinationKey(typeof(TView), typeof(NavigationUnit), typeof(TResult)))
        {
            ViewType = typeof(TView)
        };

    public static NavigationRoute<TParameter, TResult> For<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView, TParameter, TResult>(
        string title,
        NavigationCachePolicy cache = NavigationCachePolicy.Retain)
        where TView : class, IManagedView =>
        new(title, static (ctx, _) => ActivatorUtilities.CreateInstance<TView>(ctx.Services), cache,
            new TypedDestinationKey(typeof(TView), typeof(TParameter), typeof(TResult)))
        {
            ViewType = typeof(TView),
            InjectParameter = true
        };
}

/// <summary>The result of a navigation entry, distinguishing no result from a default value.</summary>
public readonly record struct NavigationResult<TResult>(bool HasResult, TResult? Value);

/// <summary>A handle for completing a pushed navigation entry and observing its result.</summary>
public sealed class NavigationTicket<TResult>
{
    private readonly object gate = new();
    private readonly TaskCompletionSource<NavigationResult<TResult>>? result;
    private Func<TResult, CancellationToken, ValueTask<bool>>? complete;
    private NavigationTicket<TResult>? delegatedTarget;
    private string id;

    public string Id
    {
        get
        {
            lock (gate)
            {
                return delegatedTarget is { } target ? target.Id : id;
            }
        }
    }

    public Task<NavigationResult<TResult>> Result
    {
        get
        {
            lock (gate)
            {
                if (delegatedTarget is { } target)
                    return target.Result;
                return result?.Task ?? Task.FromResult(new NavigationResult<TResult>(false, default));
            }
        }
    }

    internal NavigationTicket(
        string id,
        Func<TResult, CancellationToken, ValueTask<bool>> complete)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(complete);
        this.id = id;
        this.complete = complete;
        result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private NavigationTicket(NavigationTicket<TResult> initialTarget)
    {
        id = initialTarget.Id;
        delegatedTarget = initialTarget;
    }

    internal static NavigationTicket<TResult> CreateProxy(NavigationTicket<TResult> initialTarget) =>
        new(initialTarget);

    internal void RebindProxy(NavigationTicket<TResult>? nextTarget)
    {
        lock (gate)
        {
            delegatedTarget = nextTarget;
            if (nextTarget is not null)
                id = nextTarget.Id;
        }
    }

    public ValueTask<bool> CompleteAsync(TResult value, CancellationToken cancellationToken = default)
    {
        Func<TResult, CancellationToken, ValueTask<bool>>? callback;
        NavigationTicket<TResult>? target;
        lock (gate)
        {
            target = delegatedTarget;
            callback = complete;
        }

        if (target is not null)
            return target.CompleteAsync(value, cancellationToken);

        return callback is null
            ? ValueTask.FromResult(false)
            : callback(value, cancellationToken);
    }

    internal void Finish(NavigationResult<TResult> value)
    {
        lock (gate)
        {
            complete = null;
        }

        result?.TrySetResult(value);
    }
}
