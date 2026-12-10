using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Giral;

public readonly record struct ViewBlueprint(Assembly Assembly, string ResourcePath, string RootId);

public abstract partial class View<TRoot> : IManagedView, IBindingHost, IInternalViewLifetime where TRoot : Gtk.Widget
{
    private readonly int creationThreadId = Environment.CurrentManagedThreadId;
    private LifetimeScope? lifetime;
    private LifetimeScope? bindingLifetime;
    private BindingScope? bindingScope;
    private BindingScope? viewBindingScope;
    private BindingScope? activationBindingScope;
    private volatile AsyncScope? asyncScope;
    private volatile AsyncScope? viewAsyncScope;
    private volatile AsyncScope? activationAsyncScope;
    private Dictionary<string, ActionScope>? actionScopes;
    private Shortcuts? viewShortcuts;
    private Shortcuts? activationShortcuts;
    private TextClipboard? clipboard;
    private FilePicker? files;
    private UriLauncher? launcher;
    private TRoot? root;
    private bool initialized;
    private bool initializing;
    private bool retired;
    private bool resourcesRetained;
    private ViewContext? context;
    private ViewActivationCoordinator? activationCoordinator;

    protected View()
    {
    }

    protected LifetimeScope Lifetime => EnsureLifetime();

    protected LifetimeScope BindingLifetime => EnsureBindingLifetime();

    protected BindingScope Bindings => bindingScope ??= new BindingScope(BindingLifetime, Context.Dispatcher, context);

    protected BindingScope ViewBindings => viewBindingScope ??= new BindingScope(Lifetime, Context.Dispatcher, context);

    protected BindingScope ActivationBindings => activationBindingScope ??= new BindingScope(
        ActivationLifetime ?? throw new InvalidOperationException("The view is not currently active."),
        Context.Dispatcher,
        context);

    protected AsyncScope Async => asyncScope ?? EnsureAsyncScope();

    protected AsyncScope ViewAsync => viewAsyncScope ?? EnsureViewAsyncScope();

    protected AsyncScope ActivationAsync => activationAsyncScope ?? EnsureActivationAsyncScope();

    private AsyncScope EnsureAsyncScope() =>
        asyncScope ??= new AsyncScope(BindingLifetime, Context.Dispatcher, ErrorSubsystem.View);

    private AsyncScope EnsureViewAsyncScope() =>
        viewAsyncScope ??= new AsyncScope(Lifetime, Context.Dispatcher, ErrorSubsystem.View);

    private AsyncScope EnsureActivationAsyncScope() =>
        activationAsyncScope ??= new AsyncScope(
            ActivationLifetime ?? throw new InvalidOperationException("The view is not currently active."),
            Context.Dispatcher,
            ErrorSubsystem.View);

    protected string DefaultActionPrefix => this is IWindowSource ? "win" : ItemContext is not null ? "item" : "view";

    protected CommandRegistry? Commands =>
        context is not null && context.TryGet<CommandRegistry>(out var registry) ? registry : null;

    protected ActionScope Actions => ActionsFor(DefaultActionPrefix);

    protected ActionScope ActionsFor(string prefix)
    {
        EnsureUsable();
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        if (ItemContext is { } itemContext && string.Equals(prefix, "item", StringComparison.Ordinal))
        {
            if (itemContext.IsBound)
                return itemContext.Actions("item", Commands, GetType());
            throw new InvalidOperationException("Item-scoped actions can only be accessed while an item is bound.");
        }
        actionScopes ??= new Dictionary<string, ActionScope>(StringComparer.Ordinal);
        if (actionScopes.TryGetValue(prefix, out var existing))
            return existing;
        var scope = this is IWindowSource && string.Equals(prefix, "win", StringComparison.Ordinal)
            ? ActionScope.ForWindow((Gtk.Window)(object)Root, Lifetime, Context.Dispatcher, Commands, GetType())
            : ActionScope.ForWidget(Root, prefix, Lifetime, Context.Dispatcher, Commands, GetType());
        actionScopes.Add(prefix, scope);
        return scope;
    }

