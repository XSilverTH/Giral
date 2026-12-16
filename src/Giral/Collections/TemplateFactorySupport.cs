using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral.Internal
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface ITemplateFactoryBridge<T> where T : class
    {
        int BoundSlotCount { get; }
        uint? GetMinBoundPosition(Gtk.Widget? viewport);
        void BindOptions(
            IItemsCollectionContext? collectionContext,
            Func<Gio.ListModel?> getPresentedModel,
            IReadOnlyList<Action<ActionScope, T, LifetimeScope>> actions,
            string actionPrefix,
            Action<uint>? onPositionBound,
            Action<Gtk.Widget, ItemContext, Func<uint>>? configureReorder);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class TemplateFactoryAdapter<T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>
        : ITemplateFactoryBridge<T>
        where T : class
        where TView : class, IManagedItemView<T>
    {
        private Gtk.SignalListItemFactory? ownerFactory;
        private ViewContext? context;
        private ItemFactoryController<T>? controller;

        int ITemplateFactoryBridge<T>.BoundSlotCount => controller?.GetBoundSlotCount() ?? 0;

        uint? ITemplateFactoryBridge<T>.GetMinBoundPosition(Gtk.Widget? viewport) =>
            controller?.GetMinBoundPosition(viewport);

        public void AttachContext(Gtk.SignalListItemFactory factory, ViewContext viewContext)
        {
            ArgumentNullException.ThrowIfNull(factory);
            ArgumentNullException.ThrowIfNull(viewContext);
            ownerFactory = factory;
            if (controller is not null)
                return;
            context = viewContext;
            controller = new ItemFactoryController<T>(viewContext, ItemTemplateSpec<T>.FromView<TView>());
            controller.AttachToFactory(factory);
        }

        void ITemplateFactoryBridge<T>.BindOptions(
            IItemsCollectionContext? collectionContext,
            Func<Gio.ListModel?> getPresentedModel,
            IReadOnlyList<Action<ActionScope, T, LifetimeScope>> actions,
            string actionPrefix,
            Action<uint>? onPositionBound,
            Action<Gtk.Widget, ItemContext, Func<uint>>? configureReorder)
        {
            var options = new ItemSlotOptions<T>
            {
                ActionPrefix = actionPrefix,
                OnPositionBound = onPositionBound,
                ConfigureReorder = configureReorder
            };
            options.ActionRegistrations.AddRange(actions);

            if (controller is null)
            {
                if (ownerFactory is null || context is null)
                    throw new InvalidOperationException("The native template factory has not been attached to a ViewContext.");
                controller = new ItemFactoryController<T>(context, ItemTemplateSpec<T>.FromView<TView>(), collectionContext, getPresentedModel, options);
                controller.AttachToFactory(ownerFactory);
                return;
            }
            controller.UpdateRuntimeOptions(collectionContext, getPresentedModel, options);
        }
    }
}

namespace Giral
{

/// <summary>Implemented by generated native item-template factories instantiated from Blueprint.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IContextAttachedFactory
{
    void AttachContext(ViewContext context);
}

/// <summary>A native item-template factory bound to a specific managed item type.</summary>
public interface IItemTemplateFactory<T> : IContextAttachedFactory where T : class
{
    Gtk.ListItemFactory NativeFactory { get; }
    [EditorBrowsable(EditorBrowsableState.Never)]
    Internal.ITemplateFactoryBridge<T> Bridge { get; }
}

internal sealed class ItemSlotOptions<T> where T : class
{
    public string ActionPrefix { get; set; } = "item";
    public List<Action<ActionScope, T, LifetimeScope>> ActionRegistrations { get; } = [];
    public Action<uint>? OnPositionBound { get; set; }
    public Action<Gtk.Widget, ItemContext, Func<uint>>? ConfigureReorder { get; set; }
}

internal interface IListItemSlot
{
    GObject.Object NativeObject { get; }
    GObject.Object? Item { get; }
    uint Position { get; }
    bool Selected { get; }
    void SetChild(Gtk.Widget? child);
}

internal sealed class GtkListItemSlot(Gtk.ListItem listItem) : IListItemSlot
{
    public GObject.Object NativeObject => listItem;
    public GObject.Object? Item => listItem.GetItem();
    public uint Position => listItem.GetPosition();
    public bool Selected => listItem.GetSelected();
    public void SetChild(Gtk.Widget? child) => listItem.SetChild(child);
}

internal sealed class GtkColumnViewCellSlot(Gtk.ColumnViewCell cell) : IListItemSlot
{
    public GObject.Object NativeObject => cell;
    public GObject.Object? Item => cell.GetItem();
    public uint Position => cell.GetPosition();
    public bool Selected => cell.GetSelected();
    public void SetChild(Gtk.Widget? child) => cell.SetChild(child);
}

internal sealed class GtkListHeaderSlot(Gtk.ListHeader header) : IListItemSlot
{
    public GObject.Object NativeObject => header;
    public GObject.Object? Item => header.GetItem();
    public uint Position => header.GetStart();
    public bool Selected => false;
    public void SetChild(Gtk.Widget? child) => header.SetChild(child);
}

internal sealed class ItemTemplateSpec<T> where T : class
{
    private readonly Func<IServiceProvider, IManagedItemView<T>>? createView;
    private readonly Func<Gtk.Widget>? createWidget;
    private readonly Action<Gtk.Widget, ItemContext<T>>? bindWidget;

