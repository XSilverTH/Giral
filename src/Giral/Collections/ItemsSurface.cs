using System.Runtime.CompilerServices;

namespace Giral;

/// <summary>Controls how scroll position is preserved across collection updates.</summary>
public enum ScrollPreservation
{
    None,
    AnchorItem,
    Offset
}

/// <summary>A captured scroll position and optional item key for restoring scroll state.</summary>
public sealed class CollectionScrollState
{
    internal CollectionScrollState(object? anchorKey, uint position, double verticalValue, double horizontalValue)
    {
        AnchorKey = anchorKey;
        Position = position;
        VerticalValue = verticalValue;
        HorizontalValue = horizontalValue;
    }

    public object? AnchorKey { get; }
    public uint Position { get; }
    public double VerticalValue { get; }
    public double HorizontalValue { get; }
}

/// <summary>Represents a UI surface capable of presenting a bound collection.</summary>
public interface IItemsSurface
{
    Gtk.Widget Widget { get; }
}

/// <summary>Describes mount operations for a non-virtualized container surface.</summary>
public sealed class ContainerItemsSurface : IItemsSurface
{
    public ContainerItemsSurface(
        Gtk.Widget widget,
        Action<Gtk.Widget> append,
        Action<Gtk.Widget> remove,
        Action<Gtk.Widget, Gtk.Widget?>? reorderAfter = null,
        Action<Gtk.Widget, int>? insertAt = null)
    {
        Widget = widget ?? throw new ArgumentNullException(nameof(widget));
        Append = append ?? throw new ArgumentNullException(nameof(append));
        Remove = remove ?? throw new ArgumentNullException(nameof(remove));
        ReorderAfter = reorderAfter;
        InsertAt = insertAt;
    }

    public Gtk.Widget Widget { get; }
    internal Action<Gtk.Widget> Append { get; }
    internal Action<Gtk.Widget> Remove { get; }
    internal Action<Gtk.Widget, Gtk.Widget?>? ReorderAfter { get; }
    internal Action<Gtk.Widget, int>? InsertAt { get; }
}

internal sealed class ColumnTemplateRegistration<T> where T : class
{
    public Gtk.ColumnViewColumn? ExistingColumn { get; init; }
    public string? Title { get; init; }
    public bool? Expand { get; init; }
    public bool? Resizable { get; init; }
    public int? FixedWidth { get; init; }
    public string? Id { get; init; }
    public required ItemTemplateSpec<T> Template { get; init; }
    public Comparison<T>? SortBy { get; init; }
}

internal interface ICollectionSurfaceAdapter<T> : IDisposable where T : class
{
    Gtk.Widget Widget { get; }
    Gtk.Adjustment? VerticalAdjustment { get; }
    Gtk.Adjustment? HorizontalAdjustment { get; }
    Gtk.ListItemFactory? PrimaryFactory { get; }
    Gtk.Sorter? SurfaceSorter { get; }

    void PrepareSort(LifetimeScope lifetime);
    void Attach(
        ViewContext context,
        Gio.ListModel presentedModel,
        Gtk.SelectionModel? selectionModel,
        ItemSelectionMode selectionMode,
        ItemTemplateSpec<T>? itemTemplate,
        ItemTemplateSpec<T>? headerTemplate,
        ItemSlotOptions<T> slotOptions,
        IItemsCollectionContext collectionContext,
        Action<T>? onActivate);
    void ScrollTo(uint position, bool select, bool focus);
    CollectionScrollState CaptureScroll(Func<uint, object?> keyAtPosition);
    void RestoreScroll(CollectionScrollState state, Func<object, uint?> findKeyPosition, ScrollPreservation mode, bool onlyIfMoved = false);
}

internal static class SurfaceScrollHelper
{
    public static Gtk.ScrolledWindow? FindAncestorScrolledWindow(Gtk.Widget widget)
    {
        for (var current = widget.GetParent(); current is not null; current = current.GetParent())
        {
            if (current is Gtk.ScrolledWindow scroller)
                return scroller;
        }
        return null;
    }

    public static void RestoreAdjustmentValue(Gtk.Adjustment? adjustment, double value)
    {
        if (adjustment is null)
            return;
        var lower = adjustment.GetLower();
        var max = Math.Max(lower, adjustment.GetUpper() - adjustment.GetPageSize());
        var clamped = Math.Clamp(value, lower, max);
        if (Math.Abs(adjustment.GetValue() - clamped) > 0.01)
            adjustment.SetValue(clamped);
    }

    public static Gtk.ListScrollFlags BuildScrollFlags(bool select, bool focus)
    {
        var flags = Gtk.ListScrollFlags.None;
        if (select)
            flags |= Gtk.ListScrollFlags.Select;
        if (focus)
            flags |= Gtk.ListScrollFlags.Focus;
        return flags;
    }

    public static T? ResolveItemAt<T>(Gio.ListModel? model, uint position) where T : class
    {
        if (model is null || position >= model.GetNItems())
            return null;
        return model.GetObject(position) is CollectionRow row && row.Item is T item ? item : null;
    }
}

internal sealed class ListViewSurfaceAdapter<T>(Gtk.ListView listView) : ICollectionSurfaceAdapter<T> where T : class
{
    private ItemFactoryController<T>? factoryController;
    private ItemFactoryController<T>? headerController;
    private IItemTemplateFactory<T>? externalFactory;
    private Gio.ListModel? presentedModel;
    private Action<T>? onActivate;
    private bool attachedToExistingFactory;
    private bool disposed;

