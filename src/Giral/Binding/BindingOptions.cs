namespace Giral;

public enum BindingMode
{
    OneWay,
    TwoWay,
    OneTime,
    OneWayToSource
}

public enum BindingUpdateSourceTrigger
{
    Changed,
    Explicit
}

/// <summary>Conversion, validation, coalescing, and update policy for a binding.</summary>
public sealed class BindingOptions<TSource, TTarget>
{
    public BindingMode Mode { get; set; } = BindingMode.OneWay;
    public Func<TSource, TTarget> Convert { get; set; } = BindingConversion<TSource, TTarget>.Convert;
    public Func<TTarget, TSource>? ConvertBack { get; set; }
    /// <summary>Returns null when valid, otherwise the validation message.</summary>
    public Func<TSource, string?>? Validate { get; set; }
    /// <summary>Asynchronously validates a value, returning null when valid or an error message.</summary>
    public Func<TSource, CancellationToken, ValueTask<string?>>? ValidateAsync { get; set; }
    /// <summary>Optional debounce interval applied before invoking <see cref="ValidateAsync"/>.</summary>
    public TimeSpan ValidationDebounce { get; set; }
    /// <summary>
    /// Receives validation errors, conversion failures, and source write rejections (or <c>null</c> when cleared).
    /// </summary>
    public Action<string?>? ValidationChanged { get; set; }
    /// <summary>Receives whether asynchronous validation is currently in flight.</summary>
    public Action<bool>? ValidatingChanged { get; set; }
    public BindingUpdateSourceTrigger UpdateSourceTrigger { get; set; } = BindingUpdateSourceTrigger.Changed;
    /// <summary>
    /// Enables <see cref="FallbackValue"/> when the source input is <c>null</c> or forward conversion throws.
    /// </summary>
    public bool HasFallbackValue { get; set; }
    public TTarget? FallbackValue { get; set; }
    /// <summary>Optional debounce interval applied to source-to-target updates.</summary>
    public TimeSpan SourceDebounce { get; set; }
    /// <summary>Optional throttle interval applied to source-to-target updates.</summary>
    public TimeSpan SourceThrottle { get; set; }
}

internal static class BindingConversion<TSource, TTarget>
{
    private static readonly bool SameType = typeof(TSource) == typeof(TTarget);
    private static readonly bool Assignable = typeof(TTarget).IsAssignableFrom(typeof(TSource));
    private static readonly bool ReverseSameType = typeof(TTarget) == typeof(TSource);
    private static readonly bool ReverseAssignable = typeof(TSource).IsAssignableFrom(typeof(TTarget));

    internal static TTarget Convert(TSource value)
    {
        if (SameType)
            return System.Runtime.CompilerServices.Unsafe.As<TSource, TTarget>(ref value);
        if (Assignable)
            return value is null ? default! : (TTarget)(object)value;
        throw new InvalidOperationException(
            $"A converter is required to convert {typeof(TSource)} to {typeof(TTarget)}.");
    }

    internal static TSource ConvertBack(TTarget value)
    {
        if (ReverseSameType)
            return System.Runtime.CompilerServices.Unsafe.As<TTarget, TSource>(ref value);
        if (ReverseAssignable)
            return value is null ? default! : (TSource)(object)value;
        throw new InvalidOperationException(
            $"A reverse converter is required to convert {typeof(TTarget)} to {typeof(TSource)}.");
    }
}
