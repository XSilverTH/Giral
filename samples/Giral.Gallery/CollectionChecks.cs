using System.Collections.ObjectModel;
using Giral;

internal static class CollectionChecks
{
    internal static async Task RunAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        await CheckCollectionChangesAsync(dispatcher);
        await CheckTypedSelectionAsync(dispatcher);
        await CheckPagingAsync(dispatcher);
        await CheckListViewFactoryAsync(window, dispatcher);
    }

    private static async Task CheckCollectionChangesAsync(IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var source = new ObservableCollection<Entry>
        {
            new(1, "one"), new(2, "two"), new(3, "three")
        };
        var model = new CollectionModel<Entry, int>(lifetime, entry => entry.Id);
        model.Observe(source);

        Require(model.Count == 3 && model.Store.GetNItems() == 3,
            "The native collection did not publish its initial items.");
        var first = NativeItem(model, 0);
        var second = NativeItem(model, 1);
        var third = NativeItem(model, 2);

        source.Add(new Entry(4, "four"));
        Require(model.Count == 4 && ReferenceEquals(first, NativeItem(model, 0)),
            "Adding an item changed the existing native occurrence identities.");

        source.RemoveAt(1);
        Require(model.Count == 3 && ReferenceEquals(first, NativeItem(model, 0)) &&
            ReferenceEquals(third, NativeItem(model, 1)),
            "Removing an item did not preserve the remaining native identities.");

        source.Move(1, 0);
        Require(ReferenceEquals(third, NativeItem(model, 0)) &&
            ReferenceEquals(first, NativeItem(model, 1)),
            "Moving an item did not move its native occurrence identity.");

        var replacement = new Entry(1, "one replaced");
        source[1] = replacement;
        Require(model.Count == 3 && ReferenceEquals(first, NativeItem(model, 1)),
            "Replacing an item with the same key did not preserve its native occurrence.");

        source.Clear();
        Require(model.Count == 0 && model.Store.GetNItems() == 0,
            "Reset did not clear the native collection.");
        source.Add(new Entry(5, "five"));
        Require(model.Count == 1 && model[0].Id == 5,
            "The native collection did not accept items after reset.");

        var duplicateSource = new ObservableCollection<Entry>
        {
            new(7, "first duplicate"), new(7, "second duplicate")
        };
        model.Observe(duplicateSource);
        Require(model.Count == 2 && !ReferenceEquals(NativeItem(model, 0), NativeItem(model, 1)),
            "Duplicate typed items shared one native occurrence identity.");

        model.Dispose();
        await lifetime.DisposeAsync();
    }

    private static async Task CheckTypedSelectionAsync(IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var model = new CollectionModel<Entry, int>(lifetime, entry => entry.Id);
        model.SetItems([new Entry(1, "one"), new Entry(2, "two")]);
        var filtered = CollectionTransforms.Filter<Entry>(model.Store, static entry => entry.Id > 0, lifetime);
        var sorted = CollectionTransforms.Sort<Entry>(filtered, static (left, right) => left.Id.CompareTo(right.Id), lifetime);
        using var selection = new ItemSelection<Entry>(sorted, lifetime);

        selection.SelectedItem = model[1];
        Require(selection.SelectedItem?.Id == 2 && selection.Position == 1,
            "Typed selection did not resolve the selected item and position.");
        selection.Native.SetSelected(0);
        Require(selection.SelectedItem?.Id == 1 && selection.Position == 0,
            "Native selection changes did not update the typed selection.");

        selection.Native.SetSelected(1);
        var selected = selection.SelectedItem;
        var nativeIdentity = NativeItem(model, 1);
        var changes = 0;
        selection.Changed += () => changes++;
        model.SetItems([new Entry(1, "one updated"), new Entry(2, "two updated")]);
        Require(ReferenceEquals(nativeIdentity, NativeItem(model, 1)) &&
            selection.SelectedItem?.Id == 2 && !ReferenceEquals(selected, selection.SelectedItem) && changes == 1,
            "Keyed replacement did not preserve occurrence identity and update typed selection.");

        await lifetime.DisposeAsync();
        model.Dispose();
    }

    private static async Task CheckPagingAsync(IUiDispatcher dispatcher)
    {
        var owner = new LifetimeScope();
        var model = new CollectionModel<Entry, int>(owner, static entry => entry.Id);
        var first = NewSignal<PagedItemsPage<Entry>>();
        var second = NewSignal<PagedItemsPage<Entry>>();
        var requests = new List<int>();
        var pager = new PagedItems<Entry, int>(owner, dispatcher, model, (offset, count, _) =>
        {
            requests.Add(offset);
            return requests.Count == 1 ? first.Task : second.Task;
        }, pageSize: 2);

        var pending = pager.LoadMoreAsync();
        Require(await pager.LoadMoreAsync() == OperationDisposition.Rejected,
            "A second page request loaded an already pending offset.");
        pager.Reset();
        first.SetResult(new PagedItemsPage<Entry>([new Entry(9, "stale")], true));
        Require(await pending == OperationDisposition.Cancelled && model.Count == 0,
            "Reset applied a stale page.");

        var current = pager.LoadMoreAsync();
        second.SetResult(new PagedItemsPage<Entry>([new Entry(1, "current")], false));
        Require(await current == OperationDisposition.Completed && model.Count == 1 &&
            model[0].Id == 1 && !pager.HasMore && requests.SequenceEqual([0, 0]),
            "Paging did not restart at zero and publish only the current page.");
        await owner.DisposeAsync();
    }

    private static async Task CheckListViewFactoryAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var owner = new LifetimeScope();
        var model = new CollectionModel<Entry, int>(owner, entry => entry.Id);
        var source = new ObservableCollection<Entry> { new(1, "bound") };
        model.Observe(source);

        var setup = NewSignal();
        var bound = NewSignal<CancellationToken>();
        var unbound = NewSignal();
        var template = new ItemTemplate<Entry, Gtk.Label>(
            () =>
            {
                setup.TrySetResult();
                return Gtk.Label.New(null);
            },
            (widget, context) =>
            {
                widget.SetLabel($"{context.Position}:{context.Item.Name}");
                context.CancellationToken.Register(() => unbound.TrySetResult());
                bound.TrySetResult(context.CancellationToken);
            });
        using var selection = new ItemSelection<Entry>(model.Store, owner);
        var factory = ItemFactories.Create(owner, template);
        var listView = Gtk.ListView.New(selection.Native, factory);
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(listView);
        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(240, 120);
        testWindow.SetChild(scroller);
        testWindow.Present();

        try
        {
            await setup.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var token = await bound.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(!token.IsCancellationRequested,
                "The list item bind scope was already cancelled while bound.");

            source.RemoveAt(0);
            await unbound.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(token.IsCancellationRequested,
                "Unbinding a recycled list item did not cancel its binding scope.");
        }
        finally
        {
            testWindow.Close();
            model.Dispose();
            await owner.DisposeAsync();
        }
    }

    private static GObject.Object NativeItem(CollectionModel<Entry, int> model, int index) =>
        model.Store.GetObject((uint)index) ?? throw new InvalidOperationException("A native item was missing.");

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> NewSignal<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record Entry(int Id, string Name);
}
