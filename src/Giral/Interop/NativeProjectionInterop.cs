using System.ComponentModel;
using System.Runtime.InteropServices;
using GObject.Internal;

namespace Giral;

public enum NativeValueKind
{
    String,
    Boolean,
    Int32,
    UInt32,
    Double
}

public readonly record struct NativeProjectionProperty(string Name, NativeValueKind Kind, bool Writable, bool Nullable);

public interface INativeModelProjection<TModel> where TModel : class
{
    void Attach(TModel model, LifetimeScope lifetime);
}

/// <summary>Native GObject property plumbing used by generated managed projections.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static unsafe class NativeProjectionInterop
{
    private const uint Readable = 1;
    private const uint Writable = 2;
    private const uint ExplicitNotify = 1u << 30;

    public static void Install(
        nint klass,
        delegate* unmanaged<nint, uint, nint, nint, void> getter,
        delegate* unmanaged<nint, uint, nint, nint, void> setter,
        NativeProjectionProperty[] properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (klass == 0 || getter == null)
            throw new ArgumentException("A valid class and getter callback are required.");

        var hasWritableProperty = false;
        for (var i = 0; i < properties.Length; i++)
        {
            var property = properties[i];
            if (string.IsNullOrEmpty(property.Name))
                throw new ArgumentException("Native property names must not be empty.", nameof(properties));
            for (var previous = 0; previous < i; previous++)
            {
                if (string.Equals(properties[previous].Name, property.Name, StringComparison.Ordinal))
                    throw new ArgumentException($"Duplicate native property '{property.Name}'.", nameof(properties));
            }
            hasWritableProperty |= property.Writable;
        }
        if (hasWritableProperty && setter == null)
            throw new ArgumentException("A setter callback is required for writable properties.", nameof(setter));

        var objectClass = (ObjectClassUnmanaged*)klass;
        if (setter != null)
            objectClass->SetProperty = setter;
        objectClass->GetProperty = getter;

        for (var i = 0; i < properties.Length; i++)
        {
            var property = properties[i];
            var flags = Readable | (property.Writable ? Writable | ExplicitNotify : 0);
            var spec = CreateParamSpec(property, flags);
            if (spec == 0)
                throw new InvalidOperationException($"Could not create native property '{property.Name}'.");
            g_object_class_install_property(klass, checked((uint)i + 1), spec);
        }
    }

    public static T? Find<T>(nint instance) where T : GObject.Object
    {
        if (instance == 0)
            return null;
        return InstanceCache.TryGetObject(instance, out var wrapper) ? wrapper as T : null;
    }

    public static void SetDefault(nint spec, nint value) => g_param_value_set_default(spec, value);


    public static string? GetString(nint value) => PtrToString(g_value_get_string(value));
    public static bool GetBoolean(nint value) => g_value_get_boolean(value) != 0;
    public static int GetInt32(nint value) => g_value_get_int(value);
    public static uint GetUInt32(nint value) => g_value_get_uint(value);
    public static double GetDouble(nint value) => g_value_get_double(value);

    public static void SetString(nint value, string? content)
    {
        var utf8 = content is null ? 0 : Marshal.StringToCoTaskMemUTF8(content);
        try { g_value_set_string(value, utf8); }
        finally { if (utf8 != 0) Marshal.FreeCoTaskMem(utf8); }
    }
    public static void SetBoolean(nint value, bool content) => g_value_set_boolean(value, content ? 1 : 0);
    public static void SetInt32(nint value, int content) => g_value_set_int(value, content);
    public static void SetUInt32(nint value, uint content) => g_value_set_uint(value, content);
    public static void SetDouble(nint value, double content) => g_value_set_double(value, content);

    public static void Report(Exception error) => Report(error, "NativeCallback");

    public static void Report(Exception error, string operation, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        ErrorReporter.ReportUnhandled(error, ErrorSubsystem.Interop, operation, ErrorPhase.Execution, context);
    }


    private static nint CreateParamSpec(NativeProjectionProperty property, uint flags)
    {
        var name = Marshal.StringToCoTaskMemUTF8(property.Name);
        byte empty = 0;
        try
        {
            return property.Kind switch
            {
                NativeValueKind.String => g_param_spec_string(name, name, name, property.Nullable ? 0 : (nint)(&empty), flags),
                NativeValueKind.Boolean => g_param_spec_boolean(name, name, name, 0, flags),
                NativeValueKind.Int32 => g_param_spec_int(name, name, name, int.MinValue, int.MaxValue, 0, flags),
                NativeValueKind.UInt32 => g_param_spec_uint(name, name, name, 0, uint.MaxValue, 0, flags),
                NativeValueKind.Double => g_param_spec_double(name, name, name, double.MinValue, double.MaxValue, 0, flags),
                _ => throw new ArgumentOutOfRangeException(nameof(property), property.Kind, "Unsupported native property kind.")
            };
        }
        finally { Marshal.FreeCoTaskMem(name); }
    }

    private static string? PtrToString(nint pointer) => pointer == 0 ? null : Marshal.PtrToStringUTF8(pointer);

    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_object_class_install_property")]
    private static extern void g_object_class_install_property(nint klass, uint propertyId, nint spec);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_string")]
    private static extern nint g_param_spec_string(nint name, nint nick, nint blurb, nint defaultValue, uint flags);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_boolean")]
    private static extern nint g_param_spec_boolean(nint name, nint nick, nint blurb, int defaultValue, uint flags);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_int")]
    private static extern nint g_param_spec_int(nint name, nint nick, nint blurb, int minimum, int maximum, int defaultValue, uint flags);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_uint")]
    private static extern nint g_param_spec_uint(nint name, nint nick, nint blurb, uint minimum, uint maximum, uint defaultValue, uint flags);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_double")]
    private static extern nint g_param_spec_double(nint name, nint nick, nint blurb, double minimum, double maximum, double defaultValue, uint flags);
[DllImport("libgobject-2.0.so.0", EntryPoint = "g_param_value_set_default")]
    private static extern void g_param_value_set_default(nint spec, nint value);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_get_string")]
    private static extern nint g_value_get_string(nint value);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_set_string")]
    private static extern void g_value_set_string(nint value, nint content);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_get_boolean")]
    private static extern int g_value_get_boolean(nint value);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_set_boolean")]
    private static extern void g_value_set_boolean(nint value, int content);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_get_int")]
    private static extern int g_value_get_int(nint value);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_set_int")]
    private static extern void g_value_set_int(nint value, int content);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_get_uint")]
    private static extern uint g_value_get_uint(nint value);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_set_uint")]
    private static extern void g_value_set_uint(nint value, uint content);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_get_double")]
    private static extern double g_value_get_double(nint value);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_value_set_double")]
    private static extern void g_value_set_double(nint value, double content);
}