    public Gtk.Widget Widget => listView;
    public Gtk.Adjustment? VerticalAdjustment => listView.GetVadjustment() ?? SurfaceScrollHelper.FindAncestorScrolledWindow(listView)?.GetVadjustment();
    public Gtk.Adjustment? HorizontalAdjustment => listView.GetHadjustment() ?? SurfaceScrollHelper.FindAncestorScrolledWindow(listView)?.GetHadjustment();
    public Gtk.ListItemFactory? PrimaryFactory => listView.GetFactory();
    public Gtk.Sorter? SurfaceSorter => null;

    public void PrepareSort(LifetimeScope lifetime) { }

    public void Attach(
        ViewContext context,
        Gio.ListModel presentedModel,
        Gtk.SelectionModel? selectionModel,
        ItemSelectionMode selectionMode,
        ItemTemplateSpec<T>? itemTemplate,
        ItemTemplateSpec<T>? headerTemplate,
        ItemSlotOptions<T> slotOptions,
        IItemsCollectionContext collectionContext,
        Action<T>? onActivate)
    {
        this.presentedModel = presentedModel;
        this.onActivate = onActivate;

        if (itemTemplate is not null)
        {
            factoryController = new ItemFactoryController<T>(
                context,
                itemTemplate,
                collectionContext,
                () => this.presentedModel,
                slotOptions);
            listView.SetFactory(factoryController.AttachNewFactory());
        }
        else if (listView.GetFactory() is IItemTemplateFactory<T> existingFactory)
        {
            externalFactory = existingFactory;
            attachedToExistingFactory = true;
            existingFactory.AttachContext(context);
            existingFactory.Bridge.BindOptions(
                collectionContext,
                () => this.presentedModel,
                slotOptions.ActionRegistrations,
                slotOptions.ActionPrefix,
                slotOptions.OnPositionBound,
                slotOptions.ConfigureReorder);
        }
        else
        {
            throw new InvalidOperationException("An item template must be configured via .Template<TView>() or a Blueprint factory.");
        }

        if (headerTemplate is not null)
        {
            headerController = new ItemFactoryController<T>(
                context,
                headerTemplate,
                collectionContext,
                () => this.presentedModel,
                slotOptions);
            listView.SetHeaderFactory(headerController.AttachNewFactory());
        }

        listView.SetModel(selectionModel);
        if (onActivate is not null)
            listView.OnActivate += OnListActivate;
    }

    private void OnListActivate(Gtk.ListView sender, Gtk.ListView.ActivateSignalArgs args)
    {
        if (disposed)
            return;
        if (SurfaceScrollHelper.ResolveItemAt<T>(presentedModel, args.Position) is { } item)
            onActivate?.Invoke(item);
    }

    public void ScrollTo(uint position, bool select, bool focus)
    {
        if (disposed || presentedModel is null || position >= presentedModel.GetNItems())
            return;
        listView.ScrollTo(position, SurfaceScrollHelper.BuildScrollFlags(select, focus), null);
    }

    public CollectionScrollState CaptureScroll(Func<uint, object?> keyAtPosition)
    {
        var anchorPos = factoryController?.GetMinBoundPosition(listView)
            ?? externalFactory?.Bridge.GetMinBoundPosition(listView)
            ?? Gtk.Constants.INVALID_LIST_POSITION;
        var key = anchorPos != Gtk.Constants.INVALID_LIST_POSITION ? keyAtPosition(anchorPos) : null;
        return new CollectionScrollState(
            key,
            anchorPos,
            VerticalAdjustment?.GetValue() ?? 0,
            HorizontalAdjustment?.GetValue() ?? 0);
    }

    public void RestoreScroll(CollectionScrollState state, Func<object, uint?> findKeyPosition, ScrollPreservation mode, bool onlyIfMoved = false)
    {
        if (disposed || presentedModel is null || mode == ScrollPreservation.None)
            return;

        if (mode == ScrollPreservation.AnchorItem && state.AnchorKey is not null)
        {
            var newPos = findKeyPosition(state.AnchorKey);
            if (newPos is { } pos && pos < presentedModel.GetNItems())
            {
                if (pos == state.Position)
                {
                    if (onlyIfMoved)
                        return;
                }
                else
                {
                    listView.ScrollTo(pos, Gtk.ListScrollFlags.None, null);
                    return;
                }
            }
        }

        SurfaceScrollHelper.RestoreAdjustmentValue(VerticalAdjustment, state.VerticalValue);
        SurfaceScrollHelper.RestoreAdjustmentValue(HorizontalAdjustment, state.HorizontalValue);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (onActivate is not null)
        {
            try { listView.OnActivate -= OnListActivate; } catch { }
            onActivate = null;
        }
        try { listView.SetModel(null); } catch { }
        if (!attachedToExistingFactory)
        {
            try { listView.SetFactory(null); } catch { }
        }
        if (headerController is not null)
        {
            try { listView.SetHeaderFactory(null); } catch { }
        }
        factoryController?.Detach();
        headerController?.Detach();
        factoryController = null;
        headerController = null;
        externalFactory = null;
        presentedModel = null;
    }
}

internal sealed class GridViewSurfaceAdapter<T>(Gtk.GridView gridView) : ICollectionSurfaceAdapter<T> where T : class
{
    private ItemFactoryController<T>? factoryController;
    private IItemTemplateFactory<T>? externalFactory;
    private Gio.ListModel? presentedModel;
    private Action<T>? onActivate;
    private bool attachedToExistingFactory;
    private bool disposed;

