using System.ComponentModel;
using System.Runtime.InteropServices;
using GObject.Internal;

namespace Giral;

/// <summary>Native GObject property and signal plumbing for generated components.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static unsafe partial class NativeComponentMembers
{
    private const uint Readable = 1;
    private const uint Writable = 1u << 1;
    private const uint Construct = 1u << 2;
    private const uint RunLast = 1u << 1;
    private static readonly uint PropertyMetadataQuark = g_quark_from_string_utf8("giral-component-property-storage-quark");

    /// <summary>Native property metadata emitted by the component generator.</summary>
    public readonly record struct NativeComponentProperty(string Name, NativeValueKind Kind, bool Nullable, bool Construct);

    /// <summary>Installs component properties and their native storage callbacks on a GObject class.</summary>
    public static void InstallProperties(nint klass, string nativeType, NativeComponentProperty[] properties)
    {
        ArgumentNullException.ThrowIfNull(nativeType);
        ArgumentNullException.ThrowIfNull(properties);
        if (klass == 0)
            throw new ArgumentException("A valid native class is required.", nameof(klass));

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
        }

        var objectClass = (ObjectClassUnmanaged*)klass;
        objectClass->GetProperty = &GetProperty;
        objectClass->SetProperty = &SetProperty;

        for (var i = 0; i < properties.Length; i++)
        {
            var property = properties[i];
            var quarkName = Marshal.StringToCoTaskMemUTF8($"{nativeType}::{property.Name}");
            uint storageQuark;
            try { storageQuark = g_quark_from_string(quarkName); }
            finally { Marshal.FreeCoTaskMem(quarkName); }

            var spec = CreateParamSpec(property);
            if (spec == 0)
                throw new InvalidOperationException($"Could not create native component property '{property.Name}'.");
            g_param_spec_set_qdata(spec, PropertyMetadataQuark, (nint)storageQuark);
            g_object_class_install_property(klass, checked((uint)i + 1), spec);
        }
    }

    /// <summary>Registers a zero-argument, void, RUN_LAST signal.</summary>
    public static uint RegisterSignal(GObject.Type type, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("Signal names must not be empty.", nameof(name));
        var utf8 = Marshal.StringToCoTaskMemUTF8(name);
        try { return g_signal_newv(utf8, type, RunLast, 0, 0, 0, 0, GObject.Type.None, 0, 0); }
        finally { Marshal.FreeCoTaskMem(utf8); }
    }

    /// <summary>Emits a zero-argument component signal with the instance as its sender.</summary>
    public static void EmitSignal(GObject.Object instance, GObject.Type type, uint signalId)
    {
        ArgumentNullException.ThrowIfNull(instance);
        NativeGValue value = default;
        g_value_init((nint)(&value), type);
        try
        {
            g_value_set_object((nint)(&value), instance.Handle.DangerousGetHandle());
            g_signal_emitv((nint)(&value), signalId, 0, 0);
        }
        finally { g_value_unset((nint)(&value)); }
    }

    /// <summary>Sinks the native floating reference returned by a managed-parent widget factory, if present.</summary>
    public static T NormalizeFloating<T>(T widget) where T : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(widget);
        if (g_object_is_floating(widget.Handle) != 0)
            _ = g_object_ref_sink(widget.Handle);
        return widget;
    }

    [UnmanagedCallersOnly]
    private static void GetProperty(nint instance, uint propertyId, nint value, nint spec)
    {
        try
        {
            var quark = (uint)g_param_spec_get_qdata(spec, PropertyMetadataQuark);
            var stored = g_object_get_qdata(instance, quark);
            if (stored != 0)
            {
                g_value_copy(stored, value);
                return;
            }
            // GObject dispatches inherited properties to the class that owns the param spec.
            NativeProjectionInterop.SetDefault(spec, value);
        }
        catch (Exception error) { NativeProjectionInterop.Report(error, "ComponentGetProperty"); }
    }

    [UnmanagedCallersOnly]
    private static void SetProperty(nint instance, uint propertyId, nint value, nint spec)
    {
        try
        {
            var quark = (uint)g_param_spec_get_qdata(spec, PropertyMetadataQuark);
            var stored = g_object_get_qdata(instance, quark);
            if (stored == 0)
            {
                stored = g_malloc0((nuint)sizeof(NativeGValue));
                g_value_init(stored, *(nuint*)value);
                g_object_set_qdata_full(instance, quark, stored, &DestroyValue);
            }
            g_value_copy(value, stored);
        }
        catch (Exception error) { NativeProjectionInterop.Report(error, "ComponentSetProperty"); }
    }

    [UnmanagedCallersOnly]
    private static void DestroyValue(nint value)
    {
        if (value == 0)
            return;
        g_value_unset(value);
        g_free(value);
    }

    private static nint CreateParamSpec(NativeComponentProperty property)
    {
        var name = Marshal.StringToCoTaskMemUTF8(property.Name);
        byte empty = 0;
        var flags = Readable | Writable | (property.Construct ? Construct : 0);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeGValue
    {
#pragma warning disable CS0649 // Populated by native GValue functions via pointer.
        public nuint Type;
        public ulong Data0;
        public ulong Data1;
#pragma warning restore CS0649
    }

    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_string")]
    private static partial nint g_param_spec_string(nint name, nint nick, nint blurb, nint defaultValue, uint flags);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_boolean")]
    private static partial nint g_param_spec_boolean(nint name, nint nick, nint blurb, int defaultValue, uint flags);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_int")]
    private static partial nint g_param_spec_int(nint name, nint nick, nint blurb, int minimum, int maximum, int defaultValue, uint flags);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_uint")]
    private static partial nint g_param_spec_uint(nint name, nint nick, nint blurb, uint minimum, uint maximum, uint defaultValue, uint flags);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_double")]
    private static partial nint g_param_spec_double(nint name, nint nick, nint blurb, double minimum, double maximum, double defaultValue, uint flags);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_object_class_install_property")]
    private static partial void g_object_class_install_property(nint klass, uint propertyId, nint spec);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_set_qdata")]
    private static partial void g_param_spec_set_qdata(nint spec, uint quark, nint data);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_param_spec_get_qdata")]
    private static partial nint g_param_spec_get_qdata(nint spec, uint quark);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_object_get_qdata")]
    private static partial nint g_object_get_qdata(nint instance, uint quark);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_object_set_qdata_full")]
    private static partial void g_object_set_qdata_full(nint instance, uint quark, nint data, delegate* unmanaged<nint, void> destroy);
    [LibraryImport("libglib-2.0.so.0", EntryPoint = "g_quark_from_string")]
    private static partial uint g_quark_from_string(nint value);
    [LibraryImport("libglib-2.0.so.0", EntryPoint = "g_quark_from_string", StringMarshalling = StringMarshalling.Utf8)]
    private static partial uint g_quark_from_string_utf8(string value);
    [LibraryImport("libglib-2.0.so.0", EntryPoint = "g_malloc0")]
    private static partial nint g_malloc0(nuint size);
    [LibraryImport("libglib-2.0.so.0", EntryPoint = "g_free")]
    private static partial void g_free(nint value);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_value_init")]
    private static partial nint g_value_init(nint value, nuint type);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_value_copy")]
    private static partial void g_value_copy(nint source, nint destination);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_value_unset")]
    private static partial void g_value_unset(nint value);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_value_set_object")]
    private static partial void g_value_set_object(nint value, nint instance);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_signal_newv")]
    private static partial uint g_signal_newv(nint name, nuint type, uint flags, nint classClosure, nint accumulator, nint accuData, nint marshaller, nuint returnType, uint parameterCount, nint parameterTypes);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_signal_emitv")]
    private static partial void g_signal_emitv(nint instanceAndParams, uint signalId, uint detail, nint returnValue);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_object_is_floating")]
    private static partial int g_object_is_floating(ObjectHandle instance);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_object_ref_sink")]
    private static partial nint g_object_ref_sink(ObjectHandle instance);
}