    private ItemTemplateSpec(
        Func<IServiceProvider, IManagedItemView<T>>? createView,
        Func<Gtk.Widget>? createWidget,
        Action<Gtk.Widget, ItemContext<T>>? bindWidget)
    {
        this.createView = createView;
        this.createWidget = createWidget;
        this.bindWidget = bindWidget;
    }

    public static ItemTemplateSpec<T> FromView<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>()
        where TView : class, IManagedItemView<T> =>
        new(static services => ActivatorUtilities.CreateInstance<TView>(services), null, null);

    public static ItemTemplateSpec<T> FromViewFactory<TView>(Func<IServiceProvider, TView> factory)
        where TView : class, IManagedItemView<T>
    {
        ArgumentNullException.ThrowIfNull(factory);
        return new(services => factory(services), null, null);
    }

    public static ItemTemplateSpec<T> FromWidget<TWidget>(
        Func<TWidget> create,
        Action<TWidget, ItemContext<T>> bind)
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(bind);
        return new(null, create, (widget, context) => bind((TWidget)widget, context));
    }

    public static ItemTemplateSpec<T> FromWidgetTemplate<TWidget>(ItemTemplate<T, TWidget> template)
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(template.Create);
        ArgumentNullException.ThrowIfNull(template.Bind);
        return FromWidget(template.Create, template.Bind);
    }

    public bool IsViewTemplate => createView is not null;

    public IManagedItemView<T> CreateView(IServiceProvider services) => createView!(services);

    public Gtk.Widget CreateWidget() => createWidget!();

    public void BindWidget(Gtk.Widget widget, ItemContext<T> context) => bindWidget!(widget, context);
}

internal sealed class ItemFactoryController<T> where T : class
{
    private readonly ViewContext ownerContext;
    private readonly ItemTemplateSpec<T> template;
    private readonly Dictionary<GObject.Object, SlotState> slots = new(ReferenceEqualityComparer.Instance);
    private IItemsCollectionContext? collectionContext;
    private Func<Gio.ListModel?>? getPresentedModel;
    private Gio.ListModel? observedModel;
    private ItemSlotOptions<T> options;
    private Gtk.SignalListItemFactory? factory;
    private FactoryRelay? relay;
    private bool detached;

    public ItemFactoryController(
        ViewContext ownerContext,
        ItemTemplateSpec<T> template,
        IItemsCollectionContext? collectionContext = null,
        Func<Gio.ListModel?>? getPresentedModel = null,
        ItemSlotOptions<T>? options = null)
    {
        this.ownerContext = ownerContext ?? throw new ArgumentNullException(nameof(ownerContext));
        this.template = template ?? throw new ArgumentNullException(nameof(template));
        this.collectionContext = collectionContext;
        this.getPresentedModel = getPresentedModel;
        this.options = options ?? new ItemSlotOptions<T>();
    }

    public Gtk.SignalListItemFactory AttachNewFactory()
    {
        var signalFactory = Gtk.SignalListItemFactory.New();
        AttachToFactory(signalFactory);
        return signalFactory;
    }

    public void AttachToFactory(Gtk.SignalListItemFactory signalFactory)
    {
        ArgumentNullException.ThrowIfNull(signalFactory);
        ownerContext.Dispatcher.VerifyAccess();
        if (factory is not null)
            throw new InvalidOperationException("This template controller is already attached to a factory.");

        factory = signalFactory;
        relay = new FactoryRelay(this);
        signalFactory.OnSetup += relay.Setup;
        signalFactory.OnBind += relay.Bind;
        signalFactory.OnUnbind += relay.Unbind;
        signalFactory.OnTeardown += relay.Teardown;
        ownerContext.Lifetime.OnRetire(Detach);
        RefreshObservedModel();
    }

