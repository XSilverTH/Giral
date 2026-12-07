using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using Gtk.Internal;
using GObject.Internal;

namespace Giral;

/// <summary>GTK composite-template helpers used by generated component classes.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static partial class ComponentTemplate
{
    /// <summary>Installs a Blueprint template on a native GObject class.</summary>
    public static void SetTemplate(nint cls, Assembly assembly, string resourcePath, Gtk.BuilderCScope? scope = null)
    {
        using var resource = BlueprintResources.Load(assembly);
        using var bytes = resource.LookupData(resourcePath, Gio.ResourceLookupFlags.None);
        using var widgetClass = new WidgetClassUnownedHandle(cls);
        WidgetClass.SetTemplate(widgetClass, bytes.Handle);
        if (scope is not null)
            SetScope(cls, scope);
    }

    /// <summary>Registers a generated template child on its declaring native class.</summary>
    public static void BindChild(nint cls, string id)
    {
        using var name = GLib.Internal.NonNullableUtf8StringOwnedHandle.Create(id);
        using var widgetClass = new WidgetClassUnownedHandle(cls);
        WidgetClass.BindTemplateChildFull(widgetClass, name, internalChild: false, structOffset: 0);
    }

    /// <summary>Initializes the template for an instance.</summary>
    public static void Initialize(nint instance) => Widget.InitTemplate(instance);

    /// <summary>Disposes this class's part of an instance template.</summary>
    public static void Dispose(nint instance, GObject.Type declaringType) => Widget.DisposeTemplate(instance, declaringType);

    /// <summary>Sets the Builder scope used when GTK parses this class template.</summary>
    public static void SetScope(nint cls, Gtk.BuilderCScope scope)
    {
        using var widgetClass = new WidgetClassUnownedHandle(cls);
        WidgetClass.SetTemplateScope(widgetClass, scope.Handle.DangerousGetHandle());
    }

    /// <summary>Finds a managed wrapper for a native instance when one is already cached.</summary>
    public static T? Callback<T>(nint pointer) where T : GObject.Object =>
        pointer != 0 && InstanceCache.TryGetObject(pointer, out var wrapper) ? wrapper as T : null;

    /// <summary>Reports failures caught by generated unmanaged callbacks.</summary>
    public static void Report(Exception exception) => Report(exception, "TemplateCallback");

    /// <summary>Reports failures caught by generated unmanaged callbacks with operation context.</summary>
    public static void Report(Exception exception, string operation, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ErrorReporter.ReportUnhandled(exception, ErrorSubsystem.Interop, operation, ErrorPhase.Execution, context);
    }

    public static void AddCallback(Gtk.BuilderCScope scope, string name, nint callback)
    {
        AddCallbackSymbol(scope.Handle, name, callback);
    }

    [LibraryImport("libgtk-4.so.1", EntryPoint = "gtk_builder_cscope_add_callback_symbol", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void AddCallbackSymbol(ObjectHandle scope, string name, nint callback);

    /// <summary>Duplicates a UTF-8 string with GLib's allocator for native string ownership.</summary>
    public static nint DuplicateUtf8(string? value) => value is null ? 0 : g_strdup(value);

    [LibraryImport("libglib-2.0.so.0", EntryPoint = "g_strdup", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint g_strdup(string value);
}
