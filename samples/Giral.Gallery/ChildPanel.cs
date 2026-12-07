using Giral;

[View]
internal sealed partial class ChildPanel(
    CompositionProbe probe,
    CompositionMarker marker,
    CompositionWindowMarker? windowMarker = null) : View<Gtk.Box>
{
    protected override void OnInitialized()
    {
        var label = Root.GetFirstChild() as Gtk.Label
            ?? throw new InvalidOperationException("The child panel Blueprint label is missing.");

        label.SetLabel(probe.Format(marker.Text, windowMarker?.Text));
        probe.MarkInitialized();
        Lifetime.OnRelease(probe.MarkReleased);
    }
}
