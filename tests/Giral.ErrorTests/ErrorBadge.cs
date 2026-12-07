using Giral;

namespace Giral.ErrorTests;

[GObject.Subclass<Gtk.Box>("GiralErrorTestsErrorBadge")]
[Component("ErrorBadge.blp", "ErrorTests", "ErrorBadge")]
public sealed partial class ErrorBadge : Gtk.Box
{
    internal static bool ThrowInFormatter { get; set; }
    internal static bool ThrowInClick { get; set; }

    [ComponentProperty("caption-text", Construct = true)]
    public partial string CaptionText { get; set; }

    private void OnFailClicked()
    {
        if (ThrowInClick)
            throw new InvalidOperationException("component-callback-boom");
    }

    private static string FormatCaption(string? caption)
    {
        if (ThrowInFormatter)
            throw new InvalidOperationException("computed-closure-boom");
        return caption ?? string.Empty;
    }
}