    protected Shortcuts ViewShortcuts => viewShortcuts ??= new Shortcuts(
        Root,
        Lifetime,
        Gtk.ShortcutScope.Local,
        Commands,
        this is IWindowSource ? CommandScopeKind.Window : CommandScopeKind.View,
        GetType());

    protected NavigationController Navigation => Context.Get<NavigationController>();

    protected DestinationSelector Destinations => Context.Get<DestinationSelector>();

    protected NavigationController CreateNavigation(Gtk.Stack stack, NavigationOptions? options = null) =>
        new(Context, new GtkStackNavigationHost(stack ?? throw new ArgumentNullException(nameof(stack))), options);

    protected NavigationController CreateNavigation(INavigationHost host, NavigationOptions? options = null) =>
        new(Context, host, options);

    protected DestinationSelector CreateSelector(INavigationHost host) => new(Context, host);

    protected TextClipboard Clipboard => clipboard ??= new TextClipboard(Root, Context);

    protected FilePicker Files => files ??= new FilePicker(RequireHostWindow(nameof(Files)), Context);

    protected UriLauncher Launcher => launcher ??= new UriLauncher(RequireHostWindow(nameof(Launcher)), Context);

    protected void TrackWindowState(IWindowStateStore store, string key, WindowStateOptions? options = null) =>
        WindowStateTracking.Attach(RequireHostWindow(nameof(TrackWindowState)), Context, store, key, options);

    protected void TrackWindowState(string stateFilePath, string key, WindowStateOptions? options = null) =>
        TrackWindowState(new JsonWindowStateStore(stateFilePath), key, options);

    private Gtk.Window RequireHostWindow(string featureName) =>
        Root as Gtk.Window ?? Root.GetRoot() as Gtk.Window
        ?? throw new InvalidOperationException($"{featureName} requires the view to be attached to a Gtk.Window.");

    protected TWindow OpenWindow<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TWindow>(
        bool transient = true,
        Action<TWindow>? configure = null)
        where TWindow : class, IWindowSource
    {
        EnsureUsable();
        var parentWindow = transient ? (Root as Gtk.Window ?? Root.GetRoot() as Gtk.Window) : null;
        return ManagedWindowHost.OpenWindow(Context, parentWindow, closeWithParent: transient, configure);
    }

    protected Shortcuts ActivationShortcuts => activationShortcuts ??= new Shortcuts(
        Root,
        ActivationLifetime ?? throw new InvalidOperationException("Activation shortcuts are only available while the view is active."),
        Gtk.ShortcutScope.Managed,
        Commands,
        CommandScopeKind.Activation,
        GetType());

    BindingScope IBindingHost.BindingScope => Bindings;

    protected ViewContext Context => context
        ?? throw new InvalidOperationException("A view context has not been attached.");

    protected ItemContext? ItemContext =>
        context is not null && context.TryGet<ItemContext>(out var itemContext) ? itemContext : null;

    protected LifetimeScope? ActivationLifetime { get; private set; }

    internal LifetimeScope InternalBindingLifetime => EnsureBindingLifetime();

    LifetimeScope IInternalViewLifetime.ActiveBindingLifetime => EnsureBindingLifetime();

    private protected virtual bool ShouldBindViewModelOnInitialize => true;

    protected abstract ViewBlueprint Blueprint { get; }
    protected bool IsInitialized => initialized;
    public bool IsRetired => retired || (lifetime?.IsRetired ?? false);

    public TRoot Root
    {
        get
        {
            EnsureThread();
            return root ?? throw new InvalidOperationException("The view has not been initialized.");
        }
    }

    /// <summary>Attaches the dependency context before the view is built. The view creates a child lifetime supervised by <paramref name="context"/>.</summary>
    public void AttachContext(ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        EnsureUsable();
        if (this.context is not null || lifetime is not null || initialized || initializing)
            throw new InvalidOperationException("A view context can only be attached once, before initialization.");
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);

