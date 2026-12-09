using System.ComponentModel;

namespace Giral;

/// <summary>Observable incremental-loading controller exposed by <see cref="ItemsBinding{T}"/>.</summary>
public sealed class IncrementalCollectionState : INotifyPropertyChanged
{
    private readonly Func<CancellationToken, Task<OperationDisposition>> loadMore;
    private readonly Action<Action<Exception>?, CancellationToken> triggerLoadMore;
    private readonly Func<CancellationToken, Task<OperationDisposition>> refreshAsync;
    private readonly Action reset;
    private readonly Func<int> getOffset;
    private readonly Func<int> getPageCount;
    private readonly Func<object?> getCursor;
    private readonly Func<bool> getHasMore;
    private readonly Func<bool> getIsLoading;
    private readonly Func<bool> getCanLoadMore;
    private readonly Func<Exception?> getError;
    private readonly Func<string?> getErrorMessage;
    private readonly Func<bool> getHasError;
    private readonly Func<AsyncOperationSnapshot> getState;

    internal IncrementalCollectionState(
        INotifyPropertyChanged source,
        Func<CancellationToken, Task<OperationDisposition>> loadMore,
        Action<Action<Exception>?, CancellationToken> triggerLoadMore,
        Action reset,
        Func<int> getOffset,
        Func<bool> getHasMore,
        Func<bool> getIsLoading,
        Func<bool> getCanLoadMore,
        Func<Exception?> getError,
        Func<string?> getErrorMessage,
        Func<bool> getHasError,
        Func<AsyncOperationSnapshot> getState,
        Func<CancellationToken, Task<OperationDisposition>>? refreshAsync = null,
        Func<int>? getPageCount = null,
        Func<object?>? getCursor = null)
    {
        this.loadMore = loadMore;
        this.triggerLoadMore = triggerLoadMore;
        this.refreshAsync = refreshAsync ?? (ct =>
        {
            reset();
            return loadMore(ct);
        });
        this.reset = reset;
        this.getOffset = getOffset;
        this.getPageCount = getPageCount ?? (static () => 0);
        this.getCursor = getCursor ?? (static () => null);
        this.getHasMore = getHasMore;
        this.getIsLoading = getIsLoading;
        this.getCanLoadMore = getCanLoadMore;
        this.getError = getError;
        this.getErrorMessage = getErrorMessage;
        this.getHasError = getHasError;
        this.getState = getState;
        source.PropertyChanged += (_, e) => PropertyChanged?.Invoke(this, e);
    }

    public int Offset => getOffset();
    public int PageCount => getPageCount();
    public object? Cursor => getCursor();
    public bool HasMore => getHasMore();
    public bool IsLoading => getIsLoading();
    public bool CanLoadMore => getCanLoadMore();
    public Exception? Error => getError();
    public string? ErrorMessage => getErrorMessage();
    public bool HasError => getHasError();
    public AsyncOperationSnapshot State => getState();

    public event PropertyChangedEventHandler? PropertyChanged;

    public Task<OperationDisposition> LoadMoreAsync(CancellationToken cancellationToken = default) =>
        loadMore(cancellationToken);

    public void TriggerLoadMore(Action<Exception>? onError = null, CancellationToken cancellationToken = default) =>
        triggerLoadMore(onError, cancellationToken);

    public Task<OperationDisposition> RefreshAsync(CancellationToken cancellationToken = default) =>
        refreshAsync(cancellationToken);

    public void Reset() => reset();
}