    public Gtk.Widget Widget => gridView;
    public Gtk.Adjustment? VerticalAdjustment => gridView.GetVadjustment() ?? SurfaceScrollHelper.FindAncestorScrolledWindow(gridView)?.GetVadjustment();
    public Gtk.Adjustment? HorizontalAdjustment => gridView.GetHadjustment() ?? SurfaceScrollHelper.FindAncestorScrolledWindow(gridView)?.GetHadjustment();
    public Gtk.ListItemFactory? PrimaryFactory => gridView.GetFactory();
    public Gtk.Sorter? SurfaceSorter => null;

    public void PrepareSort(LifetimeScope lifetime) { }

    public void Attach(
        ViewContext context,
        Gio.ListModel presentedModel,
        Gtk.SelectionModel? selectionModel,
        ItemSelectionMode selectionMode,
        ItemTemplateSpec<T>? itemTemplate,
        ItemTemplateSpec<T>? headerTemplate,
        ItemSlotOptions<T> slotOptions,
        IItemsCollectionContext collectionContext,
        Action<T>? onActivate)
    {
        this.presentedModel = presentedModel;
        this.onActivate = onActivate;

        if (itemTemplate is not null)
        {
            factoryController = new ItemFactoryController<T>(
                context,
                itemTemplate,
                collectionContext,
                () => this.presentedModel,
                slotOptions);
            gridView.SetFactory(factoryController.AttachNewFactory());
        }
        else if (gridView.GetFactory() is IItemTemplateFactory<T> existingFactory)
        {
            externalFactory = existingFactory;
            attachedToExistingFactory = true;
            existingFactory.AttachContext(context);
            existingFactory.Bridge.BindOptions(
                collectionContext,
                () => this.presentedModel,
                slotOptions.ActionRegistrations,
                slotOptions.ActionPrefix,
                slotOptions.OnPositionBound,
                slotOptions.ConfigureReorder);
        }
        else
        {
            throw new InvalidOperationException("An item template must be configured via .Template<TView>() or a Blueprint factory.");
        }

        gridView.SetModel(selectionModel);
        if (onActivate is not null)
            gridView.OnActivate += OnGridActivate;
    }

    private void OnGridActivate(Gtk.GridView sender, Gtk.GridView.ActivateSignalArgs args)
    {
        if (disposed)
            return;
        if (SurfaceScrollHelper.ResolveItemAt<T>(presentedModel, args.Position) is { } item)
            onActivate?.Invoke(item);
    }

    public void ScrollTo(uint position, bool select, bool focus)
    {
        if (disposed || presentedModel is null || position >= presentedModel.GetNItems())
            return;
        gridView.ScrollTo(position, SurfaceScrollHelper.BuildScrollFlags(select, focus), null);
    }

    public CollectionScrollState CaptureScroll(Func<uint, object?> keyAtPosition)
    {
        var anchorPos = factoryController?.GetMinBoundPosition(gridView)
            ?? externalFactory?.Bridge.GetMinBoundPosition(gridView)
            ?? Gtk.Constants.INVALID_LIST_POSITION;
        var key = anchorPos != Gtk.Constants.INVALID_LIST_POSITION ? keyAtPosition(anchorPos) : null;
        return new CollectionScrollState(
            key,
            anchorPos,
            VerticalAdjustment?.GetValue() ?? 0,
            HorizontalAdjustment?.GetValue() ?? 0);
    }

    public void RestoreScroll(CollectionScrollState state, Func<object, uint?> findKeyPosition, ScrollPreservation mode, bool onlyIfMoved = false)
    {
        if (disposed || presentedModel is null || mode == ScrollPreservation.None)
            return;

        if (mode == ScrollPreservation.AnchorItem && state.AnchorKey is not null)
        {
            var newPos = findKeyPosition(state.AnchorKey);
            if (newPos is { } pos && pos < presentedModel.GetNItems())
            {
                if (pos == state.Position)
                {
                    if (onlyIfMoved)
                        return;
                }
                else
                {
                    gridView.ScrollTo(pos, Gtk.ListScrollFlags.None, null);
                    return;
                }
            }
        }

        SurfaceScrollHelper.RestoreAdjustmentValue(VerticalAdjustment, state.VerticalValue);
        SurfaceScrollHelper.RestoreAdjustmentValue(HorizontalAdjustment, state.HorizontalValue);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (onActivate is not null)
        {
            try { gridView.OnActivate -= OnGridActivate; } catch { }
            onActivate = null;
        }
        try { gridView.SetModel(null); } catch { }
        if (!attachedToExistingFactory)
        {
            try { gridView.SetFactory(null); } catch { }
        }
        factoryController?.Detach();
        factoryController = null;
        externalFactory = null;
        presentedModel = null;
    }
}