        var owned = context.Lifetime.CreateChild();
        RegisterLifetimeCallbacks(owned);
        lifetime = owned;
        var coordinator = new ViewActivationCoordinator();
        activationCoordinator = coordinator;
        this.context = new ViewContext(context, owned).WithActivationCoordinator(coordinator);
        bindingLifetime = owned.CreateChild();
        viewAsyncScope = new AsyncScope(owned, context.Dispatcher, ErrorSubsystem.View);
        asyncScope = new AsyncScope(bindingLifetime, context.Dispatcher, ErrorSubsystem.View);
    }

    protected abstract void BindBlueprint(Gtk.Builder builder);
    protected virtual void ConfigureBuilder(Gtk.Builder builder) { }

    protected virtual void RegisterBlueprintTypes() { }

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    protected virtual void RegisterGeneratedActions() { }

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    protected virtual void RegisterGeneratedActivationShortcuts() { }

    protected virtual void BindActions() { }

    protected virtual void BindActivationShortcuts() { }

    protected virtual void BindViewModel() { }

    protected virtual void OnViewModelBound() { }

    protected abstract void ClearBlueprint();

    protected virtual void OnInitialized() { }

    protected virtual void OnItemInitialized(ItemContext itemContext) { }

    protected virtual void OnActivated() { }

    protected virtual void OnDeactivated() { }

    private protected virtual void ReleaseViewState() { }

    protected T GetObject<T>(Gtk.Builder builder, string id) where T : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return builder.GetObject(id) as T
            ?? throw new InvalidOperationException($"Object '{id}' is missing or is not a {typeof(T).FullName}.");
    }

    protected BindingHandle Observe<TSource, TValue>(
        TSource source,
        Func<TSource, TValue> selector,
        Action<TValue> onChanged,
        bool invokeImmediately = true) =>
        Bindings.Observe(source, selector, onChanged, invokeImmediately);

    protected BindingHandle Observe<TValue>(
        BindingEndpoint<TValue> source,
        Action<TValue> onChanged,
        bool invokeImmediately = true) =>
        Bindings.Observe(source, onChanged, invokeImmediately);

    protected TargetBinding<TTargetValue> Bind<TTarget, TTargetValue>(
        TTarget target,
        Func<TTarget, TTargetValue> property)
        where TTarget : GObject.Object =>
        Bindings.Bind(target, property);

    protected TargetBinding<TTargetValue> Bind<TTarget, TOwner, TTargetValue>(
        TTarget target,
        GObject.Property<TTargetValue, TOwner> property)
        where TTarget : GObject.Object, TOwner
        where TOwner : class =>
        Bindings.Bind(target, property);

    protected TargetBinding<TTargetValue> Bind<TTargetValue>(BindingEndpoint<TTargetValue> target) =>
        Bindings.Bind(target);

    protected TargetBinding<TItem?> Bind<TItem>(ItemSelection<TItem> selection) where TItem : class =>
        Bindings.Bind(selection);

    protected TargetBinding<TViewModel> Bind<TViewModel>(IViewModelHost<TViewModel> host) =>
        Bindings.Bind(host);

    protected TargetBinding<TTargetValue> BindProperty<TTargetValue>(
        GObject.Object target,
        string nativePropertyName,
        Func<GObject.Object, TTargetValue> read,
        Action<GObject.Object, TTargetValue>? write = null) =>
        Bindings.BindProperty(target, nativePropertyName, read, write);

    protected TargetBinding<TEnum> BindEnum<TEnum>(
        Gtk.DropDown dropDown,
        Func<TEnum, string>? format = null)
        where TEnum : struct, Enum =>
        Bindings.BindEnum(dropDown, format);

    protected TargetBinding<TItem?> BindSelection<TItem>(
        Gtk.DropDown dropDown,
        IReadOnlyList<TItem> items,
        Func<TItem, string>? format = null,
        IEqualityComparer<TItem>? comparer = null) =>
        Bindings.BindSelection(dropDown, items, format, comparer);

    protected ItemsBindingTarget BindItems(Gtk.ListView target) => Bindings.BindItems(target);
    protected ItemsBindingTarget BindItems(Gtk.GridView target) => Bindings.BindItems(target);
    protected ColumnItemsBindingTarget BindItems(Gtk.ColumnView target) => Bindings.BindItems(target);
    protected ItemsBindingTarget BindItems(Gtk.Box target) => Bindings.BindItems(target);
    protected ItemsBindingTarget BindItems(Gtk.ListBox target) => Bindings.BindItems(target);
    protected ItemsBindingTarget BindItems(Gtk.FlowBox target) => Bindings.BindItems(target);
    protected ItemsBindingTarget BindItems(IItemsSurface target) => Bindings.BindItems(target);

    protected TargetBinding<TValue> BindMenu<TValue>(Gio.Menu menu, Action<MenuBuilder, TValue> populate) =>
        Bindings.BindMenu(menu, populate);

    protected MenuBindingTarget BindMenu(Gio.Menu menu) =>
        Bindings.BindMenu(menu);

    protected MenuBindingTarget BindMenu(Gtk.MenuButton button) =>
        Bindings.BindMenu(button);

    protected IDisposable BindMenuItems<T>(Gio.Menu menu, IEnumerable<T> items, Action<MenuBuilder, T> buildItem) =>
        Bindings.BindMenuItems(menu, items, buildItem);

    protected IDisposable BindMenuItems<T>(Gtk.MenuButton button, IEnumerable<T> items, Action<MenuBuilder, T> buildItem) =>
        Bindings.BindMenuItems(button, items, buildItem);

    protected IDisposable? SyncMenuAccelerators(Gio.Menu menu)
    {
        ArgumentNullException.ThrowIfNull(menu);
        return Commands is { } registry
            ? NativeMenu.SyncAccelerators(menu, registry, Lifetime, Context.Dispatcher)
            : null;
    }

    protected IDisposable? SyncMenuAccelerators(Gtk.MenuButton button)
    {
        ArgumentNullException.ThrowIfNull(button);
        return Commands is { } registry
            ? NativeMenu.SyncAccelerators(button, registry, Lifetime, Context.Dispatcher)
            : null;
    }

    protected IDisposable BindSensitivity<T>(
        Gtk.Widget widget,
        string actionName,
        ActionParameter<T> parameter,
        T target,
        string? prefix = null) =>
        (prefix is null ? Actions : ActionsFor(prefix)).BindSensitivity(widget, actionName, parameter, target, BindingLifetime);

    protected IDisposable BindActionableSensitivity(
        Gtk.Widget widget,
        string actionName,
        string? prefix = null) =>
        (prefix is null ? Actions : ActionsFor(prefix)).BindActionableSensitivity(widget, actionName, BindingLifetime);

    protected ActionScope ItemActions(string prefix = "item")
    {
        if (ItemContext is { } itemContext)
            return itemContext.Actions(prefix, Commands, GetType());
        return ActionScope.ForWidget(Root, prefix, BindingLifetime, Context.Dispatcher, Commands, GetType());
    }

    protected ValueTask ReplaceBindingLifetimeAsync()
    {
        EnsureUsable();
        var scope = EnsureLifetime();
        var previous = EnsureBindingLifetime();
        bindingScope = null;
        bindingLifetime = scope.CreateChild();
        asyncScope = context is { } ctx ? new AsyncScope(bindingLifetime, ctx.Dispatcher, ErrorSubsystem.View) : null;
        previous.Retire();
        return previous.IsExecutingWithin() ? ValueTask.CompletedTask : previous.DisposeAsync();
    }

    protected void RetireBindingLifetime()
    {
        EnsureUsable();
        var scope = EnsureLifetime();
        var previous = EnsureBindingLifetime();
        bindingScope = null;
        bindingLifetime = scope.CreateChild();
        asyncScope = context is { } ctx ? new AsyncScope(bindingLifetime, ctx.Dispatcher, ErrorSubsystem.View) : null;
        previous.Retire();
    }

    public void Activate()
    {
        EnsureUsable();
        var scope = EnsureLifetime();
        if (ActivationLifetime is not null)
            return;
        var activation = scope.CreateChild();
        activationBindingScope = null;
        activationAsyncScope = context is { } ctx ? new AsyncScope(activation, ctx.Dispatcher, ErrorSubsystem.View) : null;
        activation.OnRetire(() =>
        {
            if (ReferenceEquals(ActivationLifetime, activation))
                ActivationLifetime = null;
            activationBindingScope = null;
            activationAsyncScope = null;
            activationShortcuts = null;
            OnDeactivated();
        });
        ActivationLifetime = activation;
        RegisterGeneratedActivationShortcuts();
        BindActivationShortcuts();
        RunWithBindingBatch(OnActivated);
        activationCoordinator?.Activate();
    }

    public void Deactivate()
    {
        EnsureThread();
        var previous = ActivationLifetime;
        if (previous is null)
            return;
        activationCoordinator?.Deactivate();
        ActivationLifetime = null;
        activationBindingScope = null;
        activationAsyncScope = null;
        activationShortcuts = null;
        previous.Retire();
    }

    public ValueTask DeactivateAsync()
    {
        EnsureThread();
        var previous = ActivationLifetime;
        if (previous is null)
            return ValueTask.CompletedTask;
        ActivationLifetime = null;
        activationBindingScope = null;
        activationAsyncScope = null;
        activationShortcuts = null;
        return DeactivateCoreAsync(previous);
    }

    private async ValueTask DeactivateCoreAsync(LifetimeScope previous)
    {
        Exception? childFailure = null;
        if (activationCoordinator is not null)
        {
            try
            {
                await activationCoordinator.DeactivateAsync();
            }
            catch (Exception ex)
            {
                childFailure = ex;
            }
        }

        previous.Retire();
        if (!previous.IsExecutingWithin())
        {
            try
            {
                await previous.DisposeAsync();
            }
            catch (Exception ex)
            {
                childFailure = childFailure is null ? ex : new AggregateException(childFailure, ex);
            }
        }

        if (childFailure is not null)
            throw childFailure;
    }

    private void InitializeBlueprint()
    {
        if (initializing)
            throw new InvalidOperationException("View initialization cannot be reentered.");

        EnsureLifetime();
        initializing = true;
        Gtk.Builder? builder = null;
        Gtk.Widget? builtRoot = null;
        try
        {
            var blueprint = Blueprint;
            BlueprintResources.Retain(blueprint.Assembly);
            resourcesRetained = true;

            RegisterBlueprintTypes();
            builder = Gtk.Builder.New();
            NativeLocalization? localization = null;
            if (context?.TryGet<NativeLocalization>(out localization) == true)
                builder.SetTranslationDomain(localization.Domain);
            ConfigureBuilder(builder);
            if (localization is not null && localization.RequiresBuilderXmlFallback)
            {
                var xml = BlueprintResources.LookupUtf8String(blueprint.Assembly, blueprint.ResourcePath);
                var translatedXml = localization.TranslateBuilderXml(xml);
                builder.AddFromString(translatedXml, -1);
            }
            else
            {
                builder.AddFromResource(blueprint.ResourcePath);
            }
            builtRoot = builder.GetObject(blueprint.RootId) as Gtk.Widget
                ?? throw new InvalidOperationException($"Root object '{blueprint.RootId}' is missing or is not a Gtk.Widget.");
            root = builtRoot as TRoot
                ?? throw new InvalidOperationException($"Root object '{blueprint.RootId}' is not a {typeof(TRoot).FullName}.");

            // Ensure non-window view roots own a GtkActionMuxer before being attached to a window
            // so descendant GtkPopover / GtkMenuButton muxers parent to this view even when actions
            // are attached later (e.g. via ItemActions in OnViewModelBound or in OnActivated).
            if (root is not Gtk.Window)
                root.InsertActionGroup("__giral_muxer", null);

            if (context is not null)
                ViewRootContexts.Register(root, context);
            BindBlueprint(builder);
            if (context is not null)
                ViewHost.AttachDescendants(root, context);
            RegisterGeneratedActions();
            BindActions();
            if (ShouldBindViewModelOnInitialize)
            {
                RunWithBindingBatch(() =>
                {
                    BindViewModel();
                    OnViewModelBound();
                });
            }
            initialized = true;
            RunWithBindingBatch(() =>
            {
                OnInitialized();
                if (ItemContext is { } itemContext)
                    OnItemInitialized(itemContext);
            });
        }
        catch
        {
            Retire();
            if (builtRoot is Gtk.Window window)
                window.Destroy();
            throw;
        }
        finally
        {
            builder?.Dispose();
            initializing = false;
        }
    }

    public TRoot CreateWidget()
    {
        EnsureUsable();
        if (initializing)
            throw new InvalidOperationException("View initialization cannot be reentered.");
        if (!initialized)
            InitializeBlueprint();
        return Root;
    }

    public Gtk.Widget CreateRoot() => CreateWidget();

    /// <summary>Synchronously retires this view's lifetime without blocking on outstanding work.</summary>
    public void Retire()
    {
        EnsureThread();
        if (retired)
            return;
        retired = true;
        lifetime?.Retire();
    }

    public ValueTask DisposeAsync()
    {
        EnsureThread();
        GC.SuppressFinalize(this);
        retired = true;
        if (lifetime is null)
            return ValueTask.CompletedTask;
        return lifetime.DisposeAsync();
    }

    private LifetimeScope EnsureLifetime()
    {
        EnsureThread();
        if (lifetime is not null)
            return lifetime;
        ObjectDisposedException.ThrowIf(retired, this);
        var standalone = new LifetimeScope();
        RegisterLifetimeCallbacks(standalone);
        lifetime = standalone;
        bindingLifetime = standalone.CreateChild();
        return standalone;
    }

    private LifetimeScope EnsureBindingLifetime()
    {
        EnsureThread();
        EnsureLifetime();
        return bindingLifetime!;
    }

    private void RegisterLifetimeCallbacks(LifetimeScope scope)
    {
        scope.OnRetire(() =>
        {
            retired = true;
            ActivationLifetime = null;
        });
        scope.OnRelease(ReleaseOwnedResources);
    }

    private void ReleaseOwnedResources()
    {
        List<Exception>? errors = null;
        try
        {
            ClearBlueprint();
        }
        catch (Exception ex)
        {
            (errors ??= []).Add(ex);
        }

        try
        {
            ReleaseViewState();
        }
        catch (Exception ex)
        {
            (errors ??= []).Add(ex);
        }

        if (root is not null)
            ViewRootContexts.Unregister(root);
        root = null;
        context = null;
        activationCoordinator = null;
        initialized = false;
        ActivationLifetime = null;
        bindingLifetime = null;
        bindingScope = null;
        viewBindingScope = null;
        activationBindingScope = null;
        activationAsyncScope = null;
        actionScopes?.Clear();
        actionScopes = null;
        viewShortcuts = null;
        activationShortcuts = null;
        if (resourcesRetained)
        {
            try
            {
                BlueprintResources.Release(Blueprint.Assembly);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
            finally
            {
                resourcesRetained = false;
            }
        }

        if (errors is { Count: 1 })
            throw errors[0];
        if (errors is { Count: > 1 })
            throw new AggregateException(errors);
    }

    private protected void RunWithBindingBatch(Action action)
    {
        if (context is null)
        {
            action();
            return;
        }
        var activeScope = bindingScope;
        if (activeScope is null)
        {
            action();
            bindingScope?.Commit();
            viewBindingScope?.Commit();
            activationBindingScope?.Commit();
            return;
        }
        activeScope.BeginBatch();
        try
        {
            action();
        }
        finally
        {
            activeScope.EndBatch();
            bindingScope?.Commit();
            viewBindingScope?.Commit();
            activationBindingScope?.Commit();
        }
    }

    private protected void EnsureUsable()
    {
        EnsureThread();
        ObjectDisposedException.ThrowIf(IsRetired, this);
    }

    private void EnsureThread()
    {
        if (Environment.CurrentManagedThreadId != creationThreadId)
            throw new InvalidOperationException("A view must be initialized and released on its creation thread.");
    }
}

