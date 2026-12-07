using System.ComponentModel;

namespace Giral;

/// <summary>Connects a managed model's changes to its native projected object.</summary>
public sealed class ProjectionAttachment<TModel> where TModel : class
{
    private readonly object gate = new();
    private TModel? model;
    private GObject.Object? owner;
    private Dictionary<string, string>? propertyNames;
    private INotifyPropertyChanged? observable;
    private PropertyChangedEventHandler? changedHandler;
    private LifetimeScope? lifetime;
    private IDisposable? lifetimeRegistration;
    private object? lifetimeToken;
    private SynchronizationContext? synchronizationContext;
    private int ownerThreadId;
    private long generation;
    private bool attached;

    public TModel? Model
    {
        get { lock (gate) return model; }
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public void ReportError(Exception error, string operation)
    {
        ArgumentNullException.ThrowIfNull(error);
        LifetimeScope? currentLifetime;
        lock (gate)
            currentLifetime = lifetime;

        if (currentLifetime is not null)
            currentLifetime.Report(error, ErrorSubsystem.Interop, operation);
        else
            ErrorReporter.ReportUnhandled(error, ErrorSubsystem.Interop, operation);
    }

    public void Attach(
        GObject.Object owner,
        TModel model,
        LifetimeScope lifetime,
        (string Managed, string Native)[] names)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(names);

        var mappings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (managed, native) in names)
        {
            ArgumentException.ThrowIfNullOrEmpty(managed);
            ArgumentException.ThrowIfNullOrEmpty(native);
            mappings[managed] = native;
        }

        lock (gate)
        {
            if (attached && ownerThreadId != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("A model projection must be replaced on the GTK thread.");
            var nextGeneration = ++generation;
            if (observable is not null && changedHandler is not null)
                observable.PropertyChanged -= changedHandler;
            observable = null;
            changedHandler = null;

            if (!ReferenceEquals(this.lifetime, lifetime))
            {
                lifetimeRegistration?.Dispose();

                this.lifetime = lifetime;
                lifetimeToken = new object();
                var releaseToken = lifetimeToken;
                lifetimeRegistration = lifetime.OnRetire(() => Release(releaseToken));
                synchronizationContext = SynchronizationContext.Current;
                ownerThreadId = Environment.CurrentManagedThreadId;
            }

            this.owner = owner;
            this.model = model;
            propertyNames = mappings;
            attached = true;

            if (model is INotifyPropertyChanged source)
            {
                observable = source;
                var token = nextGeneration;
                changedHandler = (_, args) => OnPropertyChanged(token, args.PropertyName);
                source.PropertyChanged += changedHandler;
            }
        }

        OnPropertyChanged(generation, null);
    }

    private void OnPropertyChanged(long token, string? propertyName)
    {
        LifetimeScope? currentLifetime;
        GObject.Object? currentOwner;
        string[] nativeNames;
        SynchronizationContext? context;
        bool runInline;

        lock (gate)
        {
            if (!attached || lifetime?.IsActive != true || token != generation || model is null || owner is null || propertyNames is null)
                return;

            if (string.IsNullOrEmpty(propertyName))
                nativeNames = propertyNames.Values.Distinct(StringComparer.Ordinal).ToArray();
            else if (propertyNames.TryGetValue(propertyName, out var nativeName))
                nativeNames = [nativeName];
            else
                return;

            currentLifetime = lifetime;
            currentOwner = owner;
            context = synchronizationContext;
            runInline = Environment.CurrentManagedThreadId == ownerThreadId;
        }

        if (runInline)
        {
            Notify(currentLifetime, currentOwner, nativeNames);
            return;
        }

        void Deliver()
        {
            GObject.Object? targetOwner;
            LifetimeScope? targetLifetime;
            lock (gate)
            {
                if (!attached || lifetime?.IsActive != true || token != generation || model is null || owner is null)
                    return;
                targetOwner = owner;
                targetLifetime = lifetime;
            }
            Notify(targetLifetime, targetOwner, nativeNames);
        }

        try
        {
            if (context is not null)
            {
                context.Post(static state => ((Action)state!).Invoke(), (Action)Deliver);
            }
            else
            {
                GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
                {
                    try { Deliver(); }
                    catch (Exception error) { Report(currentLifetime, error, "NativeProjectionNotify"); }
                    return false;
                });
            }
        }
        catch (Exception error)
        {
            Report(currentLifetime, error, "NativeProjectionDispatch");
        }
    }

    private static void Notify(LifetimeScope? lifetime, GObject.Object target, IEnumerable<string> nativeNames)
    {
        foreach (var name in nativeNames)
        {
            try { target.Notify(name); }
            catch (Exception error) { Report(lifetime, error, "NativeProjectionNotify"); }
        }
    }

    private static void Report(LifetimeScope? lifetime, Exception error, string operation)
    {
        if (lifetime is not null)
            lifetime.Report(error, ErrorSubsystem.Binding, operation);
        else
            ErrorReporter.ReportUnhandled(error, ErrorSubsystem.Binding, operation);
    }

    private void Release(object? token)
    {
        lock (gate)
        {
            if (!ReferenceEquals(token, lifetimeToken))
                return;
            DetachCore();
        }
    }

    private void DetachCore()
    {
        ++generation;
        if (observable is not null && changedHandler is not null)
            observable.PropertyChanged -= changedHandler;
        observable = null;
        changedHandler = null;
        model = null;
        owner = null;
        propertyNames = null;
        lifetime = null;
        lifetimeToken = null;
        lifetimeRegistration = null;
        synchronizationContext = null;
        attached = false;
    }
}
