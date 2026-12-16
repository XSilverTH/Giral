using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Giral;

/// <summary>
/// Manages a bound collection pipeline (model, filter, sort, selection, incremental loading,
/// reordering, scroll preservation, and template presentation) on a GTK or Adwaita surface.
/// </summary>
public sealed class ItemsBinding<T> : IDisposable, IItemsCollectionContext where T : class
{
    private readonly ViewContext context;
    private readonly ICollectionSurfaceAdapter<T> surface;
    private readonly ICollectionModel<T> collectionModel;
    private readonly bool ownsCollectionModel;
    private readonly List<IDisposable> subscriptions = [];
    private readonly List<Action> detachCallbacks = [];
    private readonly ScrollPreservation scrollPreservation;
    private readonly Action<int, int>? onReorder;
    private readonly bool allowReorder;
    private readonly ReorderOptions reorderOptions;
    private CollectionRow? activeDraggedRow;

    private Gio.ListModel presentedModel;
    private Gtk.FilterListModel? filterModel;
    private Gtk.SortListModel? sortModel;
    private Gtk.CustomFilter? customFilter;
    private Gtk.CustomSorter? customSorter;
    private ItemSelection<T>? singleSelection;
    private MultiItemSelection<T>? multiSelection;
    private Gtk.NoSelection? noSelection;
    private Gtk.SelectionModel? nativeSelection;
    private IncrementalCollectionState? incremental;
    private PagedRunner? pagedRunner;
    private Gtk.Adjustment? watchedVAdjustment;
    private int prefetchThreshold;

    private IDisposable? observableSelectedSync;
    private bool preservingSelection;
    private bool pendingScrollRestore;
    private CollectionScrollState? capturedScroll;
    private CollectionRow? preservedSingleRow;
    private List<CollectionRow>? preservedMultiRows;
    private bool disposed;

    internal ItemsBinding(
        ViewContext context,
        ICollectionSurfaceAdapter<T> surface,
        ItemsBindingConfiguration<T> config)
    {
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        this.surface = surface ?? throw new ArgumentNullException(nameof(surface));
        ArgumentNullException.ThrowIfNull(config);

        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);

        scrollPreservation = config.ScrollPreservation;
        onReorder = config.OnReorder;
        allowReorder = config.AllowReorder;
        reorderOptions = config.ReorderOptions ?? new ReorderOptions();
        prefetchThreshold = config.PrefetchThreshold;

        if (config.ExternalModel is not null)
        {
            collectionModel = config.ExternalModel;
            ownsCollectionModel = false;
        }
        else if (config.ModelFactory is not null)
        {
            collectionModel = config.ModelFactory(context.Lifetime);
            ownsCollectionModel = true;
        }
        else
        {
            collectionModel = new CollectionModel<T, T>(context.Lifetime, static item => item);
            ownsCollectionModel = true;
        }

        collectionModel.RowsUpdatedInPlace += OnRowsUpdatedInPlace;
        collectionModel.BeforeSplice += OnBeforeModelSplice;
        collectionModel.AfterSplice += OnAfterModelSplice;

        presentedModel = collectionModel.Store;

        // Filtering stage
        if (config.NativeFilter is not null)
        {
            filterModel = CollectionTransforms.Filter(presentedModel, config.NativeFilter, context.Lifetime);
            presentedModel = filterModel;
        }
        else if (config.FilterPredicate is not null)
        {
            customFilter = CollectionTransforms.CreateFilter(config.FilterPredicate, context.Lifetime, out var detachFilter);
            detachCallbacks.Add(detachFilter);
            filterModel = CollectionTransforms.Filter(presentedModel, customFilter, context.Lifetime);
            presentedModel = filterModel;
        }
        else if (config.ReactiveFilterFactory is not null)
        {
            var (filter, endpoint, sub) = config.ReactiveFilterFactory(context.Lifetime, InvalidateFilter);
            customFilter = filter;
            detachCallbacks.Add(sub);
            filterModel = CollectionTransforms.Filter(presentedModel, customFilter, context.Lifetime);
            presentedModel = filterModel;
            _ = endpoint;
        }

        // Sorting stage
        surface.PrepareSort(context.Lifetime);
        var surfaceSorter = surface.SurfaceSorter;
        if (config.NativeSorter is not null)
        {
            var effectiveSorter = CombineSorters(surfaceSorter, config.NativeSorter);
            sortModel = CollectionTransforms.Sort(presentedModel, effectiveSorter, context.Lifetime);
            presentedModel = sortModel;
        }
        else if (config.SortComparison is not null)
        {
            customSorter = CollectionTransforms.CreateSorter(config.SortComparison, context.Lifetime, out var detachSort);
            detachCallbacks.Add(detachSort);
            var effectiveSorter = CombineSorters(surfaceSorter, customSorter);
            sortModel = CollectionTransforms.Sort(presentedModel, effectiveSorter, context.Lifetime);
            presentedModel = sortModel;
        }
        else if (config.ReactiveSortFactory is not null)
        {
            var (sorter, sub) = config.ReactiveSortFactory(context.Lifetime, InvalidateSort);
            customSorter = sorter;
            detachCallbacks.Add(sub);
            var effectiveSorter = CombineSorters(surfaceSorter, customSorter);
            sortModel = CollectionTransforms.Sort(presentedModel, effectiveSorter, context.Lifetime);
            presentedModel = sortModel;
        }
        else if (surfaceSorter is not null)
        {
            sortModel = CollectionTransforms.Sort(presentedModel, surfaceSorter, context.Lifetime);
            presentedModel = sortModel;
        }

