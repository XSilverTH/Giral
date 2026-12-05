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
                lifetimeRegistration = lifetime.OnRelease(() => Release(releaseToken));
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
        lock (gate)
        {
            if (!attached || lifetime?.IsActive != true || token != generation || model is null || owner is null || propertyNames is null)
                return;

            string[] nativeNames;
            if (string.IsNullOrEmpty(propertyName))
                nativeNames = propertyNames.Values.Distinct(StringComparer.Ordinal).ToArray();
            else if (propertyNames.TryGetValue(propertyName, out var nativeName))
                nativeNames = [nativeName];
            else
                return;

            if (Environment.CurrentManagedThreadId == ownerThreadId)
            {
                Notify(owner, nativeNames);
                return;
            }

            void Deliver()
            {
                lock (gate)
                {
                    if (!attached || lifetime?.IsActive != true || token != generation || model is null || owner is null)
                        return;
                    Notify(owner, nativeNames);
                }
            }

            try
            {
                if (synchronizationContext is not null)
                    synchronizationContext.Post(static state => ((Action)state!).Invoke(), (Action)Deliver);
                else
                    GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () => { Deliver(); return false; });
            }
            catch (Exception error) { NativeProjectionInterop.Report(error); }
        }
    }

    private static void Notify(GObject.Object target, IEnumerable<string> nativeNames)
    {
        foreach (var name in nativeNames)
        {
            try { target.Notify(name); }
            catch (Exception error) { NativeProjectionInterop.Report(error); }
        }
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
