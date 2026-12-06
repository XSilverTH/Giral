using Giral;

namespace Giral.Controls;

[GObject.Subclass<Badge>("GiralGalleryControlsFeaturedBadge")]
[Component("FeaturedBadge.blp", "GalleryControls", "FeaturedBadge")]
public sealed partial class FeaturedBadge : Badge
{
    private static string FormatFeature(string caption) => $"Featured · {caption}";
}