        // Selection stage
        var selectionMode = config.SelectionMode ?? ResolveDefaultSelectionMode(config);
        switch (selectionMode)
        {
            case ItemSelectionMode.Single:
                singleSelection = new ItemSelection<T>(presentedModel, context.Lifetime);
                if (config.CanUnselect.HasValue)
                    singleSelection.Native.SetCanUnselect(config.CanUnselect.Value);
                if (config.Autoselect.HasValue)
                    singleSelection.Native.SetAutoselect(config.Autoselect.Value);
                nativeSelection = singleSelection.Native;
                break;
            case ItemSelectionMode.Multiple:
                multiSelection = new MultiItemSelection<T>(presentedModel, context.Lifetime);
                nativeSelection = multiSelection.Native;
                break;
            case ItemSelectionMode.None:
                noSelection = Gtk.NoSelection.New(presentedModel);
                nativeSelection = noSelection;
                break;
        }

        if (singleSelection is not null && config.OnSingleSelectionChanged is not null)
            singleSelection.Changed += () => config.OnSingleSelectionChanged(singleSelection.SelectedItem);
        if (multiSelection is not null && config.OnMultiSelectionChanged is not null)
            multiSelection.Changed += () => config.OnMultiSelectionChanged(multiSelection.SelectedItems);

        // Incremental loading stage
        var ownsIncremental = false;
        if (config.ExternalIncremental is not null)
        {
            incremental = config.ExternalIncremental;
        }
        else if (config.CursorIncrementalFactory is not null)
        {
            incremental = config.CursorIncrementalFactory(
                context.Lifetime,
                context.Dispatcher,
                collectionModel,
                () => observedObservable);
            ownsIncremental = true;
        }
        else if (config.IncrementalFetch is not null)
        {
            pagedRunner = new PagedRunner(
                context.Lifetime,
                context.Dispatcher,
                this,
                config.IncrementalFetch,
                config.PageSize);
            incremental = pagedRunner.CreateState();
            ownsIncremental = true;
        }

        var slotOptions = new ItemSlotOptions<T>
        {
            ActionPrefix = config.ActionPrefix
        };
        slotOptions.ActionRegistrations.AddRange(config.ActionRegistrations);
        if (incremental is not null && prefetchThreshold > 0)
            slotOptions.OnPositionBound = OnSlotPositionBound;
        if (allowReorder)
            slotOptions.ConfigureReorder = ConfigureItemDragDrop;

        surface.Attach(
            context,
            presentedModel,
            nativeSelection,
            selectionMode,
            config.ItemTemplate,
            config.HeaderTemplate,
            slotOptions,
            this,
            config.OnActivate);

        // Wire source endpoint / static items
        if (config.StaticItems is not null)
            ApplyItemsSource(config.StaticItems);
        else if (config.SourceConnector is not null)
            subscriptions.Add(config.SourceConnector(context.Lifetime, context.Dispatcher, ApplyItemsSource));

        // Wire selection bindings
        if (singleSelection is not null && config.SelectedItemBinding is not null)
            subscriptions.Add(config.SelectedItemBinding(context.Lifetime, context.Dispatcher, singleSelection.Endpoint));
        if (multiSelection is not null && config.SelectedItemsBinding is not null)
            subscriptions.Add(config.SelectedItemsBinding(context.Lifetime, context.Dispatcher, multiSelection));
        if (multiSelection is not null && config.SelectedItemsObservableConnector is not null)
        {
            subscriptions.Add(config.SelectedItemsObservableConnector(context.Lifetime, context.Dispatcher, obs =>
            {
                observableSelectedSync?.Dispose();
                observableSelectedSync = obs is null
                    ? null
                    : new ObservableSelectionSync(multiSelection, obs, context.Lifetime, context.Dispatcher);
            }));
        }
        if (multiSelection is not null && config.ObservableSelectedTarget is not null)
            observableSelectedSync = new ObservableSelectionSync(multiSelection, config.ObservableSelectedTarget, context.Lifetime, context.Dispatcher);

        // Wire scroll-based incremental prefetch
        if (incremental is not null && prefetchThreshold > 0)
        {
            watchedVAdjustment = surface.VerticalAdjustment;
            if (watchedVAdjustment is not null)
                watchedVAdjustment.OnValueChanged += OnAdjustmentValueChanged;
        }

        if (config.LoadInitialPage && ownsIncremental && incremental is not null)
            incremental.TriggerLoadMore();

        config.ConfigureNative?.Invoke(new ItemsNativeContext(
            surface.Widget,
            collectionModel.Store,
            presentedModel,
            filterModel,
            sortModel,
            nativeSelection,
            surface.PrimaryFactory));

