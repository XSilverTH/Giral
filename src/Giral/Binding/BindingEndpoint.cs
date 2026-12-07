using System.ComponentModel;

namespace Giral;

internal delegate bool TryReadFunc<T>(out T value);

/// <summary>A typed read/write endpoint with an optional change subscription.</summary>
public sealed class BindingEndpoint<T>
{
    public BindingEndpoint(Func<T> Read, Action<T>? Write = null, Func<Action, IDisposable>? Subscribe = null)
    {
        this.Read = Read ?? throw new ArgumentNullException(nameof(Read));
        this.Write = Write;
        this.Subscribe = Subscribe;
    }

    internal BindingEndpoint(TryReadFunc<T> tryRead, Action<T>? write = null, Func<Action, IDisposable>? subscribe = null)
    {
        ArgumentNullException.ThrowIfNull(tryRead);
        TryRead = tryRead;
        Read = () => tryRead(out var value) ? value : default!;
        Write = write;
        Subscribe = subscribe;
    }

    public Func<T> Read { get; }
    public Action<T>? Write { get; }
    public Func<Action, IDisposable>? Subscribe { get; }
    internal TryReadFunc<T>? TryRead { get; }
    internal object? TargetObject { get; init; }

    public static BindingEndpoint<T> ReadOnly(Func<T> read, Func<Action, IDisposable>? subscribe = null) =>
        new(read, null, subscribe);

    public static BindingEndpoint<T> WriteOnly(Action<T> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        return new(static () => throw new InvalidOperationException("Write-only binding endpoint cannot be read."), write);
    }

