using Giral;

internal sealed record GalleryRecord(int Id, string Name, string Category, int Score, bool Pinned = false);

internal sealed class RecordDetailLoader
{
    public async Task<string> LoadDetailAsync(GalleryRecord record, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(120), cancellationToken);
        return record.Pinned ? $"score {record.Score} · pinned" : $"score {record.Score} · ready";
    }
}

[View]
[TemplateFactory("GalleryModels", "RecordCardFactory")]
internal sealed partial class RecordCard(RecordDetailLoader loader) : View<Gtk.Box, GalleryRecord>
{
    internal Gtk.Label IndexBadgeControl => IndexBadge;
    internal Gtk.Label TitleControl => TitleLabel;
    internal Gtk.Label CategoryControl => CategoryBadge;
    internal Gtk.Label DetailControl => DetailLabel;
    internal Gtk.Button PinButtonControl => PinButton;

    protected override void OnInitialized()
    {
        if (ItemContext is { } itemContext)
        {
            ViewBindings.Bind(IndexBadge, l => l.Label_)
                .From(itemContext, ctx => $"#{ctx.DisplayIndex}");
        }
    }

    protected override void OnViewModelBound()
    {
        Bind(TitleLabel, l => l.Label_)
            .From(r => r.Name);

        Bind(CategoryBadge, l => l.Label_)
            .From(r => r.Category);

        Bind(PinButton, b => b.Label)
            .From(r => r.Pinned ? "Unpin" : "Pin");

        Bind(DetailLabel, l => l.Label_)
            .FromAsync(r => r, loader.LoadDetailAsync)
            .PendingValue("loading…")
            .LoadingTo(DetailSpinner, s => s.Spinning);
    }
}
