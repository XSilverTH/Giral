using Giral;

internal sealed record MediaItem(
    int Id,
    string Title,
    string Kind,
    string Category,
    long SizeKb,
    byte Red,
    byte Green,
    byte Blue,
    bool IsFavorite,
    IReadOnlyList<string> Tags);

internal sealed class MediaPreviewService
{
    public async Task<Gdk.Texture?> LoadPreviewAsync(MediaItem item, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        return AsyncShowcaseView.CreateSolidTexture(item.Red, item.Green, item.Blue);
    }
}

[View]
internal sealed partial class MediaCardView(MediaPreviewService previews) : View<Gtk.Box, MediaItem>
{
    internal Gtk.Label TitleControl => TitleLabel;
    internal Gtk.Label SubtitleControl => SubtitleLabel;
    internal Gtk.Label PositionBadgeControl => PositionBadge;
    internal Gtk.Picture PreviewControl => PreviewPicture;
    internal Gtk.Button FavoriteButtonControl => FavoriteButton;

    protected override void OnInitialized()
    {
        if (ItemContext is { } ctx)
        {
            ViewBindings.Bind(PositionBadge, l => l.Label_)
                .From(ctx, c => c.IsSelected ? $"★ #{c.DisplayIndex}" : $"#{c.DisplayIndex}");
        }
    }

    protected override void OnViewModelBound()
    {
        Bind(TitleLabel, l => l.Label_)
            .From(m => m.Title);

        Bind(SubtitleLabel, l => l.Label_)
            .From(m => $"{m.Category} · {m.Kind} · {m.SizeKb} KB");

        Bind(FavoriteButton, b => b.Label)
            .From(m => m.IsFavorite ? "Starred" : "Star");

        Bind(PreviewPicture, p => p.Paintable)
            .FromAsync(m => m, previews.LoadPreviewAsync)
            .PendingValue(null)
            .Owned()
            .LoadingTo(PreviewSpinner, s => s.Spinning);
    }
}
