using System.Reflection;

namespace Giral;

public readonly record struct ViewBlueprint(Assembly Assembly, string ResourcePath, string RootId);

public abstract class View<TRoot> : IDisposable where TRoot : Gtk.Widget
{
    private readonly int creationThreadId = Environment.CurrentManagedThreadId;
    private TRoot? root;
    private bool initialized;
    private bool disposed;
    private bool resourcesRetained;

    protected View() { }

    protected abstract ViewBlueprint Blueprint { get; }

    public TRoot Root
    {
        get
        {
            EnsureUsable();
            return root ?? throw new InvalidOperationException("The view has not been initialized.");
        }
    }

    protected abstract void BindBlueprint(Gtk.Builder builder);

    protected abstract void ClearBlueprint();

    protected virtual void OnInitialized() { }

    protected T GetObject<T>(Gtk.Builder builder, string id) where T : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return builder.GetObject(id) as T
            ?? throw new InvalidOperationException($"Object '{id}' is missing or is not a {typeof(T).FullName}.");
    }

    private void InitializeBlueprint()
    {

        Gtk.Builder? builder = null;
        Gtk.Widget? builtRoot = null;
        try
        {
            var blueprint = Blueprint;
            BlueprintResources.Retain(blueprint.Assembly);
            resourcesRetained = true;

            builder = Gtk.Builder.New();
            builder.AddFromResource(blueprint.ResourcePath);
            builtRoot = builder.GetObject(blueprint.RootId) as Gtk.Widget
                ?? throw new InvalidOperationException($"Root object '{blueprint.RootId}' is missing or is not a Gtk.Widget.");
            root = builtRoot as TRoot
                ?? throw new InvalidOperationException($"Root object '{blueprint.RootId}' is not a {typeof(TRoot).FullName}.");

            BindBlueprint(builder);
            initialized = true;
            OnInitialized();
        }
        catch
        {
            try
            {
                ClearBlueprint();
            }
            finally
            {
                root = null;
                initialized = false;
                if (builtRoot is Gtk.Window window)
                    window.Destroy();
                if (resourcesRetained)
                {
                    BlueprintResources.Release(Blueprint.Assembly);
                    resourcesRetained = false;
                }
            }
            throw;
        }
        finally
        {
            builder?.Dispose();
        }
    }

    public TRoot CreateWidget()
    {
        EnsureUsable();
        if (!initialized)
            InitializeBlueprint();
        return Root;
    }

    public void Dispose()
    {
        EnsureThread();
        if (disposed)
            return;

        disposed = true;
        try
        {
            ClearBlueprint();
        }
        finally
        {
            root = null;
            initialized = false;
            if (resourcesRetained)
            {
                BlueprintResources.Release(Blueprint.Assembly);
                resourcesRetained = false;
            }
        }
        GC.SuppressFinalize(this);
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
    protected View(TViewModel viewModel) => ViewModel = viewModel;

    protected TViewModel ViewModel { get; }
}

public abstract class Window<TRoot, TViewModel> : View<TRoot, TViewModel>, IWindowSource where TRoot : Gtk.Window
{
    protected Window(TViewModel viewModel) : base(viewModel) { }

    public Gtk.Window CreateWindow() => CreateWidget();
}
