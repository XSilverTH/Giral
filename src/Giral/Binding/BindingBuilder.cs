using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Giral;

/// <summary>Represents a bound target awaiting a source declaration.</summary>
public class TargetBinding<TTargetValue>
{
    internal TargetBinding(BindingScope scope, BindingEndpoint<TTargetValue> target)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Target = target ?? throw new ArgumentNullException(nameof(target));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public BindingScope Scope { get; }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public BindingEndpoint<TTargetValue> Target { get; }

    public BindingBuilder<TSourceValue, TTargetValue> From<TSource, TSourceValue>(
        TSource source,
        Func<TSource, TSourceValue> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"Source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example model => model.Property) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T>.");
    }

    public BindingBuilder<TSourceValue, TTargetValue> From<TSource, T1, T2, TSourceValue>(
        TSource source,
        Func<TSource, T1> first,
        Func<TSource, T2> second,
        Func<T1, T2, TSourceValue> combine)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(combine);
        throw new NotSupportedException(
            $"Multi-value source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass inline lambda expressions with Giral.Generator enabled, or use BindingEndpoint<T>.Combine.");
    }

    public BindingBuilder<TSourceValue, TTargetValue> From<TSource, T1, T2, T3, TSourceValue>(
        TSource source,
        Func<TSource, T1> first,
        Func<TSource, T2> second,
        Func<TSource, T3> third,
        Func<T1, T2, T3, TSourceValue> combine)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(third);
        ArgumentNullException.ThrowIfNull(combine);
        throw new NotSupportedException(
            $"Multi-value source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass inline lambda expressions with Giral.Generator enabled, or use BindingEndpoint<T>.Combine.");
    }

    public BindingBuilder<TSourceValue, TTargetValue> From<TSourceValue>(BindingEndpoint<TSourceValue> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CreateBuilder(source);
    }

    public BindingBuilder<TSourceValue, TTargetValue> From<T1, T2, TSourceValue>(
        BindingEndpoint<T1> first,
        BindingEndpoint<T2> second,
        Func<T1, T2, TSourceValue> combine)
    {
        return CreateBuilder(BindingEndpoint<object>.Combine(first, second, combine));
    }

    public BindingBuilder<TSourceValue, TTargetValue> From<T1, T2, T3, TSourceValue>(
        BindingEndpoint<T1> first,
        BindingEndpoint<T2> second,
        BindingEndpoint<T3> third,
        Func<T1, T2, T3, TSourceValue> combine)
    {
        return CreateBuilder(BindingEndpoint<object>.Combine(first, second, third, combine));
    }

    public BindingBuilder<TTargetValue, TTargetValue> FromConstant(TTargetValue value) =>
        CreateBuilder(new BindingEndpoint<TTargetValue>(() => value)).OneTime();

    public BindingBuilder<TSourceValue, TTargetValue> OneTime<TSourceValue>(Func<TSourceValue> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        return CreateBuilder(new BindingEndpoint<TSourceValue>(read)).OneTime();
    }

    [OverloadResolutionPriority(1)]
    public AsyncBindingBuilder<bool, TResult, TTargetValue> FromAsync<TResult>(
        Func<CancellationToken, ValueTask<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return CreateAsyncBuilder(new BindingEndpoint<bool>(static () => true), (_, ct) => execute(ct));
    }

    public AsyncBindingBuilder<bool, TResult, TTargetValue> FromAsync<TResult>(
        Func<CancellationToken, Task<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return CreateAsyncBuilder(new BindingEndpoint<bool>(static () => true), (_, ct) => new ValueTask<TResult>(execute(ct)));
    }

    [OverloadResolutionPriority(1)]
    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TSource, TInput, TResult>(
        TSource source,
        Func<TSource, TInput> selector,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(execute);
        throw new NotSupportedException(
            $"Async source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<T>.");
    }

    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TSource, TInput, TResult>(
        TSource source,
        Func<TSource, TInput> selector,
        Func<TInput, CancellationToken, Task<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(execute);
        throw new NotSupportedException(
            $"Async source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<T>.");
    }

    [OverloadResolutionPriority(1)]
    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TSource, TInput, TResult>(
        TSource source,
        Func<TSource, TInput> selector,
        Func<TInput, ValueTask<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(execute);
        throw new NotSupportedException(
            $"Async source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<T>.");
    }

    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TSource, TInput, TResult>(
        TSource source,
        Func<TSource, TInput> selector,
        Func<TInput, Task<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(execute);
        throw new NotSupportedException(
            $"Async source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<T>.");
    }

    [OverloadResolutionPriority(1)]
    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TInput, TResult>(
        BindingEndpoint<TInput> source,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(execute);
        return CreateAsyncBuilder(source, execute);
    }

    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TInput, TResult>(
        BindingEndpoint<TInput> source,
        Func<TInput, CancellationToken, Task<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(execute);
        return CreateAsyncBuilder(source, (input, ct) => new ValueTask<TResult>(execute(input, ct)));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public BindingBuilder<TSourceValue, TTargetValue> CreateBuilder<TSourceValue>(BindingEndpoint<TSourceValue> source) =>
        new(Scope, source, Target);

    [EditorBrowsable(EditorBrowsableState.Never)]
    public AsyncBindingBuilder<TInput, TResult, TTargetValue> CreateAsyncBuilder<TInput, TResult>(
        BindingEndpoint<TInput> source,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute) =>
        new(Scope, source, Target, execute);
}

