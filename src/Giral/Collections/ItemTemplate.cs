namespace Giral;

/// <summary>Creates and binds a widget for one item in a GTK item view.</summary>
public sealed record ItemTemplate<T, TWidget>(
    Func<TWidget> Create,
    Action<TWidget, ItemContext<T>> Bind)
    where T : class
    where TWidget : Gtk.Widget;

/// <summary>The item, bindings, async scope, and activation lifetime for one factory binding.</summary>
public sealed class ItemContext<T> : IBindingHost<T> where T : class
{
    private readonly IUiDispatcher? dispatcher;
    private Func<uint>? position;
    private T? item;
    private BindingScope? rawBindings;
    private BindingScope<T>? bindings;
    private AsyncScope? asyncScope;
    private bool inBindBatch;

    internal ItemContext(T item, Func<uint> position, LifetimeScope lifetime, IUiDispatcher? dispatcher = null)
    {
        this.item = item;
        this.position = position;
        Lifetime = lifetime;
        this.dispatcher = dispatcher;
    }

    public T Item => item ?? throw new ObjectDisposedException(nameof(ItemContext<T>));

    public uint Position => position?.Invoke() ?? throw new ObjectDisposedException(nameof(ItemContext<T>));

    public LifetimeScope Lifetime { get; }

    public CancellationToken CancellationToken => Lifetime.CancellationToken;

    public IUiDispatcher Dispatcher => dispatcher
        ?? throw new InvalidOperationException(
            "No UI dispatcher is available for this item context. Pass ViewContext or IUiDispatcher to ItemFactories.Create or EagerItems.Attach.");

    public BindingScope<T> Bindings => EnsureBindings();

    public AsyncScope Async => asyncScope ??= new AsyncScope(Lifetime, Dispatcher, ErrorSubsystem.Collection);

    BindingScope IBindingHost.BindingScope => EnsureRawBindings();

    BindingScope<T> IBindingHost<T>.ViewModelBindingScope => EnsureBindings();

    public TargetBinding<T, TTargetValue> Bind<TTarget, TTargetValue>(
        TTarget target,
        Func<TTarget, TTargetValue> property)
        where TTarget : GObject.Object =>
        Bindings.Bind(target, property);

    public TargetBinding<T, TTargetValue> Bind<TTarget, TOwner, TTargetValue>(
        TTarget target,
        GObject.Property<TTargetValue, TOwner> property)
        where TTarget : GObject.Object, TOwner
        where TOwner : class =>
        Bindings.Bind(target, property);

    public TargetBinding<T, TTargetValue> Bind<TTargetValue>(BindingEndpoint<TTargetValue> target) =>
        Bindings.Bind(target);

    public TargetBinding<T, TItem?> Bind<TItem>(ItemSelection<TItem> selection) where TItem : class =>
        Bindings.Bind(selection);

    public TargetBinding<T, TTargetValue> BindProperty<TTargetValue>(
        GObject.Object target,
        string nativePropertyName,
        Func<GObject.Object, TTargetValue> read,
        Action<GObject.Object, TTargetValue>? write = null) =>
        Bindings.BindProperty(target, nativePropertyName, read, write);

    public TargetBinding<T, TEnum> BindEnum<TEnum>(
        Gtk.DropDown dropDown,
        Func<TEnum, string>? format = null)
        where TEnum : struct, Enum =>
        Bindings.BindEnum(dropDown, format);

    public TargetBinding<T, TItem?> BindSelection<TItem>(
        Gtk.DropDown dropDown,
        IReadOnlyList<TItem> items,
        Func<TItem, string>? format = null,
        IEqualityComparer<TItem>? comparer = null) =>
        Bindings.BindSelection(dropDown, items, format, comparer);

    internal void BeginBindBatch() => inBindBatch = true;

    internal void EndBindBatch()
    {
        if (!inBindBatch)
            return;
        inBindBatch = false;
        rawBindings?.EndBatch();
    }

    internal void Clear()
    {
        inBindBatch = false;
        item = null;
        position = null;
        rawBindings = null;
        bindings = null;
        asyncScope = null;
    }

    private BindingScope EnsureRawBindings()
    {
        if (rawBindings is not null)
            return rawBindings;
        var scope = new BindingScope(Lifetime, Dispatcher);
        if (inBindBatch)
            scope.BeginBatch();
        rawBindings = scope;
        return scope;
    }

    private BindingScope<T> EnsureBindings() =>
        bindings ??= EnsureRawBindings().For(Item);
}