internal sealed class ColumnViewSurfaceAdapter<T>(
    Gtk.ColumnView columnView,
    IReadOnlyList<ColumnTemplateRegistration<T>> columns) : ICollectionSurfaceAdapter<T> where T : class
{
    private readonly List<ItemFactoryController<T>> controllers = [];
    private readonly List<Gtk.ColumnViewColumn> createdColumns = [];
    private readonly List<(Gtk.ColumnViewColumn Column, Action Detach)> columnSorters = [];
    private ItemFactoryController<T>? headerController;
    private Gio.ListModel? presentedModel;
    private Action<T>? onActivate;
    private bool hasColumnSorters;
    private bool disposed;

    public Gtk.Widget Widget => columnView;
    public Gtk.Adjustment? VerticalAdjustment => columnView.GetVadjustment() ?? SurfaceScrollHelper.FindAncestorScrolledWindow(columnView)?.GetVadjustment();
    public Gtk.Adjustment? HorizontalAdjustment => columnView.GetHadjustment() ?? SurfaceScrollHelper.FindAncestorScrolledWindow(columnView)?.GetHadjustment();
    public Gtk.ListItemFactory? PrimaryFactory => controllers.Count > 0 ? createdColumns.FirstOrDefault()?.GetFactory() ?? columns.FirstOrDefault()?.ExistingColumn?.GetFactory() : null;
    public Gtk.Sorter? SurfaceSorter => hasColumnSorters ? columnView.GetSorter() : null;

    public void PrepareSort(LifetimeScope lifetime)
    {
        foreach (var reg in columns)
        {
            var col = reg.ExistingColumn ?? EnsureCreatedColumn(reg);
            if (reg.SortBy is not null)
            {
                hasColumnSorters = true;
                var sorter = CollectionTransforms.CreateSorter(reg.SortBy, lifetime, out var detach);
                col.SetSorter(sorter);
                columnSorters.Add((col, detach));
            }
        }
    }

    public void Attach(
        ViewContext context,
        Gio.ListModel presentedModel,
        Gtk.SelectionModel? selectionModel,
        ItemSelectionMode selectionMode,
        ItemTemplateSpec<T>? itemTemplate,
        ItemTemplateSpec<T>? headerTemplate,
        ItemSlotOptions<T> slotOptions,
        IItemsCollectionContext collectionContext,
        Action<T>? onActivate)
    {
        if (columns.Count == 0)
            throw new InvalidOperationException("Gtk.ColumnView requires at least one column template configured via .Column(...).");

        this.presentedModel = presentedModel;
        this.onActivate = onActivate;

        var first = true;
        foreach (var reg in columns)
        {
            var column = reg.ExistingColumn ?? EnsureCreatedColumn(reg);
            var controller = new ItemFactoryController<T>(
                context,
                reg.Template,
                collectionContext,
                () => this.presentedModel,
                first ? slotOptions : CreateSecondarySlotOptions(slotOptions));
            first = false;
            controllers.Add(controller);
            column.SetFactory(controller.AttachNewFactory());
        }

        if (headerTemplate is not null)
        {
            headerController = new ItemFactoryController<T>(
                context,
                headerTemplate,
                collectionContext,
                () => this.presentedModel,
                slotOptions);
            columnView.SetHeaderFactory(headerController.AttachNewFactory());
        }

        columnView.SetModel(selectionModel);
        if (onActivate is not null)
            columnView.OnActivate += OnColumnViewActivate;
    }

    private Gtk.ColumnViewColumn EnsureCreatedColumn(ColumnTemplateRegistration<T> reg)
    {
        foreach (var existing in createdColumns)
        {
            if (reg.Id is not null && existing.GetId() == reg.Id)
                return existing;
        }
        var col = Gtk.ColumnViewColumn.New(reg.Title, null);
        if (reg.Expand is { } expand) col.SetExpand(expand);
        if (reg.Resizable is { } resizable) col.SetResizable(resizable);
        if (reg.FixedWidth is { } width) col.SetFixedWidth(width);
        if (reg.Id is not null) col.SetId(reg.Id);
        createdColumns.Add(col);
        columnView.AppendColumn(col);
        return col;
    }

    private static ItemSlotOptions<T> CreateSecondarySlotOptions(ItemSlotOptions<T> source)
    {
        var copy = new ItemSlotOptions<T>
        {
            ActionPrefix = source.ActionPrefix,
            ConfigureReorder = source.ConfigureReorder
        };
        copy.ActionRegistrations.AddRange(source.ActionRegistrations);
        return copy;
    }

    private void OnColumnViewActivate(Gtk.ColumnView sender, Gtk.ColumnView.ActivateSignalArgs args)
    {
        if (disposed)
            return;
        if (SurfaceScrollHelper.ResolveItemAt<T>(presentedModel, args.Position) is { } item)
            onActivate?.Invoke(item);
    }

    public void ScrollTo(uint position, bool select, bool focus)
    {
        if (disposed || presentedModel is null || position >= presentedModel.GetNItems())
            return;
        columnView.ScrollTo(position, null, SurfaceScrollHelper.BuildScrollFlags(select, focus), null);
    }

    public CollectionScrollState CaptureScroll(Func<uint, object?> keyAtPosition)
    {
        var anchorPos = controllers.FirstOrDefault()?.GetMinBoundPosition(columnView)
            ?? Gtk.Constants.INVALID_LIST_POSITION;
        var key = anchorPos != Gtk.Constants.INVALID_LIST_POSITION ? keyAtPosition(anchorPos) : null;
        return new CollectionScrollState(
            key,
            anchorPos,
            VerticalAdjustment?.GetValue() ?? 0,
            HorizontalAdjustment?.GetValue() ?? 0);
    }

    public void RestoreScroll(CollectionScrollState state, Func<object, uint?> findKeyPosition, ScrollPreservation mode, bool onlyIfMoved = false)
    {
        if (disposed || presentedModel is null || mode == ScrollPreservation.None)
            return;

        if (mode == ScrollPreservation.AnchorItem && state.AnchorKey is not null)
        {
            var newPos = findKeyPosition(state.AnchorKey);
            if (newPos is { } pos && pos < presentedModel.GetNItems())
            {
                if (pos == state.Position)
                {
                    if (onlyIfMoved)
                        return;
                }
                else
                {
                    columnView.ScrollTo(pos, null, Gtk.ListScrollFlags.None, null);
                    return;
                }
            }
        }

        SurfaceScrollHelper.RestoreAdjustmentValue(VerticalAdjustment, state.VerticalValue);
        SurfaceScrollHelper.RestoreAdjustmentValue(HorizontalAdjustment, state.HorizontalValue);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (onActivate is not null)
        {
            try { columnView.OnActivate -= OnColumnViewActivate; } catch { }
            onActivate = null;
        }
        try { columnView.SetModel(null); } catch { }
        foreach (var (col, detach) in columnSorters)
        {
            try { col.SetSorter(null); } catch { }
            try { detach(); } catch { }
        }
        columnSorters.Clear();

        foreach (var reg in columns)
        {
            if (reg.ExistingColumn is { } existing)
                try { existing.SetFactory(null); } catch { }
        }
        foreach (var col in createdColumns)
        {
            try { col.SetFactory(null); } catch { }
            try { columnView.RemoveColumn(col); } catch { }
        }
        createdColumns.Clear();

        if (headerController is not null)
        {
            try { columnView.SetHeaderFactory(null); } catch { }
            headerController.Detach();
            headerController = null;
        }
        foreach (var controller in controllers)
            controller.Detach();
        controllers.Clear();
        presentedModel = null;
    }
}

