# Display collections

Use `BindItems` to connect a source, a presentation and an item template. Choose the widget first: `Gtk.ListView` and `Gtk.GridView` reuse item widgets as you scroll, and `Gtk.ColumnView` presents a table. `Gtk.Box`, `Gtk.ListBox`, `Gtk.FlowBox`, `Adw.PreferencesGroup` and `Adw.WrapBox` create children eagerly. Reserve eager containers for collections small enough to display all at once.

## Show a list

Suppose `RecordsList` is a `Gtk.ListView` and the current view model exposes `Records` and a writable `GalleryRecord? SelectedRecord`. In `OnViewModelBound()`:

```csharp
BindItems(RecordsList)
    .ItemsSource(vm => vm.Records)
    .Key(record => record.Id)
    .SelectedItem(vm => vm.SelectedRecord)
    .Template<RecordCard>()
    .Connect();
```

`RecordCard` is the view for **one** record. `Connect()` attaches the configured pipeline. Keep the source selector inline for the generator. You can also pass an existing collection directly to `ItemsSource` when its instance won't change.

Choose a source according to how the data changes. Items must be reference types.

| Source | How to publish a change |
| --- | --- |
| `ObservableCollection<T>` | Add, remove, move or replace entries in the collection. |
| `IReadOnlyList<T>` or `IEnumerable<T>` snapshot | Replace the source property and raise `PropertyChanged`. Mutating an ordinary list in place doesn't notify GTK. |
| `CollectionModel<T, TKey>` | Share an explicitly managed keyed model with the presentation. |
| `PagedItems<T, TKey>` or `CursorPagedItems<T, TKey, TCursor>` | Load batches on demand using offsets or a continuation cursor. |

Membership changes and item property changes are separate. An observable collection tells the list that a record was added. A notifying record tells its card that the title changed.

## Keep identity and selection stable

Choose a stable, non-null key such as a database ID. This lets Giral reconcile a replacement snapshot with existing rows even when the application created new C# objects. A display position isn't a stable key after sorting. Duplicate occurrences have distinct native rows; use unique keys when you need an unambiguous match across refreshes.

- `.SelectedItem(vm => vm.SelectedRecord)` binds one nullable record.
- `.SelectedItems(vm => vm.SelectedItems)` binds multiple items, for example a writable `IReadOnlyList<MediaItem>` initialized to `[]`. You can also supply an `ObservableCollection<T>` for the selection.
- `.Selection(ItemSelectionMode.None)` turns selection off.

Use `.PreserveScroll()` when replacing the dataset should keep the user's place. See the [snapshot example](../samples/Giral.Gallery/GalleryCollection.cs).

## Write a recyclable card

The same card can display several items over its lifetime. Configure the slot in `OnItemInitialized` and read the current item in `OnViewModelBound`. This excerpt uses the [gallery media card](../samples/Giral.Gallery/MediaCardView.cs), its Blueprint widget IDs and an injected preview service:

```csharp
[View]
internal sealed partial class MediaCardView(MediaPreviewService previews)
    : View<Gtk.Box, MediaItem>
{
    protected override void OnItemInitialized(ItemContext context)
    {
        ViewBindings.Bind(PositionBadge, l => l.Label_)
            .From(context, c => $"#{c.DisplayIndex}");
    }

    protected override void OnViewModelBound()
    {
        Bind(TitleLabel, l => l.Label_).From(item => item.Title);
        Bind(PreviewPicture, p => p.Paintable)
            .FromAsync(item => item, previews.LoadPreviewAsync)
            .PendingValue(null)
            .Owned()
            .LoadingTo(PreviewSpinner, s => s.Spinning);
    }
}
```

Clearing the pending picture avoids showing the previous item's image while the next one loads. The loader should honor cancellation. `.Owned()` is appropriate here because the loader gives the binding ownership of its result. Use `.Shared()` for cache-owned results. Never capture the first item in a view-lifetime subscription.

For a simple widget without a Blueprint file, supply a factory and a bind callback. Here `Entry` is an application record with a `Name` property:

