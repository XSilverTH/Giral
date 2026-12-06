using System.Reflection;

namespace Giral;

public readonly record struct ViewBlueprint(Assembly Assembly, string ResourcePath, string RootId);

public abstract partial class View<TRoot> : IManagedView where TRoot : Gtk.Widget
{
    private readonly int creationThreadId = Environment.CurrentManagedThreadId;
    private TRoot? root;
    private bool initialized;
    private bool initializing;
    private bool disposed;
    private bool resourcesRetained;
    private Task? releaseTask;
    private ViewContext? context;

    protected View()
    {
        Lifetime = new LifetimeScope();
        BindingLifetime = Lifetime.CreateChild();
    }

    protected LifetimeScope Lifetime { get; }

    protected LifetimeScope BindingLifetime { get; private set; }
    protected ViewContext Context => context
        ?? throw new InvalidOperationException("A view context has not been attached.");

    protected LifetimeScope? ActivationLifetime { get; private set; }

    protected abstract ViewBlueprint Blueprint { get; }
    protected bool IsInitialized => initialized;

    public TRoot Root
    {
        get
        {
            EnsureThread();
            return root ?? throw new InvalidOperationException("The view has not been initialized.");
        }
    }

    /// <summary>Attaches the dependency context before the view is built. The caller owns the view.</summary>
    public void AttachContext(ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        EnsureUsable();
        if (this.context is not null || initialized || initializing)
            throw new InvalidOperationException("A view context can only be attached once, before initialization.");
        this.context = new ViewContext(context, Lifetime);
    }

    protected abstract void BindBlueprint(Gtk.Builder builder);
    protected virtual void ConfigureBuilder(Gtk.Builder builder) { }

    protected virtual void RegisterBlueprintTypes() { }

    protected virtual void BindViewModel() { }

    protected virtual void OnViewModelBound() { }

    protected abstract void ClearBlueprint();

    protected virtual void OnInitialized() { }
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
        var previous = BindingLifetime;
        BindingLifetime = Lifetime.CreateChild();
        return previous.DisposeAsync();
    }
    public void Activate()
    {
        EnsureUsable();
        if (ActivationLifetime is null)
            ActivationLifetime = Lifetime.CreateChild();
    }

    public async ValueTask DeactivateAsync()
    {
        EnsureThread();
        var previous = ActivationLifetime;
        if (previous is null)
            return;
        ActivationLifetime = null;
        await previous.DisposeAsync();
    }

    private void InitializeBlueprint()
    {
        if (initializing)
            throw new InvalidOperationException("View initialization cannot be reentered.");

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
            BeginRelease();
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


    public ValueTask DisposeAsync()
    {
        EnsureThread();
        var task = BeginRelease();
        GC.SuppressFinalize(this);
        return new ValueTask(task);
    }

    private Task BeginRelease()
    {
        if (releaseTask is not null)
            return releaseTask;

        disposed = true;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseTask = completion.Task;

        Task lifetimeDrain;
        try
        {
            lifetimeDrain = Lifetime.DisposeAsync().AsTask();
        }
        catch (Exception ex)
        {
            lifetimeDrain = Task.FromException(ex);
        }
        _ = CompleteReleaseAsync(lifetimeDrain, completion);
        return releaseTask;
    }

    private async Task CompleteReleaseAsync(Task lifetimeDrain, TaskCompletionSource completion)
    {
        try
        {
            await ReleaseAfterLifetimeAsync(lifetimeDrain);
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task ReleaseAfterLifetimeAsync(Task lifetimeDrain)
    {
        try
        {
            await lifetimeDrain;
        }
        finally
        {
            try
            {
                ClearBlueprint();
            }
            finally
            {
                root = null;
                context = null;
                initialized = false;
                ActivationLifetime = null;
                if (resourcesRetained)
                {
                    BlueprintResources.Release(Blueprint.Assembly);
                    resourcesRetained = false;
                }
            }
        }
    }

    private void EnsureUsable()
    {
        EnsureThread();
        ObjectDisposedException.ThrowIf(disposed, this);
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

    protected async ValueTask ReplaceViewModelAsync(TViewModel next)
    {
        var revision = ++modelRevision;
        var previous = ReplaceBindingLifetimeAsync();
        try
        {
            if (revision != modelRevision || !Lifetime.IsActive)
                return;
            ViewModel = next;
            if (IsInitialized)
            {
                BindViewModel();
                OnViewModelBound();
            }
        }
        finally
        {
            await previous;
        }
    }
}

public abstract class Window<TRoot, TViewModel> : View<TRoot, TViewModel>, IWindowSource where TRoot : Gtk.Window
{
    protected Window(TViewModel viewModel) : base(viewModel) { }

    public Gtk.Window CreateWindow() => CreateWidget();
}