/// <summary>Represents a bound target with an implicit default source model (such as a ViewModel).</summary>
public sealed class TargetBinding<TSource, TTargetValue> : TargetBinding<TTargetValue>
{
    internal TargetBinding(BindingScope scope, TSource source, BindingEndpoint<TTargetValue> target)
        : base(scope, target)
    {
        Source = source;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public TSource Source { get; }

    public BindingBuilder<TSourceValue, TTargetValue> From<TSourceValue>(Func<TSource, TSourceValue> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"Source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.Property) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T>.");
    }

    public BindingBuilder<TSourceValue, TTargetValue> From<T1, T2, TSourceValue>(
        Func<TSource, T1> first,
        Func<TSource, T2> second,
        Func<T1, T2, TSourceValue> combine)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(combine);
        throw new NotSupportedException(
            $"Multi-value source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass inline lambda expressions with Giral.Generator enabled, or use BindingEndpoint<T>.Combine.");
    }

    public BindingBuilder<TSourceValue, TTargetValue> From<T1, T2, T3, TSourceValue>(
        Func<TSource, T1> first,
        Func<TSource, T2> second,
        Func<TSource, T3> third,
        Func<T1, T2, T3, TSourceValue> combine)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(third);
        ArgumentNullException.ThrowIfNull(combine);
        throw new NotSupportedException(
            $"Multi-value source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass inline lambda expressions with Giral.Generator enabled, or use BindingEndpoint<T>.Combine.");
    }

    [OverloadResolutionPriority(1)]
    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TInput, TResult>(
        Func<TSource, TInput> selector,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(execute);
        throw new NotSupportedException(
            $"Async source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<T>.");
    }

    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TInput, TResult>(
        Func<TSource, TInput> selector,
        Func<TInput, CancellationToken, Task<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(execute);
        throw new NotSupportedException(
            $"Async source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<T>.");
    }

    [OverloadResolutionPriority(1)]
    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TInput, TResult>(
        Func<TSource, TInput> selector,
        Func<TInput, ValueTask<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(execute);
        throw new NotSupportedException(
            $"Async source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<T>.");
    }

    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TInput, TResult>(
        Func<TSource, TInput> selector,
        Func<TInput, Task<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(execute);
        throw new NotSupportedException(
            $"Async source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<T>.");
    }
}

/// <summary>Configures and activates a managed synchronous (or async-validated) binding.</summary>
public sealed class BindingBuilder<TSource, TTarget> : IPendingBinding
{
    private readonly BindingScope scope;
    private readonly BindingEndpoint<TSource> source;
    private readonly BindingEndpoint<TTarget> target;
    private readonly BindingOptions<TSource, TTarget> options = new();
    private BindingHandle? handle;
    private bool cancelled;

    internal BindingBuilder(BindingScope scope, BindingEndpoint<TSource> source, BindingEndpoint<TTarget> target)
    {
        this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        scope.EnqueuePending(this);
    }