internal sealed class EagerSurfaceAdapter<T> : ICollectionSurfaceAdapter<T> where T : class
{
    private readonly ContainerItemsSurface surface;
    private readonly Gtk.ListBox? listBox;
    private readonly Gtk.FlowBox? flowBox;
    private readonly List<Entry> entries = new();
    private readonly ConditionalWeakTable<Gtk.Widget, Gtk.ListBoxRow>? listBoxRows;
    private readonly ConditionalWeakTable<Gtk.Widget, Gtk.FlowBoxChild>? flowBoxChildren;
    private ViewContext? ownerContext;
    private Gio.ListModel? presentedModel;
    private Gtk.SelectionModel? selectionModel;
    private ItemTemplateSpec<T>? itemTemplate;
    private ItemSlotOptions<T>? slotOptions;
    private IItemsCollectionContext? collectionContext;
    private Action<T>? onActivate;
    private ItemSelectionMode selectionMode;
    private bool syncingSelection;
    private bool disposed;

    public EagerSurfaceAdapter(ContainerItemsSurface surface)
    {
        this.surface = surface;
    }

    public EagerSurfaceAdapter(Gtk.ListBox listBox)
    {
        this.listBox = listBox;
        listBoxRows = new ConditionalWeakTable<Gtk.Widget, Gtk.ListBoxRow>();
        surface = new ContainerItemsSurface(
            listBox,
            w => listBox.Append(GetOrWrapListBoxRow(w)),
            w => { if (listBoxRows.TryGetValue(w, out var r)) listBox.Remove(r); },
            null,
            (w, index) => listBox.Insert(GetOrWrapListBoxRow(w), index));
    }

    public EagerSurfaceAdapter(Gtk.FlowBox flowBox)
    {
        this.flowBox = flowBox;
        flowBoxChildren = new ConditionalWeakTable<Gtk.Widget, Gtk.FlowBoxChild>();
        surface = new ContainerItemsSurface(
            flowBox,
            w => flowBox.Append(GetOrWrapFlowBoxChild(w)),
            w => { if (flowBoxChildren.TryGetValue(w, out var c)) flowBox.Remove(c); },
            null,
            (w, index) => flowBox.Insert(GetOrWrapFlowBoxChild(w), index));
    }

    public Gtk.Widget Widget => surface.Widget;
    public Gtk.Adjustment? VerticalAdjustment => SurfaceScrollHelper.FindAncestorScrolledWindow(Widget)?.GetVadjustment();
    public Gtk.Adjustment? HorizontalAdjustment => SurfaceScrollHelper.FindAncestorScrolledWindow(Widget)?.GetHadjustment();
    public Gtk.ListItemFactory? PrimaryFactory => null;
    public Gtk.Sorter? SurfaceSorter => null;

    public void PrepareSort(LifetimeScope lifetime) { }

    private Gtk.ListBoxRow GetOrWrapListBoxRow(Gtk.Widget child) =>
        listBoxRows!.GetValue(child, static widget =>
        {
            var row = Gtk.ListBoxRow.New();
            row.SetChild(widget);
            return row;
        });

    private Gtk.FlowBoxChild GetOrWrapFlowBoxChild(Gtk.Widget child) =>
        flowBoxChildren!.GetValue(child, static widget =>
        {
            var item = Gtk.FlowBoxChild.New();
            item.SetChild(widget);
            return item;
        });

    public void Attach(
        ViewContext context,
        Gio.ListModel presentedModel,
        Gtk.SelectionModel? selectionModel,
        ItemSelectionMode selectionMode,
        ItemTemplateSpec<T>? itemTemplate,
        ItemTemplateSpec<T>? headerTemplate,
        ItemSlotOptions<T> slotOptions,
        IItemsCollectionContext collectionContext,
        Action<T>? onActivate)
    {
        if (itemTemplate is null)
            throw new InvalidOperationException("An item template must be configured via .Template<TView>() or .Template(create, bind).");

        ownerContext = context;
        this.presentedModel = presentedModel;
        this.selectionModel = selectionModel;
        this.selectionMode = selectionMode;
        this.itemTemplate = itemTemplate;
        this.slotOptions = slotOptions;
        this.collectionContext = collectionContext;
        this.onActivate = onActivate;

        presentedModel.OnItemsChanged += OnModelItemsChanged;

        if (listBox is not null)
        {
            listBox.SetSelectionMode(MapSelectionMode(selectionMode));
            listBox.OnSelectedRowsChanged += OnListBoxSelectionChanged;
            if (onActivate is not null)
                listBox.OnRowActivated += OnListBoxRowActivated;
        }
        else if (flowBox is not null)
        {
            flowBox.SetSelectionMode(MapSelectionMode(selectionMode));
            flowBox.OnSelectedChildrenChanged += OnFlowBoxSelectionChanged;
            if (onActivate is not null)
                flowBox.OnChildActivated += OnFlowBoxChildActivated;
        }

        if (selectionModel is not null)
            selectionModel.OnSelectionChanged += OnNativeSelectionChanged;

        Reconcile();
    }