    public static BindingEndpoint<T> ForProperty<TObject>(TObject instance, Func<TObject, T> read,
        Action<TObject, T>? write = null, string? propertyName = null)
        where TObject : class, INotifyPropertyChanged
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(read);
        return ForObjectProperty(instance, read, write, propertyName);
    }

    /// <summary>
    /// Creates an endpoint for a property on an object, observing <see cref="INotifyPropertyChanged"/>
    /// when implemented by <paramref name="instance"/>.
    /// </summary>
    public static BindingEndpoint<T> ForObjectProperty<TObject>(TObject instance, Func<TObject, T> read,
        Action<TObject, T>? write = null, string? propertyName = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(read);
        return new BindingEndpoint<T>(
            () => read(instance),
            write is null ? null : value => write(instance, value),
            instance is INotifyPropertyChanged observable
                ? changed => SubscribePropertyChanged(observable, propertyName, changed)
                : null);
    }

    /// <summary>Creates an endpoint backed by a Gir.Core <see cref="GObject.Property{T, TOwner}"/> definition.</summary>
    public static BindingEndpoint<T> ForNativeProperty<TOwner>(
        TOwner instance,
        GObject.Property<T, TOwner> property,
        bool readOnly = false,
        bool writeOnly = false)
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(property);

        var coerceEditableNull = typeof(T) == typeof(string) &&
                                 instance is Gtk.Editable &&
                                 string.Equals(property.UnmanagedName, "text", StringComparison.Ordinal);

        Func<T> read = writeOnly
            ? static () => throw new InvalidOperationException("Write-only native property cannot be read.")
            : () =>
            {
                var value = property.Get(instance);
                if (coerceEditableNull && value is null)
                    return (T)(object)string.Empty;
                return value;
            };

        Action<T>? write = readOnly
            ? null
            : value =>
            {
                if (coerceEditableNull && value is null)
                {
                    property.Set(instance, (T)(object)string.Empty);
                    return;
                }
                property.Set(instance, value);
            };

        Func<Action, IDisposable>? subscribe = writeOnly
            ? null
            : changed =>
            {
                var relay = new NotifyRelay(changed);
                GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> handler = relay.Invoke;
                property.Notify(instance, handler);
                return new EventSubscription(() =>
                {
                    relay.Clear();
                    property.Unnotify(instance, handler);
                });
            };

        return new BindingEndpoint<T>(read, write, subscribe) { TargetObject = instance };
    }

    /// <summary>Creates an endpoint for a custom native GObject property identified by its native name.</summary>
    public static BindingEndpoint<T> ForNativeProperty(
        GObject.Object instance,
        string nativePropertyName,
        Func<GObject.Object, T> read,
        Action<GObject.Object, T>? write = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePropertyName);
        ArgumentNullException.ThrowIfNull(read);

        return new BindingEndpoint<T>(
            () => read(instance),
            write is null ? null : value => write(instance, value),
            changed =>
            {
                var relay = new NotifyRelay(changed);
                GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> handler = relay.Invoke;
                GObject.Object.NotifySignal.Connect(instance, handler, detail: nativePropertyName);
                return new EventSubscription(() =>
                {
                    relay.Clear();
                    GObject.Object.NotifySignal.Disconnect(instance, handler);
                });
            });
    }

    internal static IDisposable SubscribePropertyChanged(
        INotifyPropertyChanged observable,
        string? propertyName,
        Action changed)
    {
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (string.IsNullOrEmpty(args.PropertyName) || propertyName is null || args.PropertyName == propertyName)
                changed();
        };
        observable.PropertyChanged += handler;
        return new EventSubscription(() => observable.PropertyChanged -= handler);
    }

    /// <summary>Combines observable typed inputs into a read-only endpoint.</summary>
    public static BindingEndpoint<TResult> Combine<TResult>(IReadOnlyList<BindingEndpoint<T>> sources,
        Func<IReadOnlyList<T>, TResult> combine)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(combine);
        if (sources.Count == 0) throw new ArgumentException("At least one source is required.", nameof(sources));
        var inputs = sources.ToArray();
        foreach (var source in inputs)
            ArgumentNullException.ThrowIfNull(source);
        return new BindingEndpoint<TResult>(
            () => combine(inputs.Select(static source => source.Read()).ToArray()),
            Subscribe: changed => SubscribeAll(inputs.Select(static s => s.Subscribe), changed));
    }

    /// <summary>Combines two observable typed inputs into a read-only endpoint.</summary>
    public static BindingEndpoint<TResult> Combine<T1, T2, TResult>(
        BindingEndpoint<T1> first,
        BindingEndpoint<T2> second,
        Func<T1, T2, TResult> combine)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(combine);
        return new BindingEndpoint<TResult>(
            () => combine(first.Read(), second.Read()),
            Subscribe: changed => SubscribeAll([first.Subscribe, second.Subscribe], changed));
    }

    /// <summary>Combines three observable typed inputs into a read-only endpoint.</summary>
    public static BindingEndpoint<TResult> Combine<T1, T2, T3, TResult>(
        BindingEndpoint<T1> first,
        BindingEndpoint<T2> second,
        BindingEndpoint<T3> third,
        Func<T1, T2, T3, TResult> combine)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(third);
        ArgumentNullException.ThrowIfNull(combine);
        return new BindingEndpoint<TResult>(
            () => combine(first.Read(), second.Read(), third.Read()),
            Subscribe: changed => SubscribeAll([first.Subscribe, second.Subscribe, third.Subscribe], changed));
    }

    internal static IDisposable SubscribeAll(IEnumerable<Func<Action, IDisposable>?> subscribers, Action changed)
    {
        var subscriptions = new List<IDisposable>();
        try
        {
            foreach (var subscribe in subscribers)
                if (subscribe?.Invoke(changed) is { } subscription)
                    subscriptions.Add(subscription);
        }
        catch (Exception error)
        {
            try { DisposeAll(subscriptions); }
            catch (Exception disposeError) { throw new AggregateException(error, disposeError); }
            throw;
        }
        return new CompositeSubscription(subscriptions.ToArray());
    }

    /// <summary>
    /// Creates an endpoint that follows a selected child endpoint as its parent value changes.
    /// Parent and child notifications are serialized; callers should marshal reads and subscriptions
    /// to the owning UI thread when the underlying endpoints are UI-affine.
    /// </summary>
    public static BindingEndpoint<T> ForPath<TParent>(BindingEndpoint<TParent?> parent,
        Func<TParent, BindingEndpoint<T>> select, T fallback)
        where TParent : class
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(select);
        return new BindingEndpoint<T>(
            () =>
            {
                var value = parent.Read();
                return value is null ? fallback : select(value).Read();
            },
            Subscribe: changed => new PathSubscription<TParent>(parent, select, changed));
    }

    private static void DisposeAll(IReadOnlyList<IDisposable> subscriptions)
    {
        List<Exception>? errors = null;
        for (var index = subscriptions.Count - 1; index >= 0; index--)
            try { subscriptions[index].Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is not null) throw new AggregateException(errors);
    }

    private sealed class PathSubscription<TParent> : IDisposable where TParent : class
    {
        private readonly object gate = new();
        private readonly BindingEndpoint<TParent?> parent;
        private readonly Func<TParent, BindingEndpoint<T>> select;
        private readonly Action changed;
        private IDisposable? parentSubscription;
        private IDisposable? childSubscription;
        private BindingEndpoint<T>? child;
        private long generation;
        private bool active = true;
        private bool initializing = true;

        public PathSubscription(BindingEndpoint<TParent?> parent,
            Func<TParent, BindingEndpoint<T>> select, Action changed)
        {
            this.parent = parent;
            this.select = select;
            this.changed = changed;
            try
            {
                parentSubscription = parent.Subscribe?.Invoke(ParentChanged);
                lock (gate) initializing = false;
                Refresh(notify: false);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void ParentChanged()
        {
            lock (gate)
                if (!active || initializing) return;
            Refresh(notify: true);
        }

        private void Refresh(bool notify)
        {
            BindingEndpoint<T>? next;
            IDisposable? oldSubscription;
            long currentGeneration;
            lock (gate)
            {
                if (!active) return;
                var parentValue = parent.Read();
                next = parentValue is null ? null : select(parentValue);
                if (ReferenceEquals(next, child))
                {
                    if (notify) changed();
                    return;
                }
                child = next;
                currentGeneration = ++generation;
                oldSubscription = childSubscription;
                childSubscription = null;
            }
            oldSubscription?.Dispose();

            IDisposable? newSubscription = null;
            if (next?.Subscribe is { } subscribe)
                newSubscription = subscribe(() => ChildChanged(currentGeneration));

            lock (gate)
            {
                if (!active || generation != currentGeneration)
                {
                    newSubscription?.Dispose();
                    return;
                }
                childSubscription = newSubscription;
                if (notify) changed();
            }
        }

        private void ChildChanged(long childGeneration)
        {
            lock (gate)
                if (active && generation == childGeneration) changed();
        }

        public void Dispose()
        {
            IDisposable? parentToken;
            IDisposable? childToken;
            lock (gate)
            {
                if (!active) return;
                active = false;
                generation++;
                parentToken = parentSubscription;
                childToken = childSubscription;
                parentSubscription = null;
                childSubscription = null;
            }
            DisposeAll(new[] { childToken, parentToken }.OfType<IDisposable>().ToArray());
        }
    }

    private sealed class NotifyRelay(Action changed)
    {
        private Action? changed = changed;

        public void Invoke(GObject.Object sender, GObject.Object.NotifySignalArgs args) =>
            Volatile.Read(ref changed)?.Invoke();

        public void Clear() => Interlocked.Exchange(ref changed, null);
    }

    private sealed class EventSubscription(Action dispose) : IDisposable
    {
        private Action? dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref dispose, null)?.Invoke();
    }

    private sealed class CompositeSubscription(IDisposable[] subscriptions) : IDisposable
    {
        private IDisposable[]? subscriptions = subscriptions;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref subscriptions, null);
            if (current is null) return;
            DisposeAll(current);
        }
    }
}


