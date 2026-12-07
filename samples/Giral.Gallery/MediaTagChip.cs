using Giral;

[View]
internal sealed partial class MediaTagChip : View<Gtk.Box, string>
{
    internal Gtk.Label TagLabelControl => TagLabel;

    protected override void OnViewModelBound()
    {
        Bind(TagLabel, l => l.Label_).From(tag => tag);
    }
}