public abstract class Window<TRoot> : View<TRoot>, IWindowSource where TRoot : Gtk.Window
{
    protected Window() { }

    public Gtk.Window CreateWindow() => CreateWidget();
}

public abstract class View<TRoot, TViewModel> : View<TRoot>, IBindingHost<TViewModel>, IManagedItemView<TViewModel> where TRoot : Gtk.Widget
{
    private uint modelRevision;
    private TViewModel viewModel;
    private bool hasViewModel;

    protected View()
    {
        viewModel = default!;
        hasViewModel = false;
    }

    protected View(TViewModel viewModel)
    {
        this.viewModel = viewModel;
        hasViewModel = true;
    }

    protected TViewModel ViewModel
    {
        get
        {
            if (!hasViewModel)
                throw new InvalidOperationException(
                    "No view model is currently bound to this view. " +
                    "For a DI-provided view model, pass it to the base constructor (': View<TRoot, TViewModel>(viewModel)'); " +
                    "for a parent- or template-provided view model, access ViewModel inside OnViewModelBound().");
            return viewModel;
        }
        private set
        {
            viewModel = value;
            hasViewModel = true;
        }
    }

    protected bool HasViewModel => hasViewModel;

    private protected override bool ShouldBindViewModelOnInitialize => hasViewModel;

