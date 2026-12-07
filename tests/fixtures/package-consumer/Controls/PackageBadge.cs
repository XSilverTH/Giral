using Giral;

namespace PackageConsumer.Controls;

[GObject.Subclass<Gtk.Box>("GiralPackageConsumerBadge")]
[Component("PackageBadge.blp", "PackageConsumer", "Badge")]
public partial class PackageBadge : Gtk.Box
{
    [ComponentProperty("caption-text", Construct = true)]
    public partial string CaptionText { get; set; }
}
