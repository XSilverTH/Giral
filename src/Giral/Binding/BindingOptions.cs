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

/// <summary>Conversion, validation, and update policy for a binding.</summary>
public sealed class BindingOptions<TSource, TTarget>
{
    public BindingMode Mode { get; set; } = BindingMode.OneWay;
    public Func<TSource, TTarget> Convert { get; set; } = BindingConversion<TSource, TTarget>.Convert;
    public Func<TTarget, TSource>? ConvertBack { get; set; }
    /// <summary>Returns null when valid, otherwise the validation message.</summary>
    public Func<TSource, string?>? Validate { get; set; }
    /// <summary>
    /// Receives validation errors, conversion failures, and source write rejections (or <c>null</c> when cleared).
    /// </summary>
    public Action<string?>? ValidationChanged { get; set; }
    public BindingUpdateSourceTrigger UpdateSourceTrigger { get; set; } = BindingUpdateSourceTrigger.Changed;
    /// <summary>
    /// Enables <see cref="FallbackValue"/> when the source input is <c>null</c> or forward conversion throws.
    /// </summary>
    public bool HasFallbackValue { get; set; }
    public TTarget? FallbackValue { get; set; }
}

internal static class BindingConversion<TSource, TTarget>
{
    private static readonly bool SameType = typeof(TSource) == typeof(TTarget);

    internal static TTarget Convert(TSource value)
    {
        if (SameType)
            return System.Runtime.CompilerServices.Unsafe.As<TSource, TTarget>(ref value);
        throw new InvalidOperationException(
            $"A converter is required to convert {typeof(TSource)} to {typeof(TTarget)}.");
    }

    internal static TSource ConvertBack(TTarget value)
    {
        if (SameType)
            return System.Runtime.CompilerServices.Unsafe.As<TTarget, TSource>(ref value);
        throw new InvalidOperationException(
            $"A reverse converter is required to convert {typeof(TTarget)} to {typeof(TSource)}.");
    }
}