    protected bool TryGetViewModel(out TViewModel value)
    {
        value = hasViewModel ? viewModel : default!;
        return hasViewModel;
    }

    protected new BindingScope<TViewModel> Bindings => base.Bindings.For(ViewModel);

    BindingScope<TViewModel> IBindingHost<TViewModel>.ViewModelBindingScope => base.Bindings.For(ViewModel);

    protected BindingHandle Observe<TValue>(
        Func<TViewModel, TValue> selector,
        Action<TValue> onChanged,
        bool invokeImmediately = true) =>
        Bindings.Observe(selector, onChanged, invokeImmediately);

    protected new TargetBinding<TViewModel, TTargetValue> Bind<TTarget, TTargetValue>(
        TTarget target,
        Func<TTarget, TTargetValue> property)
        where TTarget : GObject.Object =>
        Bindings.Bind(target, property);

    protected new TargetBinding<TViewModel, TTargetValue> Bind<TTarget, TOwner, TTargetValue>(
        TTarget target,
        GObject.Property<TTargetValue, TOwner> property)
        where TTarget : GObject.Object, TOwner
        where TOwner : class =>
        Bindings.Bind(target, property);

    protected new TargetBinding<TViewModel, TTargetValue> Bind<TTargetValue>(BindingEndpoint<TTargetValue> target) =>
        Bindings.Bind(target);

