namespace Giral;

/// <summary>A detached result from one page request.</summary>
public sealed record PagedItemsPage<T>(IReadOnlyList<T> Items, bool HasMore);

/// <summary>
/// Loads pages into a collection model. The model must initially be empty or contain the
/// starting prefix represented by its count; while paging, callers must not mutate it.
/// </summary>
public sealed class PagedItems<T, TKey> where T : class where TKey : notnull
{
    private readonly IUiDispatcher dispatcher;
    private readonly CollectionModel<T, TKey> model;
    private readonly int pageSize;
    private readonly ScopedOperation<int, PagedItemsPage<T>> operation;
    private int offset;
    private bool hasMore = true;
    private int generation;
    private bool pending;

    public PagedItems(LifetimeScope lifetime, IUiDispatcher dispatcher,
        CollectionModel<T, TKey> model,
        Func<int, int, CancellationToken, Task<PagedItemsPage<T>>> fetch, int pageSize)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        this.pageSize = pageSize;
        offset = model.Count;
        operation = new ScopedOperation<int, PagedItemsPage<T>>(lifetime, dispatcher,
            (start, token) => new ValueTask<PagedItemsPage<T>>(fetch(start, this.pageSize, token)),
            Publish, OperationPolicy.LatestWins);
    }

    public CollectionModel<T, TKey> Model => model;
    public int Offset => offset;
    public bool HasMore => hasMore;

    /// <summary>Requests the next page. A concurrent request is rejected.</summary>
    public async Task<OperationDisposition> LoadMoreAsync(CancellationToken cancellationToken = default)
    {
        dispatcher.VerifyAccess();
        if (!hasMore) return OperationDisposition.Completed;
        if (pending) return OperationDisposition.Rejected;

        var requestGeneration = generation;
        pending = true;
        try { return await operation.RunAsync(offset, cancellationToken); }
        finally
        {
            if (requestGeneration == generation)
                pending = false;
        }
    }

    /// <summary>Cancels the current request and clears all loaded items.</summary>
    public void Reset()
    {
        dispatcher.VerifyAccess();
        model.SetItems(Array.Empty<T>());
        generation++;
        pending = false;
        operation.Cancel();
        offset = 0;
        hasMore = true;
    }

    private void Publish(PagedItemsPage<T> page)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(page.Items);
        if (page.Items.Count > pageSize)
            throw new InvalidOperationException("A fetched page cannot exceed the configured page size.");

        // Cancellation can race with completion; never append a result for a previous offset.
        if (model.Count != offset)
            throw new InvalidOperationException("The collection model changed while paging.");
        model.AppendItems(page.Items);
        offset = checked(offset + page.Items.Count);
        // An empty page cannot advance an offset-based source; stop rather than fetch repeatedly.
        hasMore = page.HasMore && page.Items.Count != 0;
    }
}
