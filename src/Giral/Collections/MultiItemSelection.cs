namespace Giral;

/// <summary>A typed multiple selection over a native list model.</summary>
public sealed class MultiItemSelection<T> : IDisposable where T : class
{
    private Gio.ListModel? model;
    private readonly LifetimeScope owner;
    private readonly IDisposable release;
    private readonly SelectionRelay relay;
    private bool disposed;

    public MultiItemSelection(Gio.ListModel model, LifetimeScope owner)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(owner);
        owner.VerifyAccess();
        if (!owner.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
        this.owner = owner;
        this.model = model;
        Native = Gtk.MultiSelection.New(model);
        relay = new SelectionRelay(this);
        Native.OnSelectionChanged += relay.OnSelectionChanged;
        relay.TrackSelectedRows(GetSelectedRows());
        release = owner.OnRetire(Dispose);
    }

    public Gtk.MultiSelection Native { get; }

    public int Count
    {
        get
        {
            ThrowIfDisposed();
            using var bitset = Native.GetSelection();
            return checked((int)bitset.GetSize());
        }
    }

    public IReadOnlyList<uint> Positions
    {
        get
        {
            ThrowIfDisposed();
            using var bitset = Native.GetSelection();
            var size = checked((uint)bitset.GetSize());
            if (size == 0)
                return [];
            var result = new uint[size];
            for (uint i = 0; i < size; i++)
                result[i] = bitset.GetNth(i);
            return result;
        }
    }

    public IReadOnlyList<T> SelectedItems
    {
        get
        {
            ThrowIfDisposed();
            var currentModel = model!;
            using var bitset = Native.GetSelection();
            var size = checked((uint)bitset.GetSize());
            if (size == 0)
                return [];
            var result = new List<T>((int)size);
            for (uint i = 0; i < size; i++)
            {
                var pos = bitset.GetNth(i);
                if (currentModel.GetObject(pos) is CollectionRow row && row.Item is T item)
                    result.Add(item);
            }
            return result;
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            SelectItems(value);
        }
    }

    public event Action? Changed;

    public BindingEndpoint<IReadOnlyList<T>> Endpoint => new(
        () => SelectedItems,
        value => SelectedItems = value ?? [],
        callback =>
        {
            Changed += callback;
            return new Subscription(() => Changed -= callback);
        });

    public bool IsSelectedAt(uint position)
    {
        ThrowIfDisposed();
        return Native.IsSelected(position);
    }

    public bool IsSelected(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ThrowIfDisposed();
        var currentModel = model!;
        using var bitset = Native.GetSelection();
        var size = checked((uint)bitset.GetSize());
        for (uint i = 0; i < size; i++)
        {
            var pos = bitset.GetNth(i);
            if (currentModel.GetObject(pos) is CollectionRow row && ReferenceEquals(row.Item, item))
                return true;
        }
        var equality = EqualityComparer<T>.Default;
        for (uint i = 0; i < size; i++)
        {
            var pos = bitset.GetNth(i);
            if (currentModel.GetObject(pos) is CollectionRow row && row.Item is T candidate && equality.Equals(candidate, item))
                return true;
        }
        return false;
    }

    public void Select(T item, bool unselectOthers = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        ThrowIfDisposed();
        owner.VerifyAccess();
        var pos = FindPosition(item);
        if (pos != Gtk.Constants.INVALID_LIST_POSITION)
            Native.SelectItem(pos, unselectOthers);
        else if (unselectOthers)
            Native.UnselectAll();
    }

    public void SelectRange(uint position, uint count, bool unselectOthers = false)
    {
        ThrowIfDisposed();
        owner.VerifyAccess();
        Native.SelectRange(position, count, unselectOthers);
    }

    public void SelectItems(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        ThrowIfDisposed();
        owner.VerifyAccess();

        var currentModel = model!;
        var total = currentModel.GetNItems();
        if (total == 0)
        {
            Native.UnselectAll();
            return;
        }

        var targets = items as IReadOnlyCollection<T> ?? items.ToArray();
        if (targets.Count == 0)
        {
            Native.UnselectAll();
            return;
        }

        using var selected = Gtk.Bitset.NewEmpty();
        using var mask = Gtk.Bitset.NewRange(0, total);
        var equality = EqualityComparer<T>.Default;

        // Match by reference identity first, then fall back to value equality while keeping occurrences distinct.
        var matchedPositions = new HashSet<uint>();
        foreach (var target in targets)
        {
            if (target is null)
                continue;

            var matched = false;
            for (uint i = 0; i < total; i++)
            {
                if (matchedPositions.Contains(i))
                    continue;
                if (currentModel.GetObject(i) is CollectionRow row && ReferenceEquals(row.Item, target))
                {
                    selected.Add(i);
                    matchedPositions.Add(i);
                    matched = true;
                    break;
                }
            }
            if (matched)
                continue;

            for (uint i = 0; i < total; i++)
            {
                if (matchedPositions.Contains(i))
                    continue;
                if (currentModel.GetObject(i) is CollectionRow row && row.Item is T candidate && equality.Equals(candidate, target))
                {
                    selected.Add(i);
                    matchedPositions.Add(i);
                    break;
                }
            }
        }

        Native.SetSelection(selected, mask);
    }

