using System.Diagnostics.CodeAnalysis;

namespace Giral;

/// <summary>Builds GTK list-item factories from typed item templates.</summary>
public static class ItemFactories
{
    public static Gtk.SignalListItemFactory Create<T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>(
        ViewContext context)
        where T : class
        where TView : class, IManagedItemView<T>
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Dispatcher.VerifyAccess();
        var controller = new ItemFactoryController<T>(context, ItemTemplateSpec<T>.FromView<TView>());
        return controller.AttachNewFactory();
    }

    public static Gtk.SignalListItemFactory Create<T, TWidget>(
        ViewContext context,
        ItemTemplate<T, TWidget> template)
        where T : class
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(context);
        return Create(context.Lifetime, context.Dispatcher, template);
    }

    public static Gtk.SignalListItemFactory Create<T, TWidget>(
        LifetimeScope owner,
        ItemTemplate<T, TWidget> template)
        where T : class
        where TWidget : Gtk.Widget =>
        CreateCore(owner, UiDispatcher.TryFromCurrentSynchronizationContext(), template);

    public static Gtk.SignalListItemFactory Create<T, TWidget>(
        LifetimeScope owner,
        IUiDispatcher dispatcher,
        ItemTemplate<T, TWidget> template)
        where T : class
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        return CreateCore(owner, dispatcher, template);
    }

    private static Gtk.SignalListItemFactory CreateCore<T, TWidget>(
        LifetimeScope owner,
        IUiDispatcher? dispatcher,
        ItemTemplate<T, TWidget> template)
        where T : class
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(template.Create);
        ArgumentNullException.ThrowIfNull(template.Bind);
        owner.VerifyAccess();

        var factory = Gtk.SignalListItemFactory.New();
        var relay = new FactoryRelay<T, TWidget>(owner, dispatcher, template, factory);
        factory.OnSetup += relay.Setup;
        factory.OnBind += relay.Bind;
        factory.OnUnbind += relay.Unbind;
        factory.OnTeardown += relay.Teardown;
        owner.OnRetire(relay.Detach);
        return factory;
    }

    private sealed class FactoryRelay<T, TWidget> where T : class where TWidget : Gtk.Widget
    {
        private Controller? controller;

        public FactoryRelay(LifetimeScope owner, IUiDispatcher? dispatcher, ItemTemplate<T, TWidget> template, Gtk.SignalListItemFactory factory)
        {
            controller = new Controller(owner, dispatcher, template, factory, this);
        }

        public void Setup(object? sender, Gtk.SignalListItemFactory.SetupSignalArgs args) =>
            Invoke("Setup", controller => controller.Setup(args));

        public void Bind(object? sender, Gtk.SignalListItemFactory.BindSignalArgs args) =>
            Invoke("Bind", controller => controller.Bind(args));

        public void Unbind(object? sender, Gtk.SignalListItemFactory.UnbindSignalArgs args) =>
            Invoke("Unbind", controller => controller.Unbind(args));

        public void Teardown(object? sender, Gtk.SignalListItemFactory.TeardownSignalArgs args) =>
            Invoke("Teardown", controller => controller.Teardown(args));

        public void Detach()
        {
            var current = controller;
            controller = null;
            current?.Detach();
        }

        private void Invoke(string operation, Action<Controller> action)
        {
            var current = controller;
            current?.Invoke(operation, () => action(current));
        }

        private sealed class Controller
        {
            private readonly LifetimeScope owner;
            private readonly IUiDispatcher? dispatcher;
            private readonly ItemTemplate<T, TWidget> template;
            private readonly Dictionary<Gtk.ListItem, ItemState> items = new(ReferenceEqualityComparer.Instance);
            private Gtk.SignalListItemFactory? factory;
            private FactoryRelay<T, TWidget>? relay;
            private bool detached;

            public Controller(LifetimeScope owner, IUiDispatcher? dispatcher, ItemTemplate<T, TWidget> template,
                Gtk.SignalListItemFactory factory, FactoryRelay<T, TWidget> relay)
            {
                this.owner = owner;
                this.dispatcher = dispatcher;
                this.template = template;
                this.factory = factory;
                this.relay = relay;
            }

            public void Invoke(string operation, Action action)
            {
                try
                {
                    owner.VerifyAccess();
                    if (!detached)
                        action();
                }
                catch (Exception error)
                {
                    owner.Report(error, ErrorSubsystem.Collection, operation);
                }
            }

            public void Setup(Gtk.SignalListItemFactory.SetupSignalArgs args)
            {
                var listItem = (Gtk.ListItem)args.Object;
                if (items.ContainsKey(listItem))
                    throw new InvalidOperationException("The GTK list item was set up more than once.");

                var widget = template.Create();
                var state = new ItemState(listItem, widget);
                items.Add(listItem, state);
                listItem.SetChild(widget);
            }

            public void Bind(Gtk.SignalListItemFactory.BindSignalArgs args)
            {
                var listItem = (Gtk.ListItem)args.Object;
                if (!items.TryGetValue(listItem, out var state))
                    throw new InvalidOperationException("The GTK list item has not been set up.");
                BindItem(state);
            }

            public void Unbind(Gtk.SignalListItemFactory.UnbindSignalArgs args)
            {
                if (items.TryGetValue((Gtk.ListItem)args.Object, out var state))
                    EndBinding(state);
            }

            public void Teardown(Gtk.SignalListItemFactory.TeardownSignalArgs args)
            {
                var listItem = (Gtk.ListItem)args.Object;
                if (items.Remove(listItem, out var state))
                    EndBinding(state);
                listItem.SetChild(null);
            }

            public void Detach()
            {
                if (detached)
                    return;
                owner.VerifyAccess();
                detached = true;

                List<Exception>? errors = null;
                var native = factory;
                var callbacks = relay;
                if (native is not null && callbacks is not null)
                {
                    try { native.OnSetup -= callbacks.Setup; } catch (Exception ex) { (errors ??= []).Add(ex); }
                    try { native.OnBind -= callbacks.Bind; } catch (Exception ex) { (errors ??= []).Add(ex); }
                    try { native.OnUnbind -= callbacks.Unbind; } catch (Exception ex) { (errors ??= []).Add(ex); }
                    try { native.OnTeardown -= callbacks.Teardown; } catch (Exception ex) { (errors ??= []).Add(ex); }
                }
                factory = null;
                relay = null;

                foreach (var state in items.Values)
                {
                    try { EndBinding(state); } catch (Exception ex) { (errors ??= []).Add(ex); }
                    try { state.ListItem.SetChild(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
                }
                items.Clear();

                if (errors is { Count: 1 }) throw errors[0];
                if (errors is { Count: > 1 }) throw new AggregateException(errors);
            }

            private void BindItem(ItemState state)
            {
                EndBinding(state);
                if (state.ListItem.Item is not CollectionRow row)
                    throw new InvalidOperationException("The GTK list item does not contain a Giral collection row.");
                if (row.Item is not T item)
                    throw new InvalidOperationException("The collection row contains an item of an unexpected type.");

                var activation = owner.CreateChild();
                var activeDispatcher = dispatcher ?? UiDispatcher.TryFromCurrentSynchronizationContext();
                var context = new ItemContext<T>(item, () => state.ListItem.Position, activation, activeDispatcher);
                Action changed = () => Invoke("ItemChanged", () =>
                {
                    if (state.IsBoundTo(row))
                        BindItem(state);
                });
                state.Activate(row, activation, changed, context);
                context.BeginBindBatch();
                try
                {
                    template.Bind(state.Widget, context);
                    context.EndBindBatch();
                }
                catch
                {
                    EndBinding(state);
                    throw;
                }
            }

            private static void EndBinding(ItemState state)
            {
                var activation = state.Deactivate();
                activation?.Retire();
            }

            private sealed class ItemState(Gtk.ListItem listItem, TWidget widget)
            {
                private CollectionRow? row;
                private Action? changed;
                private LifetimeScope? activation;
                private ItemContext<T>? context;

                public Gtk.ListItem ListItem { get; } = listItem;
                public TWidget Widget { get; } = widget;

                public bool IsBoundTo(CollectionRow expected) => ReferenceEquals(row, expected) && activation is not null;

                public void Activate(CollectionRow boundRow, LifetimeScope scope, Action handler, ItemContext<T> itemContext)
                {
                    row = boundRow;
                    activation = scope;
                    changed = handler;
                    context = itemContext;
                    boundRow.Changed += handler;
                }

                public LifetimeScope? Deactivate()
                {
                    if (row is not null && changed is not null)
                        row.Changed -= changed;
                    row = null;
                    changed = null;
                    context?.Clear();
                    context = null;
                    var previous = activation;
                    activation = null;
                    return previous;
                }
            }
        }
    }
}