    bool IPendingBinding.IsCommitted => handle is not null || cancelled;

    public BindingBuilder<TSource, TTarget> OneWay()
    {
        EnsureConfigurable();
        options.Mode = BindingMode.OneWay;
        return this;
    }

    public BindingBuilder<TSource, TTarget> TwoWay()
    {
        EnsureConfigurable();
        options.Mode = BindingMode.TwoWay;
        return this;
    }

    public BindingBuilder<TSource, TTarget> OneTime()
    {
        EnsureConfigurable();
        options.Mode = BindingMode.OneTime;
        return this;
    }

    public BindingBuilder<TSource, TTarget> OneWayToSource()
    {
        EnsureConfigurable();
        options.Mode = BindingMode.OneWayToSource;
        return this;
    }

    public BindingBuilder<TSource, TTarget> Trigger(BindingUpdateSourceTrigger trigger)
    {
        EnsureConfigurable();
        options.UpdateSourceTrigger = trigger;
        return this;
    }

    public BindingBuilder<TSource, TTarget> OnExplicitUpdate() =>
        Trigger(BindingUpdateSourceTrigger.Explicit);

    public BindingBuilder<TSource, TTarget> Debounce(TimeSpan delay)
    {
        EnsureConfigurable();
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay));
        options.SourceDebounce = delay;
        options.SourceThrottle = TimeSpan.Zero;
        return this;
    }

    public BindingBuilder<TSource, TTarget> Throttle(TimeSpan interval)
    {
        EnsureConfigurable();
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval));
        options.SourceThrottle = interval;
        options.SourceDebounce = TimeSpan.Zero;
        return this;
    }

    public BindingBuilder<TSource, TTarget> Convert(Func<TSource, TTarget> convert)
    {
        EnsureConfigurable();
        options.Convert = convert ?? throw new ArgumentNullException(nameof(convert));
        return this;
    }

    public BindingBuilder<TSource, TTarget> Convert(
        Func<TSource, TTarget> convert,
        Func<TTarget, TSource> convertBack)
    {
        EnsureConfigurable();
        options.Convert = convert ?? throw new ArgumentNullException(nameof(convert));
        options.ConvertBack = convertBack ?? throw new ArgumentNullException(nameof(convertBack));
        return this;
    }

    public BindingBuilder<TSource, TTarget> ConvertBack(Func<TTarget, TSource> convertBack)
    {
        EnsureConfigurable();
        options.ConvertBack = convertBack ?? throw new ArgumentNullException(nameof(convertBack));
        return this;
    }

    public BindingBuilder<TSource, TTarget> Fallback(TTarget fallbackValue)
    {
        EnsureConfigurable();
        options.HasFallbackValue = true;
        options.FallbackValue = fallbackValue;
        return this;
    }

    public BindingBuilder<TSource, TTarget> Validate(Func<TSource, string?> validate)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(validate);
        if (options.Validate is null)
            options.Validate = validate;
        else
        {
            var previous = options.Validate;
            options.Validate = value => previous(value) ?? validate(value);
        }
        return this;
    }

    public BindingBuilder<TSource, TTarget> Validate(Func<TSource, bool> isValid, string errorMessage)
    {
        ArgumentNullException.ThrowIfNull(isValid);
        ArgumentException.ThrowIfNullOrEmpty(errorMessage);
        return Validate(value => isValid(value) ? null : errorMessage);
    }

    [OverloadResolutionPriority(1)]
    public BindingBuilder<TSource, TTarget> ValidateAsync(
        Func<TSource, CancellationToken, ValueTask<string?>> validate,
        TimeSpan debounce = default)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(validate);
        if (debounce < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(debounce));
        options.ValidateAsync = validate;
        if (debounce > TimeSpan.Zero)
            options.ValidationDebounce = debounce;
        return this;
    }

    public BindingBuilder<TSource, TTarget> ValidateAsync(
        Func<TSource, CancellationToken, Task<string?>> validate,
        TimeSpan debounce = default)
    {
        ArgumentNullException.ThrowIfNull(validate);
        return ValidateAsync((value, ct) => new ValueTask<string?>(validate(value, ct)), debounce);
    }

    public BindingBuilder<TSource, TTarget> ValidationDebounce(TimeSpan delay)
    {
        EnsureConfigurable();
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay));
        options.ValidationDebounce = delay;
        return this;
    }

    public BindingBuilder<TSource, TTarget> OnValidationChanged(Action<string?> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        options.ValidationChanged += handler;
        return this;
    }

    public BindingBuilder<TSource, TTarget> OnValidatingChanged(Action<bool> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        options.ValidatingChanged += handler;
        return this;
    }

    public BindingBuilder<TSource, TTarget> ValidatingTo(Gtk.Widget widget)
    {
        ArgumentNullException.ThrowIfNull(widget);
        return OnValidatingChanged(widget.SetVisible);
    }

    public BindingBuilder<TSource, TTarget> ValidatingTo<TTargetWidget, TOwner>(
        TTargetWidget widget,
        GObject.Property<bool, TOwner> property)
        where TTargetWidget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        return OnValidatingChanged(validating => property.Set(widget, validating));
    }

    public BindingBuilder<TSource, TTarget> ValidatingTo<TTargetWidget>(
        TTargetWidget widget,
        Func<TTargetWidget, bool> property)
        where TTargetWidget : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        throw new NotSupportedException(
            $"Validating target property selector for '{typeof(TTargetWidget).Name}' was not intercepted at compile time. " +
            "Pass a GObject.Property<bool, TOwner> definition or use OnValidatingChanged.");
    }

    public BindingBuilder<TSource, TTarget> ValidationTo(Gtk.Label label, Func<string?, string>? format = null)
    {
        ArgumentNullException.ThrowIfNull(label);
        return OnValidationChanged(error => label.SetLabel(format is null ? error ?? string.Empty : format(error)));
    }

    public BindingBuilder<TSource, TTarget> ValidationTo<TTargetWidget, TOwner>(
        TTargetWidget widget,
        GObject.Property<string?, TOwner> property,
        Func<string?, string>? format = null)
        where TTargetWidget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        return OnValidationChanged(error => property.Set(widget, format is null ? error ?? string.Empty : format(error)));
    }

    public BindingBuilder<TSource, TTarget> ValidationTo<TTargetWidget>(
        TTargetWidget widget,
        Func<TTargetWidget, string?> property,
        Func<string?, string>? format = null)
        where TTargetWidget : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        throw new NotSupportedException(
            $"Validation target property selector for '{typeof(TTargetWidget).Name}' was not intercepted at compile time. " +
            "Pass a GObject.Property<string?, TOwner> definition or use OnValidationChanged.");
    }

    public BindingBuilder<TSource, TTarget> ValidationStyle(string cssClass = "error") =>
        ValidationStyle(RequireTargetWidget(nameof(ValidationStyle)), cssClass);

    public BindingBuilder<TSource, TTarget> ValidationStyle(Gtk.Widget widget, string cssClass = "error")
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentException.ThrowIfNullOrWhiteSpace(cssClass);
        return OnValidationChanged(error =>
        {
            if (string.IsNullOrEmpty(error))
                widget.RemoveCssClass(cssClass);
            else
                widget.AddCssClass(cssClass);
        });
    }

    public BindingBuilder<TSource, TTarget> ValidationVisible(Gtk.Widget widget)
    {
        ArgumentNullException.ThrowIfNull(widget);
        return OnValidationChanged(error => widget.SetVisible(!string.IsNullOrEmpty(error)));
    }

    /// <summary>Immediately connects this binding and returns its disposable handle.</summary>
    public BindingHandle Connect()
    {
        scope.Dispatcher.VerifyAccess();
        if (handle is not null)
            return handle;
        if (cancelled)
            throw new ObjectDisposedException(nameof(LifetimeScope));
        scope.RemovePending(this);
        handle = Binding.Connect(scope.Lifetime, scope.Dispatcher, source, target, options);
        return handle;
    }

    void IPendingBinding.Commit() => Connect();

    void IPendingBinding.Cancel() => cancelled = true;

    private void EnsureConfigurable()
    {
        if (handle is not null)
            throw new InvalidOperationException("Binding options cannot be modified after the binding has connected.");
        if (cancelled)
            throw new ObjectDisposedException(nameof(LifetimeScope));
    }

    private Gtk.Widget RequireTargetWidget(string methodName) =>
        target.TargetObject as Gtk.Widget
        ?? throw new InvalidOperationException($"{methodName}() without an explicit widget requires a binding target backed by a Gtk.Widget.");
}

