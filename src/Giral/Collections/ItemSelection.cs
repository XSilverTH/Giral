namespace Giral;

/// <summary>Specifies how items can be selected in a collection view.</summary>
public enum ItemSelectionMode
{
    None,
    Single,
    Multiple
}

/// <summary>A typed selection over a native list model.</summary>
public sealed class ItemSelection<T> : IDisposable where T : class
{
    private Gio.ListModel? model;
    private readonly LifetimeScope owner;
    private readonly IDisposable release;
    private readonly SelectionRelay relay;
    private bool disposed;

    public ItemSelection(Gio.ListModel model, LifetimeScope owner)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(owner);
        owner.VerifyAccess();
        if (!owner.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
        this.owner = owner;
        this.model = model;
        Native = Gtk.SingleSelection.New(model);
        Native.SetCanUnselect(true);
        Native.SetAutoselect(false);
        relay = new SelectionRelay(this);
        Native.OnSelectionChanged += relay.OnSelectionChanged;
        relay.TrackSelectedRow(Native.GetSelectedItem() as CollectionRow);
        release = owner.OnRetire(Dispose);
    }

    public Gtk.SingleSelection Native { get; }

    public T? SelectedItem
    {
        get
        {
            ThrowIfDisposed();
            var item = Native.GetSelectedItem();
            return item is CollectionRow row && row.Item is T value ? value : null;
        }
        set
        {
            ThrowIfDisposed();
            owner.VerifyAccess();
            if (value is null)
            {
                Native.SetSelected(Gtk.Constants.INVALID_LIST_POSITION);
                return;
            }

            var model = this.model!;
            uint current = Native.GetSelected();
            if (current != Gtk.Constants.INVALID_LIST_POSITION && current < model.GetNItems() &&
                Native.GetSelectedItem() is CollectionRow selected && ReferenceEquals(selected.Item, value))
                return;

            uint count = model.GetNItems();
            for (uint i = 0; i < count; i++)
            {
                if (model.GetObject(i) is CollectionRow row && ReferenceEquals(row.Item, value))
                {
                    Native.SetSelected(i);
                    return;
                }
            }
            var equality = EqualityComparer<T>.Default;
            for (uint i = 0; i < count; i++)
            {
                if (model.GetObject(i) is CollectionRow row && row.Item is T candidate && equality.Equals(candidate, value))
                {
                    Native.SetSelected(i);
                    return;
                }
            }
            Native.SetSelected(Gtk.Constants.INVALID_LIST_POSITION);
        }
    }

    public uint Position
    {
        get
        {
            ThrowIfDisposed();
            return Native.GetSelected();
        }
    }

    public event Action? Changed;

    public BindingEndpoint<T?> Endpoint => new(
        () => SelectedItem,
        value => SelectedItem = value,
        callback =>
        {
            Changed += callback;
            return new Subscription(() => Changed -= callback);
        });

    private void NativeSelectionChanged(Gtk.SelectionModel sender, Gtk.SelectionModel.SelectionChangedSignalArgs args)
    {
        if (disposed) return;
        try
        {
            relay.TrackSelectedRow(Native.GetSelectedItem() as CollectionRow);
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
        if (disposed) throw new ObjectDisposedException(nameof(ItemSelection<T>));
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

    private sealed class SelectionRelay(ItemSelection<T> selection)
    {
        private ItemSelection<T>? selection = selection;
        private CollectionRow? selectedRow;

        public void OnSelectionChanged(Gtk.SelectionModel sender, Gtk.SelectionModel.SelectionChangedSignalArgs args)
            => selection?.NativeSelectionChanged(sender, args);

        public void TrackSelectedRow(CollectionRow? row)
        {
            if (ReferenceEquals(selectedRow, row)) return;
            if (selectedRow is not null) selectedRow.Changed -= OnSelectedRowChanged;
            selectedRow = row;
            if (selectedRow is not null) selectedRow.Changed += OnSelectedRowChanged;
        }

        private void OnSelectedRowChanged() => selection?.SelectedRowChanged();

        public void Clear()
        {
            TrackSelectedRow(null);
            selection = null;
        }
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private Action? dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref dispose, null)?.Invoke();
    }
}
