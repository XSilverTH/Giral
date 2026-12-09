using System.ComponentModel;

namespace Giral;

/// <summary>A detached result from one cursor- or continuation-token-based page request.</summary>
public sealed record CursorPage<T, TCursor>(
    IReadOnlyList<T> Items,
    TCursor? NextCursor,
    bool HasMore)
{
    public static CursorPage<T, TCursor> More(IReadOnlyList<T> items, TCursor nextCursor) =>
        new(items, nextCursor, HasMore: true);

    public static CursorPage<T, TCursor> Final(IReadOnlyList<T> items) =>
        new(items, default, HasMore: false);
}

/// <summary>Controls how cursor pagination reacts when the underlying collection model is mutated externally.</summary>
public enum CursorExternalMutationPolicy
{
    /// <summary>
    /// Rejects subsequent paging and discards any in-flight page if the collection model was modified externally,
    /// preventing incompatible paging state from being silently mixed. Call <c>Reset()</c>, <c>RefreshAsync()</c>,
    /// or <c>RestoreSnapshot(...)</c> to resynchronize.
    /// </summary>
    Reject = 0,

    /// <summary>
    /// Preserves backend cursor progress across external local mutations (such as deleting or editing individual
    /// items in-place).
    /// </summary>
    PreserveCursor = 1
}

/// <summary>Configuration options for cursor-based incremental loading.</summary>
public sealed record CursorPaginationOptions<TCursor>(
    int MaxConsecutiveEmptyPages = 8,
    bool AutoAdvanceEmptyPages = true,
    bool DeduplicateByKey = true,
    IEqualityComparer<TCursor>? CursorComparer = null,
    CursorExternalMutationPolicy ExternalMutationPolicy = CursorExternalMutationPolicy.Reject);

/// <summary>
/// Loads variable-sized pages driven by an opaque or strongly typed cursor/continuation token into a
/// keyed <see cref="CollectionModel{T, TKey}"/>. Presentation filtering and external refreshes never
/// corrupt backend cursor progress.
/// </summary>
public sealed class CursorPagedItems<T, TKey, TCursor> : INotifyPropertyChanged
    where T : class
    where TKey : notnull
{
    private readonly CursorPaginatorCore<T, TCursor> core;
    private readonly CollectionModel<T, TKey> model;

    public CursorPagedItems(
        ViewContext context,
        CollectionModel<T, TKey> model,
        Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch,
        CursorPaginationOptions<TCursor>? options = null)
        : this(
            (context ?? throw new ArgumentNullException(nameof(context))).Lifetime,
            context.Dispatcher,
            model,
            fetch,
            options)
    {
    }

    public CursorPagedItems(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        CollectionModel<T, TKey> model,
        Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch,
        CursorPaginationOptions<TCursor>? options = null)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        ArgumentNullException.ThrowIfNull(fetch);

        core = new CursorPaginatorCore<T, TCursor>(
            lifetime,
            dispatcher,
            model,
            fetch,
            options,
            replaceItems: items => model.SetItems(items),
            appendItems: (items, deduplicate) =>
            {
                if (deduplicate) model.AppendOrUpdateByKey(items);
                else model.AppendItems(items);
            },
            clearItems: () => model.SetItems(Array.Empty<T>()));
        core.PropertyChanged += (_, e) => PropertyChanged?.Invoke(this, e);
    }

    public CollectionModel<T, TKey> Model => model;
    public TCursor? CurrentCursor => core.CurrentCursor;
    public int PageCount => core.PageCount;
    public int FetchedItemCount => core.FetchedItemCount;
    public bool HasMore => core.HasMore;
    public bool IsLoading => core.IsLoading;
    public bool IsRefreshing => core.IsRefreshing;
    public bool CanLoadMore => core.CanLoadMore;
    public Exception? Error => core.Error;
    public string? ErrorMessage => core.ErrorMessage;
    public bool HasError => core.HasError;
    public AsyncOperationSnapshot State => core.State;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Requests the next page (auto-advancing through empty intermediate pages up to <see cref="CursorPaginationOptions{TCursor}.MaxConsecutiveEmptyPages"/>).</summary>
    public Task<OperationDisposition> LoadMoreAsync(CancellationToken cancellationToken = default) =>
        core.LoadMoreAsync(cancellationToken);

    /// <summary>Requests the next page without awaiting; unhandled errors are passed to <paramref name="onError"/> or reported.</summary>
    public void TriggerLoadMore(Action<Exception>? onError = null, CancellationToken cancellationToken = default) =>
        core.TriggerLoadMore(onError, cancellationToken);

    /// <summary>
    /// Cancels any in-flight fetch and loads the first page from scratch while keeping existing items visible until
    /// the refreshed page arrives, reconciling by key to preserve row identity and scroll/selection state.
    /// </summary>
    public Task<OperationDisposition> RefreshAsync(CancellationToken cancellationToken = default) =>
        core.RefreshAsync(cancellationToken);

    /// <summary>Cancels any in-flight request, clears all items, and resets pagination state.</summary>
    public void Reset() => core.Reset();

    /// <summary>
    /// Restores a previously captured items snapshot and continuation cursor into the existing collection model
    /// without replacing the model or corrupting paging state.
    /// </summary>
    public void RestoreSnapshot(IEnumerable<T> items, TCursor? nextCursor, bool hasMore) =>
        core.RestoreSnapshot(items, nextCursor, hasMore);

    internal IncrementalCollectionState CreateState() => core.CreateState();
}