        subscriptions.Add(context.Lifetime.OnRetire(Dispose));
    }

    public int Count
    {
        get
        {
            ThrowIfDisposed();
            return checked((int)presentedModel.GetNItems());
        }
    }

    public T? SelectedItem
    {
        get
        {
            ThrowIfDisposed();
            return singleSelection is not null
                ? singleSelection.SelectedItem
                : multiSelection?.SelectedItems.FirstOrDefault();
        }
        set
        {
            ThrowIfDisposed();
            if (singleSelection is not null)
                singleSelection.SelectedItem = value;
            else if (multiSelection is not null)
            {
                if (value is null) multiSelection.UnselectAll();
                else multiSelection.Select(value, unselectOthers: true);
            }
        }
    }

    public IReadOnlyList<T> SelectedItems
    {
        get
        {
            ThrowIfDisposed();
            if (multiSelection is not null)
                return multiSelection.SelectedItems;
            if (singleSelection?.SelectedItem is { } single)
                return [single];
            return [];
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            ThrowIfDisposed();
            if (multiSelection is not null)
                multiSelection.SelectedItems = value;
            else if (singleSelection is not null)
                singleSelection.SelectedItem = value.FirstOrDefault();
        }
    }

    public uint SelectedPosition
    {
        get
        {
            ThrowIfDisposed();
            if (singleSelection is not null)
                return singleSelection.Position;
            if (multiSelection is not null)
            {
                var positions = multiSelection.Positions;
                return positions.Count > 0 ? positions[0] : Gtk.Constants.INVALID_LIST_POSITION;
            }
            return Gtk.Constants.INVALID_LIST_POSITION;
        }
    }

    public IReadOnlyList<uint> SelectedPositions
    {
        get
        {
            ThrowIfDisposed();
            if (multiSelection is not null)
                return multiSelection.Positions;
            if (singleSelection is not null && singleSelection.Position != Gtk.Constants.INVALID_LIST_POSITION)
                return [singleSelection.Position];
            return [];
        }
    }

    public ItemSelection<T>? SingleSelection => singleSelection;
    public MultiItemSelection<T>? MultiSelection => multiSelection;
    public Gtk.SelectionModel? NativeSelection => nativeSelection;
    public Gio.ListStore Store => collectionModel.Store;
    public Gio.ListModel PresentedModel => presentedModel;
    public Gtk.FilterListModel? FilterModel => filterModel;
    public Gtk.SortListModel? SortModel => sortModel;
    public Gtk.ListItemFactory? Factory => surface.PrimaryFactory;
    public IncrementalCollectionState? Incremental => incremental;

    public T this[int index]
    {
        get
        {
            ThrowIfDisposed();
            if (!TryGetItem(index, out var item))
                throw new ArgumentOutOfRangeException(nameof(index));
            return item;
        }
    }

    public bool TryGetItem(int index, [MaybeNullWhen(false)] out T item)
    {
        ThrowIfDisposed();
        if ((uint)index < presentedModel.GetNItems() &&
            presentedModel.GetObject((uint)index) is CollectionRow row &&
            row.Item is T typed)
        {
            item = typed;
            return true;
        }
        item = default;
        return false;
    }

    public void Refresh()
    {
        ThrowIfDisposed();
        context.Dispatcher.VerifyAccess();
        if (filterModel is not null)
            InvalidateFilter();
        if (sortModel is not null)
            InvalidateSort();
    }

    public void InvalidateFilter()
    {
        ThrowIfDisposed();
        context.Dispatcher.VerifyAccess();
        if (filterModel?.GetFilter() is not { } filter)
            return;

        CapturePreservationState();
        filter.Changed(Gtk.FilterChange.Different);
        RestorePreservationState();
    }

    public void InvalidateSort()
    {
        ThrowIfDisposed();
        context.Dispatcher.VerifyAccess();
        if (sortModel?.GetSorter() is not { } sorter)
            return;

        CapturePreservationState();
        sorter.Changed(Gtk.SorterChange.Different);
        RestorePreservationState();
    }

    /// <summary>Returns whether drag-and-drop reordering is currently permitted given active filter/sort transforms.</summary>
    public bool CanReorderCurrently
    {
        get
        {
            if (disposed || !allowReorder)
                return false;
            var hasSort = sortModel?.GetSorter() is not null;
            var hasFilter = filterModel?.GetFilter() is not null;
            return reorderOptions.TransformBehavior switch
            {
                FilteredReorderBehavior.DisabledWhenSorted => !hasSort,
                FilteredReorderBehavior.DisabledWhenTransformed => !hasSort && !hasFilter,
                FilteredReorderBehavior.AlwaysAllow => true,
                _ => !hasSort
            };
        }
    }

    public void Move(int oldIndex, int newIndex)
    {
        ThrowIfDisposed();
        context.Dispatcher.VerifyAccess();
        if (onReorder is not null)
        {
            onReorder(oldIndex, newIndex);
            return;
        }
        collectionModel.Move(oldIndex, newIndex);
    }

    /// <summary>
    /// Moves the item at presented position <paramref name="fromDisplayIndex"/> before or after the item at
    /// <paramref name="targetDisplayIndex"/>, translating to source collection indices safely across filters.
    /// </summary>
    public bool ReorderByDisplayPosition(int fromDisplayIndex, int targetDisplayIndex, ReorderDropPlacement placement)
    {
        ThrowIfDisposed();
        context.Dispatcher.VerifyAccess();
        if (!CanReorderCurrently || placement == ReorderDropPlacement.None)
            return false;

        var n = checked((int)presentedModel.GetNItems());
        if ((uint)fromDisplayIndex >= (uint)n || (uint)targetDisplayIndex >= (uint)n)
            return false;
        if (presentedModel.GetObject((uint)fromDisplayIndex) is not CollectionRow draggedRow ||
            presentedModel.GetObject((uint)targetDisplayIndex) is not CollectionRow targetRow)
            return false;

        return TryPerformDrop(draggedRow, targetRow, placement);
    }

    private bool TryPerformDrop(CollectionRow draggedRow, CollectionRow targetRow, ReorderDropPlacement placement)
    {
        if (!CanReorderCurrently || placement == ReorderDropPlacement.None)
            return false;

        var fromSourceIndex = collectionModel.IndexOfRow(draggedRow);
        var targetSourceIndex = collectionModel.IndexOfRow(targetRow);
        if (fromSourceIndex < 0 || targetSourceIndex < 0 || fromSourceIndex == targetSourceIndex)
            return false;

        var destination = ReorderMath.ComputeMoveDestinationIndex(
            fromSourceIndex,
            targetSourceIndex,
            placement,
            collectionModel.Count);
        if (destination == fromSourceIndex)
            return false;

        Move(fromSourceIndex, destination);
        return true;
    }

    public void ScrollTo(T item, bool select = false, bool focus = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        ThrowIfDisposed();
        context.Dispatcher.VerifyAccess();
        var pos = FindPresentedPosition(item);
        if (pos != Gtk.Constants.INVALID_LIST_POSITION)
            surface.ScrollTo(pos, select, focus);
    }

    public void ScrollToPosition(uint position, bool select = false, bool focus = false)
    {
        ThrowIfDisposed();
        context.Dispatcher.VerifyAccess();
        surface.ScrollTo(position, select, focus);
    }

    public CollectionScrollState SaveScrollPosition()
    {
        ThrowIfDisposed();
        context.Dispatcher.VerifyAccess();
        return surface.CaptureScroll(GetKeyAtPresentedPosition);
    }

    public void RestoreScrollPosition(CollectionScrollState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ThrowIfDisposed();
        context.Dispatcher.VerifyAccess();
        surface.RestoreScroll(state, FindPresentedPositionByKey, ScrollPreservation.AnchorItem);
    }

    private void ApplyItemsSource(IEnumerable<T>? items)
    {
        if (disposed)
            return;
        context.Dispatcher.VerifyAccess();
        var incoming = items ?? Array.Empty<T>();
        observedObservable = incoming as ObservableCollection<T>;
        if (incoming is INotifyCollectionChanged observable)
            collectionModel.Observe(incoming, observable);
        else
            collectionModel.SetItems(incoming);
    }

    private void OnRowsUpdatedInPlace()
    {
        if (disposed)
            return;
        if (filterModel?.GetFilter() is { } filter)
            filter.Changed(Gtk.FilterChange.Different);
        if (sortModel?.GetSorter() is { } sorter)
            sorter.Changed(Gtk.SorterChange.Different);
    }

    private void OnBeforeModelSplice()
    {
        if (disposed)
            return;
        CapturePreservationState();
    }

    private void OnAfterModelSplice()
    {
        if (disposed)
            return;
        RestorePreservationState();
    }

    private void CapturePreservationState()
    {
        if (preservingSelection)
            return;
        if (singleSelection is not null)
            preservedSingleRow = singleSelection.Native.GetSelectedItem() as CollectionRow;
        else if (multiSelection is not null)
        {
            using var bitset = multiSelection.Native.GetSelection();
            var count = checked((uint)bitset.GetSize());
            if (count > 0)
            {
                preservedMultiRows = new List<CollectionRow>((int)count);
                for (uint i = 0; i < count; i++)
                {
                    if (presentedModel.GetObject(bitset.GetNth(i)) is CollectionRow row)
                        preservedMultiRows.Add(row);
                }
            }
            else
            {
                preservedMultiRows = null;
            }
        }

        if (scrollPreservation != ScrollPreservation.None && capturedScroll is null)
            capturedScroll = surface.CaptureScroll(GetKeyAtPresentedPosition);
    }

    private void RestorePreservationState()
    {
        if (preservingSelection)
            return;
        preservingSelection = true;
        try
        {
            if (singleSelection is not null && preservedSingleRow is { } singleRow)
            {
                if (!ReferenceEquals(singleSelection.Native.GetSelectedItem(), singleRow))
                {
                    var pos = FindPresentedRowPosition(singleRow);
                    if (pos != Gtk.Constants.INVALID_LIST_POSITION)
                        singleSelection.Native.SetSelected(pos);
                }
                preservedSingleRow = null;
            }
            else if (multiSelection is not null && preservedMultiRows is { Count: > 0 } multiRows)
            {
                var total = presentedModel.GetNItems();
                using var desired = Gtk.Bitset.NewEmpty();
                using var mask = Gtk.Bitset.NewRange(0, total);
                var anySurviving = false;
                foreach (var row in multiRows)
                {
                    var pos = FindPresentedRowPosition(row);
                    if (pos != Gtk.Constants.INVALID_LIST_POSITION)
                    {
                        desired.Add(pos);
                        anySurviving = true;
                    }
                }
                if (anySurviving)
                    multiSelection.Native.SetSelection(desired, mask);
                preservedMultiRows = null;
            }
        }
        finally
        {
            preservingSelection = false;
        }

        if (scrollPreservation != ScrollPreservation.None && capturedScroll is not null && !pendingScrollRestore)
        {
            pendingScrollRestore = true;
            try
            {
                context.Dispatcher.Post(() =>
                {
                    pendingScrollRestore = false;
                    var scroll = capturedScroll;
                    capturedScroll = null;
                    if (!disposed && context.Lifetime.IsActive && scroll is not null)
                        surface.RestoreScroll(scroll, FindPresentedPositionByKey, scrollPreservation, onlyIfMoved: true);
                });
            }
            catch
            {
                pendingScrollRestore = false;
                capturedScroll = null;
            }
        }
    }

    private void OnSlotPositionBound(uint position)
    {
        if (disposed || incremental is null || !incremental.CanLoadMore || incremental.HasError)
            return;
        var total = checked((int)presentedModel.GetNItems());
        if (total > 0 && position >= (uint)Math.Max(0, total - 1 - prefetchThreshold))
            incremental.TriggerLoadMore();
    }

    private void OnAdjustmentValueChanged(Gtk.Adjustment sender, EventArgs args)
    {
        if (disposed || incremental is null || !incremental.CanLoadMore || incremental.HasError)
            return;
        var upper = sender.GetUpper();
        var pageSize = sender.GetPageSize();
        var value = sender.GetValue();
        if (upper > pageSize && upper - (value + pageSize) <= Math.Max(48, pageSize * 0.3))
            incremental.TriggerLoadMore();
    }

    private void ConfigureItemDragDrop(Gtk.Widget widget, ItemContext itemContext, Func<uint> getPosition)
    {
        var opts = reorderOptions;
        var dragSource = Gtk.DragSource.New();
        dragSource.SetActions(Gdk.DragAction.Move);

        Gtk.Widget? currentDragHost = null;
        var prepareX = 0.0;
        var prepareY = 0.0;
        var currentPlacement = ReorderDropPlacement.None;

        void AttachDragSource(Gtk.Widget? explicitHandle)
        {
            var nextHost = explicitHandle ?? widget;
            if (ReferenceEquals(currentDragHost, nextHost))
                return;
            if (currentDragHost is not null)
                currentDragHost.RemoveController(dragSource);
            currentDragHost = nextHost;
            currentDragHost.AddController(dragSource);
        }

        void SetDropFeedback(ReorderDropPlacement nextPlacement)
        {
            if (currentPlacement == nextPlacement)
                return;
            if (!string.IsNullOrEmpty(opts.DropBeforeCssClass))
                widget.RemoveCssClass(opts.DropBeforeCssClass);
            if (!string.IsNullOrEmpty(opts.DropAfterCssClass))
                widget.RemoveCssClass(opts.DropAfterCssClass);

            currentPlacement = nextPlacement;
            if (nextPlacement == ReorderDropPlacement.Before && !string.IsNullOrEmpty(opts.DropBeforeCssClass))
                widget.AddCssClass(opts.DropBeforeCssClass);
            else if (nextPlacement == ReorderDropPlacement.After && !string.IsNullOrEmpty(opts.DropAfterCssClass))
                widget.AddCssClass(opts.DropAfterCssClass);

            var pos = getPosition();
            var displayIndex = pos == Gtk.Constants.INVALID_LIST_POSITION ? -1 : checked((int)pos);
            opts.OnDropFeedbackChanged?.Invoke(new ReorderDropTargetInfo(widget, displayIndex, nextPlacement));
        }

        void ClearAllDragFeedback()
        {
            if (!string.IsNullOrEmpty(opts.DraggingCssClass))
                widget.RemoveCssClass(opts.DraggingCssClass);
            if (!string.IsNullOrEmpty(opts.DropBeforeCssClass))
                widget.RemoveCssClass(opts.DropBeforeCssClass);
            if (!string.IsNullOrEmpty(opts.DropAfterCssClass))
                widget.RemoveCssClass(opts.DropAfterCssClass);
            if (currentPlacement != ReorderDropPlacement.None)
            {
                currentPlacement = ReorderDropPlacement.None;
                var pos = getPosition();
                var displayIndex = pos == Gtk.Constants.INVALID_LIST_POSITION ? -1 : checked((int)pos);
                opts.OnDropFeedbackChanged?.Invoke(new ReorderDropTargetInfo(widget, displayIndex, ReorderDropPlacement.None));
            }
        }

        var initialHandle = opts.DragHandleSelector?.Invoke(widget) ?? itemContext.DragHandle;
        AttachDragSource(initialHandle);
        itemContext.RegisterDragHooks(
            handle => AttachDragSource(opts.DragHandleSelector?.Invoke(widget) ?? handle),
            ClearAllDragFeedback);

        dragSource.OnPrepare += (_, args) =>
        {
            if (disposed || !CanReorderCurrently)
                return null;
            // When dragging from the full row (no explicit drag handle), avoid stealing gestures from interactive children.
            if (ReferenceEquals(currentDragHost, widget) && IsInteractiveChildAt(widget, args.X, args.Y))
                return null;

            var pos = getPosition();
            if (pos >= presentedModel.GetNItems() || presentedModel.GetObject(pos) is not CollectionRow row)
                return null;

            prepareX = args.X;
            prepareY = args.Y;
            activeDraggedRow = row;
            using var val = new GObject.Value(CollectionRow.GetGType());
            val.SetObject(row);
            return Gdk.ContentProvider.NewForValue(val);
        };

        dragSource.OnDragBegin += (_, args) =>
        {
            if (disposed)
                return;
            if (!string.IsNullOrEmpty(opts.DraggingCssClass))
                widget.AddCssClass(opts.DraggingCssClass);

            if (opts.ConfigureDragIcon is not null)
            {
                opts.ConfigureDragIcon(widget, dragSource, args.Drag);
            }
            else if (opts.ShowDragPreview)
            {
                var paintable = Gtk.WidgetPaintable.New(widget);
                var hotX = ReferenceEquals(currentDragHost, widget) ? (int)Math.Round(prepareX) : 0;
                var hotY = ReferenceEquals(currentDragHost, widget) ? (int)Math.Round(prepareY) : 0;
                dragSource.SetIcon(paintable, Math.Max(0, hotX), Math.Max(0, hotY));
            }
        };

        dragSource.OnDragCancel += (_, _) =>
        {
            activeDraggedRow = null;
            if (!string.IsNullOrEmpty(opts.DraggingCssClass))
                widget.RemoveCssClass(opts.DraggingCssClass);
            return false;
        };

        dragSource.OnDragEnd += (_, _) =>
        {
            activeDraggedRow = null;
            if (!string.IsNullOrEmpty(opts.DraggingCssClass))
                widget.RemoveCssClass(opts.DraggingCssClass);
        };

        var dropTarget = Gtk.DropTarget.New(CollectionRow.GetGType(), Gdk.DragAction.Move);

        Gdk.DragAction HandleHover(double x, double y)
        {
            if (disposed || !CanReorderCurrently)
            {
                SetDropFeedback(ReorderDropPlacement.None);
                return 0;
            }
            var targetPos = getPosition();
            if (targetPos >= presentedModel.GetNItems() ||
                presentedModel.GetObject(targetPos) is not CollectionRow targetRow)
            {
                SetDropFeedback(ReorderDropPlacement.None);
                return 0;
            }
            if (activeDraggedRow is not null && ReferenceEquals(activeDraggedRow, targetRow))
            {
                SetDropFeedback(ReorderDropPlacement.None);
                return 0;
            }

            var placement = ReorderMath.ComputePlacement(
                x, y, widget.GetWidth(), widget.GetHeight(), opts.Orientation);
            SetDropFeedback(placement);
            return Gdk.DragAction.Move;
        }

        dropTarget.OnEnter += (_, args) => HandleHover(args.X, args.Y);
        dropTarget.OnMotion += (_, args) => HandleHover(args.X, args.Y);
        dropTarget.OnLeave += (_, _) => SetDropFeedback(ReorderDropPlacement.None);
        dropTarget.OnDrop += (_, args) =>
        {
            try
            {
                if (disposed || !CanReorderCurrently)
                    return false;
                if (args.Value.GetObject() is not CollectionRow draggedRow)
                    return false;
                var targetPos = getPosition();
                if (targetPos >= presentedModel.GetNItems() ||
                    presentedModel.GetObject(targetPos) is not CollectionRow targetRow)
                    return false;

                var placement = ReorderMath.ComputePlacement(
                    args.X, args.Y, widget.GetWidth(), widget.GetHeight(), opts.Orientation);
                return TryPerformDrop(draggedRow, targetRow, placement);
            }
            finally
            {
                activeDraggedRow = null;
                ClearAllDragFeedback();
            }
        };
        widget.AddController(dropTarget);
    }

    private static bool IsInteractiveChildAt(Gtk.Widget root, double x, double y)
    {
        var picked = root.Pick(x, y, Gtk.PickFlags.Default);
        while (picked is not null && !ReferenceEquals(picked, root))
        {
            if (picked is Gtk.Editable or Gtk.TextView or Gtk.Button or Gtk.Switch or Gtk.CheckButton or Gtk.Scale or Gtk.SpinButton)
                return true;
            picked = picked.GetParent();
        }
        return false;
    }

    private uint FindPresentedPosition(T item)
    {
        var count = presentedModel.GetNItems();
        for (uint i = 0; i < count; i++)
        {
            if (presentedModel.GetObject(i) is CollectionRow row && ReferenceEquals(row.Item, item))
                return i;
        }
        var equality = EqualityComparer<T>.Default;
        for (uint i = 0; i < count; i++)
        {
            if (presentedModel.GetObject(i) is CollectionRow row && row.Item is T candidate && equality.Equals(candidate, item))
                return i;
        }
        return Gtk.Constants.INVALID_LIST_POSITION;
    }

    private uint FindPresentedRowPosition(CollectionRow target)
    {
        var count = presentedModel.GetNItems();
        for (uint i = 0; i < count; i++)
        {
            if (ReferenceEquals(presentedModel.GetObject(i), target))
                return i;
        }
        return Gtk.Constants.INVALID_LIST_POSITION;
    }

    private object? GetKeyAtPresentedPosition(uint position)
    {
        if (position >= presentedModel.GetNItems())
            return null;
        return presentedModel.GetObject(position) is CollectionRow row && row.Item is T item
            ? collectionModel.GetKeyObject(item)
            : null;
    }

    private uint? FindPresentedPositionByKey(object key)
    {
        var count = presentedModel.GetNItems();
        for (uint i = 0; i < count; i++)
        {
            if (presentedModel.GetObject(i) is CollectionRow row && row.Item is T item &&
                Equals(collectionModel.GetKeyObject(item), key))
                return i;
        }
        return null;
    }

    private Gtk.Sorter CombineSorters(Gtk.Sorter? primary, Gtk.Sorter secondary)
    {
        if (primary is null)
            return secondary;
        var multi = Gtk.MultiSorter.New();
        multi.Append(primary);
        multi.Append(secondary);
        return multi;
    }

    private static ItemSelectionMode ResolveDefaultSelectionMode(ItemsBindingConfiguration<T> config)
    {
        if (config.SelectedItemsBinding is not null ||
            config.SelectedItemsObservableConnector is not null ||
            config.ObservableSelectedTarget is not null ||
            config.OnMultiSelectionChanged is not null)
            return ItemSelectionMode.Multiple;
        return ItemSelectionMode.Single;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        context.Dispatcher.VerifyAccess();

        if (watchedVAdjustment is not null)
        {
            try { watchedVAdjustment.OnValueChanged -= OnAdjustmentValueChanged; } catch { }
            watchedVAdjustment = null;
        }

        collectionModel.RowsUpdatedInPlace -= OnRowsUpdatedInPlace;
        collectionModel.BeforeSplice -= OnBeforeModelSplice;
        collectionModel.AfterSplice -= OnAfterModelSplice;

        observableSelectedSync?.Dispose();
        observableSelectedSync = null;

        foreach (var sub in subscriptions)
        {
            try { sub.Dispose(); } catch { }
        }
        subscriptions.Clear();

        foreach (var detach in detachCallbacks)
        {
            try { detach(); } catch { }
        }
        detachCallbacks.Clear();

        surface.Dispose();
        singleSelection?.Dispose();
        multiSelection?.Dispose();
        noSelection?.SetModel(null);
        if (ownsCollectionModel)
            collectionModel.Dispose();
    }

    private sealed class PagedRunner : INotifyPropertyChanged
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
        private readonly ItemsBinding<T> owner;
        private readonly int pageSize;
        private readonly ScopedOperation<int, PagedItemsPage<T>> operation;
        private int offset;
        private bool hasMore = true;

        public PagedRunner(
            LifetimeScope lifetime,
            IUiDispatcher dispatcher,
            ItemsBinding<T> owner,
            Func<int, int, CancellationToken, Task<PagedItemsPage<T>>> fetch,
            int pageSize)
        {
            this.lifetime = lifetime;
            this.dispatcher = dispatcher;
            this.owner = owner;
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
            this.pageSize = pageSize;
            offset = owner.collectionModel.Count;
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

        public int Offset => offset;
        public bool HasMore => hasMore;
        public bool IsLoading => operation.IsRunning;
        public bool CanLoadMore => hasMore && !operation.IsRunning;
        public Exception? Error => operation.Error;
        public string? ErrorMessage => operation.ErrorMessage;
        public bool HasError => operation.HasError;
        public AsyncOperationSnapshot State => operation.Snapshot;

        public event PropertyChangedEventHandler? PropertyChanged;

        public IncrementalCollectionState CreateState() => new(
            this,
            LoadMoreAsync,
            TriggerLoadMore,
            Reset,
            () => Offset,
            () => HasMore,
            () => IsLoading,
            () => CanLoadMore,
            () => Error,
            () => ErrorMessage,
            () => HasError,
            () => State);

        public Task<OperationDisposition> LoadMoreAsync(CancellationToken cancellationToken = default)
        {
            dispatcher.VerifyAccess();
            if (!hasMore) return Task.FromResult(OperationDisposition.Completed);
            return operation.RunAsync(offset, cancellationToken);
        }

        public void TriggerLoadMore(Action<Exception>? onError = null, CancellationToken cancellationToken = default)
        {
            dispatcher.VerifyAccess();
            if (!hasMore) return;
            var task = operation.RunAsync(offset, cancellationToken);
            if (!task.IsCompletedSuccessfully)
                _ = ObserveLoadMoreAsync(task, onError);
        }

        public void Reset()
        {
            dispatcher.VerifyAccess();
            var prevOffset = offset;
            var prevHasMore = hasMore;
            if (owner.collectionModel.IsObservingSource)
            {
                if (owner.observedObservable is { } obs)
                    obs.Clear();
            }
            else
            {
                owner.collectionModel.SetItems(Array.Empty<T>());
            }
            offset = 0;
            hasMore = true;
            operation.Reset();
            if (prevOffset != 0)
                Notify(OffsetChangedArgs);
            if (!prevHasMore)
                Notify(HasMoreChangedArgs);
            Notify(CanLoadMoreChangedArgs);
        }

        private async Task ObserveLoadMoreAsync(Task<OperationDisposition> task, Action<Exception>? onError)
        {
            try { await task.ConfigureAwait(true); }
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

            var prevOffset = offset;
            var prevHasMore = hasMore;
            if (owner.observedObservable is { } obs)
            {
                foreach (var item in page.Items)
                    obs.Add(item);
            }
            else
            {
                owner.collectionModel.AppendItems(page.Items);
            }
            offset = checked(offset + page.Items.Count);
            hasMore = page.HasMore && page.Items.Count != 0;

            if (offset != prevOffset)
                Notify(OffsetChangedArgs);
            if (hasMore != prevHasMore)
            {
                Notify(HasMoreChangedArgs);
                Notify(CanLoadMoreChangedArgs);
            }
        }

        private void OnOperationPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(ScopedOperation<int, PagedItemsPage<T>>.IsRunning):
                    Notify(IsLoadingChangedArgs);
                    Notify(CanLoadMoreChangedArgs);
                    break;
                case nameof(ScopedOperation<int, PagedItemsPage<T>>.Error):
                    Notify(ErrorChangedArgs);
                    break;
                case nameof(ScopedOperation<int, PagedItemsPage<T>>.ErrorMessage):
                    Notify(ErrorMessageChangedArgs);
                    break;
                case nameof(ScopedOperation<int, PagedItemsPage<T>>.HasError):
                    Notify(HasErrorChangedArgs);
                    break;
                case nameof(ScopedOperation<int, PagedItemsPage<T>>.Snapshot):
                    Notify(StateChangedArgs);
                    break;
            }
        }

        private void Notify(PropertyChangedEventArgs args) => PropertyChanged?.Invoke(this, args);
    }

    private ObservableCollection<T>? observedObservable;

    private sealed class ObservableSelectionSync : IDisposable
    {
        private readonly MultiItemSelection<T> selection;
        private readonly ObservableCollection<T> target;
        private readonly IDisposable release;
        private bool syncing;
        private bool disposed;

        public ObservableSelectionSync(
            MultiItemSelection<T> selection,
            ObservableCollection<T> target,
            LifetimeScope lifetime,
            IUiDispatcher dispatcher)
        {
            this.selection = selection;
            this.target = target;
            dispatcher.VerifyAccess();
            selection.Changed += OnNativeChanged;
            target.CollectionChanged += OnTargetChanged;
            release = lifetime.OnRetire(Dispose);
            OnNativeChanged();
        }

        private void OnNativeChanged()
        {
            if (disposed || syncing)
                return;
            syncing = true;
            try
            {
                var items = selection.SelectedItems;
                target.Clear();
                foreach (var item in items)
                    target.Add(item);
            }
            finally
            {
                syncing = false;
            }
        }

        private void OnTargetChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (disposed || syncing)
                return;
            syncing = true;
            try
            {
                selection.SelectItems(target);
            }
            finally
            {
                syncing = false;
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            selection.Changed -= OnNativeChanged;
            target.CollectionChanged -= OnTargetChanged;
            release.Dispose();
        }
    }
}

