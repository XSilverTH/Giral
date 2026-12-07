using System.ComponentModel;

namespace Giral;

/// <summary>A detached result from one page request.</summary>
public sealed record PagedItemsPage<T>(IReadOnlyList<T> Items, bool HasMore);

/// <summary>
/// Loads pages into a collection model using an exclusive scoped operation. The model must
/// initially be empty or contain the starting prefix represented by its count; while paging,
/// callers must not mutate it.
/// </summary>
public sealed class PagedItems<T, TKey> : INotifyPropertyChanged where T : class where TKey : notnull
{
    private static readonly PropertyChangedEventArgs IsLoadingChangedArgs = new(nameof(IsLoading));
    private static readonly PropertyChangedEventArgs CanLoadMoreChangedArgs = new(nameof(CanLoadMore));
    private static readonly PropertyChangedEventArgs HasMoreChangedArgs = new(nameof(HasMore));
    private static readonly PropertyChangedEventArgs OffsetChangedArgs = new(nameof(Offset));
    private static readonly PropertyChangedEventArgs ErrorChangedArgs = new(nameof(Error));
    private static readonly PropertyChangedEventArgs ErrorMessageChangedArgs = new(nameof(ErrorMessage));
    private static readonly PropertyChangedEventArgs HasErrorChangedArgs = new(nameof(HasError));
    private static readonly PropertyChangedEventArgs StateChangedArgs = new(nameof(State));

    private readonly LifetimeScope lifetime;
    private readonly IUiDispatcher dispatcher;
    private readonly CollectionModel<T, TKey> model;
    private readonly int pageSize;
    private readonly ScopedOperation<int, PagedItemsPage<T>> operation;
    private int offset;
    private bool hasMore = true;

    public PagedItems(
        ViewContext context,
        CollectionModel<T, TKey> model,
        Func<int, int, CancellationToken, Task<PagedItemsPage<T>>> fetch,
        int pageSize)
        : this(
            (context ?? throw new ArgumentNullException(nameof(context))).Lifetime,
            context.Dispatcher,
            model,
            fetch,
            pageSize)
    {
    }

    public PagedItems(LifetimeScope lifetime, IUiDispatcher dispatcher,
        CollectionModel<T, TKey> model,
        Func<int, int, CancellationToken, Task<PagedItemsPage<T>>> fetch, int pageSize)
    {
        this.lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        this.pageSize = pageSize;
        offset = model.Count;
        operation = new ScopedOperation<int, PagedItemsPage<T>>(
            lifetime,
            dispatcher,
            (start, token) => new ValueTask<PagedItemsPage<T>>(fetch(start, this.pageSize, token)),
            Publish,
            OperationPolicy.Exclusive,
            releaseUndelivered: null,
            ErrorSubsystem.Collection);
        operation.PropertyChanged += OnOperationPropertyChanged;
    }

    public CollectionModel<T, TKey> Model => model;
    public int Offset => offset;
    public bool HasMore => hasMore;
    public bool IsLoading => operation.IsRunning;
    public bool CanLoadMore => hasMore && !operation.IsRunning;
    public Exception? Error => operation.Error;
    public string? ErrorMessage => operation.ErrorMessage;
    public bool HasError => operation.HasError;
    public AsyncOperationSnapshot State => operation.Snapshot;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Requests the next page. A concurrent request is rejected.</summary>
    public Task<OperationDisposition> LoadMoreAsync(CancellationToken cancellationToken = default)
    {
        dispatcher.VerifyAccess();
        if (!hasMore) return Task.FromResult(OperationDisposition.Completed);
        return operation.RunAsync(offset, cancellationToken);
    }

    /// <summary>Requests the next page without awaiting; unhandled errors are passed to <paramref name="onError"/> or reported.</summary>
    public void TriggerLoadMore(Action<Exception>? onError = null, CancellationToken cancellationToken = default)
    {
        dispatcher.VerifyAccess();
        if (!hasMore) return;
        var task = operation.RunAsync(offset, cancellationToken);
        if (!task.IsCompletedSuccessfully)
            _ = ObserveLoadMoreAsync(task, onError);
    }

    /// <summary>Cancels the current request and clears all loaded items.</summary>
    public void Reset()
    {
        dispatcher.VerifyAccess();
        var prevOffset = offset;
        var prevHasMore = hasMore;
        model.SetItems(Array.Empty<T>());
        offset = 0;
        hasMore = true;
        operation.Reset();
        if (prevOffset != 0)
            NotifyProperty(OffsetChangedArgs);
        if (!prevHasMore)
            NotifyProperty(HasMoreChangedArgs);
        NotifyProperty(CanLoadMoreChangedArgs);
    }

    private async Task ObserveLoadMoreAsync(Task<OperationDisposition> task, Action<Exception>? onError)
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
                catch (Exception handlerError) { lifetime.Report(handlerError, ErrorSubsystem.Collection, "LoadMoreError"); }
            }
            else
            {
                lifetime.Report(ex, ErrorSubsystem.Collection, "LoadMore");
            }
        }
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

        var prevOffset = offset;
        var prevHasMore = hasMore;
        model.AppendItems(page.Items);
        offset = checked(offset + page.Items.Count);
        // An empty page cannot advance an offset-based source; stop rather than fetch repeatedly.
        hasMore = page.HasMore && page.Items.Count != 0;

        if (offset != prevOffset)
            NotifyProperty(OffsetChangedArgs);
        if (hasMore != prevHasMore)
        {
            NotifyProperty(HasMoreChangedArgs);
            NotifyProperty(CanLoadMoreChangedArgs);
        }
    }

    private void OnOperationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ScopedOperation<int, PagedItemsPage<T>>.IsRunning):
                NotifyProperty(IsLoadingChangedArgs);
                NotifyProperty(CanLoadMoreChangedArgs);
                break;
            case nameof(ScopedOperation<int, PagedItemsPage<T>>.Error):
                NotifyProperty(ErrorChangedArgs);
                break;
            case nameof(ScopedOperation<int, PagedItemsPage<T>>.ErrorMessage):
                NotifyProperty(ErrorMessageChangedArgs);
                break;
            case nameof(ScopedOperation<int, PagedItemsPage<T>>.HasError):
                NotifyProperty(HasErrorChangedArgs);
                break;
            case nameof(ScopedOperation<int, PagedItemsPage<T>>.Snapshot):
                NotifyProperty(StateChangedArgs);
                break;
        }
    }

    private void NotifyProperty(PropertyChangedEventArgs args) =>
        PropertyChanged?.Invoke(this, args);
}
