using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Giral;
using Giral.Adwaita;

internal enum MediaSortOption
{
    IdAscending,
    TitleAscending,
    SizeDescending,
    FavoritesFirst
}

internal readonly record struct MediaFilterCriteria(string Query, string Category);

internal sealed class MediaBrowserViewModel : INotifyPropertyChanged
{
    private const int TotalCatalogSize = 3000;
    private string searchQuery = string.Empty;
    private string selectedCategory = "All";
    private MediaSortOption sortOption = MediaSortOption.IdAscending;
    private IReadOnlyList<MediaItem> selectedItems = [];
    private IReadOnlyList<string> activeTags = ["All Media"];
    private string lastInspected = string.Empty;
    private bool fullCatalogLoaded;

    public ObservableCollection<MediaItem> Items { get; } = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public string SearchQuery
    {
        get => searchQuery;
        set
        {
            if (searchQuery == value) return;
            searchQuery = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FilterCriteria));
        }
    }

    public string SelectedCategory
    {
        get => selectedCategory;
        set
        {
            if (selectedCategory == value) return;
            selectedCategory = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FilterCriteria));
        }
    }

    public MediaFilterCriteria FilterCriteria => new(SearchQuery, SelectedCategory);

    public MediaSortOption SortOption
    {
        get => sortOption;
        set
        {
            if (sortOption == value) return;
            sortOption = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<MediaItem> SelectedItems
    {
        get => selectedItems;
        set
        {
            selectedItems = value;
            OnPropertyChanged();
            UpdateActiveTags();
        }
    }

    public IReadOnlyList<string> ActiveTags
    {
        get => activeTags;
        private set
        {
            activeTags = value;
            OnPropertyChanged();
        }
    }

    public string LastInspected
    {
        get => lastInspected;
        private set
        {
            if (lastInspected == value) return;
            lastInspected = value;
            OnPropertyChanged();
        }
    }

    public async Task<PagedItemsPage<MediaItem>> FetchPageAsync(int offset, int pageSize, CancellationToken cancellationToken)
    {
        if (fullCatalogLoaded)
            return new PagedItemsPage<MediaItem>([], false);
        await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        if (fullCatalogLoaded)
            return new PagedItemsPage<MediaItem>([], false);
        var batch = new List<MediaItem>(pageSize);
        for (var i = 0; i < pageSize && offset + i < TotalCatalogSize; i++)
            batch.Add(CreateCatalogItem(offset + i + 1));
        return new PagedItemsPage<MediaItem>(batch, offset + batch.Count < TotalCatalogSize);
    }

    public void PopulateFullCatalog()
    {
        fullCatalogLoaded = true;
        var all = new List<MediaItem>(TotalCatalogSize);
        for (var i = Items.Count + 1; i <= TotalCatalogSize; i++)
            all.Add(CreateCatalogItem(i));
        foreach (var item in all)
            Items.Add(item);
    }

    public void ToggleFavorite(MediaItem item)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id == item.Id)
            {
                Items[i] = Items[i] with { IsFavorite = !Items[i].IsFavorite };
                break;
            }
        }
        UpdateActiveTags();
    }

    public void InspectItem(MediaItem item)
    {
        LastInspected = $"Inspected {item.Title}";
    }

    private void UpdateActiveTags()
    {
        if (selectedItems.Count == 0)
        {
            ActiveTags = ["All Media"];
            return;
        }
        ActiveTags = selectedItems
            .SelectMany(item => item.Tags)
            .Distinct(StringComparer.Ordinal)
            .Take(8)
            .ToArray();
    }

    private static MediaItem CreateCatalogItem(int id)
    {
        var category = (id % 4) switch
        {
            0 => "Video",
            1 => "Photo",
            2 => "Document",
            _ => "Audio"
        };
        var kind = (id % 4) switch
        {
            0 => "MP4",
            1 => "RAW",
            2 => "PDF",
            _ => "FLAC"
        };
        return new MediaItem(
            id,
            $"Asset {id:D4}",
            kind,
            category,
            120 + (id * 37 % 4800),
            (byte)((id * 47) % 200 + 40),
            (byte)((id * 83) % 200 + 40),
            (byte)((id * 131) % 200 + 40),
            IsFavorite: id % 7 == 0,
            Tags: [category, kind, id % 2 == 0 ? "HDR" : "Archive"]);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

[View(Composable = true)]
internal sealed partial class MediaBrowserView(MediaBrowserViewModel viewModel)
    : View<Gtk.Box, MediaBrowserViewModel>(viewModel)
{
    private static readonly string[] Categories = ["All", "Video", "Photo", "Document", "Audio"];
    private ItemsBinding<MediaItem>? mediaBinding;

    internal MediaBrowserViewModel Model => ViewModel;
    internal Gtk.GridView GridControl => MediaGrid;
    internal Gtk.SearchEntry SearchControl => SearchEntry;
    internal Gtk.Label SelectionSummaryControl => SelectionSummaryLabel;
    internal Gtk.Label StatusControl => StatusLabel;
    internal Adw.WrapBox TagsWrapControl => SelectedTagsWrap;
    internal ItemsBinding<MediaItem>? MediaBinding => mediaBinding;

    protected override void OnViewModelBound()
    {
        Bind(SearchEntry, e => e.Text_)
            .From(vm => vm.SearchQuery)
            .Debounce(TimeSpan.FromMilliseconds(120))
            .TwoWay();

        Bind(CategoryDropdown.AsSelection(Categories))
            .From(vm => vm.SelectedCategory!)
            .TwoWay();

        Bind(SortDropdown.AsEnum<MediaSortOption>())
            .From(vm => vm.SortOption)
            .TwoWay();

        mediaBinding = BindItems(MediaGrid)
            .ItemsSource(vm => vm.Items)
            .Key(m => m.Id)
            .Filter(vm => vm.FilterCriteria, static (item, criteria) =>
                (criteria.Category == "All" || item.Category == criteria.Category) &&
                (string.IsNullOrWhiteSpace(criteria.Query) ||
                 item.Title.Contains(criteria.Query.Trim(), StringComparison.OrdinalIgnoreCase) ||
                 item.Category.Contains(criteria.Query.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Sort(vm => vm.SortOption, CompareMedia)
            .SelectedItems(vm => vm.SelectedItems)
            .IncrementalLoading(ViewModel.FetchPageAsync, pageSize: 60, prefetchThreshold: 12)
            .Action("favorite", item => ViewModel.ToggleFavorite(item))
            .Action("open", item => ViewModel.InspectItem(item))
            .PreserveScroll()
            .Template<MediaCardView>()
            .Connect();

        if (mediaBinding.Incremental is { } inc)
        {
            Bind(LoadMoreButton, b => b.Sensitive).From(inc, p => p.CanLoadMore);
            Bind(PageSpinner, s => s.Spinning).From(inc, p => p.IsLoading);
            Bind(StatusLabel, l => l.Label_)
                .From(inc, p => $"{p.Offset} loaded{(p.HasMore ? " (more available)" : " (all loaded)")}");
        }

        Bind(SelectionSummaryLabel, l => l.Label_)
            .From(vm => vm.SelectedItems, vm => vm.LastInspected, static (selected, inspected) =>
                selected.Count == 0
                    ? (string.IsNullOrEmpty(inspected) ? "No items selected" : inspected)
                    : $"{selected.Count} selected · first: {selected[0].Title}" +
                      (string.IsNullOrEmpty(inspected) ? string.Empty : $" · {inspected}"));

        this.BindItems(SelectedTagsWrap)
            .ItemsSource(vm => vm.ActiveTags)
            .Selection(ItemSelectionMode.None)
            .Template<MediaTagChip>();
    }

    private void OnLoadMore() => mediaBinding?.Incremental?.TriggerLoadMore();

    private void OnSelectAll() => mediaBinding?.MultiSelection?.SelectAll();

    private void OnClearSelection() => mediaBinding?.MultiSelection?.UnselectAll();

    private static int CompareMedia(MediaItem left, MediaItem right, MediaSortOption sort) => sort switch
    {
        MediaSortOption.TitleAscending => string.Compare(left.Title, right.Title, StringComparison.Ordinal),
        MediaSortOption.SizeDescending => right.SizeKb.CompareTo(left.SizeKb),
        MediaSortOption.FavoritesFirst => right.IsFavorite.CompareTo(left.IsFavorite) is var fav && fav != 0
            ? fav
            : left.Id.CompareTo(right.Id),
        _ => left.Id.CompareTo(right.Id)
    };
}
