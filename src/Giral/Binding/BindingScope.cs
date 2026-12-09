using System.ComponentModel;

namespace Giral;

/// <summary>Implemented by views and binding hosts that own a <see cref="Giral.BindingScope"/>.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IBindingHost
{
    BindingScope BindingScope { get; }
    [EditorBrowsable(EditorBrowsableState.Never)]
    ViewContext BindingViewContext => BindingScope.EffectiveViewContext;
}

/// <summary>Implemented by model-backed views and binding hosts.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IBindingHost<TViewModel> : IBindingHost
{
    BindingScope<TViewModel> ViewModelBindingScope { get; }
}

internal interface IPendingBinding
{
    bool IsCommitted { get; }
    void Commit();
    void Cancel();
}

/// <summary>
/// Owns a group of managed bindings sharing a <see cref="LifetimeScope"/> and <see cref="IUiDispatcher"/>.
/// </summary>
public sealed class BindingScope
{
    private readonly List<IPendingBinding> pending = new();
    private readonly IDisposable? retireRegistration;
    private readonly ViewContext? viewContext;
    private ViewContext? fallbackContext;
    private int batchDepth;
    private bool commitPosted;
    private bool retired;

    public BindingScope(LifetimeScope lifetime, IUiDispatcher dispatcher)
        : this(lifetime, dispatcher, null)
    {
    }

