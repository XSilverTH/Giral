using System.ComponentModel;
using System.Runtime.CompilerServices;
using Giral;

internal sealed record VideoCardItem(int Id, string Title, byte Red, byte Green, byte Blue);

internal sealed class TelemetryModel : INotifyPropertyChanged
{
    private double progress;

    public event PropertyChangedEventHandler? PropertyChanged;

    public double Progress
    {
        get => progress;
        set
        {
            if (Math.Abs(progress - value) < 0.0001) return;
            progress = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Progress)));
        }
    }
}

[View]
internal sealed partial class AsyncShowcaseView : View<Gtk.Box>
{
    private readonly TelemetryModel telemetry = new();
    private CollectionModel<VideoCardItem, int>? videoModel;
    private ItemSelection<VideoCardItem>? videoSelection;
    private PagedItems<VideoCardItem, int>? pager;
    private ScopedDelay? osdHideDelay;
    private int osdVolume = 40;
    private int telemetryUpdates;

    internal Gtk.SearchEntry SearchEntryControl => SearchEntry;
    internal Gtk.Label SuggestionsControl => SuggestionsLabel;
    internal Gtk.Label SearchErrorControl => SearchErrorLabel;
    internal Gtk.Spinner SearchSpinnerControl => SearchSpinner;
    internal Gtk.Button LoadMoreControl => LoadMoreButton;
    internal Gtk.Label PageStatusControl => PageStatusLabel;
    internal Gtk.ProgressBar TelemetryBarControl => TelemetryBar;
    internal Gtk.Revealer OsdRevealerControl => OsdRevealer;
    internal Gtk.Label OsdLabelControl => OsdLabel;

    protected override void OnInitialized()
    {
        // 1. Debounced search suggestions directly observing Gtk.SearchEntry.Text_
        Bind(SuggestionsLabel, l => l.Label_)
            .FromAsync(SearchEntry, e => e.Text_, SuggestVideosAsync)
            .Debounce(TimeSpan.FromMilliseconds(180))
            .LoadingTo(SearchSpinner, s => s.Spinning)
            .ErrorTo(SearchErrorLabel, l => l.Label_)
            .ErrorVisible(SearchErrorLabel)
            .ErrorStyle(SearchEntry)
            .Fallback("Search unavailable");

        // 2. Recycled video cards loading native Gdk.MemoryTexture thumbnails with Owned ownership
        videoModel = new CollectionModel<VideoCardItem, int>(Lifetime, static item => item.Id);
        videoSelection = new ItemSelection<VideoCardItem>(videoModel.Store, Lifetime);
        var template = new ItemTemplate<VideoCardItem, Gtk.Box>(
            static () =>
            {
                var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
                var picture = Gtk.Picture.New();
                picture.SetSizeRequest(32, 24);
                var title = Gtk.Label.New(string.Empty);
                title.SetXalign(0);
                row.Append(picture);
                row.Append(title);
                return row;
            },
            static (row, item) =>
            {
                var picture = (Gtk.Picture)row.GetFirstChild()!;
                var title = (Gtk.Label)picture.GetNextSibling()!;

                item.Bind(title, l => l.Label_).From(v => v.Title);
                item.Bind(picture, p => p.Paintable)
                    .FromAsync(ct => LoadThumbnailAsync(item.Item, ct))
                    .PendingValue(null)
                    .Owned();
            });
        VideoList.SetModel(videoSelection.Native);
        VideoList.SetFactory(ItemFactories.Create(Context, template));

        // 3. Paginated list preventing simultaneous next-page requests (OperationPolicy.Exclusive)
        pager = new PagedItems<VideoCardItem, int>(Context, videoModel, FetchPageAsync, pageSize: 4);
        Bind(LoadMoreButton, b => b.Sensitive).From(pager, p => p.CanLoadMore);
        Bind(PageSpinner, s => s.Spinning).From(pager, p => p.IsLoading);
        Bind(PageStatusLabel, l => l.Label_)
            .From(pager, p => $"{p.Offset} items{(p.HasMore ? " (more available)" : " (end)")}");
        pager.TriggerLoadMore();

        // 4. High-frequency playback/telemetry updates throttled for presentation
        Bind(TelemetryBar, p => p.Fraction)
            .From(telemetry, t => t.Progress)
            .Throttle(TimeSpan.FromMilliseconds(50));
        Bind(TelemetryBar, p => p.Text)
            .From(telemetry, t => $"Telemetry {t.Progress:P0}")
            .Throttle(TimeSpan.FromMilliseconds(50));

        // 5. OSD auto-hide resettable delay
        osdHideDelay = Async.CreateDelay(TimeSpan.FromMilliseconds(900), () => OsdRevealer.SetRevealChild(false));
    }

    private void OnLoadMore() => pager?.TriggerLoadMore();

    private void OnResetPages()
    {
        pager?.Reset();
        pager?.TriggerLoadMore();
    }

    private void OnTelemetryBurst()
    {
        Async.Run(async ct =>
        {
            for (var i = 1; i <= 20; i++)
            {
                ct.ThrowIfCancellationRequested();
                var value = ((telemetryUpdates++ % 20) + 1) / 20.0;
                telemetry.Progress = value;
                await Task.Delay(TimeSpan.FromMilliseconds(5), ct);
            }
        });
    }

    private void OnBumpOsd()
    {
        osdVolume = (osdVolume + 10) % 110;
        OsdLabel.SetLabel($"Volume: {osdVolume}%");
        OsdRevealer.SetRevealChild(true);
        osdHideDelay?.Restart();
    }

    private static async Task<string> SuggestVideosAsync(string? query, CancellationToken cancellationToken)
    {
        if (string.Equals(query?.Trim(), "error", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Simulated search service failure");
        await Task.Delay(TimeSpan.FromMilliseconds(40), cancellationToken);
        return string.IsNullOrWhiteSpace(query)
            ? "Type to search catalog"
            : $"Suggestions for '{query.Trim()}': 3 matches";
    }

    private static async Task<Gdk.Texture?> LoadThumbnailAsync(VideoCardItem item, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(35), cancellationToken);
        return CreateSolidTexture(item.Red, item.Green, item.Blue);
    }

    private static async Task<PagedItemsPage<VideoCardItem>> FetchPageAsync(
        int offset,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(45), cancellationToken);
        var items = new List<VideoCardItem>(pageSize);
        for (var i = 0; i < pageSize && offset + i < 12; i++)
        {
            var id = offset + i + 1;
            items.Add(new VideoCardItem(
                id,
                $"Clip #{id:D2}",
                (byte)((id * 47) % 200 + 40),
                (byte)((id * 83) % 200 + 40),
                (byte)((id * 131) % 200 + 40)));
        }
        return new PagedItemsPage<VideoCardItem>(items, offset + items.Count < 12);
    }

    internal static Gdk.MemoryTexture CreateSolidTexture(byte r, byte g, byte b, byte a = 255)
    {
        var pixels = new byte[] { r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a };
        using var bytes = GLib.Bytes.New(pixels);
        return Gdk.MemoryTexture.New(2, 2, Gdk.MemoryFormat.R8g8b8a8, bytes, 8);
    }
}