    protected new TargetBinding<TViewModel, TItem?> Bind<TItem>(ItemSelection<TItem> selection) where TItem : class =>
        Bindings.Bind(selection);

    protected new TargetBinding<TViewModel, TTargetViewModel> Bind<TTargetViewModel>(IViewModelHost<TTargetViewModel> host) =>
        Bindings.Bind(host);

    protected new TargetBinding<TViewModel, TTargetValue> BindProperty<TTargetValue>(
        GObject.Object target,
        string nativePropertyName,
        Func<GObject.Object, TTargetValue> read,
        Action<GObject.Object, TTargetValue>? write = null) =>
        Bindings.BindProperty(target, nativePropertyName, read, write);

    protected new TargetBinding<TViewModel, TEnum> BindEnum<TEnum>(
        Gtk.DropDown dropDown,
        Func<TEnum, string>? format = null)
        where TEnum : struct, Enum =>
        Bindings.BindEnum(dropDown, format);

    protected new TargetBinding<TViewModel, TItem?> BindSelection<TItem>(
        Gtk.DropDown dropDown,
        IReadOnlyList<TItem> items,
        Func<TItem, string>? format = null,
        IEqualityComparer<TItem>? comparer = null) =>
        Bindings.BindSelection(dropDown, items, format, comparer);