```csharp
var template = new ItemTemplate<Entry, Gtk.Label>(
    () => Gtk.Label.New(null),
    (label, context) => label.SetLabel(context.Item.Name));
BindItems(RecordsList).ItemsSource(entries).Template(template).Connect();
```

The callback sets a value on each bind. Use a scoped binding if the name must also update while displayed. For a native `Gtk.SignalListItemFactory` type, add `[TemplateFactory]` to a `[View]` item controller. Its default native name is the view type name followed by `Factory`. See [QueueRowView](../samples/Giral.Gallery/QueueRowView.cs).

## Filter, sort and load more

The [media browser](../samples/Giral.Gallery/MediaBrowserView.cs) keeps criteria and sorting choices on the model. This shortened version filters by favorites and registers a command for each item:

```csharp
BindItems(MediaGrid)
    .ItemsSource(vm => vm.Items)
    .Key(item => item.Id)
    .Filter(vm => vm.FilterCriteria,
        static (item, criteria) => !criteria.FavoritesOnly || item.IsFavorite)
    .Sort(vm => vm.SortOption, CompareMedia)
    .SelectedItems(vm => vm.SelectedItems)
    .IncrementalLoading(ViewModel.FetchPageAsync, pageSize: 60, prefetchThreshold: 12)
    .Action("favorite", ViewModel.ToggleFavoriteCommand)
    .PreserveScroll()
    .Template<MediaCardView>()
    .Connect();
```

`CompareMedia` is the application's comparison function. The filter and sort change the presentation rather than requiring a second application collection. Notify when the criteria or option changes. The item action follows the current binding, not the widget's first occupant.

An offset loader returns `Task<PagedItemsPage<T>>` and receives `(int offset, int pageSize, CancellationToken cancellationToken)`. Return `new PagedItemsPage<MediaItem>(batch, hasMore)` where `hasMore` says whether another page exists. For an empty final page return `new PagedItemsPage<MediaItem>([], false)`. The defaults request 40 items, prefetch within 8 items and load the initial page automatically. Pass `loadInitialPage: false` to defer that first request.

When the server supplies opaque continuation tokens, use `CursorPagedItems` rather than computing a new offset. A cursor refresh keeps existing rows visible while fetching replacements. Overlapping load requests are rejected, and a refresh supersedes stale loads. Use stable keys to reconcile the response.

## Bind columns

For `Gtk.ColumnView`, declare the columns in Blueprint and configure each generated column member. A text column takes a value selector; a template column takes a view. The optional comparison controls sorting by that column:

```csharp
BindItems(TableView)
    .ItemsSource(vm => vm.Items)
    .Key(item => item.Id)
    .TextColumn(NameColumn, static item => item.Name,
        sortBy: static (a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal))
    .TextColumn(GroupColumn, static item => item.Group)
    .Column<ProbeCardView>(ScoreColumn,
        sortBy: static (a, b) => a.Score.CompareTo(b.Score))
    .Connect();
```

See [ColumnTableHost](../samples/Giral.Gallery/ColumnTableHost.cs) for the model and column declarations used by this example.

## Allow drag reordering

Add `.AllowReorder(new ReorderOptions())` before `Connect()`. An optional `Action<int, int>` receives reorder indices. In `OnItemInitialized`, call `context.SetDragHandle(DragHandle)` to restrict dragging to a specific widget. Otherwise non-interactive parts of the item root can start the drag.

The default shows a drag preview, uses vertical placement and applies `giral-dragging`, `giral-drop-before` and `giral-drop-after` CSS classes. Choose `ReorderOptions.TransformBehavior` deliberately:

- `FilteredReorderBehavior.DisabledWhenSorted` (default) translates filtered positions to source indices but disables dragging under a sort.
- `DisabledWhenTransformed` disables dragging with either a filter or a sort.
- `AlwaysAllow` resolves transformed targets to source indices. A sort can still display the moved item in its old position.

[Back to Giral](../README.md)