    public void Unselect(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ThrowIfDisposed();
        owner.VerifyAccess();
        var pos = FindPosition(item);
        if (pos != Gtk.Constants.INVALID_LIST_POSITION)
            Native.UnselectItem(pos);
    }

    public void SelectAll()
    {
        ThrowIfDisposed();
        owner.VerifyAccess();
        Native.SelectAll();
    }

    public void UnselectAll()
    {
        ThrowIfDisposed();
        owner.VerifyAccess();
        Native.UnselectAll();
    }

    private uint FindPosition(T item)
    {
        var currentModel = model!;
        var count = currentModel.GetNItems();
        for (uint i = 0; i < count; i++)
        {
            if (currentModel.GetObject(i) is CollectionRow row && ReferenceEquals(row.Item, item))
                return i;
        }
        var equality = EqualityComparer<T>.Default;
        for (uint i = 0; i < count; i++)
        {
            if (currentModel.GetObject(i) is CollectionRow row && row.Item is T candidate && equality.Equals(candidate, item))
                return i;
        }
        return Gtk.Constants.INVALID_LIST_POSITION;
    }

    private List<CollectionRow> GetSelectedRows()
    {
        var currentModel = model;
        if (currentModel is null)
            return [];
        using var bitset = Native.GetSelection();
        var size = checked((uint)bitset.GetSize());
        var rows = new List<CollectionRow>((int)size);
        for (uint i = 0; i < size; i++)
        {
            if (currentModel.GetObject(bitset.GetNth(i)) is CollectionRow row)
                rows.Add(row);
        }
        return rows;
    }

    private void NativeSelectionChanged(Gtk.SelectionModel sender, Gtk.SelectionModel.SelectionChangedSignalArgs args)
    {
        if (disposed) return;
        try
        {
            relay.TrackSelectedRows(GetSelectedRows());
            RaiseChanged();
        }
        catch (Exception error)
        {
            owner.Report(error, ErrorSubsystem.Collection, "SelectionChanged");
        }
    }

    private void SelectedRowChanged()
    {
        if (!disposed) RaiseChanged();
    }

    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers is null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception error) { owner.Report(error, ErrorSubsystem.Collection, "SelectionChanged"); }
        }
    }

    private void ThrowIfDisposed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(MultiItemSelection<T>));
    }

    public void Dispose()
    {
        if (disposed) return;
        owner.VerifyAccess();
        disposed = true;
        model = null;
        List<Exception>? errors = null;
        try { Native.OnSelectionChanged -= relay.OnSelectionChanged; }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        try { relay.Clear(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        Changed = null;
        try { Native.SetModel(null); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        try { release.Dispose(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private sealed class SelectionRelay(MultiItemSelection<T> selection)
    {
        private MultiItemSelection<T>? selection = selection;
        private readonly List<CollectionRow> selectedRows = new();

        public void OnSelectionChanged(Gtk.SelectionModel sender, Gtk.SelectionModel.SelectionChangedSignalArgs args)
            => selection?.NativeSelectionChanged(sender, args);

        public void TrackSelectedRows(List<CollectionRow> nextRows)
        {
            foreach (var oldRow in selectedRows)
                oldRow.Changed -= OnSelectedRowChanged;
            selectedRows.Clear();
            selectedRows.AddRange(nextRows);
            foreach (var row in selectedRows)
                row.Changed += OnSelectedRowChanged;
        }

        private void OnSelectedRowChanged() => selection?.SelectedRowChanged();

        public void Clear()
        {
            foreach (var row in selectedRows)
                row.Changed -= OnSelectedRowChanged;
            selectedRows.Clear();
            selection = null;
        }
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private Action? dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref dispose, null)?.Invoke();
    }
}
