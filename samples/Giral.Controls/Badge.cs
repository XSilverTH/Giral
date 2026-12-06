using Giral;

namespace Giral.Controls;

[GObject.Subclass<Gtk.Box>("GiralGalleryControlsBadge")]
[Component("Badge.blp", "GalleryControls", "Badge")]
[ComponentSignal("toggled")]
public partial class Badge : Gtk.Box
{
    private string _configuredCaptionText = "Badge";

    [ComponentProperty("caption-text", Construct = true)]
    public partial string CaptionText { get; set; }

    partial void Initialize()
    {
        if (string.IsNullOrEmpty(CaptionText))
            CaptionText = "Badge";

        _configuredCaptionText = CaptionText;
    }

    private void OnToggleClicked()
    {
        CaptionText = CaptionText == "Toggled" ? _configuredCaptionText : "Toggled";
        EmitToggled();
    }
}
