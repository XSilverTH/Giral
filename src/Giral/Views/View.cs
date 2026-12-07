using System.Reflection;

namespace Giral;

public readonly record struct ViewBlueprint(Assembly Assembly, string ResourcePath, string RootId);

public abstract partial class View<TRoot> : IManagedView where TRoot : Gtk.Widget
{
    private readonly int creationThreadId = Environment.CurrentManagedThreadId;
    private LifetimeScope? lifetime;
    private LifetimeScope? bindingLifetime;
    private TRoot? root;
    private bool initialized;
    private bool initializing;
    private bool retired;
    private bool resourcesRetained;
    private ViewContext? context;

    protected View()
    {
    }

    protected LifetimeScope Lifetime => EnsureLifetime();

    protected LifetimeScope BindingLifetime => EnsureBindingLifetime();

    protected ViewContext Context => context
        ?? throw new InvalidOperationException("A view context has not been attached.");

    protected LifetimeScope? ActivationLifetime { get; private set; }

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
        this.context = new ViewContext(context, owned);
        bindingLifetime = owned.CreateChild();
    }

    protected abstract void BindBlueprint(Gtk.Builder builder);
    protected virtual void ConfigureBuilder(Gtk.Builder builder) { }

    protected virtual void RegisterBlueprintTypes() { }

    protected virtual void BindViewModel() { }

    protected virtual void OnViewModelBound() { }

    protected abstract void ClearBlueprint();

    protected virtual void OnInitialized() { }

    private protected virtual void ReleaseViewState() { }

    protected T GetObject<T>(Gtk.Builder builder, string id) where T : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return builder.GetObject(id) as T
            ?? throw new InvalidOperationException($"Object '{id}' is missing or is not a {typeof(T).FullName}.");
    }

    protected ValueTask ReplaceBindingLifetimeAsync()
    {
        EnsureUsable();
        var scope = EnsureLifetime();
        var previous = EnsureBindingLifetime();
        bindingLifetime = scope.CreateChild();
        previous.Retire();
        return previous.IsExecutingWithin() ? ValueTask.CompletedTask : previous.DisposeAsync();
    }

    protected void RetireBindingLifetime()
    {
        EnsureUsable();
        var scope = EnsureLifetime();
        var previous = EnsureBindingLifetime();
        bindingLifetime = scope.CreateChild();
        previous.Retire();
    }

    public void Activate()
    {
        EnsureUsable();
        var scope = EnsureLifetime();
        ActivationLifetime ??= scope.CreateChild();
    }

    public void Deactivate()
    {
        EnsureThread();
        var previous = ActivationLifetime;
        if (previous is null)
            return;
        ActivationLifetime = null;
        previous.Retire();
    }

    public ValueTask DeactivateAsync()
    {
        EnsureThread();
        var previous = ActivationLifetime;
        if (previous is null)
            return ValueTask.CompletedTask;
        ActivationLifetime = null;
        previous.Retire();
        return previous.IsExecutingWithin() ? ValueTask.CompletedTask : previous.DisposeAsync();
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
            if (context?.TryGet<NativeLocalization>(out var localization) == true)
                builder.SetTranslationDomain(localization.Domain);
            ConfigureBuilder(builder);
            builder.AddFromResource(blueprint.ResourcePath);
            builtRoot = builder.GetObject(blueprint.RootId) as Gtk.Widget
                ?? throw new InvalidOperationException($"Root object '{blueprint.RootId}' is missing or is not a Gtk.Widget.");
            root = builtRoot as TRoot
                ?? throw new InvalidOperationException($"Root object '{blueprint.RootId}' is not a {typeof(TRoot).FullName}.");

            BindBlueprint(builder);
            BindViewModel();
            OnViewModelBound();
            initialized = true;
            OnInitialized();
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

        root = null;
        context = null;
        initialized = false;
        ActivationLifetime = null;
        bindingLifetime = null;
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

public abstract class View<TRoot, TViewModel> : View<TRoot> where TRoot : Gtk.Widget
{
    private uint modelRevision;

    protected View(TViewModel viewModel) => ViewModel = viewModel;

    protected TViewModel ViewModel { get; private set; }

    private protected override void ReleaseViewState() => ViewModel = default!;

    protected ValueTask ReplaceViewModelAsync(TViewModel next)
    {
        EnsureUsable();
        var revision = ++modelRevision;
        var previous = ReplaceBindingLifetimeAsync();
        if (revision != modelRevision || !Lifetime.IsActive)
            return previous;
        ViewModel = next;
        if (IsInitialized)
        {
            BindViewModel();
            OnViewModelBound();
        }
        return previous;
    }
}

public abstract class Window<TRoot, TViewModel> : View<TRoot, TViewModel>, IWindowSource where TRoot : Gtk.Window
{
    protected Window(TViewModel viewModel) : base(viewModel) { }

    public Gtk.Window CreateWindow() => CreateWidget();
}
