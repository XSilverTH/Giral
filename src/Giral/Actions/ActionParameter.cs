using GLib;

namespace Giral;

/// <summary>Describes a typed GVariant parameter and its managed codec.</summary>
public sealed class ActionParameter<T>
{
    private readonly Func<T, Variant> encode;
    private readonly Func<Variant, T> decode;

    private ActionParameter(string signature, Func<T, Variant> encode, Func<Variant, T> decode)
    {
        Signature = signature;
        this.encode = encode;
        this.decode = decode;
    }

    public string Signature { get; }

    /// <summary>Creates an owned native value. The caller must dispose the returned variant.</summary>
    public Variant Encode(T value) => encode(value);

    /// <summary>Decodes a borrowed incoming value. The input remains owned by its caller.</summary>
    public T Decode(Variant value) => decode(value);

    public static ActionParameter<string> String { get; } = new("s", Variant.NewString, static value => value.GetString(out _));
    public static ActionParameter<bool> Boolean { get; } = new("b", value => Variant.NewBoolean(value), value => value.GetBoolean());
    public static ActionParameter<int> Int32 { get; } = new("i", value => Variant.NewInt32(value), value => value.GetInt32());
}