    public void UpdateRuntimeOptions(
        IItemsCollectionContext? newCollectionContext,
        Func<Gio.ListModel?>? newGetPresentedModel,
        ItemSlotOptions<T> newOptions)
    {
        collectionContext = newCollectionContext;
        getPresentedModel = newGetPresentedModel;
        options = newOptions;
        RefreshObservedModel();
    }

    private void RefreshObservedModel()
    {
        var nextModel = getPresentedModel?.Invoke();
        if (ReferenceEquals(observedModel, nextModel))
            return;
        if (observedModel is not null && relay is not null)
            observedModel.OnItemsChanged -= relay.ItemsChanged;
        observedModel = nextModel;
        if (observedModel is not null && relay is not null && !detached)
            observedModel.OnItemsChanged += relay.ItemsChanged;
    }

    private void Invoke(string operation, Action action)
    {
        try
        {
            ownerContext.Dispatcher.VerifyAccess();
            if (!detached && ownerContext.Lifetime.IsActive)
                action();
        }
        catch (Exception error)
        {
            ownerContext.Lifetime.Report(error, ErrorSubsystem.Collection, operation);
        }
    }

    private void Setup(GObject.Object nativeObj)
    {
        var slot = WrapSlot(nativeObj);
        if (slots.ContainsKey(nativeObj))
            throw new InvalidOperationException("The GTK list item was set up more than once.");

        var itemContext = new ItemContext(collectionContext);
        if (template.IsViewTemplate)
        {
            var viewLifetime = ownerContext.Lifetime.CreateChild();
            var view = template.CreateView(ownerContext.Services)
                ?? throw new InvalidOperationException("The item template view factory returned null.");
            var viewContext = ownerContext.WithLifetime(viewLifetime).With(itemContext);
            view.AttachContext(viewContext);
            var widget = view.CreateRoot()
                ?? throw new InvalidOperationException("The item template view returned a null root widget.");
            var state = new SlotState(slot, widget, view, itemContext, viewLifetime);
            slots.Add(nativeObj, state);
            options.ConfigureReorder?.Invoke(widget, itemContext, () => slot.Position);
            slot.SetChild(widget);
        }
        else
        {
            var widget = template.CreateWidget()
                ?? throw new InvalidOperationException("The item template returned a null widget.");
            if (widget is not Gtk.Window)
                widget.InsertActionGroup("__giral_muxer", null);
            var state = new SlotState(slot, widget, null, itemContext, null);
            slots.Add(nativeObj, state);
            options.ConfigureReorder?.Invoke(widget, itemContext, () => slot.Position);
            slot.SetChild(widget);
        }
    }

    private void Bind(GObject.Object nativeObj)
    {
        if (!slots.TryGetValue(nativeObj, out var state))
            throw new InvalidOperationException("The GTK list item has not been set up.");
        BindSlot(state);
    }

    private void Unbind(GObject.Object nativeObj)
    {
        if (slots.TryGetValue(nativeObj, out var state))
            EndBinding(state);
    }

    private void Teardown(GObject.Object nativeObj)
    {
        if (slots.Remove(nativeObj, out var state))
            TeardownSlot(state);
        WrapSlot(nativeObj).SetChild(null);
    }

    private void OnModelItemsChanged()
    {
        if (detached)
            return;
        var count = GetCurrentCount();
        foreach (var state in slots.Values)
        {
            if (state.IsBound)
                state.ItemContext.UpdateCount(count);
        }
    }

