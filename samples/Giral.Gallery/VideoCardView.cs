using Giral;

[View]
internal sealed partial class VideoCardView : View<Gtk.Box, VideoCardItem>
{
    protected override void OnViewModelBound()
    {
        Bind(VideoTitleLabel, l => l.Label_).From(v => v.Title);
        Bind(ThumbnailPicture, p => p.Paintable)
            .FromAsync(v => v, LoadThumbnailAsync)
            .PendingValue(null)
            .Owned();
    }

    private static async Task<Gdk.Texture?> LoadThumbnailAsync(VideoCardItem item, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(35), cancellationToken);
        return AsyncShowcaseView.CreateSolidTexture(item.Red, item.Green, item.Blue);
    }
}