    private static Gtk.SelectionMode MapSelectionMode(ItemSelectionMode mode) => mode switch
    {
        ItemSelectionMode.Single => Gtk.SelectionMode.Single,
        ItemSelectionMode.Multiple => Gtk.SelectionMode.Multiple,
        _ => Gtk.SelectionMode.None
    };

    private void OnModelItemsChanged(Gio.ListModel sender, Gio.ListModel.ItemsChangedSignalArgs args)
    {
        if (disposed)
            return;
        try { Reconcile(); }
        catch (Exception error) { ownerContext?.Lifetime.Report(error, ErrorSubsystem.Collection, "ItemsChanged"); }
    }

    private void Reconcile()
    {
        if (disposed || ownerContext is null || presentedModel is null)
            return;
        ownerContext.Dispatcher.VerifyAccess();

        var count = checked((int)presentedModel.GetNItems());
        var desired = new CollectionRow[count];
        for (var i = 0; i < count; i++)
            desired[i] = presentedModel.GetObject((uint)i) as CollectionRow
                ?? throw new InvalidOperationException("The collection model contains an unexpected native item.");

        var desiredSet = new HashSet<CollectionRow>(desired, ReferenceEqualityComparer.Instance);
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (desiredSet.Contains(entry.Row))
                continue;
            surface.Remove(entry.Widget);
            entries.RemoveAt(i);
            entry.Row.Changed -= entry.Changed;
            entry.DisposeSlot();
        }

        var existingByRow = new Dictionary<CollectionRow, Entry>(entries.Count, ReferenceEqualityComparer.Instance);
        foreach (var entry in entries)
            existingByRow[entry.Row] = entry;

        var nextEntries = new List<Entry>(desired.Length);
        for (var i = 0; i < desired.Length; i++)
        {
            var row = desired[i];
            if (existingByRow.TryGetValue(row, out var existing))
                nextEntries.Add(existing);
            else
                nextEntries.Add(CreateEntry(row, (uint)i, count));
        }

        // Synchronize child order in the underlying container.
        if (surface.ReorderAfter is { } reorderAfter)
        {
            Gtk.Widget? prev = null;
            for (var i = 0; i < nextEntries.Count; i++)
            {
                var entry = nextEntries[i];
                if (!entry.Mounted)
                {
                    surface.Append(entry.Widget);
                    entry.Mounted = true;
                }
                reorderAfter(entry.Widget, prev);
                prev = entry.Widget;
            }
        }
        else if (surface.InsertAt is { } insertAt)
        {
            // Remove only entries whose relative order differs, or insert new entries at their exact index.
            var firstMismatch = 0;
            while (firstMismatch < entries.Count && firstMismatch < nextEntries.Count &&
                   ReferenceEquals(entries[firstMismatch], nextEntries[firstMismatch]))
                firstMismatch++;

            for (var i = entries.Count - 1; i >= firstMismatch; i--)
            {
                if (entries[i].Mounted)
                {
                    surface.Remove(entries[i].Widget);
                    entries[i].Mounted = false;
                }
            }
            for (var i = firstMismatch; i < nextEntries.Count; i++)
            {
                insertAt(nextEntries[i].Widget, i);
                nextEntries[i].Mounted = true;
            }
        }
        else
        {
            var firstMismatch = 0;
            while (firstMismatch < entries.Count && firstMismatch < nextEntries.Count &&
                   ReferenceEquals(entries[firstMismatch], nextEntries[firstMismatch]))
                firstMismatch++;

            for (var i = entries.Count - 1; i >= firstMismatch; i--)
            {
                if (entries[i].Mounted)
                {
                    surface.Remove(entries[i].Widget);
                    entries[i].Mounted = false;
                }
            }
            for (var i = firstMismatch; i < nextEntries.Count; i++)
            {
                surface.Append(nextEntries[i].Widget);
                nextEntries[i].Mounted = true;
            }
        }

        entries.Clear();
        entries.AddRange(nextEntries);

        for (var i = 0; i < entries.Count; i++)
        {
            var pos = (uint)i;
            var selected = selectionModel?.IsSelected(pos) ?? false;
            entries[i].UpdatePositionAndSelection(pos, count, selected);
            slotOptions?.OnPositionBound?.Invoke(pos);
        }

