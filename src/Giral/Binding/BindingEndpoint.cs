namespace Giral;

/// <summary>A typed read/write endpoint with an optional change subscription.</summary>
public sealed class BindingEndpoint<T>(Func<T> Read, Action<T>? Write = null, Func<Action, IDisposable>? Subscribe = null)
{
    public Func<T> Read { get; } = Read ?? throw new ArgumentNullException(nameof(Read));
    public Action<T>? Write { get; } = Write;
    public Func<Action, IDisposable>? Subscribe { get; } = Subscribe;

    public static BindingEndpoint<T> ForProperty<TObject>(TObject instance, Func<TObject, T> read,
        Action<TObject, T>? write = null, string? propertyName = null)
        where TObject : class, System.ComponentModel.INotifyPropertyChanged
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(read);
        return new BindingEndpoint<T>(() => read(instance), write is null ? null : value => write(instance, value),
            changed =>
            {
                System.ComponentModel.PropertyChangedEventHandler handler = (_, args) =>
                {
                    if (string.IsNullOrEmpty(args.PropertyName) || propertyName is null || args.PropertyName == propertyName)
                        changed();
                };
                instance.PropertyChanged += handler;
                return new EventSubscription(() => instance.PropertyChanged -= handler);
            });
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
        return new BindingEndpoint<TResult>(() => combine(inputs.Select(static source => source.Read()).ToArray()),
            Subscribe: changed =>
            {
                var subscriptions = new List<IDisposable>(inputs.Length);
                try
                {
                    foreach (var source in inputs)
                        if (source.Subscribe?.Invoke(changed) is { } subscription)
                            subscriptions.Add(subscription);
                }
                catch (Exception error)
                {
                    try { DisposeAll(subscriptions); }
                    catch (Exception disposeError) { throw new AggregateException(error, disposeError); }
                    throw;
                }
                return new CompositeSubscription(subscriptions.ToArray());
            });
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


