using Giral;

namespace Giral.Controls;

[GObject.Subclass<Gtk.Box>("GiralGiralControlsNativeHostCard")]
[Component("NativeHostCard.blp", "GiralControls", "NativeHostCard")]
public sealed partial class NativeHostCard : Gtk.Box
{
    public Gtk.Label CardHeading => Heading;
}