        SyncSelectionFromModel();
    }

    private Entry CreateEntry(CollectionRow row, uint position, int count)
    {
        var itemContext = new ItemContext(collectionContext);
        IManagedItemView<T>? view = null;
        Gtk.Widget widget;
        LifetimeScope? viewLifetime = null;

        if (itemTemplate!.IsViewTemplate)
        {
            viewLifetime = ownerContext!.Lifetime.CreateChild();
            view = itemTemplate.CreateView(ownerContext.Services)
                ?? throw new InvalidOperationException("The item template view factory returned null.");
            view.AttachContext(ownerContext.WithLifetime(viewLifetime).With(itemContext));
            widget = view.CreateRoot()
                ?? throw new InvalidOperationException("The item template view returned a null root widget.");
        }
        else
        {
            widget = itemTemplate.CreateWidget()
                ?? throw new InvalidOperationException("The item template returned a null widget.");
            if (widget is not Gtk.Window)
                widget.InsertActionGroup("__giral_muxer", null);
        }

        var entry = new Entry(row, widget, view, itemContext, viewLifetime) { Position = position };
        slotOptions?.ConfigureReorder?.Invoke(widget, itemContext, () => entry.Position);
        entry.Changed = () => RebindEntry(entry);
        row.Changed += entry.Changed;
        try
        {
            BindEntry(entry, count, selectionModel?.IsSelected(position) ?? false);
        }
        catch
        {
            row.Changed -= entry.Changed;
            entry.DisposeSlot();
            throw;
        }
        return entry;
    }

    private void RebindEntry(Entry entry)
    {
        if (disposed || ownerContext is null || !ownerContext.Lifetime.IsActive)
            return;
        try
        {
            var count = entries.Count;
            BindEntry(entry, count, selectionModel?.IsSelected(entry.Position) ?? false);
        }
        catch (Exception error)
        {
            ownerContext.Lifetime.Report(error, ErrorSubsystem.Collection, "ItemChanged");
        }
    }

    private void BindEntry(Entry entry, int count, bool selected)
    {
        entry.Unbind();
        if (entry.Row.Item is not T item)
            throw new InvalidOperationException("The collection row contains an unexpected item type.");

        if (entry.View is { } view)
        {
            var bindLifetime = view is IInternalViewLifetime internalView
                ? internalView.ActiveBindingLifetime
                : ownerContext!.Lifetime.CreateChild();
            entry.ItemContext.BeginBind(entry.Widget, bindLifetime, ownerContext!.Dispatcher, entry.Position, count, selected);
            RegisterItemActions(entry.ItemContext, item, bindLifetime);
            entry.ActivateView(view is IInternalViewLifetime ? null : bindLifetime);
            view.BindItem(item);
        }
        else
        {
            var activation = ownerContext!.Lifetime.CreateChild();
            entry.ItemContext.BeginBind(entry.Widget, activation, ownerContext.Dispatcher, entry.Position, count, selected);
            RegisterItemActions(entry.ItemContext, item, activation);
            var typedContext = new ItemContext<T>(
                item,
                () => entry.Position,
                activation,
                ownerContext.Dispatcher,
                entry.ItemContext);
            entry.ActivateWidget(activation, typedContext);
            typedContext.BeginBindBatch();
            itemTemplate!.BindWidget(entry.Widget, typedContext);
            typedContext.EndBindBatch();
        }
    }

    private void RegisterItemActions(ItemContext itemContext, T item, LifetimeScope bindLifetime)
    {
        if (slotOptions is null || slotOptions.ActionRegistrations.Count == 0)
            return;
        var scope = itemContext.Actions(slotOptions.ActionPrefix);
        foreach (var register in slotOptions.ActionRegistrations)
            register(scope, item, bindLifetime);
    }

    private void OnNativeSelectionChanged(Gtk.SelectionModel sender, Gtk.SelectionModel.SelectionChangedSignalArgs args)
    {
        if (disposed || syncingSelection)
            return;
        SyncSelectionFromModel();
    }

    private void SyncSelectionFromModel()
    {
        if (selectionModel is null || syncingSelection)
            return;
        syncingSelection = true;
        try
        {
            if (listBox is not null)
            {
                listBox.UnselectAll();
                for (var i = 0; i < entries.Count; i++)
                {
                    var selected = selectionModel.IsSelected((uint)i);
                    entries[i].ItemContext.UpdateSelected(selected);
                    if (selected && listBoxRows!.TryGetValue(entries[i].Widget, out var row))
                        listBox.SelectRow(row);
                }
            }
            else if (flowBox is not null)
            {
                flowBox.UnselectAll();
                for (var i = 0; i < entries.Count; i++)
                {
                    var selected = selectionModel.IsSelected((uint)i);
                    entries[i].ItemContext.UpdateSelected(selected);
                    if (selected && flowBoxChildren!.TryGetValue(entries[i].Widget, out var child))
                        flowBox.SelectChild(child);
                }
            }
            else
            {
                for (var i = 0; i < entries.Count; i++)
                    entries[i].ItemContext.UpdateSelected(selectionModel.IsSelected((uint)i));
            }
        }
        finally
        {
            syncingSelection = false;
        }
    }

    private void OnListBoxSelectionChanged(Gtk.ListBox sender, EventArgs args)
    {
        if (disposed || syncingSelection || selectionModel is null || selectionMode == ItemSelectionMode.None)
            return;
        syncingSelection = true;
        try
        {
            var count = (uint)entries.Count;
            using var selected = Gtk.Bitset.NewEmpty();
            using var mask = Gtk.Bitset.NewRange(0, count);
            for (var i = 0; i < entries.Count; i++)
            {
                var isSelected = listBoxRows!.TryGetValue(entries[i].Widget, out var row) && row.IsSelected();
                entries[i].ItemContext.UpdateSelected(isSelected);
                if (isSelected)
                    selected.Add((uint)i);
            }
            selectionModel.SetSelection(selected, mask);
        }
        finally
        {
            syncingSelection = false;
        }
    }

    private void OnFlowBoxSelectionChanged(Gtk.FlowBox sender, EventArgs args)
    {
        if (disposed || syncingSelection || selectionModel is null || selectionMode == ItemSelectionMode.None)
            return;
        syncingSelection = true;
        try
        {
            var count = (uint)entries.Count;
            using var selected = Gtk.Bitset.NewEmpty();
            using var mask = Gtk.Bitset.NewRange(0, count);
            for (var i = 0; i < entries.Count; i++)
            {
                var isSelected = flowBoxChildren!.TryGetValue(entries[i].Widget, out var child) && child.IsSelected();
                entries[i].ItemContext.UpdateSelected(isSelected);
                if (isSelected)
                    selected.Add((uint)i);
            }
            selectionModel.SetSelection(selected, mask);
        }
        finally
        {
            syncingSelection = false;
        }
    }

    private void OnListBoxRowActivated(Gtk.ListBox sender, Gtk.ListBox.RowActivatedSignalArgs args)
    {
        if (disposed || onActivate is null)
            return;
        var index = args.Row.GetIndex();
        if (index >= 0 && index < entries.Count && entries[index].Row.Item is T item)
            onActivate(item);
    }

    private void OnFlowBoxChildActivated(Gtk.FlowBox sender, Gtk.FlowBox.ChildActivatedSignalArgs args)
    {
        if (disposed || onActivate is null)
            return;
        var index = args.Child.GetIndex();
        if (index >= 0 && index < entries.Count && entries[index].Row.Item is T item)
            onActivate(item);
    }

    public void ScrollTo(uint position, bool select, bool focus)
    {
        if (disposed || position >= (uint)entries.Count)
            return;
        var entry = entries[(int)position];
        if (select && selectionModel is not null)
            selectionModel.SelectItem(position, selectionMode == ItemSelectionMode.Single);
        if (focus)
            entry.Widget.GrabFocus();
        if (VerticalAdjustment is { } vadj && entry.Widget.ComputeBounds(Widget, out var bounds))
        {
            using (bounds)
                SurfaceScrollHelper.RestoreAdjustmentValue(vadj, bounds.GetY());
        }
    }

    public CollectionScrollState CaptureScroll(Func<uint, object?> keyAtPosition)
    {
        var vValue = VerticalAdjustment?.GetValue() ?? 0;
        var hValue = HorizontalAdjustment?.GetValue() ?? 0;
        uint anchorPos = 0;
        if (entries.Count > 0)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i].Widget.ComputeBounds(Widget, out var bounds))
                {
                    using (bounds)
                    {
                        if (bounds.GetY() + bounds.GetHeight() > vValue)
                        {
                            anchorPos = (uint)i;
                            break;
                        }
                    }
                }
            }
        }
        var key = entries.Count > 0 ? keyAtPosition(anchorPos) : null;
        return new CollectionScrollState(key, anchorPos, vValue, hValue);
    }

    public void RestoreScroll(CollectionScrollState state, Func<object, uint?> findKeyPosition, ScrollPreservation mode, bool onlyIfMoved = false)
    {
        if (disposed || mode == ScrollPreservation.None)
            return;
        if (mode == ScrollPreservation.AnchorItem && state.AnchorKey is not null &&
            findKeyPosition(state.AnchorKey) is { } pos && pos < (uint)entries.Count)
        {
            if (pos == state.Position)
            {
                if (onlyIfMoved)
                    return;
            }
            else
            {
                ScrollTo(pos, select: false, focus: false);
                return;
            }
        }
        SurfaceScrollHelper.RestoreAdjustmentValue(VerticalAdjustment, state.VerticalValue);
        SurfaceScrollHelper.RestoreAdjustmentValue(HorizontalAdjustment, state.HorizontalValue);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (presentedModel is not null)
        {
            try { presentedModel.OnItemsChanged -= OnModelItemsChanged; } catch { }
        }
        if (selectionModel is not null)
        {
            try { selectionModel.OnSelectionChanged -= OnNativeSelectionChanged; } catch { }
        }
        if (listBox is not null)
        {
            try { listBox.OnSelectedRowsChanged -= OnListBoxSelectionChanged; } catch { }
            if (onActivate is not null)
                try { listBox.OnRowActivated -= OnListBoxRowActivated; } catch { }
        }
        if (flowBox is not null)
        {
            try { flowBox.OnSelectedChildrenChanged -= OnFlowBoxSelectionChanged; } catch { }
            if (onActivate is not null)
                try { flowBox.OnChildActivated -= OnFlowBoxChildActivated; } catch { }
        }
        foreach (var entry in entries)
        {
            try { if (entry.Mounted) surface.Remove(entry.Widget); } catch { }
            try { entry.Row.Changed -= entry.Changed; } catch { }
            try { entry.DisposeSlot(); } catch { }
        }
        entries.Clear();
        presentedModel = null;
        selectionModel = null;
        onActivate = null;
    }

    private sealed class Entry(
        CollectionRow row,
        Gtk.Widget widget,
        IManagedItemView<T>? view,
        ItemContext itemContext,
        LifetimeScope? viewLifetime)
    {
        private LifetimeScope? activation;
        private ItemContext<T>? widgetContext;

        public CollectionRow Row { get; } = row;
        public Gtk.Widget Widget { get; } = widget;
        public IManagedItemView<T>? View { get; } = view;
        public ItemContext ItemContext { get; } = itemContext;
        public LifetimeScope? ViewLifetime { get; } = viewLifetime;
        public uint Position { get; set; }
        public bool Mounted { get; set; }
        public Action? Changed { get; set; }

        public void ActivateView(LifetimeScope? externalBindScope) => activation = externalBindScope;

        public void ActivateWidget(LifetimeScope scope, ItemContext<T> typedContext)
        {
            activation = scope;
            widgetContext = typedContext;
        }

        public void UpdatePositionAndSelection(uint pos, int count, bool selected)
        {
            Position = pos;
            ItemContext.UpdateState(pos, count, selected, notify: true);
        }

        public void Unbind()
        {
            View?.UnbindItem();
            ItemContext.EndBind();
            widgetContext?.Clear();
            widgetContext = null;
            var previous = activation;
            activation = null;
            previous?.Retire();
        }

        public void DisposeSlot()
        {
            Unbind();
            ItemContext.Dispose();
            View?.Retire();
            ViewLifetime?.Retire();
        }
    }
}