/// <summary>Exposes the underlying GTK/Gio collection primitives for advanced customization.</summary>
public sealed record ItemsNativeContext(
    Gtk.Widget Widget,
    Gio.ListStore Store,
    Gio.ListModel PresentedModel,
    Gtk.FilterListModel? FilterModel,
    Gtk.SortListModel? SortModel,
    Gtk.SelectionModel? SelectionModel,
    Gtk.ListItemFactory? Factory);

internal sealed class ItemsBindingConfiguration<T> where T : class
{
    public Func<LifetimeScope, ICollectionModel<T>>? ModelFactory { get; set; }
    public ICollectionModel<T>? ExternalModel { get; set; }
    public IEnumerable<T>? StaticItems { get; set; }
    public Func<LifetimeScope, IUiDispatcher, Action<IEnumerable<T>?>, IDisposable>? SourceConnector { get; set; }
    public ItemTemplateSpec<T>? ItemTemplate { get; set; }
    public ItemTemplateSpec<T>? HeaderTemplate { get; set; }
    public List<ColumnTemplateRegistration<T>> Columns { get; } = [];

    public ItemSelectionMode? SelectionMode { get; set; }
    public bool? CanUnselect { get; set; }
    public bool? Autoselect { get; set; }
    public Func<LifetimeScope, IUiDispatcher, BindingEndpoint<T?>, IDisposable>? SelectedItemBinding { get; set; }
    public Func<LifetimeScope, IUiDispatcher, MultiItemSelection<T>, IDisposable>? SelectedItemsBinding { get; set; }
    public Func<LifetimeScope, IUiDispatcher, Action<ObservableCollection<T>?>, IDisposable>? SelectedItemsObservableConnector { get; set; }
    public ObservableCollection<T>? ObservableSelectedTarget { get; set; }
    public Action<T?>? OnSingleSelectionChanged { get; set; }
    public Action<IReadOnlyList<T>>? OnMultiSelectionChanged { get; set; }

