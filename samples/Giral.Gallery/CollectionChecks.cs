using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Giral;
using Giral.Adwaita;
using Microsoft.Extensions.DependencyInjection;

internal static partial class CollectionChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    internal static async Task RunAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        // Low-level collection primitives
        await CheckCollectionChangesAsync(dispatcher);
        await CheckTypedSelectionAsync(dispatcher);
        await CheckPagingAsync(dispatcher);
        await CheckCursorPagingAsync(window, dispatcher);
        await CheckListViewFactoryAsync(window, dispatcher);

        // High-level BindItems + Blueprint-backed template view suite
        await CheckVirtualizationAndRecyclingAsync(window, dispatcher);
        await CheckKeyedReconciliationDuplicatesAndStaleAsync(window, dispatcher);
        await CheckCollectibilityAsync(window, dispatcher);
        await CheckSingleAndMultipleSelectionAsync(window, dispatcher);
        await CheckColumnViewAndTransformsAsync(window, dispatcher);
        await CheckEagerContainersAsync(window, dispatcher);
        await CheckContextActionsPagingReorderScrollAsync(window, dispatcher);
        await CheckScrollPreservationOnAppendAndPrependAsync(window, dispatcher);
        await CheckDragHandleAndFilteredReorderAsync(window, dispatcher);
        await CheckDeclarativeTemplateFactoryAsync(window, dispatcher);
        await CheckMediaBrowserViewAsync(window, dispatcher);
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

    private sealed record FeedCursor(string Token, int Generation);

    private static async Task CheckCursorPagingAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        // 1. Variable page sizes, empty intermediate pages, strongly typed cursor, keyed deduplication, end-of-feed
        await using (var owner = new LifetimeScope())
        {
            var model = new CollectionModel<Entry, int>(owner, static entry => entry.Id);
            var requestedCursors = new List<FeedCursor?>();
            var failOnce = true;

            var pager = new CursorPagedItems<Entry, int, FeedCursor>(
                owner,
                dispatcher,
                model,
                async (cursor, ct) =>
                {
                    await Task.Yield();
                    requestedCursors.Add(cursor);
                    return cursor?.Token switch
                    {
                        // Page 1: 3 items
                        null => CursorPage<Entry, FeedCursor>.More(
                            [new Entry(1, "Alpha"), new Entry(2, "Beta"), new Entry(3, "Gamma")],
                            new FeedCursor("p2-empty", 1)),
                        // Page 2: empty intermediate page with valid continuation -> must auto-advance
                        "p2-empty" => CursorPage<Entry, FeedCursor>.More(
                            Array.Empty<Entry>(),
                            new FeedCursor("p3-empty", 1)),
                        // Page 3: second consecutive empty page -> still auto-advances
                        "p3-empty" => CursorPage<Entry, FeedCursor>.More(
                            Array.Empty<Entry>(),
                            new FeedCursor("p4-fail-then-single", 1)),
                        // Page 4: fails once (retry test), then returns 1 item + overlapping key 2 updated in place
                        "p4-fail-then-single" => failOnce
                            ? throw new InvalidOperationException("Transient feed error")
                            : CursorPage<Entry, FeedCursor>.More(
                                [new Entry(2, "Beta (Updated)"), new Entry(4, "Delta")],
                                new FeedCursor("p5-final", 1)),
                        // Page 5: variable larger page (5 items), final
                        "p5-final" => CursorPage<Entry, FeedCursor>.Final(
                            [new Entry(5, "Epsilon"), new Entry(6, "Zeta"), new Entry(7, "Eta"),
                             new Entry(8, "Theta"), new Entry(9, "Iota")]),
                        _ => CursorPage<Entry, FeedCursor>.Final(Array.Empty<Entry>())
                    };
                });

            // Initial load (3 items)
            Require(await pager.LoadMoreAsync() == OperationDisposition.Completed,
                "Initial cursor page did not complete.");
            Require(model.Count == 3 && pager.PageCount == 1 && pager.FetchedItemCount == 3 &&
                    pager.CurrentCursor == new FeedCursor("p2-empty", 1) && pager.HasMore,
                "Initial cursor page state mismatch.");

            var nativeRow2 = NativeItem(model, 1);

            // Next load auto-advances across two empty pages and then fails on p4-fail-then-single
            Exception? caught = null;
            try
            {
                await pager.LoadMoreAsync();
            }
            catch (InvalidOperationException ex)
            {
                caught = ex;
            }
            Require(caught is not null && pager.HasError && pager.State.Status == AsyncOperationStatus.Failed &&
                    pager.CurrentCursor == new FeedCursor("p4-fail-then-single", 1) && pager.HasMore,
                "Cursor failure did not preserve cursor progress at the failing page.");

            // Retry from same cursor succeeds, updates key 2 in-place without duplicating, appends key 4
            failOnce = false;
            Require(await pager.LoadMoreAsync() == OperationDisposition.Completed,
                "Retry after failure did not succeed.");
            Require(!pager.HasError && model.Count == 4 && model[1].Name == "Beta (Updated)" &&
                    ReferenceEquals(nativeRow2, NativeItem(model, 1)) && model[3].Id == 4,
                "Keyed deduplication/in-place update failed during cursor append.");

            // Final variable-sized page (5 items)
            Require(await pager.LoadMoreAsync() == OperationDisposition.Completed,
                "Final cursor page did not complete.");
            Require(model.Count == 9 && !pager.HasMore && !pager.CanLoadMore,
                "Final cursor page did not terminate pagination with all 9 items.");

            // RestoreSnapshot preserves existing model identity while resetting cursor cleanly
            var originalStore = model.Store;
            pager.RestoreSnapshot([new Entry(10, "Restored A"), new Entry(11, "Restored B")],
                new FeedCursor("p5-final", 2), hasMore: true);
            Require(ReferenceEquals(model.Store, originalStore) && model.Count == 2 &&
                    pager.HasMore && pager.CurrentCursor == new FeedCursor("p5-final", 2),
                "RestoreSnapshot did not preserve collection model and restore cursor state.");
        }

        // 2. Non-progressing / repeated cursor detection & MaxConsecutiveEmptyPages guard
        await using (var owner = new LifetimeScope())
        {
            var model = new CollectionModel<Entry, int>(owner, static entry => entry.Id);
            var repeatedCalls = 0;
            var pager = new CursorPagedItems<Entry, int, string>(
                owner,
                dispatcher,
                model,
                (cursor, _) =>
                {
                    repeatedCalls++;
                    return Task.FromResult(CursorPage<Entry, string>.More(
                        [new Entry(repeatedCalls, $"Item {repeatedCalls}")],
                        "stuck-token"));
                });

            Require(await pager.LoadMoreAsync() == OperationDisposition.Completed && pager.HasMore,
                "First page with new token should remain HasMore.");
            Require(await pager.LoadMoreAsync() == OperationDisposition.Completed && !pager.HasMore,
                "Repeated non-progressing cursor did not terminate pagination.");
            Require(repeatedCalls == 2,
                $"Expected 2 calls before stopping repeated cursor, got {repeatedCalls}.");

            // Sparse feed hitting MaxConsecutiveEmptyPages stops auto-advancing without corrupting HasMore
            var emptyModel = new CollectionModel<Entry, int>(owner, static entry => entry.Id);
            var emptyCalls = 0;
            var sparsePager = new CursorPagedItems<Entry, int, int>(
                owner,
                dispatcher,
                emptyModel,
                (cursor, _) =>
                {
                    emptyCalls++;
                    return Task.FromResult(CursorPage<Entry, int>.More(Array.Empty<Entry>(), emptyCalls));
                },
                new CursorPaginationOptions<int>(MaxConsecutiveEmptyPages: 3));

            Require(await sparsePager.LoadMoreAsync() == OperationDisposition.Completed,
                "Sparse feed LoadMoreAsync did not complete after hitting MaxConsecutiveEmptyPages.");
            Require(emptyCalls == 3 && sparsePager.HasMore && sparsePager.CurrentCursor == 3,
                $"MaxConsecutiveEmptyPages guard expected 3 calls with HasMore=true, got calls={emptyCalls}, hasMore={sparsePager.HasMore}.");
        }

        // 3. External mutation policy (Reject vs PreserveCursor)
        await using (var owner = new LifetimeScope())
        {
            var strictModel = new CollectionModel<Entry, int>(owner, static entry => entry.Id);
            var strictPager = new CursorPagedItems<Entry, int, string>(
                owner,
                dispatcher,
                strictModel,
                (cursor, _) => Task.FromResult(CursorPage<Entry, string>.More([new Entry(1, "A")], "c1")));
            Require(await strictPager.LoadMoreAsync() == OperationDisposition.Completed, "Initial strict load failed.");
            strictModel.SetItems([new Entry(99, "External")]);
            var threw = false;
            try { await strictPager.LoadMoreAsync(); }
            catch (InvalidOperationException) { threw = true; }
            Require(threw, "Default Reject external mutation policy did not throw after external model modification.");

            // RefreshAsync resynchronizes cleanly
            Require(await strictPager.RefreshAsync() == OperationDisposition.Completed && strictModel.Count == 1 && strictModel[0].Id == 1,
                "RefreshAsync did not resynchronize after external model mutation.");

            // PreserveCursor allows local edits without invalidating cursor
            var lenientModel = new CollectionModel<Entry, int>(owner, static entry => entry.Id);
            var lenientPager = new CursorPagedItems<Entry, int, string>(
                owner,
                dispatcher,
                lenientModel,
                (cursor, _) => Task.FromResult(cursor is null
                    ? CursorPage<Entry, string>.More([new Entry(1, "A"), new Entry(2, "B")], "c2")
                    : CursorPage<Entry, string>.Final([new Entry(3, "C")])),
                new CursorPaginationOptions<string>(ExternalMutationPolicy: CursorExternalMutationPolicy.PreserveCursor));
            Require(await lenientPager.LoadMoreAsync() == OperationDisposition.Completed, "Lenient page 1 failed.");
            lenientModel.SetItems([new Entry(2, "B-local")]); // simulate local deletion of item 1
            Require(await lenientPager.LoadMoreAsync() == OperationDisposition.Completed && lenientModel.Count == 2 &&
                    lenientModel[0].Id == 2 && lenientModel[1].Id == 3 && !lenientPager.HasMore,
                "PreserveCursor policy did not keep backend cursor across local mutation.");
        }

        // 4. High-level BindItems.IncrementalLoading<T, TCursor> with filtered presentation,
        //    concurrent scroll rejection, refresh during in-flight load, and selection preservation
        var tracker = new ProbeTracker();
        var services = BuildServices(s => s.AddSingleton(tracker));
        await using (var owner = new LifetimeScope())
        {
            var page2Started = NewSignal();
            var page2Gate = NewSignal<CursorPage<ProbeItem, string>>();
            var refreshPageGate = NewSignal<CursorPage<ProbeItem, string>>();
            var refreshRequested = false;
            var fetchCount = 0;

            var listView = Gtk.ListView.New(null, null);
            var scroller = Gtk.ScrolledWindow.New();
            scroller.SetChild(listView);
            var testWindow = Gtk.Window.New();
            testWindow.SetTransientFor(window);
            testWindow.SetDefaultSize(300, 180);
            testWindow.SetChild(scroller);

            var vm = new ProbeCollectionVm();
            var scope = new BindingScope(new ViewContext(services, owner, dispatcher)).For(vm);
            var binding = scope.BindItems(listView)
                .IncrementalLoading<ProbeItem, string>((cursor, ct) =>
                {
                    fetchCount++;
                    if (cursor is null && !refreshRequested)
                    {
                        // Page 1: 4 items, 2 match filter Score >= 20
                        return Task.FromResult(CursorPage<ProbeItem, string>.More(
                            [
                                new ProbeItem(1, "Low 1", "A", 5),
                                new ProbeItem(2, "Keep 2", "A", 25),
                                new ProbeItem(3, "Low 3", "A", 10),
                                new ProbeItem(4, "Keep 4", "A", 40)
                            ],
                            "cursor-page-2"));
                    }
                    if (cursor == "cursor-page-2")
                    {
                        page2Started.TrySetResult();
                        return page2Gate.Task;
                    }
                    // Refresh request (cursor == null && refreshRequested)
                    return refreshPageGate.Task;
                }, prefetchThreshold: 0)
                .Key(x => x.Id)
                .Filter(x => x.Score >= 20)
                .SelectedItem(m => m.Selected)
                .Template<ProbeCardView>()
                .Connect();

            testWindow.Present();
            try
            {
                // Initial page: 4 fetched from backend, 2 visible through presentation filter!
                await WaitUntilAsync(dispatcher, () => binding.Count == 2 && binding.Incremental is { IsLoading: false });
                Require(binding.Incremental is { Offset: 4, PageCount: 1, HasMore: true } &&
                        Equals(binding.Incremental.Cursor, "cursor-page-2"),
                    $"Filtered cursor presentation corrupted backend progress: count={binding.Count}, offset={binding.Incremental?.Offset}, cursor={binding.Incremental?.Cursor}.");

                // Select item 2 before refresh
                vm.Selected = binding[0];
                await DrainAsync(dispatcher);
                Require(binding.SelectedItem?.Id == 2, "Failed to select item 2 before cursor refresh.");

                // Start page 2 in-flight, verify concurrent LoadMoreAsync is rejected
                var inFlightLoad = binding.Incremental!.LoadMoreAsync();
                await page2Started.Task.WaitAsync(Timeout);
                Require(await binding.Incremental.LoadMoreAsync() == OperationDisposition.Rejected,
                    "High-level cursor IncrementalLoading did not reject concurrent LoadMoreAsync.");

                // Trigger RefreshAsync while page 2 is still in-flight!
                refreshRequested = true;
                var refreshTask = binding.Incremental.RefreshAsync();
                // Existing items stay visible while refresh is in-flight
                Require(binding.Count == 2, "RefreshAsync cleared existing items prematurely before fresh page arrived.");

                // Stale page 2 resolves after refresh started -> must be cancelled/ignored!
                page2Gate.TrySetResult(CursorPage<ProbeItem, string>.More(
                    [new ProbeItem(999, "Stale 999", "Z", 99)], "stale-cursor"));
                Require(await inFlightLoad == OperationDisposition.Cancelled,
                    "In-flight LoadMoreAsync was not cancelled when RefreshAsync started.");

                // Fresh page resolves with updated item 2 + new item 5 -> reconciles by key & preserves selection!
                refreshPageGate.TrySetResult(CursorPage<ProbeItem, string>.Final(
                    [
                        new ProbeItem(2, "Keep 2 Refreshed", "A", 30),
                        new ProbeItem(5, "Keep 5 Fresh", "B", 50)
                    ]));
                Require(await refreshTask == OperationDisposition.Completed,
                    "RefreshAsync did not complete.");
                await DrainAsync(dispatcher);
                Require(binding.Count == 2 && binding[0].Id == 2 && binding[0].Name == "Keep 2 Refreshed" &&
                        binding[1].Id == 5 && !binding.Incremental.HasMore,
                    "RefreshAsync did not reconcile fresh items cleanly.");
                Require(binding.SelectedItem?.Id == 2,
                    "Selection was not preserved across keyed cursor RefreshAsync.");
            }
            finally
            {
                page2Gate.TrySetCanceled();
                refreshPageGate.TrySetCanceled();
                testWindow.Close();
            }
        }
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
            await setup.Task.WaitAsync(Timeout);
            var token = await bound.Task.WaitAsync(Timeout);
            Require(!token.IsCancellationRequested,
                "The list item bind scope was already cancelled while bound.");

            source.RemoveAt(0);
            await unbound.Task.WaitAsync(Timeout);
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

    private static async Task CheckVirtualizationAndRecyclingAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var tracker = new ProbeTracker();
        var services = BuildServices(s => s.AddSingleton(tracker));
        await using var owner = new LifetimeScope();
        var context = new ViewContext(services, owner, dispatcher);
        var scope = new BindingScope(context);

        var items = Enumerable.Range(1, 3000)
            .Select(i => new ProbeItem(i, $"Item {i:D4}", $"G{i % 5}", i))
            .ToArray();

        var listView = Gtk.ListView.New(null, null);
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(listView);
        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(320, 220);
        testWindow.SetChild(scroller);

        var binding = scope.BindItems(listView)
            .ItemsSource(items)
            .Key(x => x.Id)
            .Template<ProbeCardView>()
            .Connect();

        testWindow.Present();
        try
        {
            await WaitUntilAsync(dispatcher, () => tracker.BoundCount > 0);
            var initialCreated = tracker.CreatedCount;
            Require(initialCreated > 0 && initialCreated < 400,
                $"Gtk.ListView did not virtualize 3,000 items: created {initialCreated} views.");
            Require(tracker.ActivatedCount == tracker.BoundCount && tracker.RetiredCount == 0,
                "Item views did not activate on bind or retired prematurely.");

            // Repeatedly jump across the 3,000-item list to force GTK widget recycling.
            foreach (var pos in new uint[] { 1500, 2999, 750, 2400, 0 })
            {
                binding.ScrollToPosition(pos);
                await WaitFramesAsync(dispatcher, 3);
            }

            Require(tracker.BoundCount > tracker.CreatedCount,
                $"Repeated scrolling did not recycle item views: created={tracker.CreatedCount}, bound={tracker.BoundCount}.");
            Require(tracker.DeactivatedCount > tracker.CreatedCount && tracker.RetiredCount < tracker.CreatedCount / 4,
                $"Recycling did not reuse pooled views across unbind/bind cycles: deactivated={tracker.DeactivatedCount}, retired={tracker.RetiredCount}, created={tracker.CreatedCount}.");
            Require(tracker.CreatedCount < 450,
                $"Virtualization created too many pooled views after scrolling: {tracker.CreatedCount}.");
        }
        finally
        {
            testWindow.Close();
        }

        // GridView virtualization check
        var gridTracker = new ProbeTracker();
        var gridServices = BuildServices(s => s.AddSingleton(gridTracker));
        await using var gridOwner = new LifetimeScope();
        var gridScope = new BindingScope(new ViewContext(gridServices, gridOwner, dispatcher));
        var gridView = Gtk.GridView.New(null, null);
        gridView.SetMinColumns(2);
        gridView.SetMaxColumns(4);
        var gridScroller = Gtk.ScrolledWindow.New();
        gridScroller.SetChild(gridView);
        var gridWindow = Gtk.Window.New();
        gridWindow.SetTransientFor(window);
        gridWindow.SetDefaultSize(360, 240);
        gridWindow.SetChild(gridScroller);

        var gridBinding = gridScope.BindItems(gridView)
            .ItemsSource(items)
            .Key(x => x.Id)
            .Template<ProbeCardView>()
            .Connect();

        gridWindow.Present();
        try
        {
            await WaitUntilAsync(dispatcher, () => gridTracker.BoundCount > 0);
            Require(gridTracker.CreatedCount > 0 && gridTracker.CreatedCount < 450,
                $"Gtk.GridView did not virtualize 3,000 items: created {gridTracker.CreatedCount} views.");
            gridBinding.ScrollToPosition(2800);
            await WaitFramesAsync(dispatcher, 3);
            Require(gridTracker.BoundCount > gridTracker.CreatedCount,
                "Gtk.GridView did not recycle item views on scroll.");
        }
        finally
        {
            gridWindow.Close();
        }
    }

    private static async Task CheckKeyedReconciliationDuplicatesAndStaleAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var gate1 = NewSignal<Gdk.MemoryTexture?>();
        var gate2 = NewSignal<Gdk.MemoryTexture?>();
        var gate3 = NewSignal<Gdk.MemoryTexture?>();
        var started = new List<(int Id, CancellationToken Token)>();
        var step = 0;

        var tracker = new ProbeTracker
        {
            AsyncLoader = (item, ct) =>
            {
                var current = Interlocked.Increment(ref step);
                started.Add((item.Id, ct));
                return current switch
                {
                    1 => new ValueTask<Gdk.MemoryTexture?>(gate1.Task),
                    2 => new ValueTask<Gdk.MemoryTexture?>(gate2.Task),
                    _ => new ValueTask<Gdk.MemoryTexture?>(gate3.Task)
                };
            }
        };

        var services = BuildServices(s => s.AddSingleton(tracker));
        await using var owner = new LifetimeScope();
        var vm = new ProbeCollectionVm
        {
            Items = [new ProbeItem(1, "First", "A", 10)]
        };

        var listView = Gtk.ListView.New(null, null);
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(listView);
        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(280, 160);
        testWindow.SetChild(scroller);

        var scope = new BindingScope(new ViewContext(services, owner, dispatcher)).For(vm);
        var binding = scope.BindItems(listView)
            .ItemsSource(m => m.Items)
            .Key(x => x.Id)
            .Template<ProbeCardView>()
            .Connect();

        var tex1 = AsyncShowcaseView.CreateSolidTexture(200, 40, 40);
        var tex2 = AsyncShowcaseView.CreateSolidTexture(40, 140, 220);
        var tex3 = AsyncShowcaseView.CreateSolidTexture(40, 200, 90);

        testWindow.Present();
        try
        {
            await WaitUntilAsync(dispatcher, () => started.Count == 1);
            var token1 = started[0].Token;
            Require(!token1.IsCancellationRequested, "Initial async bind token was cancelled prematurely.");
            var initialViews = tracker.CreatedCount;

            // Replace snapshot with same key -> reuses view, cancels old async operation, updates binding.
            vm.Items = [new ProbeItem(1, "First Updated", "A", 20)];
            await WaitUntilAsync(dispatcher, () => started.Count == 2);
            var token2 = started[1].Token;
            Require(tracker.CreatedCount == initialViews, "Keyed snapshot replacement created an extra view.");
            Require(token1.IsCancellationRequested, "Keyed replacement did not cancel prior async load.");
            Require(tracker.Views[0].TryGetTarget(out var view0) && view0.NameControl.GetLabel() == "First Updated",
                "Keyed replacement did not update managed binding on recycled view.");

            // Replace with different key -> unbinds old slot, cancels token2, starts load 3.
            vm.Items = [new ProbeItem(2, "Second", "B", 30)];
            await WaitUntilAsync(dispatcher, () => started.Count == 3 && token2.IsCancellationRequested);

            var activeView = tracker.Views
                .Select(w => w.TryGetTarget(out var target) ? target : null)
                .FirstOrDefault(v => v?.BoundItem?.Id == 2)
                ?? throw new InvalidOperationException("No active view bound to replacement item 2.");

            // Complete newest load first, then stale non-cooperative loads 1 and 2.
            gate3.TrySetResult(tex3);
            await DrainAsync(dispatcher);
            Require(ReferenceEquals(activeView.ThumbControl.GetPaintable(), tex3),
                "Current item did not display latest async preview.");

            gate1.TrySetResult(tex1);
            gate2.TrySetResult(tex2);
            await DrainAsync(dispatcher);
            await Task.Delay(20);
            await DrainAsync(dispatcher);

            Require(ReferenceEquals(activeView.ThumbControl.GetPaintable(), tex3),
                "Stale non-cooperative async results overwrote the current preview.");
            Require(tex1.Handle.IsClosed || tex1.Handle.IsInvalid, "Stale owned tex1 was not disposed.");
            Require(tex2.Handle.IsClosed || tex2.Handle.IsInvalid, "Stale owned tex2 was not disposed.");
            Require(!tex3.Handle.IsClosed && !tex3.Handle.IsInvalid, "Active owned tex3 was disposed prematurely.");

            // Duplicate keys & identical occurrences keep distinct native rows and independent bindings.
            tracker.AsyncLoader = null;
            var dup1 = new ProbeItem(7, "Dup A", "D", 1);
            var dup2 = new ProbeItem(7, "Dup B", "D", 2);
            vm.Items = [dup1, dup2];
            await DrainAsync(dispatcher);
            Require(binding.Count == 2, "Duplicate keys collapsed into one native item.");
            Require(!ReferenceEquals(binding.Store.GetObject(0), binding.Store.GetObject(1)),
                "Duplicate keyed items shared the same native CollectionRow.");
            var row0 = binding.Store.GetObject(0);
            var row1 = binding.Store.GetObject(1);
            vm.Items = [new ProbeItem(7, "Dup A2", "D", 3), new ProbeItem(7, "Dup B2", "D", 4)];
            await DrainAsync(dispatcher);
            Require(ReferenceEquals(row0, binding.Store.GetObject(0)) && ReferenceEquals(row1, binding.Store.GetObject(1)),
                "Duplicate occurrences did not preserve positional occurrence identity across replacement.");
        }
        finally
        {
            gate1.TrySetCanceled();
            gate2.TrySetCanceled();
            gate3.TrySetCanceled();
            testWindow.Close();
        }
    }

    private static async Task CheckCollectibilityAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var tracker = new ProbeTracker();
        var (weakRemoved, weakRemaining, weakViews, cleanup) = await SetupCollectibleScenarioAsync(window, dispatcher, tracker);

        // Removed items must be collectible even while the ListView and pooled views remain active.
        ForceFullGc();
        Require(weakRemoved.All(w => !w.TryGetTarget(out _)),
            "Removed collection items were retained after removal.");

        await cleanup();
        ForceFullGc();

        Require(weakRemaining.All(w => !w.TryGetTarget(out _)),
            "Remaining collection items were retained after ListView scope disposal.");
        Require(weakViews.All(w => !w.TryGetTarget(out _)),
            "Template item views were retained after teardown and scope disposal.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(
        WeakReference<ProbeItem>[] Removed,
        WeakReference<ProbeItem>[] Remaining,
        WeakReference<ProbeCardView>[] Views,
        Func<Task> Cleanup)> SetupCollectibleScenarioAsync(
            Gtk.Window window,
            IUiDispatcher dispatcher,
            ProbeTracker tracker)
    {
        var services = BuildServices(s => s.AddSingleton(tracker));
        var owner = new LifetimeScope();
        var source = new ObservableCollection<ProbeItem>
        {
            new(1, "Keep 1", "A", 10),
            new(2, "Drop 2", "A", 20),
            new(3, "Drop 3", "A", 30),
            new(4, "Keep 4", "A", 40)
        };
        var removedRefs = new[] { new WeakReference<ProbeItem>(source[1]), new WeakReference<ProbeItem>(source[2]) };
        var remainingRefs = new[] { new WeakReference<ProbeItem>(source[0]), new WeakReference<ProbeItem>(source[3]) };

        var listView = Gtk.ListView.New(null, null);
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(listView);
        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(280, 160);
        testWindow.SetChild(scroller);

        var scope = new BindingScope(new ViewContext(services, owner, dispatcher));
        scope.BindItems(listView)
            .ItemsSource(source)
            .Key(x => x.Id)
            .Template<ProbeCardView>()
            .Connect();

        testWindow.Present();
        await WaitUntilAsync(dispatcher, () => tracker.BoundCount >= 4);

        // Remove middle items and drop local references.
        source.RemoveAt(2);
        source.RemoveAt(1);
        await WaitFramesAsync(dispatcher, 2);

        var viewRefs = tracker.Views.ToArray();
        tracker.Views.Clear();

        return (removedRefs, remainingRefs, viewRefs, async () =>
        {
            source.Clear();
            testWindow.Close();
            await owner.DisposeAsync();
            await DrainAsync(dispatcher);
        });
    }

    private static async Task CheckSingleAndMultipleSelectionAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var tracker = new ProbeTracker();
        var services = BuildServices(s => s.AddSingleton(tracker));
        await using var owner = new LifetimeScope();

        var a = new ProbeItem(1, "Alpha", "G", 10);
        var b = new ProbeItem(2, "Beta", "G", 20);
        var c = new ProbeItem(3, "Gamma", "G", 30);

        var singleVm = new ProbeCollectionVm
        {
            Items = [a, b, c],
            Selected = b
        };

        var listView = Gtk.ListView.New(null, null);
        var scope = new BindingScope(new ViewContext(services, owner, dispatcher)).For(singleVm);
        var singleBinding = scope.BindItems(listView)
            .ItemsSource(m => m.Items)
            .Key(x => x.Id)
            .SelectedItem(m => m.Selected)
            .Template<ProbeCardView>()
            .Connect();

        await DrainAsync(dispatcher);
        Require(ReferenceEquals(singleBinding.SelectedItem, b) && singleBinding.SelectedPosition == 1,
            "Initial two-way SelectedItem did not sync to SingleSelection.");

        // Reorder snapshot so 'b' moves to index 0 -> selection must follow 'b'.
        singleVm.Items = [b, c, a];
        await DrainAsync(dispatcher);
        Require(singleBinding.SelectedItem?.Id == 2 && singleBinding.SelectedPosition == 0,
            "Selection was lost across keyed reorder.");

        // Select via native selection -> ViewModel updates.
        singleBinding.SingleSelection!.Native.SetSelected(2);
        await DrainAsync(dispatcher);
        Require(singleVm.Selected?.Id == 1,
            "Native SingleSelection change did not update ViewModel.Selected.");

        // Multiple selection with both ObservableCollection and IReadOnlyList
        var multiListView = Gtk.ListView.New(null, null);
        var multiVm = new ProbeCollectionVm
        {
            Items = [a, b, c]
        };
        var multiScope = new BindingScope(new ViewContext(services, owner, dispatcher)).For(multiVm);
        var multiBinding = multiScope.BindItems(multiListView)
            .ItemsSource(m => m.Items)
            .Key(x => x.Id)
            .SelectedItems(m => m.MultiSelected)
            .Template<ProbeCardView>()
            .Connect();

        multiBinding.MultiSelection!.SelectRange(0, 2, unselectOthers: true);
        await DrainAsync(dispatcher);
        Require(multiVm.MultiSelected.Count == 2 && multiVm.MultiSelected[0].Id == 1 && multiVm.MultiSelected[1].Id == 2,
            "MultiSelection changes did not sync into ObservableCollection<T>.");

        multiVm.MultiSelected.Add(c);
        await DrainAsync(dispatcher);
        Require(multiBinding.SelectedItems.Count == 3,
            "Adding to ViewModel ObservableCollection did not select item in MultiSelection.");

        multiBinding.MultiSelection.UnselectAll();
        await DrainAsync(dispatcher);
        Require(multiVm.MultiSelected.Count == 0,
            "UnselectAll did not clear ViewModel.MultiSelected.");
    }

    private static async Task CheckColumnViewAndTransformsAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var tracker = new ProbeTracker();
        var services = BuildServices(s => s.AddSingleton(tracker));
        await using var owner = new LifetimeScope();

        var vm = new ColumnTableViewModel
        {
            Items =
            [
                new ProbeItem(1, "Zebra", "Zoo", 40),
                new ProbeItem(2, "Alpha", "Art", 95),
                new ProbeItem(3, "Middle", "Mid", 70)
            ],
            MinScore = 50
        };

        var host = new ColumnTableHost(vm);
        host.AttachContext(new ViewContext(services, owner, dispatcher));
        var root = host.CreateWidget();
        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(420, 220);
        testWindow.SetChild(root);
        testWindow.Present();

        try
        {
            await WaitUntilAsync(dispatcher, () => tracker.BoundCount >= 2);
            Require(host.Binding!.Count == 2,
                $"ColumnView filter expected 2 items with Score >= 50, got {host.Binding.Count}.");

            host.TableControl.SortByColumn(host.ScoreColumnControl, Gtk.SortType.Descending);
            await DrainAsync(dispatcher);
            var first = host.Binding[0];
            Require(first.Id == 2, "ColumnView descending sort did not put highest score first.");

            // Updating an item with the same key so its score now passes filter must automatically include it.
            vm.Items =
            [
                new ProbeItem(1, "Zebra", "Zoo", 99),
                new ProbeItem(2, "Alpha", "Art", 95),
                new ProbeItem(3, "Middle", "Mid", 70)
            ];
            await DrainAsync(dispatcher);
            Require(host.Binding.Count == 3,
                "In-place keyed update did not re-evaluate ColumnView filter.");
            var newTop = host.Binding[0];
            Require(newTop.Id == 1,
                "In-place keyed update did not re-evaluate ColumnView sort order.");

            vm.MinScore = 80;
            await DrainAsync(dispatcher);
            Require(host.Binding.Count == 2,
                "Reactive Filter argument change did not refilter ColumnView.");
        }
        finally
        {
            testWindow.Close();
        }
    }

    private static async Task CheckEagerContainersAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var tracker = new ProbeTracker();
        var services = BuildServices(s => s.AddSingleton(tracker));
        await using var owner = new LifetimeScope();
        var context = new ViewContext(services, owner, dispatcher);

        var items = new ObservableCollection<ProbeItem>
        {
            new(1, "One", "A", 10),
            new(2, "Two", "B", 20),
            new(3, "Three", "C", 30)
        };

        // 1. Gtk.Box + Move + Keyed Update without recreating views
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        var boxScope = new BindingScope(context);
        var boxBinding = boxScope.BindItems(box)
            .ItemsSource(items)
            .Key(x => x.Id)
            .Template<ProbeCardView>()
            .Connect();
        Require(tracker.CreatedCount == 3, $"Gtk.Box expected 3 created views, got {tracker.CreatedCount}.");
        var createdBeforeMove = tracker.CreatedCount;

        items.Move(2, 0);
        await DrainAsync(dispatcher);
        Require(tracker.CreatedCount == createdBeforeMove,
            "Reordering Gtk.Box items recreated item views unnecessarily.");

        items[0] = new ProbeItem(3, "Three Updated", "C", 35);
        await DrainAsync(dispatcher);
        Require(tracker.CreatedCount == createdBeforeMove,
            "Keyed replacement in Gtk.Box recreated item view unnecessarily.");

        // 2. Gtk.ListBox with Single Selection + Activation
        var listBox = Gtk.ListBox.New();
        var listVm = new ProbeCollectionVm { Items = [items[0], items[1]] };
        var activatedIds = new List<int>();
        var listBoxBinding = new BindingScope(context).For(listVm)
            .BindItems(listBox)
            .ItemsSource(m => m.Items)
            .Key(x => x.Id)
            .SelectedItem(m => m.Selected)
            .OnActivate(item => activatedIds.Add(item.Id))
            .Template<ProbeCardView>()
            .Connect();
        listVm.Selected = listVm.Items[1];
        await DrainAsync(dispatcher);
        Require(listBoxBinding.SelectedItem?.Id == 1 && listBox.GetSelectedRow()?.GetIndex() == 1,
            "Gtk.ListBox selection did not sync with SelectedItem.");

        // 3. Gtk.FlowBox, Adw.PreferencesGroup, Adw.WrapBox
        var flowBox = Gtk.FlowBox.New();
        new BindingScope(context).BindItems(flowBox)
            .ItemsSource(items)
            .Key(x => x.Id)
            .Template<ProbeCardView>()
            .Connect();
        Require(flowBox.GetChildAtIndex(2) is not null, "Gtk.FlowBox did not mount all 3 items.");

        var prefsGroup = Adw.PreferencesGroup.New();
        var prefsBinding = new BindingScope(context).BindItems(prefsGroup)
            .ItemsSource(items)
            .Key(x => x.Id)
            .Template(static () => Adw.ActionRow.New(), static (row, item) => item.Bind(row, r => r.Title).From(i => i.Name))
            .Connect();
        Require(prefsBinding.Count == 3, "Adw.PreferencesGroup did not bind all 3 items.");

        var wrapBox = Adw.WrapBox.New();
        var wrapBinding = new BindingScope(context).BindItems(wrapBox)
            .ItemsSource(items)
            .Key(x => x.Id)
            .Template<ProbeCardView>()
            .Connect();
        Require(wrapBinding.Count == 3, "Adw.WrapBox did not bind all 3 items.");
    }

    private static async Task CheckContextActionsPagingReorderScrollAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var tracker = new ProbeTracker();
        var services = BuildServices(s => s.AddSingleton(tracker));
        await using var owner = new LifetimeScope();

        var actionLog = new List<int>();
        var asyncActionStarted = NewSignal<CancellationToken>();
        var listView = Gtk.ListView.New(null, null);
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(listView);
        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(300, 160);
        testWindow.SetChild(scroller);

        var source = new ObservableCollection<ProbeItem>
        {
            new(1, "Alpha", "G", 10),
            new(2, "Beta", "G", 20),
            new(3, "Gamma", "G", 30)
        };

        var scope = new BindingScope(new ViewContext(services, owner, dispatcher));
        var binding = scope.BindItems(listView)
            .ItemsSource(source)
            .Key(x => x.Id)
            .Action("bump", item => actionLog.Add(item.Id))
            .ActionAsync("bumpAsync", async (item, ct) =>
            {
                asyncActionStarted.TrySetResult(ct);
                await Task.Delay(50, ct);
            })
            .AllowReorder()
            .PreserveScroll()
            .Template<ProbeCardView>()
            .Connect();

        testWindow.Present();
        try
        {
            await WaitUntilAsync(dispatcher, () =>
                tracker.Views.Any(w => w.TryGetTarget(out var v) && v.BoundItem?.Id == 2));
            await DrainAsync(dispatcher);
            var view1 = tracker.Views
                .Select(w => w.TryGetTarget(out var v) ? v : null)
                .First(v => v?.BoundItem?.Id == 2)!;
            Require(view1.PosControl.GetLabel().StartsWith("2/3:", StringComparison.Ordinal),
                $"Expected live ItemContext '2/3:...', got '{view1.PosControl.GetLabel()}' (pos={view1.LiveItemContext?.Position}, updates={tracker.PermanentContextUpdates}, bound={view1.LiveItemContext?.IsBound}).");

            // Insert at index 0 -> view1's ItemContext position & count must update live to 3/4!
            source.Insert(0, new ProbeItem(0, "Zero", "G", 5));
            await DrainAsync(dispatcher);
            Require(view1.PosControl.GetLabel().StartsWith("3/4:", StringComparison.Ordinal),
                $"ItemContext did not update live after insertion: '{view1.PosControl.GetLabel()}'.");

            // Trigger per-item action directly via the button inside the item view.
            ComponentChecks.Click(view1.ActionControl);
            await DrainAsync(dispatcher);
            Require(actionLog.SequenceEqual([2]),
                $"Per-item action invoked wrong item: [{string.Join(", ", actionLog)}].");

            // Reorder programmatically via ItemsBinding.Move
            binding.Move(0, 3);
            await DrainAsync(dispatcher);
            Require(binding[3].Id == 0,
                "ItemsBinding.Move did not reorder the underlying ObservableCollection.");

            // Scroll state capture/restore
            var saved = binding.SaveScrollPosition();
            binding.RestoreScrollPosition(saved);
        }
        finally
        {
            testWindow.Close();
        }

        // High-level IncrementalLoading on BindItems
        await using var incOwner = new LifetimeScope();
        var incList = Gtk.ListView.New(null, null);
        var pageGate = NewSignal<PagedItemsPage<ProbeItem>>();
        var pageStarted = NewSignal();
        var calls = 0;

        var incBinding = new BindingScope(new ViewContext(services, incOwner, dispatcher))
            .BindItems(incList)
            .IncrementalLoading<ProbeItem>((offset, size, ct) =>
            {
                calls++;
                if (calls == 1)
                    return Task.FromResult(new PagedItemsPage<ProbeItem>(
                        Enumerable.Range(1, size).Select(i => new ProbeItem(i, $"P1-{i}", "G", i)).ToArray(),
                        HasMore: true));
                pageStarted.TrySetResult();
                return pageGate.Task;
            }, pageSize: 5, prefetchThreshold: 2)
            .Key(x => x.Id)
            .Template<ProbeCardView>()
            .Connect();

        try
        {
            await WaitUntilAsync(dispatcher, () => incBinding.Count == 5);
            Require(incBinding.Incremental is { Offset: 5, HasMore: true, CanLoadMore: true },
                "Initial incremental page did not populate 5 items.");

            var pending = incBinding.Incremental!.LoadMoreAsync();
            await pageStarted.Task.WaitAsync(Timeout);
            Require(await incBinding.Incremental.LoadMoreAsync() == OperationDisposition.Rejected,
                "IncrementalLoading allowed concurrent LoadMoreAsync calls.");

            incBinding.Incremental.Reset();
            pageGate.SetResult(new PagedItemsPage<ProbeItem>([new ProbeItem(99, "Stale", "G", 99)], false));
            Require(await pending == OperationDisposition.Cancelled && incBinding.Count == 0,
                "IncrementalLoading Reset applied a stale page.");
        }
        finally
        {
            pageGate.TrySetCanceled();
        }
    }

    private static async Task CheckScrollPreservationOnAppendAndPrependAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var tracker = new ProbeTracker();
        var services = BuildServices(s => s.AddSingleton(tracker));

        // 1. Scrolled Gtk.GridView: tail append via AppendItems and SetItems must not jump upward,
        //    prepending above viewport must preserve the anchor item, and explicit save/restore must restore exact offset.
        await using (var owner = new LifetimeScope())
        {
            var model = new CollectionModel<ProbeItem, int>(owner, static x => x.Id);
            var initial = Enumerable.Range(1, 60)
                .Select(i => new ProbeItem(i, $"Item {i:D3}", "G", i))
                .ToList();
            model.SetItems(initial);

            var gridView = Gtk.GridView.New(null, null);
            gridView.SetMinColumns(3);
            gridView.SetMaxColumns(3);
            var scroller = Gtk.ScrolledWindow.New();
            scroller.SetChild(gridView);

            var testWindow = Gtk.Window.New();
            testWindow.SetTransientFor(window);
            testWindow.SetDefaultSize(480, 240);
            testWindow.SetChild(scroller);

            var binding = new BindingScope(new ViewContext(services, owner, dispatcher))
                .BindItems(gridView)
                .ItemsSource(model)
                .Selection(ItemSelectionMode.None)
                .PreserveScroll()
                .Template<ProbeCardView>()
                .Connect();

            testWindow.Present();
            try
            {
                await WaitUntilAsync(dispatcher, () =>
                {
                    var v = scroller.GetVadjustment();
                    return v is not null && v.GetUpper() > v.GetPageSize() + 100;
                });
                await WaitFramesAsync(dispatcher, 4);

                var vadj = scroller.GetVadjustment()!;
                // Scroll down to a mid-row offset (not aligned to item boundary)
                var targetScroll = Math.Min(vadj.GetUpper() - vadj.GetPageSize() - 20, 333.0);
                vadj.SetValue(targetScroll);
                await WaitFramesAsync(dispatcher, 5);

                var beforeAppend = vadj.GetValue();
                var savedBeforeAppend = binding.SaveScrollPosition();
                Require(savedBeforeAppend.Position > 0 && savedBeforeAppend.AnchorKey is int key0 && key0 > 1,
                    $"GridView SaveScrollPosition picked stale offscreen anchor pos={savedBeforeAppend.Position}, key={savedBeforeAppend.AnchorKey} at vadj={beforeAppend:F1}.");

                // Tail append via AppendItems
                var page2 = Enumerable.Range(61, 30)
                    .Select(i => new ProbeItem(i, $"Item {i:D3}", "G", i))
                    .ToArray();
                model.AppendItems(page2);
                await WaitFramesAsync(dispatcher, 5);

                var afterAppend = vadj.GetValue();
                Require(Math.Abs(afterAppend - beforeAppend) <= 1.0,
                    $"GridView AppendItems jumped scroll position from {beforeAppend:F1} to {afterAppend:F1}.");

                // Tail append via SetItems (existing + page3)
                var all = initial.Concat(page2).Concat(
                    Enumerable.Range(91, 30).Select(i => new ProbeItem(i, $"Item {i:D3}", "G", i))).ToArray();
                var beforeSetItems = vadj.GetValue();
                model.SetItems(all);
                await WaitFramesAsync(dispatcher, 5);

                var afterSetItems = vadj.GetValue();
                Require(Math.Abs(afterSetItems - beforeSetItems) <= 1.0,
                    $"GridView SetItems tail append jumped scroll position from {beforeSetItems:F1} to {afterSetItems:F1}.");

                // Explicit SaveScrollPosition / RestoreScrollPosition restores exact offset when scrolled elsewhere
                var savedMidRow = binding.SaveScrollPosition();
                vadj.SetValue(0.0);
                await WaitFramesAsync(dispatcher, 4);
                binding.RestoreScrollPosition(savedMidRow);
                await WaitFramesAsync(dispatcher, 4);
                Require(Math.Abs(vadj.GetValue() - savedMidRow.VerticalValue) <= 1.0,
                    $"GridView RestoreScrollPosition did not restore exact offset {savedMidRow.VerticalValue:F1}, got {vadj.GetValue():F1}.");

                // Prepend 15 items (5 rows) above the viewport: anchor item must stay in view and scroll must shift down
                var beforePrepend = binding.SaveScrollPosition();
                var prepended = Enumerable.Range(-14, 15)
                    .Select(i => new ProbeItem(i, $"Pre {i:D3}", "G", i))
                    .Concat(all)
                    .ToArray();
                model.SetItems(prepended);
                await WaitFramesAsync(dispatcher, 5);

                var afterPrepend = binding.SaveScrollPosition();
                Require(afterPrepend.VerticalValue > beforePrepend.VerticalValue + 50.0,
                    $"GridView prepend did not shift scroll down to preserve anchor (before={beforePrepend.VerticalValue:F1}, after={afterPrepend.VerticalValue:F1}).");
                Require(afterPrepend.Position >= beforePrepend.Position + 12 &&
                    afterPrepend.Position <= beforePrepend.Position + 18,
                    $"GridView prepend did not keep anchor near top (beforePos={beforePrepend.Position}, afterPos={afterPrepend.Position}).");
            }
            finally
            {
                testWindow.Close();
            }
        }

        // 2. Scrolled Gtk.ListView: tail append via AppendItems and SetItems + prepend above viewport
        await using (var owner = new LifetimeScope())
        {
            var model = new CollectionModel<ProbeItem, int>(owner, static x => x.Id);
            var initial = Enumerable.Range(1, 50)
                .Select(i => new ProbeItem(i, $"Row {i:D3}", "G", i))
                .ToList();
            model.SetItems(initial);

            var listView = Gtk.ListView.New(null, null);
            var scroller = Gtk.ScrolledWindow.New();
            scroller.SetChild(listView);

            var testWindow = Gtk.Window.New();
            testWindow.SetTransientFor(window);
            testWindow.SetDefaultSize(360, 220);
            testWindow.SetChild(scroller);

            var binding = new BindingScope(new ViewContext(services, owner, dispatcher))
                .BindItems(listView)
                .ItemsSource(model)
                .Selection(ItemSelectionMode.None)
                .PreserveScroll()
                .Template<ProbeCardView>()
                .Connect();

            testWindow.Present();
            try
            {
                await WaitUntilAsync(dispatcher, () =>
                {
                    var v = scroller.GetVadjustment();
                    return v is not null && v.GetUpper() > v.GetPageSize() + 100;
                });
                await WaitFramesAsync(dispatcher, 4);

                var vadj = scroller.GetVadjustment()!;
                var targetScroll = Math.Min(vadj.GetUpper() - vadj.GetPageSize() - 20, 417.0);
                vadj.SetValue(targetScroll);
                await WaitFramesAsync(dispatcher, 5);

                var beforeAppend = vadj.GetValue();
                var savedBeforeAppend = binding.SaveScrollPosition();
                Require(savedBeforeAppend.Position > 0 && savedBeforeAppend.AnchorKey is int key0 && key0 > 1,
                    $"ListView SaveScrollPosition picked stale offscreen anchor pos={savedBeforeAppend.Position}, key={savedBeforeAppend.AnchorKey}.");

                // Tail append via AppendItems
                var page2 = Enumerable.Range(51, 25)
                    .Select(i => new ProbeItem(i, $"Row {i:D3}", "G", i))
                    .ToArray();
                model.AppendItems(page2);
                await WaitFramesAsync(dispatcher, 5);

                var afterAppend = vadj.GetValue();
                Require(Math.Abs(afterAppend - beforeAppend) <= 1.0,
                    $"ListView AppendItems jumped scroll position from {beforeAppend:F1} to {afterAppend:F1}.");

                // Tail append via SetItems
                var all = initial.Concat(page2).Concat(
                    Enumerable.Range(76, 25).Select(i => new ProbeItem(i, $"Row {i:D3}", "G", i))).ToArray();
                var beforeSetItems = vadj.GetValue();
                model.SetItems(all);
                await WaitFramesAsync(dispatcher, 5);

                var afterSetItems = vadj.GetValue();
                Require(Math.Abs(afterSetItems - beforeSetItems) <= 1.0,
                    $"ListView SetItems tail append jumped scroll position from {beforeSetItems:F1} to {afterSetItems:F1}.");

                // Prepend 10 items above the viewport
                var beforePrepend = binding.SaveScrollPosition();
                var prepended = Enumerable.Range(-9, 10)
                    .Select(i => new ProbeItem(i, $"Pre {i:D3}", "G", i))
                    .Concat(all)
                    .ToArray();
                model.SetItems(prepended);
                await WaitFramesAsync(dispatcher, 5);

                var afterPrepend = binding.SaveScrollPosition();
                Require(afterPrepend.VerticalValue > beforePrepend.VerticalValue + 50.0,
                    $"ListView prepend did not shift scroll down to preserve anchor (before={beforePrepend.VerticalValue:F1}, after={afterPrepend.VerticalValue:F1}).");
                Require(afterPrepend.Position >= beforePrepend.Position + 9 &&
                    afterPrepend.Position <= beforePrepend.Position + 11,
                    $"ListView prepend did not keep anchor near top (beforePos={beforePrepend.Position}, afterPos={afterPrepend.Position}).");
            }
            finally
            {
                testWindow.Close();
            }
        }

        // 3. Scrolled Gtk.ColumnView: tail append must not jump upward, prepend must preserve anchor
        await using (var owner = new LifetimeScope())
        {
            var source = new ObservableCollection<ProbeItem>(
                Enumerable.Range(1, 50).Select(i => new ProbeItem(i, $"Row {i:D3}", "G", i)));

            var columnView = Gtk.ColumnView.New(null);
            var scroller = Gtk.ScrolledWindow.New();
            scroller.SetChild(columnView);

            var testWindow = Gtk.Window.New();
            testWindow.SetTransientFor(window);
            testWindow.SetDefaultSize(360, 220);
            testWindow.SetChild(scroller);

            var binding = new BindingScope(new ViewContext(services, owner, dispatcher))
                .BindItems(columnView)
                .ItemsSource(source)
                .Key(static x => x.Id)
                .Selection(ItemSelectionMode.None)
                .PreserveScroll()
                .TextColumn("Name", static i => i.Name)
                .Connect();

            testWindow.Present();
            try
            {
                await WaitUntilAsync(dispatcher, () =>
                {
                    var v = scroller.GetVadjustment();
                    return v is not null && v.GetUpper() > v.GetPageSize() + 100;
                });
                await WaitFramesAsync(dispatcher, 4);

                var vadj = scroller.GetVadjustment()!;
                var targetScroll = Math.Min(vadj.GetUpper() - vadj.GetPageSize() - 20, 317.0);
                vadj.SetValue(targetScroll);
                await WaitFramesAsync(dispatcher, 5);

                var beforeAppend = vadj.GetValue();
                var savedBeforeAppend = binding.SaveScrollPosition();
                Require(savedBeforeAppend.Position > 0 && savedBeforeAppend.AnchorKey is int key0 && key0 > 1,
                    $"ColumnView SaveScrollPosition picked stale offscreen anchor pos={savedBeforeAppend.Position}, key={savedBeforeAppend.AnchorKey}.");

                for (var i = 51; i <= 75; i++)
                    source.Add(new ProbeItem(i, $"Row {i:D3}", "G", i));
                await WaitFramesAsync(dispatcher, 5);

                var afterAppend = vadj.GetValue();
                Require(Math.Abs(afterAppend - beforeAppend) <= 1.0,
                    $"ColumnView tail append jumped scroll position from {beforeAppend:F1} to {afterAppend:F1}.");

                var beforePrepend = binding.SaveScrollPosition();
                for (var i = 0; i < 10; i++)
                    source.Insert(0, new ProbeItem(-i, $"Pre {-i:D3}", "G", -i));
                await WaitFramesAsync(dispatcher, 5);

                var afterPrepend = binding.SaveScrollPosition();
                Require(afterPrepend.VerticalValue > beforePrepend.VerticalValue + 50.0,
                    $"ColumnView prepend did not shift scroll down to preserve anchor (before={beforePrepend.VerticalValue:F1}, after={afterPrepend.VerticalValue:F1}).");
            }
            finally
            {
                testWindow.Close();
            }
        }
    }

    private static async Task CheckDragHandleAndFilteredReorderAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var tracker = new QueueRowTracker();
        var services = BuildServices(s => s.AddSingleton(tracker));
        await using var owner = new LifetimeScope();

        var removedIds = new List<int>();
        var feedbackLog = new List<ReorderDropTargetInfo>();
        var source = new ObservableCollection<ProbeItem>
        {
            new(1, "Track 1", "A", 10),
            new(2, "Hidden 2", "H", 5),
            new(3, "Track 3", "B", 20),
            new(4, "Hidden 4", "H", 5),
            new(5, "Track 5", "C", 30)
        };

        var listView = Gtk.ListView.New(null, null);
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(listView);
        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(380, 220);
        testWindow.SetChild(scroller);

        var binding = new BindingScope(new ViewContext(services, owner, dispatcher))
            .BindItems(listView)
            .ItemsSource(source)
            .Key(x => x.Id)
            .Filter(x => x.Score >= 10) // Visible: [Track 1 (src 0), Track 3 (src 2), Track 5 (src 4)]
            .Action("remove", item => removedIds.Add(item.Id))
            .AllowReorder(new ReorderOptions
            {
                DraggingCssClass = "queue-dragging",
                DropBeforeCssClass = "queue-drop-before",
                DropAfterCssClass = "queue-drop-after",
                OnDropFeedbackChanged = info => feedbackLog.Add(info)
            })
            .Template<QueueRowView>()
            .Connect();

        testWindow.Present();
        try
        {
            await WaitUntilAsync(dispatcher, () => tracker.Views.Any(v => v.BoundItem?.Id == 3));
            await DrainAsync(dispatcher);

            var row3 = tracker.Views.First(v => v.BoundItem?.Id == 3);
            // Verify Gtk.DragSource is attached ONLY to the explicit drag handle, NOT the root row widget!
            Require(HasController<Gtk.DragSource>(row3.DragHandleControl),
                "Explicit drag handle did not receive a Gtk.DragSource controller.");
            Require(!HasController<Gtk.DragSource>(row3.RootControl),
                "Root row widget unexpectedly received a Gtk.DragSource despite explicit SetDragHandle.");
            Require(HasController<Gtk.DropTarget>(row3.RootControl),
                "Root row widget did not receive a Gtk.DropTarget controller.");

            // Verify row button & editable entry continue functioning without drag interference
            ComponentChecks.Click(row3.RemoveControl);
            await DrainAsync(dispatcher);
            Require(removedIds.SequenceEqual([3]),
                "Row action button failed to fire when drag-handle reordering was enabled.");
            row3.NoteControl.SetText("edited");
            Require(row3.NoteControl.GetText() == "edited",
                "Editable Gtk.Entry inside reorderable row could not be edited.");

            // Filtered before/after reorder must translate display indices to accurate source indices!
            // Source: [1(0), 2(1), 3(2), 4(3), 5(4)], Visible: [1, 3, 5]
            Require(binding.CanReorderCurrently, "Filtered-only collection should permit reordering under DisabledWhenSorted.");

            // Drag visible[0] (Track 1, src 0) AFTER visible[1] (Track 3, src 2) -> expected visible: [3, 1, 5]
            Require(binding.ReorderByDisplayPosition(0, 1, ReorderDropPlacement.After),
                "Filtered ReorderByDisplayPosition(0 -> After 1) returned false.");
            await DrainAsync(dispatcher);
            Require(binding[0].Id == 3 && binding[1].Id == 1 && binding[2].Id == 5,
                $"After moving Track 1 after Track 3, expected visible [3, 1, 5], got [{binding[0].Id}, {binding[1].Id}, {binding[2].Id}].");

            // Drag visible[2] (Track 5) BEFORE visible[0] (Track 3) -> expected visible: [5, 3, 1]
            Require(binding.ReorderByDisplayPosition(2, 0, ReorderDropPlacement.Before),
                "Filtered ReorderByDisplayPosition(2 -> Before 0) returned false.");
            await DrainAsync(dispatcher);
            Require(binding[0].Id == 5 && binding[1].Id == 3 && binding[2].Id == 1,
                $"After moving Track 5 before Track 3, expected visible [5, 3, 1], got [{binding[0].Id}, {binding[1].Id}, {binding[2].Id}].");

            // No-op: dragging Track 5 before Track 3 when it is already immediately before Track 3
            Require(!binding.ReorderByDisplayPosition(0, 1, ReorderDropPlacement.Before),
                "Moving an item immediately before its current successor should be a no-op.");

            // End-to-end GTK4 DragSource -> ContentProvider -> DropTarget format match & drop check (GIRAL-016):
            // Visible is currently [5, 3, 1]. Drag Track 1 (visible[2]) before Track 5 (visible[0]).
            var row1 = tracker.Views.First(v => v.BoundItem?.Id == 1);
            var row5 = tracker.Views.First(v => v.BoundItem?.Id == 5);
            var dragSource = FindController<Gtk.DragSource>(row1.DragHandleControl)
                ?? throw new InvalidOperationException("Track 1 drag handle missing Gtk.DragSource.");
            var dropTarget = FindController<Gtk.DropTarget>(row5.RootControl)
                ?? throw new InvalidOperationException("Track 5 root missing Gtk.DropTarget.");

            var providerPtr = EmitDragPrepare(dragSource.Handle.DangerousGetHandle(), "prepare", 0.0, 0.0);
            Require(providerPtr != nint.Zero,
                "Gtk.DragSource.prepare returned null ContentProvider.");
            using var provider = (Gdk.ContentProvider)GObject.Internal.InstanceWrapper.WrapHandle<Gdk.ContentProvider>(providerPtr, ownedRef: true);
            using var providerFormats = provider.RefFormats();
            var targetFormats = dropTarget.GetFormats()
                ?? throw new InvalidOperationException("Gtk.DropTarget.GetFormats() returned null.");
            Require(providerFormats.Match(targetFormats),
                $"DragSource ContentProvider formats ({providerFormats}) did not match DropTarget formats ({targetFormats}).");

            var rowGType = GObject.Functions.TypeFromName("GiralCollectionRow");
            using var dropValue = new GObject.Value(rowGType);
            Require(ContentProviderGetValue(provider.Handle.DangerousGetHandle(), dropValue.Handle.DangerousGetHandle(), out _) != 0,
                "ContentProvider.GetValue failed for DropTarget's expected GType.");
            var dropped = EmitDrop(dropTarget.Handle.DangerousGetHandle(), "drop", dropValue.Handle.DangerousGetHandle(), 0.0, 0.0);
            Require(dropped != 0,
                "Gtk.DropTarget.drop returned false for a valid reorder drag.");
            await DrainAsync(dispatcher);
            Require(binding[0].Id == 1 && binding[1].Id == 5 && binding[2].Id == 3,
                $"After GTK4 DropTarget.drop of Track 1 before Track 5, expected visible [1, 5, 3], got [{binding[0].Id}, {binding[1].Id}, {binding[2].Id}].");

            // Recycled item cleanup: simulate stale CSS class on a row, remove item to trigger EndBind, verify cleared
            var rootWidget = row3.RootControl;
            rootWidget.AddCssClass("queue-drop-before");
            rootWidget.AddCssClass("queue-dragging");
            source.Clear();
            await DrainAsync(dispatcher);
            Require(!rootWidget.HasCssClass("queue-drop-before") && !rootWidget.HasCssClass("queue-dragging"),
                "Unbinding/recycling a reorderable row did not clear drag/drop CSS classes.");
        }
        finally
        {
            testWindow.Close();
        }

        // Sorted collection disables drag-and-drop under default DisabledWhenSorted policy
        var sortedList = Gtk.ListView.New(null, null);
        var sortedBinding = new BindingScope(new ViewContext(services, owner, dispatcher))
            .BindItems(sortedList)
            .ItemsSource(new ObservableCollection<ProbeItem> { new(1, "B", "G", 2), new(2, "A", "G", 1) })
            .Key(x => x.Id)
            .Sort((a, b) => string.CompareOrdinal(a.Name, b.Name))
            .AllowReorder()
            .Template<QueueRowView>()
            .Connect();
        Require(!sortedBinding.CanReorderCurrently,
            "Sorted collection should disable drag-and-drop under default DisabledWhenSorted policy.");
        Require(!sortedBinding.ReorderByDisplayPosition(0, 1, ReorderDropPlacement.After),
            "Sorted collection unexpectedly permitted ReorderByDisplayPosition.");
    }

    private static bool HasController<TController>(Gtk.Widget widget) where TController : Gtk.EventController =>
        FindController<TController>(widget) is not null;

    private static TController? FindController<TController>(Gtk.Widget widget) where TController : Gtk.EventController
    {
        using var controllers = widget.ObserveControllers();
        var n = controllers.GetNItems();
        for (uint i = 0; i < n; i++)
        {
            if (controllers.GetObject(i) is TController controller)
                return controller;
        }
        return null;
    }

    private static nint EmitDragPrepare(nint dragSource, string signalName, double x, double y)
    {
        nint provider = nint.Zero;
        SignalEmitPrepare(dragSource, signalName, x, y, ref provider);
        return provider;
    }

    private static int EmitDrop(nint dropTarget, string signalName, nint valuePtr, double x, double y)
    {
        int accepted = 0;
        SignalEmitDrop(dropTarget, signalName, valuePtr, x, y, ref accepted);
        return accepted;
    }

    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_signal_emit_by_name", CharSet = CharSet.Ansi)]
    private static extern void SignalEmitPrepare(nint instance, string detailedSignal, double x, double y, ref nint result);

    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_signal_emit_by_name", CharSet = CharSet.Ansi)]
    private static extern void SignalEmitDrop(nint instance, string detailedSignal, nint value, double x, double y, ref int result);

    [DllImport("libgtk-4.so.1", EntryPoint = "gdk_content_provider_get_value")]
    private static extern int ContentProviderGetValue(nint provider, nint value, out nint error);

    private static async Task CheckDeclarativeTemplateFactoryAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var services = BuildServices(s => s.AddSingleton<RecordDetailLoader>());
        await using var owner = new LifetimeScope();

        var catalog = new GalleryCollectionModel();
        var host = new DeclarativeListHost(catalog);
        host.AttachContext(new ViewContext(services, owner, dispatcher));
        var root = host.CreateWidget();

        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(360, 200);
        testWindow.SetChild(root);
        testWindow.Present();

        try
        {
            await WaitUntilAsync(dispatcher, () => host.Binding is { Count: 2400 } &&
                host.ListControl.GetFactory() is IItemTemplateFactory<GalleryRecord>);
            await WaitFramesAsync(dispatcher, 3);
        }
        finally
        {
            testWindow.Close();
        }
    }

    private static async Task CheckMediaBrowserViewAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var services = BuildServices(s => s.AddSingleton<MediaPreviewService>());
        await using var owner = new LifetimeScope();

        var vm = new MediaBrowserViewModel();
        var view = new MediaBrowserView(vm);
        view.AttachContext(new ViewContext(services, owner, dispatcher));
        var root = view.CreateWidget();

        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(680, 420);
        testWindow.SetChild(root);
        testWindow.Present();

        try
        {
            // Initial page of 60 items loads via IncrementalLoading
            await WaitUntilAsync(dispatcher, () => view.MediaBinding is { Count: 60 });

            // Populate full 3,000-item catalog
            vm.PopulateFullCatalog();
            await DrainAsync(dispatcher);
            Require(view.MediaBinding!.Count == 3000,
                $"Expected 3,000 items in MediaBrowserView, got {view.MediaBinding.Count}.");

            // Filter by category and query
            vm.SelectedCategory = "Video";
            await DrainAsync(dispatcher);
            Require(view.MediaBinding.Count == 750,
                $"Expected 750 Video items in MediaBrowserView, got {view.MediaBinding.Count}.");

            vm.SearchQuery = "0004";
            await DrainAsync(dispatcher);
            Require(view.MediaBinding.Count == 1,
                $"Expected 1 Video matching '0004', got {view.MediaBinding.Count}.");

            // Select the filtered item and verify non-virtualized tag chips update
            view.MediaBinding.MultiSelection!.SelectAll();
            await DrainAsync(dispatcher);
            Require(vm.SelectedItems.Count == 1 &&
                view.SelectionSummaryControl.GetLabel().Contains("Asset 0004", StringComparison.Ordinal),
                "MediaBrowserView multi-selection summary did not update.");
            Require(view.TagsWrapControl.GetFirstChild() is not null,
                "MediaBrowserView Adw.WrapBox tag chips did not render.");
        }
        finally
        {
            testWindow.Close();
        }
    }

    private static IServiceProvider BuildServices(Action<ServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForceFullGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static async Task WaitFramesAsync(IUiDispatcher dispatcher, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await Task.Delay(15);
            await DrainAsync(dispatcher);
        }
    }

    private static async Task WaitUntilAsync(IUiDispatcher dispatcher, Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for collection condition.");
            await Task.Delay(15);
            await DrainAsync(dispatcher);
        }
    }

    private static Task DrainAsync(IUiDispatcher dispatcher) =>
        dispatcher.InvokeAsync(static () => { });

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

    internal sealed class ProbeCollectionVm : INotifyPropertyChanged
    {
        private IReadOnlyList<ProbeItem> items = [];
        private ProbeItem? selected;

        public ObservableCollection<ProbeItem> MultiSelected { get; } = [];

        public event PropertyChangedEventHandler? PropertyChanged;

        public IReadOnlyList<ProbeItem> Items
        {
            get => items;
            set { items = value; OnPropertyChanged(); }
        }

        public ProbeItem? Selected
        {
            get => selected;
            set { selected = value; OnPropertyChanged(); }
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
