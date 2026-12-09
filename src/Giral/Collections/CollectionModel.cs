using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace Giral;

internal interface ICollectionModel<T> : IDisposable where T : class
{
    Gio.ListStore Store { get; }
    int Count { get; }
    int MutationVersion { get; }
    T this[int index] { get; }
    bool IsObservingSource { get; }
    void SetItems(IEnumerable<T> items);
    void AppendItems(IReadOnlyList<T> items);
    void AppendOrUpdateByKey(IReadOnlyList<T> items);
    void Observe(IEnumerable<T> items, INotifyCollectionChanged changes);
    void Move(int oldIndex, int newIndex);
    int IndexOf(T item);
    int IndexOfRow(CollectionRow row);
    object GetKeyObject(T item);
    int IndexOfKeyObject(object key);
    event Action? RowsUpdatedInPlace;
    event Action? BeforeSplice;
    event Action? AfterSplice;
}

/// <summary>A GTK-thread-owned keyed occurrence sequence exposed as a native list store.</summary>
public sealed class CollectionModel<T, TKey> : ICollectionModel<T>
    where T : class
    where TKey : notnull
{
    private readonly LifetimeScope lifetime;
    private readonly Func<T, TKey> keySelector;
    private readonly IEqualityComparer<TKey> comparer;
    private readonly List<CollectionRow> rows = new();
    private readonly List<TKey> keys = new();
    private IEnumerable<T>? observedItems;
    private INotifyCollectionChanged? observedChanges;
    private IDisposable? retireRelease;
    private IDisposable? release;
    private int mutationVersion;
    private bool splicing;
    private bool disposed;

    public CollectionModel(LifetimeScope lifetime, Func<T, TKey> key,
        IEqualityComparer<TKey>? comparer = null)
    {
        this.lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        keySelector = key ?? throw new ArgumentNullException(nameof(key));
        this.comparer = comparer ?? EqualityComparer<TKey>.Default;
        lifetime.VerifyAccess();
        CollectionRow.GetGType();
        Store = Gio.ListStore.New<CollectionRow>();
        retireRelease = lifetime.OnRetire(DetachSource);
        release = lifetime.OnRelease(Dispose);
    }

    public Gio.ListStore Store { get; }

    internal bool IsObservingSource => observedChanges is not null;
    internal int MutationVersion => mutationVersion;

    bool ICollectionModel<T>.IsObservingSource => IsObservingSource;
    int ICollectionModel<T>.MutationVersion => mutationVersion;

    internal event Action? RowsUpdatedInPlace;
    internal event Action? BeforeSplice;
    internal event Action? AfterSplice;

    event Action? ICollectionModel<T>.RowsUpdatedInPlace
    {
        add => RowsUpdatedInPlace += value;
        remove => RowsUpdatedInPlace -= value;
    }

    event Action? ICollectionModel<T>.BeforeSplice
    {
        add => BeforeSplice += value;
        remove => BeforeSplice -= value;
    }

    event Action? ICollectionModel<T>.AfterSplice
    {
        add => AfterSplice += value;
        remove => AfterSplice -= value;
    }

    public int Count
    {
        get
        {
            VerifyAccess();
            return rows.Count;
        }
    }

    public T this[int index]
    {
        get
        {
            VerifyAccess();
            return (T)rows[index].Item;
        }
    }

    public void SetItems(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        VerifyCanMutate();
        mutationVersion++;
        var snapshot = items as T[] ?? items.ToArray();
        DetachSource();
        Reconcile(snapshot);
    }

    public void AppendItems(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        VerifyCanMutate();
        var snapshot = items as T[] ?? items.ToArray();
        if (snapshot.Length == 0)
            return;
        mutationVersion++;
        var newKeys = new TKey[snapshot.Length];
        for (int i = 0; i < snapshot.Length; i++)
            newKeys[i] = keySelector(snapshot[i] ?? throw new ArgumentException(
                "Collection items cannot be null.", nameof(items)));
        var newRows = new CollectionRow[snapshot.Length];
        for (int i = 0; i < snapshot.Length; i++)
            newRows[i] = CollectionRow.Create(snapshot[i]);
        int index = rows.Count;
        rows.AddRange(newRows);
        keys.AddRange(newKeys);
        Splice((uint)index, 0, newRows, (uint)newRows.Length);
    }

    public void AppendOrUpdateByKey(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        VerifyCanMutate();
        if (items.Count == 0)
            return;
        mutationVersion++;

        var existingByKey = new Dictionary<TKey, int>(rows.Count, comparer);
        for (int i = 0; i < keys.Count; i++)
            existingByKey.TryAdd(keys[i], i);

        var toAppendItems = new List<T>();
        var toAppendKeys = new List<TKey>();
        var updatedRows = new List<CollectionRow>();

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i] ?? throw new ArgumentException("Collection items cannot be null.", nameof(items));
            var key = keySelector(item);
            if (existingByKey.TryGetValue(key, out var existingIndex))
            {
                var row = rows[existingIndex];
                if (!ReferenceEquals(row.Item, item))
                {
                    row.SetItem(item);
                    updatedRows.Add(row);
                }
            }
            else
            {
                existingByKey[key] = rows.Count + toAppendItems.Count;
                toAppendItems.Add(item);
                toAppendKeys.Add(key);
            }
        }

        if (toAppendItems.Count > 0)
        {
            var newRows = new CollectionRow[toAppendItems.Count];
            for (int i = 0; i < toAppendItems.Count; i++)
                newRows[i] = CollectionRow.Create(toAppendItems[i]);
            int index = rows.Count;
            rows.AddRange(newRows);
            keys.AddRange(toAppendKeys);
            Splice((uint)index, 0, newRows, (uint)newRows.Length);
        }

        if (updatedRows.Count > 0)
        {
            foreach (var row in updatedRows)
                row.NotifyChanged();
            RowsUpdatedInPlace?.Invoke();
        }
    }

    public void Observe(IReadOnlyList<T> items, INotifyCollectionChanged changes)
    {
        Observe((IEnumerable<T>)items, changes);
    }

    public void Observe(IEnumerable<T> items, INotifyCollectionChanged changes)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(changes);
        VerifyCanMutate();
        if (ReferenceEquals(observedChanges, changes) && ReferenceEquals(observedItems, items))
            return;
        DetachSource();
        mutationVersion++;
        Reconcile(items);
        SubscribeSource(changes);
        observedItems = items;
        observedChanges = changes;
    }

    public void Observe(ObservableCollection<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Observe((IEnumerable<T>)items, items);
    }

    public void Move(int oldIndex, int newIndex)
    {
        VerifyCanMutate();
        if ((uint)oldIndex >= (uint)rows.Count)
            throw new ArgumentOutOfRangeException(nameof(oldIndex));
        if ((uint)newIndex >= (uint)rows.Count)
            throw new ArgumentOutOfRangeException(nameof(newIndex));
        if (oldIndex == newIndex)
            return;

        if (observedItems is ObservableCollection<T> observable)
        {
            observable.Move(oldIndex, newIndex);
            return;
        }

        Move(oldIndex, newIndex, 1);
    }

    public int IndexOf(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        VerifyAccess();
        for (var i = 0; i < rows.Count; i++)
        {
            if (ReferenceEquals(rows[i].Item, item))
                return i;
        }
        var equality = EqualityComparer<T>.Default;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Item is T candidate && equality.Equals(candidate, item))
                return i;
        }
        return -1;
    }

    public int IndexOfKey(TKey key)
    {
        VerifyAccess();
        for (var i = 0; i < keys.Count; i++)
        {
            if (comparer.Equals(keys[i], key))
                return i;
        }
        return -1;
    }

    int ICollectionModel<T>.IndexOfRow(CollectionRow row)
    {
        VerifyAccess();
        for (var i = 0; i < rows.Count; i++)
        {
            if (ReferenceEquals(rows[i], row))
                return i;
        }
        return -1;
    }

    object ICollectionModel<T>.GetKeyObject(T item) => keySelector(item);

    int ICollectionModel<T>.IndexOfKeyObject(object key) => key is TKey typed ? IndexOfKey(typed) : -1;

    private void SubscribeSource(INotifyCollectionChanged changes) =>
        changes.CollectionChanged += OnCollectionChanged;

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (disposed || !ReferenceEquals(sender, observedChanges))
            return;
        VerifyCanMutate();

        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Add:
                if (args.NewStartingIndex >= 0 && args.NewItems is { Count: > 0 } added)
                    Insert(args.NewStartingIndex, added);
                else
                    Reconcile(observedItems!);
                break;
            case NotifyCollectionChangedAction.Remove:
                if (args.OldStartingIndex >= 0 && args.OldItems is { Count: > 0 } removed)
                    Remove(args.OldStartingIndex, removed.Count);
                else
                    Reconcile(observedItems!);
                break;
            case NotifyCollectionChangedAction.Replace:
                if (args.NewStartingIndex >= 0 && args.NewItems is { Count: > 0 } newItems &&
                    args.OldItems is { Count: > 0 } oldItems && newItems.Count == oldItems.Count)
                    Replace(args.NewStartingIndex, newItems);
                else
                    Reconcile(observedItems!);
                break;
            case NotifyCollectionChangedAction.Move:
                if (args.OldStartingIndex >= 0 && args.NewStartingIndex >= 0 && args.OldItems is { Count: > 0 } moved)
                    Move(args.OldStartingIndex, args.NewStartingIndex, moved.Count);
                else
                    Reconcile(observedItems!);
                break;
            case NotifyCollectionChangedAction.Reset:
                Reconcile(observedItems!);
                break;
        }
    }


    private void Insert(int index, System.Collections.IList added)
    {
        var newKeys = new TKey[added.Count];
        for (int i = 0; i < added.Count; i++)
            newKeys[i] = keySelector((T)added[i]!);
        var newRows = new CollectionRow[added.Count];
        for (int i = 0; i < added.Count; i++)
            newRows[i] = CollectionRow.Create((T)added[i]!);
        rows.InsertRange(index, newRows);
        keys.InsertRange(index, newKeys);
        Splice((uint)index, 0, newRows, (uint)newRows.Length);
    }

    private void Remove(int index, int count)
    {
        var removed = rows.GetRange(index, count);
        rows.RemoveRange(index, count);
        keys.RemoveRange(index, count);
        Splice((uint)index, (uint)count, [], 0);
        foreach (var row in removed)
            row.Clear();
    }

    private void Replace(int index, System.Collections.IList changedItems)
    {
        var newKeys = new TKey[changedItems.Count];
        for (int i = 0; i < changedItems.Count; i++)
            newKeys[i] = keySelector((T)changedItems[i]!);

        var replacements = new CollectionRow[changedItems.Count];
        var discarded = new List<CollectionRow>();
        var changed = new List<CollectionRow>();
        for (int i = 0; i < changedItems.Count; i++)
        {
            var item = (T)changedItems[i]!;
            var oldRow = rows[index + i];
            if (comparer.Equals(keys[index + i], newKeys[i]))
            {
                replacements[i] = oldRow;
                if (!ReferenceEquals(oldRow.Item, item))
                    changed.Add(oldRow);
            }
            else
            {
                replacements[i] = CollectionRow.Create(item);
                discarded.Add(oldRow);
            }
        }
        for (int i = 0; i < replacements.Length; i++)
        {
            if (ReferenceEquals(replacements[i], rows[index + i]) &&
                !ReferenceEquals(replacements[i].Item, changedItems[i]))
                replacements[i].SetItem(changedItems[i]!);
            rows[index + i] = replacements[i];
            keys[index + i] = newKeys[i];
        }
        Splice((uint)index, (uint)replacements.Length, replacements, (uint)replacements.Length);
        foreach (var row in discarded)
            row.Clear();
        foreach (var row in changed)
            row.NotifyChanged();
        if (changed.Count > 0)
            RowsUpdatedInPlace?.Invoke();
    }

    private void Move(int oldIndex, int newIndex, int count)
    {
        if (oldIndex == newIndex || count == 0)
            return;
        var movingRows = rows.GetRange(oldIndex, count);
        var movingKeys = keys.GetRange(oldIndex, count);
        rows.RemoveRange(oldIndex, count);
        keys.RemoveRange(oldIndex, count);
        rows.InsertRange(newIndex, movingRows);
        keys.InsertRange(newIndex, movingKeys);
        int start = Math.Min(oldIndex, newIndex);
        int length = Math.Abs(oldIndex - newIndex) + count;
        var span = rows.GetRange(start, length).ToArray();
        Splice((uint)start, (uint)length, span, (uint)span.Length);
    }

    private void Reconcile(IEnumerable<T> items)
    {
        var incoming = items as T[] ?? items.ToArray();
        var incomingKeys = new TKey[incoming.Length];
        for (int i = 0; i < incoming.Length; i++)
        {
            var item = incoming[i] ?? throw new ArgumentException(
                "Collection items cannot be null.", nameof(items));
            incomingKeys[i] = keySelector(item);
        }

        var available = new Dictionary<TKey, Queue<CollectionRow>>(comparer);
        for (int i = 0; i < rows.Count; i++)
        {
            if (!available.TryGetValue(keys[i], out var queue))
                available.Add(keys[i], queue = new Queue<CollectionRow>());
            queue.Enqueue(rows[i]);
        }

        var nextRows = new List<CollectionRow>(incoming.Length);
        var changed = new List<(CollectionRow Row, T Item)>();
        for (int i = 0; i < incoming.Length; i++)
        {
            var item = incoming[i];
            if (available.TryGetValue(incomingKeys[i], out var queue) && queue.Count != 0)
            {
                var row = queue.Dequeue();
                if (!ReferenceEquals(row.Item, item))
                    changed.Add((row, item));
                nextRows.Add(row);
            }
            else
            {
                nextRows.Add(CollectionRow.Create(item));
            }
        }

        int prefix = 0;
        while (prefix < rows.Count && prefix < nextRows.Count &&
               ReferenceEquals(rows[prefix], nextRows[prefix]))
            prefix++;
        int suffix = 0;
        while (suffix < rows.Count - prefix && suffix < nextRows.Count - prefix &&
               ReferenceEquals(rows[rows.Count - suffix - 1], nextRows[nextRows.Count - suffix - 1]))
            suffix++;

        int removedCount = rows.Count - prefix - suffix;
        int addedCount = nextRows.Count - prefix - suffix;
        var removedRows = new List<CollectionRow>();
        foreach (var queue in available.Values)
            while (queue.Count != 0)
                removedRows.Add(queue.Dequeue());

        foreach (var (row, item) in changed)
            row.SetItem(item);
        rows.Clear();
        rows.AddRange(nextRows);
        keys.Clear();
        keys.AddRange(incomingKeys);
        if (removedCount != 0 || addedCount != 0)
        {
            var additions = nextRows.GetRange(prefix, addedCount).ToArray();
            Splice((uint)prefix, (uint)removedCount, additions, (uint)additions.Length);
        }
        foreach (var row in removedRows)
            row.Clear();
        foreach (var (row, _) in changed)
            row.NotifyChanged();
        if (changed.Count > 0)
            RowsUpdatedInPlace?.Invoke();
    }

    private void Splice(uint position, uint removals, GObject.Object[] additions, uint additionCount)
    {
        if (splicing)
            throw new InvalidOperationException("Collection mutations cannot be nested during a store splice.");
        splicing = true;
        mutationVersion++;
        try
        {
            BeforeSplice?.Invoke();
            Store.Splice(position, removals, additions, additionCount);
            AfterSplice?.Invoke();
        }
        finally
        {
            splicing = false;
        }
    }

    private void VerifyCanMutate()
    {
        VerifyAccess();
        if (splicing)
            throw new InvalidOperationException("Collection mutations cannot be nested during a store splice.");
    }

    private void DetachSource()
    {
        if (observedChanges is not null)
            observedChanges.CollectionChanged -= OnCollectionChanged;
        observedChanges = null;
        observedItems = null;
    }

    private void VerifyAccess()
    {
        lifetime.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        lifetime.VerifyAccess();
        if (splicing)
            throw new InvalidOperationException("Collection cannot be disposed during a store splice.");
        disposed = true;
        List<Exception>? errors = null;
        try { DetachSource(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        try { retireRelease?.Dispose(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        retireRelease = null;
        try { release?.Dispose(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        release = null;
        int count = rows.Count;
        if (count != 0)
        {
            try { Splice(0, (uint)count, [], 0); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        foreach (var row in rows)
        {
            try { row.Clear(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        rows.Clear();
        keys.Clear();
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }
}
