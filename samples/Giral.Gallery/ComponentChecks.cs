using Giral;
using Giral.Controls;
using System.Runtime.InteropServices;

internal static partial class ComponentChecks
{
    internal static void Run(Gtk.Label galleryStatus, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();

        using var argument = new GObject.ConstructArgument("caption-text", new GObject.Value("Managed caption"));
        using var managed = Badge.Create(argument);
        using var builder = Gtk.Builder.New();
        builder.AddFromString("""
            <interface>
              <object class="GiralGalleryControlsBadge" id="native">
                <property name="caption-text">Native caption</property>
              </object>
            </interface>
            """, -1);
        using var native = builder.GetObject("native") as Badge
            ?? throw new InvalidOperationException("Gtk.Builder did not construct the native Badge component.");
        Require(ReferenceEquals(native, builder.GetObject("native")),
            "Gtk.Builder did not return the shared managed wrapper for the native Badge instance.");
        Require(!ReferenceEquals(managed, native),
            "Managed and Gtk.Builder construction unexpectedly shared a Badge instance.");
        Require(managed.Caption.GetLabel() == "Managed caption" && native.Caption.GetLabel() == "Native caption",
            "A native construct property did not reach the composite template binding.");
        Require(managed.Toggle.GetLabel() == "Toggle" && native.Toggle.GetLabel() == "Toggle",
            "A Badge template button was not initialized.");

        var calls = 0;
        GObject.SignalHandler<Badge> handler = (sender, _) =>
        {
            if (ReferenceEquals(sender, managed))
                calls++;
        };
        managed.OnToggled += handler;
        Click(managed.Toggle);
        Require(managed.Caption.GetLabel() == "Toggled" && native.Caption.GetLabel() == "Native caption" && calls == 1,
            "The template callback did not update the native property and emit the component signal.");
        managed.OnToggled -= handler;
        native.CaptionText = "Changed via managed property";
        Require(native.Caption.GetLabel() == "Changed via managed property" && managed.CaptionText == "Toggled",
            "Writing the managed property did not update its own native binding.");

        using var derived = FeaturedBadge.Create(argument);
        Require(IsFloating(derived.Handle) == 0 && derived.Caption.GetLabel() == "Managed caption" &&
            derived.FeatureIndicator.GetLabel() == "Featured · Managed caption",
            "A derived template did not initialize its base and derived children or retained a floating reference.");

        if (galleryStatus.GetPrevSibling() is not Gtk.Box slot ||
            slot.GetFirstChild() is not FeaturedBadge { CaptionText: "Library badge" } galleryBadge ||
            galleryBadge.GetNextSibling() is not Gtk.Label { } mirror || mirror.GetLabel() != "Library badge" ||
            mirror.GetNextSibling() is not Gtk.Label { } computed || computed.GetLabel() != "Formatted badge: Library badge")
            throw new InvalidOperationException("The consuming project's strict Blueprint did not build or bind the referenced component.");
        Click(galleryBadge.Toggle);
        Require(galleryStatus.GetLabel() == "Component: Toggled" && mirror.GetLabel() == "Toggled" &&
            computed.GetLabel() == "Formatted badge: Toggled" &&
            galleryBadge.FeatureIndicator.GetLabel() == "Featured · Toggled",
            "The consuming Blueprint did not receive the native custom signal and property change.");
    }

    internal static void Click(Gtk.Button button)
    {
        var type = Gtk.Button.GetGType();
        using var value = new GObject.Value(type);
        value.SetObject(button);
        Emit(value.Handle, GObject.Functions.SignalLookup("clicked", type), 0, 0);
    }

    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_object_is_floating")]
    private static partial int IsFloating(GObject.Internal.ObjectHandle instance);

    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_signal_emitv")]
    private static partial void Emit(GObject.Internal.ValueHandle values, uint signal, uint detail, nint result);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