internal sealed class CursorPaginatorCore<T, TCursor> : INotifyPropertyChanged
    where T : class
{
    private static readonly PropertyChangedEventArgs CurrentCursorChangedArgs = new(nameof(CursorPagedItems<T, object, TCursor>.CurrentCursor));
    private static readonly PropertyChangedEventArgs CursorChangedArgs = new(nameof(IncrementalCollectionState.Cursor));
    private static readonly PropertyChangedEventArgs PageCountChangedArgs = new(nameof(IncrementalCollectionState.PageCount));
    private static readonly PropertyChangedEventArgs OffsetChangedArgs = new(nameof(IncrementalCollectionState.Offset));
    private static readonly PropertyChangedEventArgs FetchedItemCountChangedArgs = new(nameof(CursorPagedItems<T, object, TCursor>.FetchedItemCount));
    private static readonly PropertyChangedEventArgs HasMoreChangedArgs = new(nameof(IncrementalCollectionState.HasMore));
    private static readonly PropertyChangedEventArgs IsLoadingChangedArgs = new(nameof(IncrementalCollectionState.IsLoading));
    private static readonly PropertyChangedEventArgs IsRefreshingChangedArgs = new(nameof(CursorPagedItems<T, object, TCursor>.IsRefreshing));
    private static readonly PropertyChangedEventArgs CanLoadMoreChangedArgs = new(nameof(IncrementalCollectionState.CanLoadMore));
    private static readonly PropertyChangedEventArgs ErrorChangedArgs = new(nameof(IncrementalCollectionState.Error));
    private static readonly PropertyChangedEventArgs ErrorMessageChangedArgs = new(nameof(IncrementalCollectionState.ErrorMessage));
    private static readonly PropertyChangedEventArgs HasErrorChangedArgs = new(nameof(IncrementalCollectionState.HasError));
    private static readonly PropertyChangedEventArgs StateChangedArgs = new(nameof(IncrementalCollectionState.State));

    private readonly LifetimeScope lifetime;
    private readonly IUiDispatcher dispatcher;
    private readonly ICollectionModel<T> model;
    private readonly Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch;
    private readonly Action<IReadOnlyList<T>> replaceItems;
    private readonly Action<IReadOnlyList<T>, bool> appendItems;
    private readonly Action clearItems;
    private readonly int maxConsecutiveEmptyPages;
    private readonly bool autoAdvanceEmptyPages;
    private readonly bool deduplicateByKey;
    private readonly IEqualityComparer<TCursor> cursorComparer;
    private readonly CursorExternalMutationPolicy externalMutationPolicy;

    private TCursor? currentCursor;
    private bool hasIssuedCursor;
    private int pageCount;
    private int fetchedItemCount;
    private bool hasMore = true;
    private bool isLoading;
    private bool isRefreshing;
    private Exception? error;
    private AsyncOperationStatus status = AsyncOperationStatus.Idle;
    private OperationDisposition? lastDisposition;
    private int expectedModelVersion;
    private long generation;
    private CancellationTokenSource? activeCts;

    public CursorPaginatorCore(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        ICollectionModel<T> model,
        Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch,
        CursorPaginationOptions<TCursor>? options,
        Action<IReadOnlyList<T>> replaceItems,
        Action<IReadOnlyList<T>, bool> appendItems,
        Action clearItems)
    {
        this.lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        this.fetch = fetch ?? throw new ArgumentNullException(nameof(fetch));
        this.replaceItems = replaceItems;
        this.appendItems = appendItems;
        this.clearItems = clearItems;

        var opts = options ?? new CursorPaginationOptions<TCursor>();
        if (opts.MaxConsecutiveEmptyPages <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConsecutiveEmptyPages must be positive.");
        maxConsecutiveEmptyPages = opts.MaxConsecutiveEmptyPages;
        autoAdvanceEmptyPages = opts.AutoAdvanceEmptyPages;
        deduplicateByKey = opts.DeduplicateByKey;
        cursorComparer = opts.CursorComparer ?? EqualityComparer<TCursor>.Default;
        externalMutationPolicy = opts.ExternalMutationPolicy;
        expectedModelVersion = model.MutationVersion;

        lifetime.OnRetire(CancelActive);
    }

    public TCursor? CurrentCursor => currentCursor;
    public int PageCount => pageCount;
    public int FetchedItemCount => fetchedItemCount;
    public bool HasMore => hasMore;
    public bool IsLoading => isLoading;
    public bool IsRefreshing => isRefreshing;
    public bool CanLoadMore => hasMore && !isLoading;
    public Exception? Error => error;
    public string? ErrorMessage => error?.Message;
    public bool HasError => error is not null;
    public AsyncOperationSnapshot State => new(status, error, lastDisposition, isLoading ? 1 : 0);

    public event PropertyChangedEventHandler? PropertyChanged;

    public IncrementalCollectionState CreateState() => new(
        this,
        LoadMoreAsync,
        TriggerLoadMore,
        Reset,
        () => FetchedItemCount,
        () => HasMore,
        () => IsLoading,
        () => CanLoadMore,
        () => Error,
        () => ErrorMessage,
        () => HasError,
        () => State,
        RefreshAsync,
        () => PageCount,
        () => CurrentCursor);

    public Task<OperationDisposition> LoadMoreAsync(CancellationToken cancellationToken = default)
    {
        dispatcher.VerifyAccess();
        if (!lifetime.IsActive)
            return Task.FromResult(OperationDisposition.Cancelled);
        if (!hasMore)
            return Task.FromResult(OperationDisposition.Completed);
        if (isLoading)
            return Task.FromResult(OperationDisposition.Rejected);
        if (externalMutationPolicy == CursorExternalMutationPolicy.Reject &&
            model.MutationVersion != expectedModelVersion)
        {
            throw new InvalidOperationException(
                "The underlying collection model was modified externally while cursor pagination was active. " +
                "Call Reset(), RefreshAsync(), or RestoreSnapshot(...) to resynchronize pagination state, " +
                "or configure CursorPaginationOptions.ExternalMutationPolicy.");
        }

        return ExecuteCoreAsync(isRefresh: false, cancellationToken);
    }

    public void TriggerLoadMore(Action<Exception>? onError = null, CancellationToken cancellationToken = default)
    {
        dispatcher.VerifyAccess();
        if (!lifetime.IsActive || !hasMore || isLoading)
            return;
        if (externalMutationPolicy == CursorExternalMutationPolicy.Reject &&
            model.MutationVersion != expectedModelVersion)
        {
            var ex = new InvalidOperationException(
                "The underlying collection model was modified externally while cursor pagination was active. " +
                "Call Reset(), RefreshAsync(), or RestoreSnapshot(...) to resynchronize pagination state, " +
                "or configure CursorPaginationOptions.ExternalMutationPolicy.");
            if (onError is not null) onError(ex);
            else lifetime.Report(ex, ErrorSubsystem.Collection, "CursorLoadMore");
            return;
        }
        var task = ExecuteCoreAsync(isRefresh: false, cancellationToken);
        if (!task.IsCompletedSuccessfully)
            _ = ObserveAsync(task, onError, "LoadMore");
    }

    public Task<OperationDisposition> RefreshAsync(CancellationToken cancellationToken = default)
    {
        dispatcher.VerifyAccess();
        if (!lifetime.IsActive)
            return Task.FromResult(OperationDisposition.Cancelled);

        // Refresh supersedes any in-flight page load by incrementing generation and canceling its CTS.
        CancelActive();
        return ExecuteCoreAsync(isRefresh: true, cancellationToken);
    }

    public void Reset()
    {
        dispatcher.VerifyAccess();
        CancelActive();

        var prevCursor = currentCursor;
        var prevHasMore = hasMore;
        var prevPages = pageCount;
        var prevCount = fetchedItemCount;
        var prevError = error;
        var prevStatus = status;

        clearItems();
        expectedModelVersion = model.MutationVersion;
        currentCursor = default;
        hasIssuedCursor = false;
        pageCount = 0;
        fetchedItemCount = 0;
        hasMore = true;
        error = null;
        status = AsyncOperationStatus.Idle;
        lastDisposition = null;

        if (!cursorComparer.Equals(prevCursor!, currentCursor!))
        {
            Notify(CurrentCursorChangedArgs);
            Notify(CursorChangedArgs);
        }
        if (prevPages != 0) Notify(PageCountChangedArgs);
        if (prevCount != 0)
        {
            Notify(FetchedItemCountChangedArgs);
            Notify(OffsetChangedArgs);
        }
        if (!prevHasMore) Notify(HasMoreChangedArgs);
        if (prevError is not null)
        {
            Notify(ErrorChangedArgs);
            Notify(ErrorMessageChangedArgs);
            Notify(HasErrorChangedArgs);
        }
        if (prevStatus != status) Notify(StateChangedArgs);
        Notify(CanLoadMoreChangedArgs);
    }

    public void RestoreSnapshot(IEnumerable<T> items, TCursor? nextCursor, bool hasMore)
    {
        ArgumentNullException.ThrowIfNull(items);
        dispatcher.VerifyAccess();
        CancelActive();

        var list = items as IReadOnlyList<T> ?? items.ToArray();
        replaceItems(list);
        expectedModelVersion = model.MutationVersion;
        currentCursor = nextCursor;
        hasIssuedCursor = list.Count > 0 || nextCursor is not null;
        pageCount = list.Count > 0 ? 1 : 0;
        fetchedItemCount = list.Count;
        this.hasMore = hasMore;
        error = null;
        status = AsyncOperationStatus.Succeeded;
        lastDisposition = OperationDisposition.Completed;

        Notify(CurrentCursorChangedArgs);
        Notify(CursorChangedArgs);
        Notify(PageCountChangedArgs);
        Notify(FetchedItemCountChangedArgs);
        Notify(OffsetChangedArgs);
        Notify(HasMoreChangedArgs);
        Notify(CanLoadMoreChangedArgs);
        Notify(ErrorChangedArgs);
        Notify(ErrorMessageChangedArgs);
        Notify(HasErrorChangedArgs);
        Notify(StateChangedArgs);
    }

    private async Task<OperationDisposition> ExecuteCoreAsync(bool isRefresh, CancellationToken cancellationToken)
    {
        var myGeneration = ++generation;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.CancellationToken);
        activeCts = cts;

        SetLoadingState(loading: true, refreshing: isRefresh, nextError: null, nextStatus: AsyncOperationStatus.Running, disposition: null);

        var consecutiveEmpty = 0;
        var requestCursor = isRefresh ? default : currentCursor;
        var hadRequestCursor = !isRefresh && hasIssuedCursor;
        var firstIterationOfRefresh = isRefresh;

        try
        {
            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();
                var page = await fetch(requestCursor, cts.Token).ConfigureAwait(false);
                if (page is null)
                    throw new InvalidOperationException("Cursor page fetch returned null.");
                if (page.Items is null)
                    throw new InvalidOperationException("Cursor page Items cannot be null.");

                var shouldContinue = false;
                var abortedByExternalMutation = false;
                await dispatcher.InvokeAsync(() =>
                {
                    if (!lifetime.IsActive || generation != myGeneration || cts.IsCancellationRequested)
                        return;

                    if (!firstIterationOfRefresh &&
                        externalMutationPolicy == CursorExternalMutationPolicy.Reject &&
                        model.MutationVersion != expectedModelVersion)
                    {
                        abortedByExternalMutation = true;
                        SetLoadingState(loading: false, refreshing: false, nextError: null, nextStatus: AsyncOperationStatus.Cancelled, disposition: OperationDisposition.Cancelled);
                        return;
                    }

                    // Detect non-progressing / repeated cursors to prevent infinite loops
                    var nextHasMore = page.HasMore;
                    if (nextHasMore)
                    {
                        var cursorUnchanged = hadRequestCursor && cursorComparer.Equals(requestCursor!, page.NextCursor!);
                        var nullRefCursor = !typeof(TCursor).IsValueType && page.NextCursor is null;
                        if (cursorUnchanged || nullRefCursor)
                            nextHasMore = false;
                    }

                    if (firstIterationOfRefresh)
                    {
                        replaceItems(page.Items);
                        fetchedItemCount = page.Items.Count;
                        pageCount = 1;
                        firstIterationOfRefresh = false;
                    }
                    else
                    {
                        if (page.Items.Count > 0)
                            appendItems(page.Items, deduplicateByKey);
                        fetchedItemCount = checked(fetchedItemCount + page.Items.Count);
                        pageCount++;
                    }
                    expectedModelVersion = model.MutationVersion;

                    currentCursor = page.NextCursor;
                    hasIssuedCursor = true;
                    hasMore = nextHasMore;

                    Notify(CurrentCursorChangedArgs);
                    Notify(CursorChangedArgs);
                    Notify(PageCountChangedArgs);
                    Notify(FetchedItemCountChangedArgs);
                    Notify(OffsetChangedArgs);
                    Notify(HasMoreChangedArgs);
                    Notify(CanLoadMoreChangedArgs);

                    if (page.Items.Count == 0 && nextHasMore && autoAdvanceEmptyPages)
                    {
                        consecutiveEmpty++;
                        if (consecutiveEmpty < maxConsecutiveEmptyPages)
                        {
                            requestCursor = currentCursor;
                            hadRequestCursor = true;
                            shouldContinue = true;
                        }
                    }
                });

                if (abortedByExternalMutation || !lifetime.IsActive || generation != myGeneration || cts.IsCancellationRequested)
                    return OperationDisposition.Cancelled;

                if (!shouldContinue)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (generation == myGeneration)
                            SetLoadingState(loading: false, refreshing: false, nextError: null, nextStatus: AsyncOperationStatus.Succeeded, disposition: OperationDisposition.Completed);
                    });
                    return OperationDisposition.Completed;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || !lifetime.IsActive || generation != myGeneration)
        {
            if (lifetime.IsActive)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (generation == myGeneration)
                        SetLoadingState(loading: false, refreshing: false, nextError: null, nextStatus: AsyncOperationStatus.Cancelled, disposition: OperationDisposition.Cancelled);
                });
            }
            return OperationDisposition.Cancelled;
        }
        catch (Exception ex)
        {
            if (lifetime.IsActive)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (generation == myGeneration)
                        SetLoadingState(loading: false, refreshing: false, nextError: ex, nextStatus: AsyncOperationStatus.Failed, disposition: null);
                });
            }
            throw;
        }
        finally
        {
            if (ReferenceEquals(activeCts, cts))
                activeCts = null;
            cts.Dispose();
        }
    }

    private void CancelActive()
    {
        generation++;
        var cts = activeCts;
        activeCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        if (isLoading || isRefreshing)
            SetLoadingState(loading: false, refreshing: false, nextError: error, nextStatus: AsyncOperationStatus.Cancelled, disposition: OperationDisposition.Cancelled);
    }

    private void SetLoadingState(bool loading, bool refreshing, Exception? nextError, AsyncOperationStatus nextStatus, OperationDisposition? disposition)
    {
        var prevLoading = isLoading;
        var prevRefreshing = isRefreshing;
        var prevError = error;
        var prevStatus = status;
        var prevDisposition = lastDisposition;

        isLoading = loading;
        isRefreshing = refreshing;
        error = nextError;
        status = nextStatus;
        lastDisposition = disposition;

        if (prevLoading != loading)
        {
            Notify(IsLoadingChangedArgs);
            Notify(CanLoadMoreChangedArgs);
        }
        if (prevRefreshing != refreshing)
            Notify(IsRefreshingChangedArgs);
        if (!ReferenceEquals(prevError, nextError))
        {
            Notify(ErrorChangedArgs);
            Notify(ErrorMessageChangedArgs);
            Notify(HasErrorChangedArgs);
        }
        if (prevStatus != nextStatus || prevLoading != loading || prevDisposition != disposition)
            Notify(StateChangedArgs);
    }

    private async Task ObserveAsync(Task<OperationDisposition> task, Action<Exception>? onError, string operationName)
    {
        try
        {
            await task.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (onError is not null)
            {
                try { onError(ex); }
                catch (Exception handlerError) { lifetime.Report(handlerError, ErrorSubsystem.Collection, operationName + "Error"); }
            }
            else
            {
                lifetime.Report(ex, ErrorSubsystem.Collection, operationName);
            }
        }
    }

    private void Notify(PropertyChangedEventArgs args) => PropertyChanged?.Invoke(this, args);
}
