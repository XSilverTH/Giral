using System.ComponentModel;

namespace Giral;

/// <summary>Provides collection-level metadata and actions to an item template.</summary>
public interface IItemsCollectionContext
{
    int Count { get; }
    void Refresh();
    void InvalidateFilter();
    void InvalidateSort();
}

/// <summary>Provides live position, selection, collection metadata, and per-item actions for a bound item view.</summary>
public sealed class ItemContext : INotifyPropertyChanged, IDisposable
{
    private static readonly PropertyChangedEventArgs PositionChangedArgs = new(nameof(Position));
    private static readonly PropertyChangedEventArgs IndexChangedArgs = new(nameof(Index));
    private static readonly PropertyChangedEventArgs DisplayIndexChangedArgs = new(nameof(DisplayIndex));
    private static readonly PropertyChangedEventArgs CountChangedArgs = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IsSelectedChangedArgs = new(nameof(IsSelected));
    private static readonly PropertyChangedEventArgs IsFirstChangedArgs = new(nameof(IsFirst));
    private static readonly PropertyChangedEventArgs IsLastChangedArgs = new(nameof(IsLast));
    private static readonly PropertyChangedEventArgs IsBoundChangedArgs = new(nameof(IsBound));

    private readonly IItemsCollectionContext? collection;
    private Dictionary<string, ActionScope>? actionScopes;
    private Gtk.Widget? rootWidget;
    private Gtk.Widget? dragHandle;
    private Action<Gtk.Widget?>? dragHandleChanged;
    private Action? clearDragFeedback;
    private LifetimeScope? bindLifetime;
    private IUiDispatcher? dispatcher;
    private uint position = Gtk.Constants.INVALID_LIST_POSITION;
    private int count;
    private bool isSelected;
    private bool disposed;

    internal ItemContext(IItemsCollectionContext? collection = null)
    {
        this.collection = collection;
        count = collection?.Count ?? 0;
    }

    public uint Position => position;

    public int Index => position == Gtk.Constants.INVALID_LIST_POSITION ? -1 : checked((int)position);

    public int DisplayIndex => position == Gtk.Constants.INVALID_LIST_POSITION ? 0 : checked((int)position + 1);

    public int Count => count;

    public bool IsSelected => isSelected;

    public bool IsFirst => position == 0 && count > 0;

    public bool IsLast => position != Gtk.Constants.INVALID_LIST_POSITION && count > 0 && position == (uint)(count - 1);

    public bool IsBound => position != Gtk.Constants.INVALID_LIST_POSITION && bindLifetime is not null;

    public IItemsCollectionContext? Collection => collection;

    /// <summary>Optional drag-handle widget registered by the item view for drag-and-drop reordering.</summary>
    public Gtk.Widget? DragHandle => dragHandle;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Registers a specific child widget (for example, a grip icon) as the drag handle for collection reordering.
    /// When set, drag gestures start exclusively from this widget instead of the entire row.
    /// </summary>
    public void SetDragHandle(Gtk.Widget? handle)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (ReferenceEquals(dragHandle, handle))
            return;
        dragHandle = handle;
        dragHandleChanged?.Invoke(handle);
    }

    internal void RegisterDragHooks(Action<Gtk.Widget?> onHandleChanged, Action onClearFeedback)
    {
        dragHandleChanged = onHandleChanged;
        clearDragFeedback = onClearFeedback;
    }

    /// <summary>Gets or creates a per-bind <see cref="ActionScope"/> attached to the item root widget.</summary>
    public ActionScope Actions(string prefix = "item") =>
        Actions(prefix, registry: null, ownerType: null);

    internal ActionScope Actions(string prefix, CommandRegistry? registry, Type? ownerType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ObjectDisposedException.ThrowIf(disposed, this);
        if (rootWidget is null || bindLifetime is null || dispatcher is null)
            throw new InvalidOperationException("Per-item actions are only available while an item is bound.");

        dispatcher.VerifyAccess();
        actionScopes ??= new Dictionary<string, ActionScope>(StringComparer.Ordinal);
        if (actionScopes.TryGetValue(prefix, out var existing))
            return existing;

        var scope = ActionScope.ForWidget(rootWidget, prefix, bindLifetime, dispatcher, registry, ownerType);
        actionScopes.Add(prefix, scope);
        return scope;
    }

    internal void BeginBind(Gtk.Widget root, LifetimeScope lifetime, IUiDispatcher uiDispatcher, uint itemPosition, int itemCount, bool selected)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        rootWidget = root ?? throw new ArgumentNullException(nameof(root));
        bindLifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        dispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        actionScopes?.Clear();
        UpdateState(itemPosition, itemCount, selected, notify: true);
    }

    internal void UpdateState(uint itemPosition, int itemCount, bool selected, bool notify = true)
    {
        if (disposed)
            return;

        var oldPosition = position;
        var oldCount = count;
        var oldSelected = isSelected;
        var oldFirst = IsFirst;
        var oldLast = IsLast;
        var oldBound = IsBound;

        position = itemPosition;
        count = Math.Max(0, itemCount);
        isSelected = selected;

        if (!notify || PropertyChanged is null)
            return;

        if (oldPosition != position)
        {
            Notify(PositionChangedArgs);
            Notify(IndexChangedArgs);
            Notify(DisplayIndexChangedArgs);
        }
        if (oldCount != count)
            Notify(CountChangedArgs);
        if (oldSelected != isSelected)
            Notify(IsSelectedChangedArgs);
        if (oldFirst != IsFirst)
            Notify(IsFirstChangedArgs);
        if (oldLast != IsLast)
            Notify(IsLastChangedArgs);
        if (oldBound != IsBound)
            Notify(IsBoundChangedArgs);
    }

    internal void UpdateCount(int itemCount) => UpdateState(position, itemCount, isSelected, notify: true);

    internal void UpdatePosition(uint itemPosition) => UpdateState(itemPosition, count, isSelected, notify: true);

    internal void UpdateSelected(bool selected) => UpdateState(position, count, selected, notify: true);

    internal void EndBind()
    {
        clearDragFeedback?.Invoke();
        actionScopes?.Clear();
        bindLifetime = null;
        rootWidget = null;
        dispatcher = null;
        UpdateState(Gtk.Constants.INVALID_LIST_POSITION, count, false, notify: true);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        clearDragFeedback?.Invoke();
        clearDragFeedback = null;
        dragHandleChanged = null;
        dragHandle = null;
        actionScopes?.Clear();
        actionScopes = null;
        bindLifetime = null;
        rootWidget = null;
        dispatcher = null;
        PropertyChanged = null;
    }

    private void Notify(PropertyChangedEventArgs args) => PropertyChanged?.Invoke(this, args);
}
