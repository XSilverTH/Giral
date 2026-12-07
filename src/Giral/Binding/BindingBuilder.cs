using System.ComponentModel;
using System.Globalization;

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

    public AsyncBindingBuilder<TInput, TResult, TTargetValue> FromAsync<TInput, TResult>(
        BindingEndpoint<TInput> source,
        Func<TInput, CancellationToken, ValueTask<TResult>> execute)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(execute);
        return CreateAsyncBuilder(source, execute);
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
}

/// <summary>Configures and activates a managed synchronous binding.</summary>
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

    public BindingBuilder<TSource, TTarget> OnValidationChanged(Action<string?> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        options.ValidationChanged += handler;
        return this;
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
}

/// <summary>Configures and activates a latest-wins asynchronous binding.</summary>
public sealed class AsyncBindingBuilder<TInput, TResult, TTarget> : IPendingBinding
{
    private readonly BindingScope scope;
    private readonly BindingEndpoint<TInput> source;
    private readonly BindingEndpoint<TTarget> target;
    private readonly Func<TInput, CancellationToken, ValueTask<TResult>> execute;
    private Func<TResult, TTarget>? convert;
    private Action<TResult>? releaseUndelivered;
    private bool hasPendingValue;
    private TTarget? pendingValue;
    private bool hasFallbackValue;
    private TTarget? fallbackValue;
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

    public AsyncBindingBuilder<TInput, TResult, TTarget> PendingValue(TTarget value)
    {
        EnsureConfigurable();
        hasPendingValue = true;
        pendingValue = value;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> Fallback(TTarget value)
    {
        EnsureConfigurable();
        hasFallbackValue = true;
        fallbackValue = value;
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> Convert(Func<TResult, TTarget> convert)
    {
        EnsureConfigurable();
        this.convert = convert ?? throw new ArgumentNullException(nameof(convert));
        return this;
    }

    public AsyncBindingBuilder<TInput, TResult, TTarget> OnReleaseUndelivered(Action<TResult> release)
    {
        EnsureConfigurable();
        releaseUndelivered = release ?? throw new ArgumentNullException(nameof(release));
        return this;
    }

    public IDisposable Connect()
    {
        scope.Dispatcher.VerifyAccess();
        if (handle is not null)
            return handle;
        if (cancelled)
            throw new ObjectDisposedException(nameof(LifetimeScope));
        if (convert is null && typeof(TResult) != typeof(TTarget))
            throw new InvalidOperationException(
                $"A converter is required to convert async result {typeof(TResult)} to target {typeof(TTarget)}.");

        scope.RemovePending(this);

        if (hasPendingValue)
            target.Write!(pendingValue!);

        var asyncTarget = new BindingEndpoint<AsyncExecutionOutcome>(
            static () => throw new InvalidOperationException("Async target is write-only."),
            outcome =>
            {
                if (!outcome.Succeeded)
                {
                    target.Write!(fallbackValue!);
                    return;
                }

                var result = outcome.Value;
                if (hasFallbackValue && result is null)
                {
                    target.Write!(fallbackValue!);
                    return;
                }

                TTarget finalValue;
                if (convert is not null)
                {
                    try
                    {
                        finalValue = convert(result);
                    }
                    catch (Exception) when (hasFallbackValue)
                    {
                        target.Write!(fallbackValue!);
                        return;
                    }
                }
                else
                {
                    finalValue = System.Runtime.CompilerServices.Unsafe.As<TResult, TTarget>(ref result);
                }

                target.Write!(finalValue);
            });

        Func<TInput, CancellationToken, ValueTask<AsyncExecutionOutcome>> run = async (input, cancellationToken) =>
        {
            if (hasPendingValue && scope.Dispatcher.CheckAccess())
                target.Write!(pendingValue!);

            try
            {
                return new AsyncExecutionOutcome(true, await execute(input, cancellationToken));
            }
            catch (Exception error) when (hasFallbackValue && error is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return new AsyncExecutionOutcome(false, default!);
            }
        };

        Action<AsyncExecutionOutcome>? releaseOutcome = releaseUndelivered is null
            ? null
            : outcome =>
            {
                if (outcome.Succeeded)
                    releaseUndelivered(outcome.Value);
            };

        handle = AsyncBinding.Connect(scope.Lifetime, scope.Dispatcher, source, asyncTarget, run, releaseOutcome);
        return handle;
    }

    private readonly struct AsyncExecutionOutcome(bool succeeded, TResult value)
    {
        public bool Succeeded { get; } = succeeded;
        public TResult Value { get; } = value;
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