    public Func<T, bool>? FilterPredicate { get; set; }
    public Gtk.Filter? NativeFilter { get; set; }
    public Func<LifetimeScope, Action, (Gtk.CustomFilter Filter, object Endpoint, Action Detach)>? ReactiveFilterFactory { get; set; }

    public Comparison<T>? SortComparison { get; set; }
    public Gtk.Sorter? NativeSorter { get; set; }
    public Func<LifetimeScope, Action, (Gtk.CustomSorter Sorter, Action Detach)>? ReactiveSortFactory { get; set; }

    public Func<int, int, CancellationToken, Task<PagedItemsPage<T>>>? IncrementalFetch { get; set; }
    public Func<LifetimeScope, IUiDispatcher, ICollectionModel<T>, Func<ObservableCollection<T>?>, IncrementalCollectionState>? CursorIncrementalFactory { get; set; }
    public IncrementalCollectionState? ExternalIncremental { get; set; }
    public int PageSize { get; set; } = 40;
    public int PrefetchThreshold { get; set; } = 8;
    public bool LoadInitialPage { get; set; } = true;

    public string ActionPrefix { get; set; } = "item";
    public List<Action<ActionScope, T, LifetimeScope>> ActionRegistrations { get; } = [];
    public Action<T>? OnActivate { get; set; }
    public bool AllowReorder { get; set; }
    public ReorderOptions? ReorderOptions { get; set; }
    public Action<int, int>? OnReorder { get; set; }
    public ScrollPreservation ScrollPreservation { get; set; } = ScrollPreservation.None;
    public Action<ItemsNativeContext>? ConfigureNative { get; set; }
}
