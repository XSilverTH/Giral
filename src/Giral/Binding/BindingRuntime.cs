using System.ComponentModel;

namespace Giral.Internal;

[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct PathStep(string PropertyName, Func<object, object?>? GetNext);

[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct PathChain(PathStep[] Steps);

[EditorBrowsable(EditorBrowsableState.Never)]
public delegate bool TrySelector<in TSource, TResult>(TSource source, out TResult value);

/// <summary>Compile-time generated binding runtime support.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class BindingRuntime
{
    public static TargetBinding<TTargetValue> BindEndpoint<TTargetValue>(
        BindingScope scope,
        BindingEndpoint<TTargetValue> target)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(target);
        return new TargetBinding<TTargetValue>(scope, target);
    }

    public static TargetBinding<TViewModel, TTargetValue> BindEndpoint<TViewModel, TTargetValue>(
        BindingScope<TViewModel> scope,
        BindingEndpoint<TTargetValue> target)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(target);
        return new TargetBinding<TViewModel, TTargetValue>(scope.Scope, scope.Source, target);
    }

    public static TargetBinding<TTargetValue> BindProperty<TTarget, TOwner, TTargetValue>(
        BindingScope scope,
        TTarget target,
        GObject.Property<TTargetValue, TOwner> property,
        bool canRead,
        bool canWrite)
        where TTarget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(property);
        return new TargetBinding<TTargetValue>(
            scope,
            BindingEndpoint<TTargetValue>.ForNativeProperty<TOwner>(
                target,
                property,
                readOnly: !canWrite,
                writeOnly: !canRead));
    }

    public static TargetBinding<TViewModel, TTargetValue> BindProperty<TViewModel, TTarget, TOwner, TTargetValue>(
        BindingScope<TViewModel> scope,
        TTarget target,
        GObject.Property<TTargetValue, TOwner> property,
        bool canRead,
        bool canWrite)
        where TTarget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(property);
        return new TargetBinding<TViewModel, TTargetValue>(
            scope.Scope,
            scope.Source,
            BindingEndpoint<TTargetValue>.ForNativeProperty<TOwner>(
                target,
                property,
                readOnly: !canWrite,
                writeOnly: !canRead));
    }

    public static BindingEndpoint<TResult> CreatePropertyEndpoint<TSource, TResult>(
        TSource source,
        string propertyName,
        Func<TSource, TResult> read,
        Action<TSource, TResult>? write = null)
    {
        ArgumentNullException.ThrowIfNull(read);
        return new BindingEndpoint<TResult>(
            (out TResult value) =>
            {
                if (source is null)
                {
                    value = default!;
                    return false;
                }
                value = read(source);
                return true;
            },
            write is null
                ? null
                : value =>
                {
                    if (source is null)
                        throw new InvalidOperationException("Cannot update a null binding source.");
                    write(source, value);
                },
            source is INotifyPropertyChanged observable
                ? changed => BindingEndpoint<TResult>.SubscribePropertyChanged(observable, propertyName, changed)
                : null);
    }

    public static BindingEndpoint<TResult> CreatePathEndpoint<TSource, TResult>(
        BindingScope scope,
        TSource source,
        TrySelector<TSource, TResult> tryRead,
        Action<TSource, TResult>? write,
        PathStep[] steps)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(tryRead);
        ArgumentNullException.ThrowIfNull(steps);
        return new BindingEndpoint<TResult>(
            (out TResult value) =>
            {
                if (source is null)
                {
                    value = default!;
                    return false;
                }
                return tryRead(source, out value);
            },
            write is null
                ? null
                : value =>
                {
                    if (source is null)
                        throw new InvalidOperationException("Cannot update a null binding source.");
                    write(source, value);
                },
            steps.Length == 0
                ? null
                : changed => new PathChainObserver(scope.Dispatcher, scope.Lifetime, source, steps, changed));
    }

    public static BindingEndpoint<TResult> CreateComputedEndpoint<TSource, TResult>(
        BindingScope scope,
        TSource source,
        Func<TSource, TResult> evaluate,
        PathChain[] dependencies,
        bool observeWholeRoot = false)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(evaluate);
        ArgumentNullException.ThrowIfNull(dependencies);
        return new BindingEndpoint<TResult>(
            (out TResult value) =>
            {
                if (source is null)
                {
                    value = default!;
                    return false;
                }
                value = evaluate(source);
                return true;
            },
            write: null,
            subscribe: (dependencies.Length == 0 && (!observeWholeRoot || source is not INotifyPropertyChanged))
                ? null
                : changed =>
                {
                    var subscriptions = new List<IDisposable>(dependencies.Length + (observeWholeRoot ? 1 : 0));
                    try
                    {
                        if (observeWholeRoot && source is INotifyPropertyChanged rootObservable)
                            subscriptions.Add(BindingEndpoint<TResult>.SubscribePropertyChanged(rootObservable, null, changed));
                        foreach (var chain in dependencies)
                        {
                            if (chain.Steps.Length > 0)
                                subscriptions.Add(new PathChainObserver(scope.Dispatcher, scope.Lifetime, source, chain.Steps, changed));
                        }
                    }
                    catch
                    {
                        for (var i = subscriptions.Count - 1; i >= 0; i--)
                            subscriptions[i].Dispose();
                        throw;
                    }
                    return new CompositeObserver(subscriptions);
                });
    }

    public static BindingBuilder<TSource, TTarget> ValidationToProperty<TSource, TTarget, TTargetWidget, TOwner, TString>(
        BindingBuilder<TSource, TTarget> builder,
        TTargetWidget widget,
        GObject.Property<TString, TOwner> property,
        Func<string?, string>? format)
        where TTargetWidget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        return builder.OnValidationChanged(error =>
            property.Set(widget, (TString)(object)(format is null ? error ?? string.Empty : format(error))));
    }

    public static BindingBuilder<TSource, TTarget> ValidatingToProperty<TSource, TTarget, TTargetWidget, TOwner>(
        BindingBuilder<TSource, TTarget> builder,
        TTargetWidget widget,
        GObject.Property<bool, TOwner> property)
        where TTargetWidget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        return builder.OnValidatingChanged(validating => property.Set(widget, validating));
    }

    public static AsyncBindingBuilder<TInput, TResult, TTarget> LoadingToProperty<TInput, TResult, TTarget, TTargetWidget, TOwner>(
        AsyncBindingBuilder<TInput, TResult, TTarget> builder,
        TTargetWidget widget,
        GObject.Property<bool, TOwner> property)
        where TTargetWidget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        return builder.OnLoadingChanged(loading => property.Set(widget, loading));
    }

    public static AsyncBindingBuilder<TInput, TResult, TTarget> ErrorToProperty<TInput, TResult, TTarget, TTargetWidget, TOwner, TString>(
        AsyncBindingBuilder<TInput, TResult, TTarget> builder,
        TTargetWidget widget,
        GObject.Property<TString, TOwner> property,
        Func<Exception?, string>? format)
        where TTargetWidget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        return builder.OnError(error =>
            property.Set(widget, (TString)(object)(format is null ? error?.Message ?? string.Empty : format(error))));
    }

    private sealed class CompositeObserver(List<IDisposable> subscriptions) : IDisposable
    {
        private List<IDisposable>? subscriptions = subscriptions;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref subscriptions, null);
            if (current is null)
                return;
            List<Exception>? errors = null;
            for (var i = current.Count - 1; i >= 0; i--)
            {
                try { current[i].Dispose(); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            if (errors is { Count: 1 }) throw errors[0];
            if (errors is { Count: > 1 }) throw new AggregateException(errors);
        }
    }

    private sealed class PathChainObserver : IDisposable
    {
        private readonly object gate = new();
        private readonly IUiDispatcher dispatcher;
        private readonly LifetimeScope lifetime;
        private readonly object? root;
        private readonly PathStep[] steps;
        private readonly Action changed;
        private readonly INotifyPropertyChanged?[] targets;
        private readonly PropertyChangedEventHandler?[] handlers;
        private long generation;
        private bool active = true;

        public PathChainObserver(
            IUiDispatcher dispatcher,
            LifetimeScope lifetime,
            object? root,
            PathStep[] steps,
            Action changed)
        {
            this.dispatcher = dispatcher;
            this.lifetime = lifetime;
            this.root = root;
            this.steps = steps;
            this.changed = changed;
            targets = new INotifyPropertyChanged?[steps.Length];
            handlers = new PropertyChangedEventHandler?[steps.Length];
            AttachFrom(0, root);
        }

        private void AttachFrom(int startIndex, object? current)
        {
            for (var i = startIndex; i < steps.Length; i++)
            {
                if (current is null)
                    break;

                if (current is INotifyPropertyChanged observable)
                {
                    var level = i;
                    var propertyName = steps[i].PropertyName;
                    var expectedTarget = observable;
                    PropertyChangedEventHandler handler = (_, args) =>
                    {
                        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == propertyName)
                            OnLevelChanged(level, expectedTarget);
                    };

                    lock (gate)
                    {
                        if (!active)
                            return;
                        targets[i] = observable;
                        handlers[i] = handler;
                    }
                    observable.PropertyChanged += handler;
                }

                if (i < steps.Length - 1 && steps[i].GetNext is { } getNext)
                    current = getNext(current);
                else
                    break;
            }
        }

        private void OnLevelChanged(int level, INotifyPropertyChanged expectedTarget)
        {
            long currentGen;
            lock (gate)
            {
                if (!active || !ReferenceEquals(targets[level], expectedTarget))
                    return;
                currentGen = generation;
            }

            if (level == steps.Length - 1)
            {
                changed();
                return;
            }

            if (dispatcher.CheckAccess())
            {
                RefreshFrom(level, expectedTarget, currentGen);
                return;
            }

            try
            {
                dispatcher.Post(() => RefreshFrom(level, expectedTarget, currentGen));
            }
            catch (InvalidOperationException) when (!lifetime.IsActive)
            {
            }
            catch (Exception error)
            {
                lifetime.Report(error, ErrorSubsystem.Binding, "RefreshPath");
            }
        }

        private void RefreshFrom(int level, INotifyPropertyChanged expectedTarget, long expectedGen)
        {
            var detached = new List<(INotifyPropertyChanged Target, PropertyChangedEventHandler Handler)>();
            object? nextValue;
            long nextGen;

            lock (gate)
            {
                if (!active || generation != expectedGen || !ReferenceEquals(targets[level], expectedTarget))
                    return;
                nextGen = ++generation;
                for (var i = level + 1; i < steps.Length; i++)
                {
                    if (targets[i] is { } oldTarget && handlers[i] is { } oldHandler)
                        detached.Add((oldTarget, oldHandler));
                    targets[i] = null;
                    handlers[i] = null;
                }
            }

            foreach (var (oldTarget, oldHandler) in detached)
            {
                try { oldTarget.PropertyChanged -= oldHandler; }
                catch (Exception error) { lifetime.Report(error, ErrorSubsystem.Binding, "DetachPath"); }
            }

            try
            {
                nextValue = steps[level].GetNext?.Invoke(expectedTarget);
            }
            catch (Exception error)
            {
                lifetime.Report(error, ErrorSubsystem.Binding, "ReadPath");
                return;
            }

            AttachFromCheckingGeneration(level + 1, nextValue, nextGen);

            bool shouldNotify;
            lock (gate)
                shouldNotify = active && generation == nextGen;

            if (shouldNotify)
                changed();
        }

        private void AttachFromCheckingGeneration(int startIndex, object? current, long expectedGen)
        {
            for (var i = startIndex; i < steps.Length; i++)
            {
                if (current is null)
                    break;

                if (current is INotifyPropertyChanged observable)
                {
                    var level = i;
                    var propertyName = steps[i].PropertyName;
                    var expectedTarget = observable;
                    PropertyChangedEventHandler handler = (_, args) =>
                    {
                        if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == propertyName)
                            OnLevelChanged(level, expectedTarget);
                    };

                    lock (gate)
                    {
                        if (!active || generation != expectedGen)
                            return;
                        targets[i] = observable;
                        handlers[i] = handler;
                    }
                    observable.PropertyChanged += handler;

                    bool stillCurrent;
                    lock (gate)
                        stillCurrent = active && generation == expectedGen && ReferenceEquals(targets[i], observable);
                    if (!stillCurrent)
                    {
                        observable.PropertyChanged -= handler;
                        return;
                    }
                }

                if (i < steps.Length - 1 && steps[i].GetNext is { } getNext)
                    current = getNext(current);
                else
                    break;
            }
        }

        public void Dispose()
        {
            var detached = new List<(INotifyPropertyChanged Target, PropertyChangedEventHandler Handler)>();
            lock (gate)
            {
                if (!active)
                    return;
                active = false;
                generation++;
                for (var i = 0; i < steps.Length; i++)
                {
                    if (targets[i] is { } target && handlers[i] is { } handler)
                        detached.Add((target, handler));
                    targets[i] = null;
                    handlers[i] = null;
                }
            }

            List<Exception>? errors = null;
            for (var i = detached.Count - 1; i >= 0; i--)
            {
                try { detached[i].Target.PropertyChanged -= detached[i].Handler; }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            if (errors is { Count: 1 }) throw errors[0];
            if (errors is { Count: > 1 }) throw new AggregateException(errors);
        }
    }
}