    public void Detach()
    {
        if (detached)
            return;
        ownerContext.Dispatcher.VerifyAccess();
        detached = true;

        List<Exception>? errors = null;
        var currentRelay = relay;
        if (observedModel is not null && currentRelay is not null)
        {
            try { observedModel.OnItemsChanged -= currentRelay.ItemsChanged; }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        observedModel = null;

        var native = factory;
        if (native is not null && currentRelay is not null)
        {
            try { native.OnSetup -= currentRelay.Setup; } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { native.OnBind -= currentRelay.Bind; } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { native.OnUnbind -= currentRelay.Unbind; } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { native.OnTeardown -= currentRelay.Teardown; } catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        currentRelay?.Clear();
        factory = null;
        relay = null;

        foreach (var state in slots.Values)
        {
            try { TeardownSlot(state); } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { state.Slot.SetChild(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        slots.Clear();

        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private void BindSlot(SlotState state)
    {
        EndBinding(state);
        if (state.Slot.Item is not CollectionRow row)
            throw new InvalidOperationException("The GTK list item does not contain a Giral collection row.");
        if (row.Item is not T item)
            throw new InvalidOperationException("The collection row contains an item of an unexpected type.");

        var count = GetCurrentCount();
        var position = state.Slot.Position;
        var selected = state.Slot.Selected;

        Action changed = () => Invoke("ItemChanged", () =>
        {
            if (state.IsBoundTo(row))
                BindSlot(state);
        });

        var slotRelay = new SlotNotifyRelay(state);
        GObject.Object.NotifySignal.Connect(state.Slot.NativeObject, slotRelay.OnNotify);

        try
        {
            if (state.View is { } view)
            {
                var bindLifetime = view is IInternalViewLifetime internalView
                    ? internalView.ActiveBindingLifetime
                    : ownerContext.Lifetime.CreateChild();
                state.ItemContext.BeginBind(state.Widget, bindLifetime, ownerContext.Dispatcher, position, count, selected);
                RegisterItemActions(state.ItemContext, item, bindLifetime);
                state.ActivateView(row, changed, slotRelay, view is IInternalViewLifetime ? null : bindLifetime);
                view.BindItem(item);
            }
            else
            {
                var activation = ownerContext.Lifetime.CreateChild();
                state.ItemContext.BeginBind(state.Widget, activation, ownerContext.Dispatcher, position, count, selected);
                RegisterItemActions(state.ItemContext, item, activation);
                var itemContext = new ItemContext<T>(
                    item,
                    () => state.Slot.Position,
                    activation,
                    ownerContext.Dispatcher,
                    state.ItemContext);
                state.ActivateWidget(row, activation, changed, itemContext, slotRelay);
                itemContext.BeginBindBatch();
                template.BindWidget(state.Widget, itemContext);
                itemContext.EndBindBatch();
            }

            options.OnPositionBound?.Invoke(position);
        }
        catch
        {
            EndBinding(state);
            throw;
        }
    }

    private void RegisterItemActions(ItemContext itemContext, T item, LifetimeScope bindLifetime)
    {
        if (options.ActionRegistrations.Count == 0)
            return;
        var scope = itemContext.Actions(options.ActionPrefix);
        foreach (var register in options.ActionRegistrations)
            register(scope, item, bindLifetime);
    }

    private static void EndBinding(SlotState state)
    {
        state.Deactivate(out var view, out var activation);
        if (view is not null)
            view.UnbindItem();
        state.ItemContext.EndBind();
        activation?.Retire();
    }

    private static void TeardownSlot(SlotState state)
    {
        EndBinding(state);
        state.ItemContext.Dispose();
        state.View?.Retire();
        state.ViewLifetime?.Retire();
    }

    private int GetCurrentCount()
    {
        if (collectionContext is { } ctx)
            return ctx.Count;
        var model = getPresentedModel?.Invoke();
        return model is null ? 0 : checked((int)model.GetNItems());
    }

    public int GetBoundSlotCount() => slots.Count;

    public uint? GetMinBoundPosition(Gtk.Widget? viewport)
    {
        uint? best = null;
        uint? visibleBest = null;
        var hasViewportBounds = viewport is not null && viewport.GetMapped() &&
            viewport.GetWidth() > 0 && viewport.GetHeight() > 0;
        var viewportWidth = hasViewportBounds ? viewport!.GetWidth() : 0;
        var viewportHeight = hasViewportBounds ? viewport!.GetHeight() : 0;

        foreach (var state in slots.Values)
        {
            if (!state.IsBound)
                continue;
            var pos = state.Slot.Position;
            if (pos == Gtk.Constants.INVALID_LIST_POSITION)
                continue;
            if (best is null || pos < best.Value)
                best = pos;

            if (hasViewportBounds && state.Widget.GetMapped() && state.Widget.ComputeBounds(viewport!, out var bounds))
            {
                using (bounds)
                {
                    var x = bounds.GetX();
                    var y = bounds.GetY();
                    var w = bounds.GetWidth();
                    var h = bounds.GetHeight();
                    if (w > 0 && h > 0 &&
                        x + w > 0 && x < viewportWidth &&
                        y + h > 0 && y < viewportHeight &&
                        (visibleBest is null || pos < visibleBest.Value))
                    {
                        visibleBest = pos;
                    }
                }
            }
        }

        return hasViewportBounds ? visibleBest : best;
    }

    private static IListItemSlot WrapSlot(GObject.Object nativeObj) => nativeObj switch
    {
        Gtk.ColumnViewCell cell => new GtkColumnViewCellSlot(cell),
        Gtk.ListItem listItem => new GtkListItemSlot(listItem),
        Gtk.ListHeader header => new GtkListHeaderSlot(header),
        _ => throw new InvalidOperationException($"Unsupported GTK list item slot type '{nativeObj.GetType().FullName}'.")
    };

    private sealed class FactoryRelay(ItemFactoryController<T> controller)
    {
        private ItemFactoryController<T>? controller = controller;

        public void Setup(object? sender, Gtk.SignalListItemFactory.SetupSignalArgs args) =>
            controller?.Invoke("Setup", () => controller.Setup(args.Object));

        public void Bind(object? sender, Gtk.SignalListItemFactory.BindSignalArgs args) =>
            controller?.Invoke("Bind", () => controller.Bind(args.Object));

        public void Unbind(object? sender, Gtk.SignalListItemFactory.UnbindSignalArgs args) =>
            controller?.Invoke("Unbind", () => controller.Unbind(args.Object));

        public void Teardown(object? sender, Gtk.SignalListItemFactory.TeardownSignalArgs args) =>
            controller?.Invoke("Teardown", () => controller.Teardown(args.Object));

        public void ItemsChanged(Gio.ListModel sender, Gio.ListModel.ItemsChangedSignalArgs args) =>
            controller?.Invoke("ItemsChanged", controller.OnModelItemsChanged);

        public void Clear() => controller = null;
    }

    private sealed class SlotNotifyRelay(SlotState state)
    {
        private SlotState? state = state;

        public void OnNotify(GObject.Object sender, GObject.Object.NotifySignalArgs args)
        {
            if (state is not { } current)
                return;
            var name = args.Pspec.GetName();
            if (name == "position")
                current.ItemContext.UpdatePosition(current.Slot.Position);
            else if (name == "selected")
                current.ItemContext.UpdateSelected(current.Slot.Selected);
        }

        public void Clear() => state = null;
    }

    private sealed class SlotState(
        IListItemSlot slot,
        Gtk.Widget widget,
        IManagedItemView<T>? view,
        ItemContext itemContext,
        LifetimeScope? viewLifetime)
    {
        private CollectionRow? row;
        private Action? changed;
        private LifetimeScope? activation;
        private ItemContext<T>? widgetContext;
        private SlotNotifyRelay? notifyRelay;

        public IListItemSlot Slot { get; } = slot;
        public Gtk.Widget Widget { get; } = widget;
        public IManagedItemView<T>? View { get; } = view;
        public ItemContext ItemContext { get; } = itemContext;
        public LifetimeScope? ViewLifetime { get; } = viewLifetime;
        public bool IsBound => row is not null;

        public bool IsBoundTo(CollectionRow expected) => ReferenceEquals(row, expected);

        public void ActivateView(CollectionRow boundRow, Action handler, SlotNotifyRelay slotRelay, LifetimeScope? externalBindScope = null)
        {
            row = boundRow;
            activation = externalBindScope;
            changed = handler;
            notifyRelay = slotRelay;
            boundRow.Changed += handler;
        }

        public void ActivateWidget(
            CollectionRow boundRow,
            LifetimeScope scope,
            Action handler,
            ItemContext<T> itemContext,
            SlotNotifyRelay slotRelay)
        {
            row = boundRow;
            activation = scope;
            changed = handler;
            widgetContext = itemContext;
            notifyRelay = slotRelay;
            boundRow.Changed += handler;
        }

        public void Deactivate(out IManagedItemView<T>? activeView, out LifetimeScope? activeLifetime)
        {
            activeView = row is not null ? View : null;
            if (row is not null && changed is not null)
                row.Changed -= changed;
            if (notifyRelay is not null)
            {
                try { GObject.Object.NotifySignal.Disconnect(Slot.NativeObject, notifyRelay.OnNotify); }
                catch { }
                notifyRelay.Clear();
                notifyRelay = null;
            }
            row = null;
            changed = null;
            widgetContext?.Clear();
            widgetContext = null;
            activeLifetime = activation;
            activation = null;
        }
    }
}
}