    protected new ItemsBindingTarget<TViewModel> BindItems(Gtk.ListView target) => Bindings.BindItems(target);
    protected new ItemsBindingTarget<TViewModel> BindItems(Gtk.GridView target) => Bindings.BindItems(target);
    protected new ColumnItemsBindingTarget<TViewModel> BindItems(Gtk.ColumnView target) => Bindings.BindItems(target);
    protected new ItemsBindingTarget<TViewModel> BindItems(Gtk.Box target) => Bindings.BindItems(target);
    protected new ItemsBindingTarget<TViewModel> BindItems(Gtk.ListBox target) => Bindings.BindItems(target);
    protected new ItemsBindingTarget<TViewModel> BindItems(Gtk.FlowBox target) => Bindings.BindItems(target);
    protected new ItemsBindingTarget<TViewModel> BindItems(IItemsSurface target) => Bindings.BindItems(target);

    protected new TargetBinding<TViewModel, TValue> BindMenu<TValue>(Gio.Menu menu, Action<MenuBuilder, TValue> populate) =>
        Bindings.BindMenu(menu, populate);

    protected new MenuBindingTarget<TViewModel> BindMenu(Gio.Menu menu) =>
        Bindings.BindMenu(menu);

    protected new MenuBindingTarget<TViewModel> BindMenu(Gtk.MenuButton button) =>
        Bindings.BindMenu(button);

