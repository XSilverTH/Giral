using Giral;
using System.Runtime.InteropServices;

internal static partial class ComponentChecks
{
    internal static async Task RunAsync(IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();

        using var managed = Badge.NewWithProperties([]);
        using var builder = Gtk.Builder.New();
        builder.AddFromString("""
            <interface>
              <object class="GiralGalleryControlsBadge" id="native"/>
            </interface>
            """, -1);
        using var native = builder.GetObject("native") as Badge
            ?? throw new InvalidOperationException("Gtk.Builder did not construct the native Badge component.");
        Require(ReferenceEquals(native, builder.GetObject("native")),
            "Gtk.Builder did not return the shared managed wrapper for the native Badge instance.");
        Require(!ReferenceEquals(managed, native),
            "Managed and Gtk.Builder construction unexpectedly shared a Badge instance.");
        Require(managed.Caption.GetLabel() == "Caption" && native.Caption.GetLabel() == "Caption",
            "A Badge template caption was not initialized.");
        Require(managed.Toggle.GetLabel() == "Toggle" && native.Toggle.GetLabel() == "Toggle",
            "A Badge template button was not initialized.");

        var buttonType = Gtk.Button.GetGType();
        using var buttonValue = new GObject.Value(buttonType);
        buttonValue.SetObject(managed.Toggle);
        Emit(buttonValue.Handle, GObject.Functions.SignalLookup("clicked", buttonType), 0, 0);
        Require(managed.Caption.GetLabel() == "Toggled" && native.Caption.GetLabel() == "Caption",
            "The native template signal did not reach the correct managed component and sender.");

        managed.Caption.SetLabel("Managed caption");
        managed.Toggle.SetLabel("Managed button");
        Require(native.Caption.GetLabel() == "Caption" && native.Toggle.GetLabel() == "Toggle",
            "Changing managed Badge children changed native Badge state.");

        native.Caption.SetLabel("Native caption");
        native.Toggle.SetLabel("Native button");
        Require(managed.Caption.GetLabel() == "Managed caption" && managed.Toggle.GetLabel() == "Managed button",
            "Changing native Badge children changed managed Badge state.");

        await dispatcher.InvokeAsync(() => dispatcher.VerifyAccess());
    }

    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_signal_emitv")]
    private static partial void Emit(GObject.Internal.ValueHandle values, uint signal, uint detail, nint result);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