    internal BindingScope(LifetimeScope lifetime, IUiDispatcher dispatcher, ViewContext? viewContext)
    {
        Lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.viewContext = viewContext;
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);
        retireRegistration = lifetime.OnRetire(OnRetired);
    }

    public BindingScope(ViewContext context)
        : this(
            (context ?? throw new ArgumentNullException(nameof(context))).Lifetime,
            context.Dispatcher,
            context)
    {
    }

    public LifetimeScope Lifetime { get; }
    public IUiDispatcher Dispatcher { get; }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public ViewContext EffectiveViewContext =>
        viewContext is not null
            ? (ReferenceEquals(viewContext.Lifetime, Lifetime) ? viewContext : viewContext.WithLifetime(Lifetime))
            : (fallbackContext ??= new ViewContext(EmptyServiceProvider.Instance, Lifetime, Dispatcher));

    public BindingScope<TSource> For<TSource>(TSource source) => new(this, source);

    /// <summary>
    /// Observes a property or derived path on <paramref name="source"/> and invokes <paramref name="onChanged"/>
    /// on the GTK UI thread using Giral's compile-time binding infrastructure.
    /// </summary>
    /// <param name="source">The observable source object.</param>
    /// <param name="selector">An inline lambda selecting a property or nested property path on <paramref name="source"/>.</param>
    /// <param name="onChanged">Synchronous callback invoked on the UI thread with the observed value.</param>
    /// <param name="invokeImmediately">
    /// When <see langword="true"/> (default), invokes <paramref name="onChanged"/> immediately with the current value
    /// before subscribing to subsequent changes. Pass <see langword="false"/> to receive only subsequent changes.
    /// </param>
    public BindingHandle Observe<TSource, TValue>(
        TSource source,
        Func<TSource, TValue> selector,
        Action<TValue> onChanged,
        bool invokeImmediately = true)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(onChanged);
        throw new NotSupportedException(
            $"Observation selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example model => model.Property) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T>.");
    }

    /// <summary>
    /// Observes an explicit <see cref="BindingEndpoint{T}"/> and invokes <paramref name="onChanged"/>
    /// on the GTK UI thread for the lifetime of this <see cref="BindingScope"/>.
    /// </summary>
    public BindingHandle Observe<TValue>(
        BindingEndpoint<TValue> source,
        Action<TValue> onChanged,
        bool invokeImmediately = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(onChanged);
        Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(retired || !Lifetime.IsActive, Lifetime);

        var suppressNext = !invokeImmediately;
        var target = BindingEndpoint<TValue>.WriteOnly(value =>
        {
            if (suppressNext)
            {
                suppressNext = false;
                return;
            }
            onChanged(value);
        });
        return Binding.Connect(Lifetime, Dispatcher, source, target, new BindingOptions<TValue, TValue>
        {
            Mode = BindingMode.OneWay,
            HasFallbackValue = true,
            FallbackValue = default!
        });
    }

    public TargetBinding<TTargetValue> Bind<TTarget, TTargetValue>(
        TTarget target,
        Func<TTarget, TTargetValue> property)
        where TTarget : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(property);
        throw new NotSupportedException(
            $"Target property selector for '{typeof(TTarget).Name}' was not intercepted at compile time. " +
            "Pass a GObject.Property<TValue, TOwner> definition (for example Gtk.Label.Label_PropertyDefinition) " +
            "or ensure the Giral source generator and InterceptorsNamespaces are enabled.");
    }

    public TargetBinding<TTargetValue> Bind<TTarget, TOwner, TTargetValue>(
        TTarget target,
        GObject.Property<TTargetValue, TOwner> property)
        where TTarget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(property);
        return new TargetBinding<TTargetValue>(this, BindingEndpoint<TTargetValue>.ForNativeProperty<TOwner>(target, property));
    }

    public TargetBinding<TTargetValue> Bind<TTargetValue>(BindingEndpoint<TTargetValue> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new TargetBinding<TTargetValue>(this, target);
    }

    public TargetBinding<TItem?> Bind<TItem>(ItemSelection<TItem> selection) where TItem : class
    {
        ArgumentNullException.ThrowIfNull(selection);
        return new TargetBinding<TItem?>(this, selection.Endpoint);
    }

    public TargetBinding<TViewModel> Bind<TViewModel>(IViewModelHost<TViewModel> host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return new TargetBinding<TViewModel>(
            this,
            new BindingEndpoint<TViewModel>(
                () => host.ViewModel,
                value => _ = host.SetViewModelAsync(value))
            {
                TargetObject = host
            });
    }

    public TargetBinding<TTargetValue> BindProperty<TTargetValue>(
        GObject.Object target,
        string nativePropertyName,
        Func<GObject.Object, TTargetValue> read,
        Action<GObject.Object, TTargetValue>? write = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePropertyName);
        ArgumentNullException.ThrowIfNull(read);
        return new TargetBinding<TTargetValue>(
            this,
            BindingEndpoint<TTargetValue>.ForNativeProperty(target, nativePropertyName, read, write));
    }

    public TargetBinding<TEnum> BindEnum<TEnum>(
        Gtk.DropDown dropDown,
        Func<TEnum, string>? format = null)
        where TEnum : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(dropDown);
        return Bind(dropDown.AsEnum(format));
    }

    public TargetBinding<TItem?> BindSelection<TItem>(
        Gtk.DropDown dropDown,
        IReadOnlyList<TItem> items,
        Func<TItem, string>? format = null,
        IEqualityComparer<TItem>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(dropDown);
        ArgumentNullException.ThrowIfNull(items);
        return Bind(dropDown.AsSelection(items, format, comparer));
    }

    public ItemsBindingTarget BindItems(Gtk.ListView target) =>
        new(this, EffectiveViewContext, new ListViewSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ItemsBindingTarget BindItems(Gtk.GridView target) =>
        new(this, EffectiveViewContext, new GridViewSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ColumnItemsBindingTarget BindItems(Gtk.ColumnView target) =>
        new(this, EffectiveViewContext, target ?? throw new ArgumentNullException(nameof(target)));

    public ItemsBindingTarget BindItems(Gtk.Box target) =>
        new(this, EffectiveViewContext, new BoxSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ItemsBindingTarget BindItems(Gtk.ListBox target) =>
        new(this, EffectiveViewContext, new ListBoxSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ItemsBindingTarget BindItems(Gtk.FlowBox target) =>
        new(this, EffectiveViewContext, new FlowBoxSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ItemsBindingTarget BindItems(IItemsSurface target) =>
        new(this, EffectiveViewContext, new CustomSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    internal CommandRegistry? TryGetCommandRegistry() =>
        viewContext is not null && viewContext.TryGet<CommandRegistry>(out var registry) ? registry : null;

    /// <summary>Binds a dynamic <see cref="Gio.Menu"/> (or Blueprint <c>section</c>) to a reactive value.</summary>
    public TargetBinding<TValue> BindMenu<TValue>(Gio.Menu menu, Action<MenuBuilder, TValue> populate)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(populate);
        var registry = TryGetCommandRegistry();
        if (registry is not null)
            NativeMenu.SyncAccelerators(menu, registry, Lifetime, Dispatcher);
        return Bind(BindingEndpoint<TValue>.WriteOnly(value => NativeMenu.Rebuild(menu, builder => populate(builder, value), registry)));
    }

    /// <summary>Starts a fluent binding to a <see cref="Gio.Menu"/>.</summary>
    public MenuBindingTarget BindMenu(Gio.Menu menu) =>
        new(this, menu ?? throw new ArgumentNullException(nameof(menu)));

    /// <summary>Starts a fluent binding to a <see cref="Gtk.MenuButton"/>'s menu model.</summary>
    public MenuBindingTarget BindMenu(Gtk.MenuButton button) =>
        BindMenu(NativeMenu.ResolveMenu(button));

    /// <summary>Binds a <see cref="Gio.Menu"/> (or Blueprint <c>section</c>) to an <see cref="IEnumerable{T}"/> (supporting live <see cref="System.Collections.Specialized.INotifyCollectionChanged"/> updates).</summary>
    public IDisposable BindMenuItems<T>(Gio.Menu menu, IEnumerable<T> items, Action<MenuBuilder, T> buildItem) =>
        NativeMenu.BindItems(menu, items, buildItem, Lifetime, Dispatcher, TryGetCommandRegistry());

    /// <summary>Binds a <see cref="Gtk.MenuButton"/>'s menu model to an <see cref="IEnumerable{T}"/>.</summary>
    public IDisposable BindMenuItems<T>(Gtk.MenuButton button, IEnumerable<T> items, Action<MenuBuilder, T> buildItem) =>
        NativeMenu.BindItems(NativeMenu.ResolveMenu(button), items, buildItem, Lifetime, Dispatcher, TryGetCommandRegistry());

    /// <summary>Commits any pending fluent bindings registered in this scope immediately.</summary>
    public void Commit()
    {
        Dispatcher.VerifyAccess();
        commitPosted = false;
        if (retired || !Lifetime.IsActive || pending.Count == 0)
            return;

        while (pending.Count > 0)
        {
            var batch = pending.ToArray();
            pending.Clear();
            foreach (var item in batch)
            {
                if (!item.IsCommitted)
                    item.Commit();
            }
        }
    }

    internal void BeginBatch()
    {
        Dispatcher.VerifyAccess();
        batchDepth++;
    }

    internal void EndBatch()
    {
        Dispatcher.VerifyAccess();
        if (batchDepth > 0)
            batchDepth--;
        if (batchDepth == 0)
            Commit();
    }

    internal void EnqueuePending(IPendingBinding binding)
    {
        Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(retired || !Lifetime.IsActive, Lifetime);
        pending.Add(binding);
        if (batchDepth == 0 && !commitPosted)
        {
            commitPosted = true;
            Dispatcher.Post(CommitScheduled);
        }
    }

    internal void RemovePending(IPendingBinding binding) => pending.Remove(binding);

    private void CommitScheduled()
    {
        commitPosted = false;
        if (retired || !Lifetime.IsActive || pending.Count == 0)
            return;
        try
        {
            Commit();
        }
        catch (Exception error)
        {
            Lifetime.Report(error, ErrorSubsystem.Binding, "Commit");
        }
    }

    private void OnRetired()
    {
        retired = true;
        commitPosted = false;
        if (pending.Count == 0)
            return;
        var remaining = pending.ToArray();
        pending.Clear();
        foreach (var item in remaining)
            item.Cancel();
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public static readonly EmptyServiceProvider Instance = new();
        public object? GetService(Type serviceType) => null;
    }
}

/// <summary>
/// A <see cref="BindingScope"/> paired with a default source object (such as a view's ViewModel).
/// </summary>
public sealed class BindingScope<TSource>
{
    public BindingScope(BindingScope scope, TSource source)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Source = source;
    }

    public BindingScope Scope { get; }
    public TSource Source { get; }

    public BindingScope<TOther> For<TOther>(TOther source) => Scope.For(source);

    /// <summary>
    /// Observes a property or derived path on <see cref="Source"/> and invokes <paramref name="onChanged"/>
    /// on the GTK UI thread using Giral's compile-time binding infrastructure.
    /// </summary>
    public BindingHandle Observe<TValue>(
        Func<TSource, TValue> selector,
        Action<TValue> onChanged,
        bool invokeImmediately = true)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(onChanged);
        throw new NotSupportedException(
            $"Observation selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.Property) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T>.");
    }

    /// <summary>
    /// Observes a property or derived path on an explicit <paramref name="source"/> object within this scope.
    /// </summary>
    public BindingHandle Observe<TOther, TValue>(
        TOther source,
        Func<TOther, TValue> selector,
        Action<TValue> onChanged,
        bool invokeImmediately = true)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(onChanged);
        throw new NotSupportedException(
            $"Observation selector for '{typeof(TOther).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example model => model.Property) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T>.");
    }

    /// <summary>Observes an explicit <see cref="BindingEndpoint{T}"/> within this scope.</summary>
    public BindingHandle Observe<TValue>(
        BindingEndpoint<TValue> source,
        Action<TValue> onChanged,
        bool invokeImmediately = true) =>
        Scope.Observe(source, onChanged, invokeImmediately);

    public TargetBinding<TSource, TTargetValue> Bind<TTarget, TTargetValue>(
        TTarget target,
        Func<TTarget, TTargetValue> property)
        where TTarget : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(property);
        throw new NotSupportedException(
            $"Target property selector for '{typeof(TTarget).Name}' was not intercepted at compile time. " +
            "Pass a GObject.Property<TValue, TOwner> definition (for example Gtk.Label.Label_PropertyDefinition) " +
            "or ensure the Giral source generator and InterceptorsNamespaces are enabled.");
    }

    public TargetBinding<TSource, TTargetValue> Bind<TTarget, TOwner, TTargetValue>(
        TTarget target,
        GObject.Property<TTargetValue, TOwner> property)
        where TTarget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(property);
        return new TargetBinding<TSource, TTargetValue>(
            Scope,
            Source,
            BindingEndpoint<TTargetValue>.ForNativeProperty<TOwner>(target, property));
    }

    public TargetBinding<TSource, TTargetValue> Bind<TTargetValue>(BindingEndpoint<TTargetValue> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new TargetBinding<TSource, TTargetValue>(Scope, Source, target);
    }

    public TargetBinding<TSource, TItem?> Bind<TItem>(ItemSelection<TItem> selection) where TItem : class
    {
        ArgumentNullException.ThrowIfNull(selection);
        return new TargetBinding<TSource, TItem?>(Scope, Source, selection.Endpoint);
    }

    public TargetBinding<TSource, TTargetViewModel> Bind<TTargetViewModel>(IViewModelHost<TTargetViewModel> host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return new TargetBinding<TSource, TTargetViewModel>(
            Scope,
            Source,
            new BindingEndpoint<TTargetViewModel>(
                () => host.ViewModel,
                value => _ = host.SetViewModelAsync(value))
            {
                TargetObject = host
            });
    }

    public TargetBinding<TSource, TTargetValue> BindProperty<TTargetValue>(
        GObject.Object target,
        string nativePropertyName,
        Func<GObject.Object, TTargetValue> read,
        Action<GObject.Object, TTargetValue>? write = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePropertyName);
        ArgumentNullException.ThrowIfNull(read);
        return new TargetBinding<TSource, TTargetValue>(
            Scope,
            Source,
            BindingEndpoint<TTargetValue>.ForNativeProperty(target, nativePropertyName, read, write));
    }

    public TargetBinding<TSource, TEnum> BindEnum<TEnum>(
        Gtk.DropDown dropDown,
        Func<TEnum, string>? format = null)
        where TEnum : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(dropDown);
        return Bind(dropDown.AsEnum(format));
    }

    public TargetBinding<TSource, TItem?> BindSelection<TItem>(
        Gtk.DropDown dropDown,
        IReadOnlyList<TItem> items,
        Func<TItem, string>? format = null,
        IEqualityComparer<TItem>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(dropDown);
        ArgumentNullException.ThrowIfNull(items);
        return Bind(dropDown.AsSelection(items, format, comparer));
    }

    public ItemsBindingTarget<TSource> BindItems(Gtk.ListView target) =>
        new(this, Scope.EffectiveViewContext, new ListViewSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ItemsBindingTarget<TSource> BindItems(Gtk.GridView target) =>
        new(this, Scope.EffectiveViewContext, new GridViewSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ColumnItemsBindingTarget<TSource> BindItems(Gtk.ColumnView target) =>
        new(this, Scope.EffectiveViewContext, target ?? throw new ArgumentNullException(nameof(target)));

    public ItemsBindingTarget<TSource> BindItems(Gtk.Box target) =>
        new(this, Scope.EffectiveViewContext, new BoxSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ItemsBindingTarget<TSource> BindItems(Gtk.ListBox target) =>
        new(this, Scope.EffectiveViewContext, new ListBoxSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ItemsBindingTarget<TSource> BindItems(Gtk.FlowBox target) =>
        new(this, Scope.EffectiveViewContext, new FlowBoxSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    public ItemsBindingTarget<TSource> BindItems(IItemsSurface target) =>
        new(this, Scope.EffectiveViewContext, new CustomSurfaceFactory(target ?? throw new ArgumentNullException(nameof(target))));

    /// <summary>Binds a dynamic <see cref="Gio.Menu"/> (or Blueprint <c>section</c>) to a value on <typeparamref name="TSource"/>.</summary>
    public TargetBinding<TSource, TValue> BindMenu<TValue>(Gio.Menu menu, Action<MenuBuilder, TValue> populate)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(populate);
        var registry = Scope.TryGetCommandRegistry();
        if (registry is not null)
            NativeMenu.SyncAccelerators(menu, registry, Scope.Lifetime, Scope.Dispatcher);
        return Bind(BindingEndpoint<TValue>.WriteOnly(value => NativeMenu.Rebuild(menu, builder => populate(builder, value), registry)));
    }

    /// <summary>Starts a fluent binding to a <see cref="Gio.Menu"/> from <typeparamref name="TSource"/>.</summary>
    public MenuBindingTarget<TSource> BindMenu(Gio.Menu menu) =>
        new(Scope, Source, menu ?? throw new ArgumentNullException(nameof(menu)));

    /// <summary>Starts a fluent binding to a <see cref="Gtk.MenuButton"/>'s menu model from <typeparamref name="TSource"/>.</summary>
    public MenuBindingTarget<TSource> BindMenu(Gtk.MenuButton button) =>
        BindMenu(NativeMenu.ResolveMenu(button));

    /// <summary>Binds a <see cref="Gio.Menu"/> (or Blueprint <c>section</c>) to an <see cref="IEnumerable{T}"/>.</summary>
    public IDisposable BindMenuItems<T>(Gio.Menu menu, IEnumerable<T> items, Action<MenuBuilder, T> buildItem) =>
        Scope.BindMenuItems(menu, items, buildItem);

    /// <summary>Binds a <see cref="Gtk.MenuButton"/>'s menu model to an <see cref="IEnumerable{T}"/>.</summary>
    public IDisposable BindMenuItems<T>(Gtk.MenuButton button, IEnumerable<T> items, Action<MenuBuilder, T> buildItem) =>
        Scope.BindMenuItems(button, items, buildItem);

    public void Commit() => Scope.Commit();
}