    protected new IDisposable BindMenuItems<T>(Gio.Menu menu, IEnumerable<T> items, Action<MenuBuilder, T> buildItem) =>
        Bindings.BindMenuItems(menu, items, buildItem);

    protected new IDisposable BindMenuItems<T>(Gtk.MenuButton button, IEnumerable<T> items, Action<MenuBuilder, T> buildItem) =>
        Bindings.BindMenuItems(button, items, buildItem);

    private protected override void ReleaseViewState()
    {
        viewModel = default!;
        hasViewModel = false;
    }

    public void BindItem(TViewModel item)
    {
        EnsureUsable();
        if (hasViewModel || ActivationLifetime is not null)
            UnbindItem();
        ++modelRevision;
        viewModel = item;
        hasViewModel = true;
        if (IsInitialized)
        {
            try
            {
                RunWithBindingBatch(() =>
                {
                    BindViewModel();
                    OnViewModelBound();
                });
                Activate();
            }
            catch
            {
                UnbindItem();
                throw;
            }
        }
    }

    public void UnbindItem()
    {
        if (IsRetired)
        {
            viewModel = default!;
            hasViewModel = false;
            return;
        }
        EnsureUsable();
        ++modelRevision;
        Deactivate();
        RetireBindingLifetime();
        viewModel = default!;
        hasViewModel = false;
    }

    public ValueTask ReplaceViewModelAsync(TViewModel next)
    {
        EnsureUsable();
        var revision = ++modelRevision;
        var previous = ReplaceBindingLifetimeAsync();
        if (revision != modelRevision || !Lifetime.IsActive)
            return previous;
        ViewModel = next;
        if (IsInitialized)
        {
            RunWithBindingBatch(() =>
            {
                BindViewModel();
                OnViewModelBound();
            });
        }
        return previous;
    }
}

public abstract class Window<TRoot, TViewModel> : View<TRoot, TViewModel>, IWindowSource where TRoot : Gtk.Window
{
    protected Window() { }

    protected Window(TViewModel viewModel) : base(viewModel) { }

    public Gtk.Window CreateWindow() => CreateWidget();
}
