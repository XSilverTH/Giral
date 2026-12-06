using Giral;

internal sealed class GalleryCollection : IDisposable
{
    private readonly CollectionModel<GalleryRecord, int> model;
    private readonly ItemSelection<GalleryRecord> selection;
    private readonly Gtk.ListView list;
    private readonly Gtk.Button filterButton;
    private readonly IUiDispatcher dispatcher;
    private readonly GalleryRecord[] records;
    private IReadOnlyList<GalleryRecord> currentRecords;
    private bool filtered;

    private GalleryCollection(
        Gtk.ListView list,
        Gtk.Button filterButton,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher)
    {
        this.list = list;
        this.filterButton = filterButton;
        this.dispatcher = dispatcher;
        records = Enumerable.Range(1, 2400)
            .Select(static id => new GalleryRecord(
                id,
                $"Record {id:D4}",
                (id % 4) switch
                {
                    0 => "Engineering",
                    1 => "Design",
                    2 => "Research",
                    _ => "Operations"
                },
                (id * 37) % 101))
            .ToArray();
        currentRecords = records;

        model = new CollectionModel<GalleryRecord, int>(lifetime, static record => record.Id);
        model.SetItems(records);
        selection = new ItemSelection<GalleryRecord>(model.Store, lifetime);

        var template = new ItemTemplate<GalleryRecord, Gtk.Label>(
            static () => Gtk.Label.New(string.Empty),
            BindRecord);
        list.SetModel(selection.Native);
        list.SetFactory(ItemFactories.Create(lifetime, template));
        lifetime.OnRelease(Dispose);
    }

    internal static GalleryCollection Attach(
        Gtk.ListView list,
        Gtk.Button filterButton,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher) => new(list, filterButton, lifetime, dispatcher);

    internal void Reset()
    {
        filtered = false;
        filterButton.SetLabel("Filter engineering");
        currentRecords = records;
        model.SetItems(currentRecords);
    }

    internal void ReplaceRecords()
    {
        filtered = false;
        filterButton.SetLabel("Filter engineering");
        currentRecords = records
            .Select(static record => record with
            {
                Name = $"Updated {record.Name}",
                Score = (record.Score + 19) % 101
            })
            .ToArray();
        model.SetItems(currentRecords);
    }

    internal void ToggleFilter()
    {
        filtered = !filtered;
        filterButton.SetLabel(filtered ? "Show all records" : "Filter engineering");
        list.SetTooltipText(filtered ? "Showing Engineering records" : "Showing all records");
        model.SetItems(filtered
            ? currentRecords.Where(static record => record.Category == "Engineering")
            : currentRecords);
    }

    public void Dispose()
    {
        selection.Dispose();
        model.Dispose();
    }

    private void BindRecord(Gtk.Label label, ItemContext<GalleryRecord> context)
    {
        var record = context.Item;
        label.SetLabel($"{record.Name}  ·  {record.Category}  ·  score {record.Score}  ·  loading details…");
        var lifetime = context.Lifetime;
        lifetime.Run(async cancellationToken =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
            await dispatcher.InvokeAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested)
                    label.SetLabel($"{record.Name}  ·  {record.Category}  ·  score {record.Score}  ·  details ready");
            }, cancellationToken);
        });
    }

    private sealed record GalleryRecord(int Id, string Name, string Category, int Score);
}