/// <summary>Configures and activates an asynchronous binding.</summary>
public sealed class AsyncBindingBuilder<TInput, TResult, TTarget> : IPendingBinding
{
    private readonly BindingScope scope;
    private readonly BindingEndpoint<TInput> source;
    private readonly BindingEndpoint<TTarget> target;
    private readonly Func<TInput, CancellationToken, ValueTask<TResult>> execute;
    private readonly AsyncBindingOptions<TInput, TResult, TTarget> options = new();
    private IDisposable? handle;
    private bool cancelled;

    internal AsyncBindingBuilder(
        BindingScope scope,
        BindingEndpoint<TInput> source,
        BindingEndpoint<TTarget> target,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute)
    {
        this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        if (target.Write is null)
            throw new ArgumentException("The target endpoint must be writable.", nameof(target));
        scope.EnqueuePending(this);
    }

    bool IPendingBinding.IsCommitted => handle is not null || cancelled;

    public AsyncBindingBuilder<TInput, TResult, TTarget> Policy(OperationPolicy policy)
    {
        EnsureConfigurable();
        options.Policy = policy;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> LatestWins() => Policy(OperationPolicy.LatestWins);

    public AsyncBindingBuilder<TInput, TResult, TTarget> Exclusive() => Policy(OperationPolicy.Exclusive);

    public AsyncBindingBuilder<TInput, TResult, TTarget> Sequential() => Policy(OperationPolicy.Sequential);

    public AsyncBindingBuilder<TInput, TResult, TTarget> Concurrent() => Policy(OperationPolicy.Concurrent);

    public AsyncBindingBuilder<TInput, TResult, TTarget> Debounce(TimeSpan delay, bool debounceInitial = false)
    {
        EnsureConfigurable();
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay));
        options.Debounce = delay;
        options.Throttle = TimeSpan.Zero;
        options.CoalesceInitial = debounceInitial;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> Throttle(TimeSpan interval, bool throttleInitial = false)
    {
        EnsureConfigurable();
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval));
        options.Throttle = interval;
        options.Debounce = TimeSpan.Zero;
        options.CoalesceInitial = throttleInitial;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> Ownership(ResultOwnership ownership)
    {
        EnsureConfigurable();
        options.Ownership = ownership;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> Owned() => Ownership(ResultOwnership.Owned);

    public AsyncBindingBuilder<TInput, TResult, TTarget> Shared() => Ownership(ResultOwnership.Shared);

    public AsyncBindingBuilder<TInput, TResult, TTarget> PendingValue(TTarget? value)
    {
        EnsureConfigurable();
        options.HasPendingValue = true;
        options.PendingValue = value;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> Fallback(TTarget? value)
    {
        EnsureConfigurable();
        options.HasFallbackValue = true;
        options.FallbackValue = value;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> Convert(Func<TResult, TTarget> convert)
    {
        EnsureConfigurable();
        options.Convert = convert ?? throw new ArgumentNullException(nameof(convert));
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> OnReleaseUndelivered(Action<TResult> release)
    {
        EnsureConfigurable();
        options.ReleaseUndelivered = release ?? throw new ArgumentNullException(nameof(release));
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> OnReleaseResult(Action<TResult> release)
    {
        EnsureConfigurable();
        options.ReleaseResult = release ?? throw new ArgumentNullException(nameof(release));
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> OnLoadingChanged(Action<bool> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        options.LoadingChanged += handler;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> LoadingStyle(string cssClass = "loading") =>
        LoadingStyle(RequireTargetWidget(nameof(LoadingStyle)), cssClass);

    public AsyncBindingBuilder<TInput, TResult, TTarget> LoadingStyle(Gtk.Widget widget, string cssClass = "loading")
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentException.ThrowIfNullOrWhiteSpace(cssClass);
        return OnLoadingChanged(loading =>
        {
            if (loading)
                widget.AddCssClass(cssClass);
            else
                widget.RemoveCssClass(cssClass);
        });
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> LoadingTo(Gtk.Widget widget)
    {
        ArgumentNullException.ThrowIfNull(widget);
        return OnLoadingChanged(widget.SetVisible);
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> LoadingTo<TTargetWidget, TOwner>(
        TTargetWidget widget,
        GObject.Property<bool, TOwner> property)
        where TTargetWidget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        return OnLoadingChanged(loading => property.Set(widget, loading));
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> LoadingTo<TTargetWidget>(
        TTargetWidget widget,
        Func<TTargetWidget, bool> property)
        where TTargetWidget : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        throw new NotSupportedException(
            $"Loading target property selector for '{typeof(TTargetWidget).Name}' was not intercepted at compile time. " +
            "Pass a GObject.Property<bool, TOwner> definition or use OnLoadingChanged.");
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> OnSuccess(Action<TResult> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        options.Succeeded += handler;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> OnError(Action<Exception?> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        options.ErrorChanged += handler;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> ErrorStyle(string cssClass = "error") =>
        ErrorStyle(RequireTargetWidget(nameof(ErrorStyle)), cssClass);

    public AsyncBindingBuilder<TInput, TResult, TTarget> ErrorStyle(Gtk.Widget widget, string cssClass = "error")
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentException.ThrowIfNullOrWhiteSpace(cssClass);
        return OnError(error =>
        {
            if (error is null)
                widget.RemoveCssClass(cssClass);
            else
                widget.AddCssClass(cssClass);
        });
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> ErrorTo(Gtk.Label label, Func<Exception?, string>? format = null)
    {
        ArgumentNullException.ThrowIfNull(label);
        return OnError(error => label.SetLabel(format is null ? error?.Message ?? string.Empty : format(error)));
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> ErrorTo<TTargetWidget, TOwner>(
        TTargetWidget widget,
        GObject.Property<string?, TOwner> property,
        Func<Exception?, string>? format = null)
        where TTargetWidget : GObject.Object, TOwner
        where TOwner : class
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        return OnError(error => property.Set(widget, format is null ? error?.Message ?? string.Empty : format(error)));
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> ErrorTo<TTargetWidget>(
        TTargetWidget widget,
        Func<TTargetWidget, string?> property,
        Func<Exception?, string>? format = null)
        where TTargetWidget : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(property);
        throw new NotSupportedException(
            $"Error target property selector for '{typeof(TTargetWidget).Name}' was not intercepted at compile time. " +
            "Pass a GObject.Property<string?, TOwner> definition or use OnError.");
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> ErrorVisible(Gtk.Widget widget)
    {
        ArgumentNullException.ThrowIfNull(widget);
        return OnError(error => widget.SetVisible(error is not null));
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> OnStateChanged(Action<AsyncOperationSnapshot> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        options.StateChanged += handler;
        return this;
    }

    public IDisposable Connect()
    {
        scope.Dispatcher.VerifyAccess();
        if (handle is not null)
            return handle;
        if (cancelled)
            throw new ObjectDisposedException(nameof(LifetimeScope));
        if (options.Convert is null &&
            typeof(TResult) != typeof(TTarget) &&
            !typeof(TTarget).IsAssignableFrom(typeof(TResult)))
        {
            throw new InvalidOperationException(
                $"A converter is required to convert async result {typeof(TResult)} to target {typeof(TTarget)}.");
        }

        scope.RemovePending(this);
        handle = AsyncBinding.Connect(scope.Lifetime, scope.Dispatcher, source, target, execute, options);
        return handle;
    }

    void IPendingBinding.Commit() => Connect();

    void IPendingBinding.Cancel() => cancelled = true;

    private void EnsureConfigurable()
    {
        if (handle is not null)
            throw new InvalidOperationException("Async binding options cannot be modified after the binding has connected.");
        if (cancelled)
            throw new ObjectDisposedException(nameof(LifetimeScope));
    }

    private Gtk.Widget RequireTargetWidget(string methodName) =>
        target.TargetObject as Gtk.Widget
        ?? throw new InvalidOperationException($"{methodName}() without an explicit widget requires a binding target backed by a Gtk.Widget.");
}

public static class BindingBuilderExtensions
{
    /// <summary>Formats source values into a string target using either a composite format (<c>{0}</c>) or <see cref="IFormattable"/> format specifier.</summary>
    public static BindingBuilder<TSource, string?> Format<TSource>(
        this BindingBuilder<TSource, string?> builder,
        string format,
        IFormatProvider? provider = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(format);
        var activeProvider = provider ?? CultureInfo.CurrentCulture;
        return builder.Convert(value => BindingFormatting.FormatValue(value, format, activeProvider));
    }

    /// <summary>Formats async results into a string target using either a composite format (<c>{0}</c>) or <see cref="IFormattable"/> format specifier.</summary>
    public static AsyncBindingBuilder<TInput, TResult, string?> Format<TInput, TResult>(
        this AsyncBindingBuilder<TInput, TResult, string?> builder,
        string format,
        IFormatProvider? provider = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(format);
        var activeProvider = provider ?? CultureInfo.CurrentCulture;
        return builder.Convert(value => BindingFormatting.FormatValue(value, format, activeProvider));
    }
}

internal static class BindingFormatting
{
    internal static string FormatValue<T>(T value, string format, IFormatProvider provider)
    {
        if (value is null)
            return string.Empty;
        if (format.Contains('{', StringComparison.Ordinal))
            return string.Format(provider, format, value);
        if (value is IFormattable formattable)
            return formattable.ToString(format, provider);
        return value.ToString() ?? string.Empty;
    }
}

public sealed class MenuBindingTarget
{
    private readonly BindingScope scope;
    private readonly Gio.Menu menu;

    internal MenuBindingTarget(BindingScope scope, Gio.Menu menu)
    {
        this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
        this.menu = menu ?? throw new ArgumentNullException(nameof(menu));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public BindingScope Scope => scope;

    public MenuBindingBuilder<TValue> From<TValue>(BindingEndpoint<TValue> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new(scope, menu, source);
    }

    public MenuBindingBuilder<TValue> From<TSource, TValue>(TSource source, Func<TSource, TValue> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"Menu source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example model => model.Items) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T>.");
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public MenuBindingBuilder<TValue> FromEndpoint<TValue>(BindingEndpoint<TValue> source) =>
        From(source);
}

public sealed class MenuBindingTarget<TSource>
{
    private readonly BindingScope scope;
    private readonly TSource source;
    private readonly Gio.Menu menu;

    internal MenuBindingTarget(BindingScope scope, TSource source, Gio.Menu menu)
    {
        this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
        this.source = source;
        this.menu = menu ?? throw new ArgumentNullException(nameof(menu));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public BindingScope Scope => scope;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public TSource Source => source;

    public MenuBindingBuilder<TValue> From<TValue>(Func<TSource, TValue> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"Menu source selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.Items) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T>.");
    }

    public MenuBindingBuilder<TValue> From<TValue>(BindingEndpoint<TValue> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new(scope, menu, source);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public MenuBindingBuilder<TValue> FromEndpoint<TValue>(BindingEndpoint<TValue> source) =>
        From(source);
}

public sealed class MenuBindingBuilder<TValue>
{
    private readonly BindingScope scope;
    private readonly Gio.Menu menu;
    private readonly BindingEndpoint<TValue> source;

    internal MenuBindingBuilder(BindingScope scope, Gio.Menu menu, BindingEndpoint<TValue> source)
    {
        this.scope = scope;
        this.menu = menu;
        this.source = source;
    }

    public BindingBuilder<TValue, TValue> Populate(Action<MenuBuilder, TValue> populate)
    {
        ArgumentNullException.ThrowIfNull(populate);
        var currentMenu = menu;
        var registry = scope.TryGetCommandRegistry();
        if (registry is not null)
            NativeMenu.SyncAccelerators(currentMenu, registry, scope.Lifetime, scope.Dispatcher);
        var target = BindingEndpoint<TValue>.WriteOnly(
            value => NativeMenu.Rebuild(currentMenu, builder => populate(builder, value), registry));
        return new TargetBinding<TValue>(scope, target).CreateBuilder(source);
    }
}
