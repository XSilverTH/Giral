using System.Diagnostics.CodeAnalysis;
using GLib;

namespace Giral;

/// <summary>Describes a typed GVariant parameter and its managed codec with type-safe decoding.</summary>
public sealed class ActionParameter<T>
{
    private readonly Func<T, Variant> encode;
    private readonly Func<Variant, T> decode;
    private readonly Func<T, bool>? validate;
    private readonly VariantType variantType;

    private ActionParameter(
        string signature,
        Func<T, Variant> encode,
        Func<Variant, T> decode,
        Func<T, bool>? validate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signature);
        if (!VariantType.StringIsValid(signature))
            throw new ArgumentException($"Invalid GVariant type signature '{signature}'.", nameof(signature));

        Signature = signature;
        variantType = VariantType.New(signature);
        this.encode = encode ?? throw new ArgumentNullException(nameof(encode));
        this.decode = decode ?? throw new ArgumentNullException(nameof(decode));
        this.validate = validate;
    }

    public string Signature { get; }

    public VariantType VariantType => VariantType.New(Signature);

    /// <summary>Creates an owned native value. The caller must dispose the returned variant.</summary>
    public Variant Encode(T value)
    {
        if (validate is not null && !validate(value))
            throw new ArgumentException($"Value '{value}' is not valid for action parameter '{Signature}'.", nameof(value));
        return encode(value);
    }

    /// <summary>Attempts to decode a borrowed incoming variant after verifying its native GVariant type.</summary>
    public bool TryDecode(Variant? value, [MaybeNullWhen(false)] out T result)
    {
        if (value is null || !value.IsOfType(variantType))
        {
            result = default;
            return false;
        }

        T decoded;
        try
        {
            decoded = decode(value);
        }
        catch
        {
            result = default;
            return false;
        }

        if (validate is not null && !validate(decoded))
        {
            result = default;
            return false;
        }

        result = decoded;
        return true;
    }

    /// <summary>Decodes a borrowed incoming value after verifying type compatibility. The input remains owned by its caller.</summary>
    public T Decode(Variant value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!value.IsOfType(variantType))
            throw new ArgumentException(
                $"Expected GVariant type '{Signature}', but received '{value.GetTypeString()}'.",
                nameof(value));

        var decoded = decode(value);
        if (validate is not null && !validate(decoded))
            throw new ArgumentException(
                $"Decoded value '{decoded}' failed validation for parameter '{Signature}'.",
                nameof(value));

        return decoded;
    }

    /// <summary>Creates a custom <see cref="ActionParameter{T}"/> codec.</summary>
    public static ActionParameter<T> Create(
        string signature,
        Func<T, Variant> encode,
        Func<Variant, T> decode,
        Func<T, bool>? validate = null) =>
        new(signature, encode, decode, validate);

    /// <summary>Returns a parameter codec with an additional domain-level validation predicate.</summary>
    public ActionParameter<T> WithValidator(Func<T, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var combined = validate is null
            ? predicate
            : value => validate(value) && predicate(value);
        return new(Signature, encode, decode, combined);
    }

    public static ActionParameter<string> String { get; } = new(
        "s",
        static value => Variant.NewString(value ?? throw new ArgumentNullException(nameof(value))),
        static value => value.GetString(out _));

    public static ActionParameter<bool> Boolean { get; } = new(
        "b",
        static value => Variant.NewBoolean(value),
        static value => value.GetBoolean());

    public static ActionParameter<int> Int32 { get; } = new(
        "i",
        static value => Variant.NewInt32(value),
        static value => value.GetInt32());

    public static ActionParameter<long> Int64 { get; } = new(
        "x",
        static value => Variant.NewInt64(value),
        static value => value.GetInt64());

    public static ActionParameter<uint> UInt32 { get; } = new(
        "u",
        static value => Variant.NewUint32(value),
        static value => value.GetUint32());

    public static ActionParameter<double> Double { get; } = new(
        "d",
        static value => Variant.NewDouble(value),
        static value => value.GetDouble());
}

/// <summary>Provides built-in <see cref="ActionParameter{T}"/> codecs and enum/custom factories.</summary>
public static class ActionParameter
{
    public static ActionParameter<string> String => ActionParameter<string>.String;
    public static ActionParameter<bool> Boolean => ActionParameter<bool>.Boolean;
    public static ActionParameter<int> Int32 => ActionParameter<int>.Int32;
    public static ActionParameter<long> Int64 => ActionParameter<long>.Int64;
    public static ActionParameter<uint> UInt32 => ActionParameter<uint>.UInt32;
    public static ActionParameter<double> Double => ActionParameter<double>.Double;

    public static ActionParameter<TEnum> Enum<TEnum>() where TEnum : struct, Enum =>
        EnumCodecCache<TEnum>.Instance;

    public static ActionParameter<T> For<T>()
    {
        if (typeof(T) == typeof(string))
            return (ActionParameter<T>)(object)String;
        if (typeof(T) == typeof(bool))
            return (ActionParameter<T>)(object)Boolean;
        if (typeof(T) == typeof(int))
            return (ActionParameter<T>)(object)Int32;
        if (typeof(T) == typeof(long))
            return (ActionParameter<T>)(object)Int64;
        if (typeof(T) == typeof(uint))
            return (ActionParameter<T>)(object)UInt32;
        if (typeof(T) == typeof(double))
            return (ActionParameter<T>)(object)Double;
        throw new NotSupportedException(
            $"Cannot infer ActionParameter<{typeof(T).Name}> automatically. Use ActionParameter.Enum<{typeof(T).Name}>() for enums or ActionParameter.Create(...) for custom types.");
    }

    public static ActionParameter<T> Create<T>(
        string signature,
        Func<T, Variant> encode,
        Func<Variant, T> decode,
        Func<T, bool>? validate = null) =>
        ActionParameter<T>.Create(signature, encode, decode, validate);

    private static class EnumCodecCache<TEnum> where TEnum : struct, Enum
    {
        public static readonly ActionParameter<TEnum> Instance = ActionParameter<TEnum>.Create(
            "s",
            static value =>
            {
                if (!System.Enum.IsDefined(value))
                    throw new ArgumentOutOfRangeException(nameof(value), value, $"Undefined {typeof(TEnum).Name} value.");
                return Variant.NewString(value.ToString());
            },
            static variant =>
            {
                var text = variant.GetString(out _);
                if (!System.Enum.TryParse<TEnum>(text, ignoreCase: true, out var parsed) || !System.Enum.IsDefined(parsed))
                    throw new ArgumentException($"Invalid {typeof(TEnum).Name} value '{text}'.", nameof(variant));
                return parsed;
            },
            static value => System.Enum.IsDefined(value));
    }
}
