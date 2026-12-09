using Giral;

internal sealed class QueueRowTracker
{
    public readonly List<QueueRowView> Views = [];
}

[View]
internal sealed partial class QueueRowView(QueueRowTracker tracker) : View<Gtk.Box, ProbeItem>
{
    internal Gtk.Box RootControl => Root;
    internal Gtk.Image DragHandleControl => DragHandle;
    internal Gtk.Label TitleControl => TitleLabel;
    internal Gtk.Entry NoteControl => NoteEntry;
    internal Gtk.Button RemoveControl => RemoveButton;
    internal ItemContext? LiveContext => ItemContext;
    internal ProbeItem? BoundItem => HasViewModel ? ViewModel : null;

    protected override void OnInitialized()
    {
        tracker.Views.Add(this);
    }

    protected override void OnItemInitialized(ItemContext ctx)
    {
        ctx.SetDragHandle(DragHandle);
    }

    protected override void OnViewModelBound()
    {
        Bind(TitleLabel, l => l.Label_).From(i => i.Name);
        Bind(NoteEntry, e => e.PlaceholderText).From(i => i.Group);
    }
}
