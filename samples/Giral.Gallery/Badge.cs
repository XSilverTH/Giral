using Giral;

[GObject.Subclass<Gtk.Box>("GiralGalleryControlsBadge")]
[Component("Badge.blp", "GalleryControls", "Badge")]
public sealed partial class Badge : Gtk.Box
{
    private void OnToggle(Gtk.Button sender)
    {
        if (ReferenceEquals(sender, Toggle))
            Caption.SetLabel(Caption.GetLabel() == "Caption" ? "Toggled" : "Caption");
    }
}
