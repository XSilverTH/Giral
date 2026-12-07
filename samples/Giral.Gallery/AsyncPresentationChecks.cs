using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Giral;

internal static class AsyncPresentationChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        await CheckRecycledVideoCardAndTextureOwnershipAsync(window, dispatcher);
        await CheckModelReplacementAndDeactivationAsync(dispatcher);
        await CheckDebouncedSearchSuggestionsAsync(dispatcher);
        await CheckAsyncPathValidationAsync(dispatcher);
        await CheckExclusivePaginationAndPoliciesAsync(dispatcher);
        await CheckThrottledPlaybackAndOsdDelayAsync(window, dispatcher);
        await CheckErrorAndShutdownGatingAsync(dispatcher);
    }

    private static async Task CheckRecycledVideoCardAndTextureOwnershipAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        // 1. Recycled Gtk.ListView item template with non-cooperative reordered thumbnail loads and Owned textures.
        await using var owner = new LifetimeScope();
        var model = new CollectionModel<VideoCardItem, int>(owner, static item => item.Id);
        var source = new ObservableCollection<VideoCardItem>
        {
            new(1, "First Video", 220, 40, 40)
        };
        model.Observe(source);

        var gate1 = NewSignal<Gdk.MemoryTexture>();
        var gate2 = NewSignal<Gdk.MemoryTexture>();
        var gate3 = NewSignal<Gdk.MemoryTexture>();
        var started1 = NewSignal<CancellationToken>();
        var started2 = NewSignal<CancellationToken>();
        var started3 = NewSignal<CancellationToken>();
        var unbound1 = NewSignal();
        var unbound2 = NewSignal();
        var widgets = new List<Gtk.Box>();
        var labels = new List<Gtk.Label>();
        var pictures = new List<Gtk.Picture>();
        var step = 0;

        var template = new ItemTemplate<VideoCardItem, Gtk.Box>(
            static () =>
            {
                var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
                row.Append(Gtk.Picture.New());
                row.Append(Gtk.Label.New(""));
                return row;
            },
            (row, item) =>
            {
                var picture = (Gtk.Picture)row.GetFirstChild()!;
                var label = (Gtk.Label)picture.GetNextSibling()!;
                widgets.Add(row);
                pictures.Add(picture);
                labels.Add(label);
                var currentStep = Interlocked.Increment(ref step);
                item.Bind(label, l => l.Label_).From(v => v.Title);
                item.Bind(picture, p => p.Paintable)
                    .FromAsync(ct =>
                    {
                        if (currentStep == 1)
                        {
                            ct.Register(() => unbound1.TrySetResult());
                            started1.TrySetResult(ct);
                            // Deliberately ignore CancellationToken!
                            return new ValueTask<Gdk.MemoryTexture?>(gate1.Task!);
                        }
                        if (currentStep == 2)
                        {
                            ct.Register(() => unbound2.TrySetResult());
                            started2.TrySetResult(ct);
                            return new ValueTask<Gdk.MemoryTexture?>(gate2.Task!);
                        }
                        started3.TrySetResult(ct);
                        return new ValueTask<Gdk.MemoryTexture?>(gate3.Task!);
                    })
                    .PendingValue(null)
                    .Owned();
            });

        using var selection = new ItemSelection<VideoCardItem>(model.Store, owner);
        var listView = Gtk.ListView.New(selection.Native, ItemFactories.Create(owner, dispatcher, template));
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(listView);
        var testWindow = Gtk.Window.New();
        testWindow.SetTransientFor(window);
        testWindow.SetDefaultSize(240, 120);
        testWindow.SetChild(scroller);
        testWindow.Present();

        var tex1 = AsyncShowcaseView.CreateSolidTexture(220, 40, 40);
        var tex2 = AsyncShowcaseView.CreateSolidTexture(40, 120, 220);
        var tex3 = AsyncShowcaseView.CreateSolidTexture(40, 200, 80);

        try
        {
            var token1 = await started1.Task.WaitAsync(Timeout);
            Require(!token1.IsCancellationRequested, "Initial video card token was cancelled prematurely.");
            Require(labels[0].GetLabel() == "First Video", "Initial recycled card title did not bind synchronously.");

            // Rebind the same slot/widget in place while item 1 is still pending.
            source[0] = new VideoCardItem(1, "First Video (Reloaded)", 40, 120, 220);
            var token2 = await started2.Task.WaitAsync(Timeout);
            Require(ReferenceEquals(widgets[0], widgets[1]),
                "Replacing with matching key did not reuse the same row widget.");
            Require(token1.IsCancellationRequested, "Rebinding recycled card did not cancel old thumbnail operation.");
            Require(!token2.IsCancellationRequested, "Replacement thumbnail token was unexpectedly cancelled.");
            Require(labels[1].GetLabel() == "First Video (Reloaded)", "Recycled card title did not update.");

            // Now replace with a different key and ensure the unbound item cancels as well.
            source[0] = new VideoCardItem(2, "Second Video", 40, 200, 80);
            var token3 = await started3.Task.WaitAsync(Timeout);
            await unbound2.Task.WaitAsync(Timeout);
            Require(token2.IsCancellationRequested, "Unbinding replaced card did not cancel its pending thumbnail operation.");
            Require(!token3.IsCancellationRequested, "New card thumbnail token was unexpectedly cancelled.");
            Require(labels[^1].GetLabel() == "Second Video", "New card title did not bind synchronously.");

            // Complete newest load first, then deliberately reordered non-cooperative stale loads.
            gate3.TrySetResult(tex3);
            await DrainAsync(dispatcher);
            var activePicture = pictures[^1];
            Require(ReferenceEquals(activePicture.GetPaintable(), tex3),
                "Current card did not display the newest thumbnail.");

            gate1.TrySetResult(tex1);
            gate2.TrySetResult(tex2);
            await DrainAsync(dispatcher);
            await Task.Delay(20);
            await DrainAsync(dispatcher);

            Require(ReferenceEquals(activePicture.GetPaintable(), tex3),
                "Late non-cooperative results from superseded items overwrote current thumbnail.");
            Require(tex1.Handle.IsClosed || tex1.Handle.IsInvalid,
                "First superseded owned Gdk.MemoryTexture was not disposed.");
            Require(tex2.Handle.IsClosed || tex2.Handle.IsInvalid,
                "Second superseded owned Gdk.MemoryTexture was not disposed.");
            Require(!tex3.Handle.IsClosed && !tex3.Handle.IsInvalid,
                "Currently displayed owned Gdk.MemoryTexture was disposed prematurely.");
        }
        finally
        {
            gate1.TrySetCanceled();
            gate2.TrySetCanceled();
            gate3.TrySetCanceled();
            testWindow.Close();
            model.Dispose();
            await owner.DisposeAsync().AsTask().WaitAsync(Timeout);
        }

        // Retiring owner must dispose the remaining owned texture delivered to the card.
        Require(tex2.Handle.IsClosed || tex2.Handle.IsInvalid,
            "Owned Gdk.MemoryTexture was not disposed when the owning scope retired.");

        // 2. Explicit Owned vs Shared ownership policies on FromAsync bindings.
        var ownedScope = new LifetimeScope();
        var ownedPic = Gtk.Picture.New();
        var ownedVm = new UrlModel("u1");
        var ownedGates = new Dictionary<string, TaskCompletionSource<Gdk.MemoryTexture>>
        {
            ["u1"] = NewSignal<Gdk.MemoryTexture>(),
            ["u2"] = NewSignal<Gdk.MemoryTexture>(),
            ["u3"] = NewSignal<Gdk.MemoryTexture>()
        };
        var ownedStarted = new Dictionary<string, TaskCompletionSource<CancellationToken>>
        {
            ["u1"] = NewSignal<CancellationToken>(),
            ["u2"] = NewSignal<CancellationToken>(),
            ["u3"] = NewSignal<CancellationToken>()
        };

        var ownedBindingScope = new BindingScope(ownedScope, dispatcher).For(ownedVm);
        ownedBindingScope.Bind(ownedPic, p => p.Paintable)
            .FromAsync(vm => vm.Url, (url, ct) =>
            {
                ownedStarted[url].TrySetResult(ct);
                return new ValueTask<Gdk.MemoryTexture?>(ownedGates[url].Task!);
            })
            .PendingValue(null)
            .Owned();
        ownedBindingScope.Commit();

        var oTex1 = AsyncShowcaseView.CreateSolidTexture(10, 20, 30);
        var oTex2 = AsyncShowcaseView.CreateSolidTexture(40, 50, 60);
        var oTex3 = AsyncShowcaseView.CreateSolidTexture(70, 80, 90);

        try
        {
            await ownedStarted["u1"].Task.WaitAsync(Timeout);
            ownedVm.Url = "u2";
            await ownedStarted["u2"].Task.WaitAsync(Timeout);

            ownedGates["u2"].SetResult(oTex2);
            await DrainAsync(dispatcher);
            Require(ReferenceEquals(ownedPic.GetPaintable(), oTex2), "Owned binding did not present oTex2.");

            ownedGates["u1"].SetResult(oTex1);
            await DrainAsync(dispatcher);
            Require(ReferenceEquals(ownedPic.GetPaintable(), oTex2), "Late oTex1 overwrote oTex2.");
            Require(oTex1.Handle.IsClosed || oTex1.Handle.IsInvalid, "Rejected/superseded oTex1 was not disposed.");

            ownedVm.Url = "u3";
            await ownedStarted["u3"].Task.WaitAsync(Timeout);
            ownedGates["u3"].SetResult(oTex3);
            await DrainAsync(dispatcher);
            Require(ReferenceEquals(ownedPic.GetPaintable(), oTex3), "Owned binding did not replace oTex2 with oTex3.");
            Require(oTex2.Handle.IsClosed || oTex2.Handle.IsInvalid, "Replaced owned texture oTex2 was not disposed.");
            Require(!oTex3.Handle.IsClosed && !oTex3.Handle.IsInvalid, "Active owned texture oTex3 was disposed prematurely.");

            await ownedScope.DisposeAsync().AsTask().WaitAsync(Timeout);
            Require(oTex3.Handle.IsClosed || oTex3.Handle.IsInvalid, "Retiring owned binding did not dispose oTex3.");
        }
        finally
        {
            foreach (var gate in ownedGates.Values)
                gate.TrySetCanceled();
        }

        // Shared policy must NEVER dispose shared/cached wrappers when superseded or retired.
        var sharedTex1 = AsyncShowcaseView.CreateSolidTexture(1, 2, 3);
        var sharedTex2 = AsyncShowcaseView.CreateSolidTexture(4, 5, 6);
        try
        {
            await using var sharedScope = new LifetimeScope();
            var sharedPic = Gtk.Picture.New();
            var sharedVm = new UrlModel("s1");
            var sGate1 = NewSignal<Gdk.MemoryTexture>();
            var sGate2 = NewSignal<Gdk.MemoryTexture>();
            var sStarted1 = NewSignal();
            var sStarted2 = NewSignal();

            var sBindings = new BindingScope(sharedScope, dispatcher).For(sharedVm);
            sBindings.Bind(sharedPic, p => p.Paintable)
                .FromAsync(vm => vm.Url, (url, _) =>
                {
                    if (url == "s1") { sStarted1.TrySetResult(); return new ValueTask<Gdk.MemoryTexture?>(sGate1.Task!); }
                    sStarted2.TrySetResult();
                    return new ValueTask<Gdk.MemoryTexture?>(sGate2.Task!);
                })
                .Shared();
            sBindings.Commit();

            await sStarted1.Task.WaitAsync(Timeout);
            sharedVm.Url = "s2";
            await sStarted2.Task.WaitAsync(Timeout);

            sGate2.SetResult(sharedTex2);
            await DrainAsync(dispatcher);
            sGate1.SetResult(sharedTex1);
            await DrainAsync(dispatcher);

            Require(ReferenceEquals(sharedPic.GetPaintable(), sharedTex2), "Shared binding did not show sharedTex2.");
            await sharedScope.DisposeAsync().AsTask().WaitAsync(Timeout);

            Require(!sharedTex1.Handle.IsClosed && !sharedTex1.Handle.IsInvalid,
                "Shared texture sharedTex1 was indiscriminately disposed when superseded.");
            Require(!sharedTex2.Handle.IsClosed && !sharedTex2.Handle.IsInvalid,
                "Shared texture sharedTex2 was indiscriminately disposed on binding retirement.");
        }
        finally
        {
            sharedTex1.Dispose();
            sharedTex2.Dispose();
        }
    }

    private static async Task CheckModelReplacementAndDeactivationAsync(IUiDispatcher dispatcher)
    {
        await using var owner = new LifetimeScope();
        var gate1 = NewSignal<string>();
        var gate2 = NewSignal<string>();
        var started1 = NewSignal<CancellationToken>();
        var started2 = NewSignal<CancellationToken>();

        await using var card = new TestAsyncCardView(new UrlModel("first"), (url, ct) =>
        {
            if (url == "first")
            {
                started1.TrySetResult(ct);
                return gate1.Task; // deliberately non-cooperative Task<string>
            }
            started2.TrySetResult(ct);
            return gate2.Task;
        });

        try
        {
            card.AttachContext(new ViewContext(EmptyServices.Instance, owner, dispatcher));
            card.CreateWidget();
            var token1 = await started1.Task.WaitAsync(Timeout);

            // Replace ViewModel before first completes (non-cooperative old load is still pending).
            var replaceCleanup = card.ReplaceViewModelAsync(new UrlModel("second"));
            var token2 = await started2.Task.WaitAsync(Timeout);
            Require(token1.IsCancellationRequested, "ReplaceViewModelAsync did not cancel previous BindingLifetime operation.");

            gate2.SetResult("Second Result");
            await DrainAsync(dispatcher);
            Require(card.StatusLabel.GetLabel() == "Second Result", "Replacement model async binding did not publish.");

            gate1.SetResult("Stale First Result");
            await replaceCleanup.AsTask().WaitAsync(Timeout);
            await DrainAsync(dispatcher);
            Require(card.StatusLabel.GetLabel() == "Second Result", "Stale result from replaced model updated view.");

            // Test ActivationLifetime + OnActivated / OnDeactivated + ActivationAsync.
            card.Activate();
            Require(card.ActivatedCount == 1 && card.DeactivatedCount == 0, "Activate did not invoke OnActivated.");
            var activationToken = card.LastActivationToken;
            Require(!activationToken.IsCancellationRequested, "Active ActivationAsync token was cancelled.");

            await card.DeactivateAsync().AsTask().WaitAsync(Timeout);
            Require(card.DeactivatedCount == 1 && activationToken.IsCancellationRequested,
                "DeactivateAsync did not invoke OnDeactivated and cancel ActivationAsync work.");

            card.Activate();
            Require(card.ActivatedCount == 2 && !card.LastActivationToken.IsCancellationRequested,
                "Reactivating view did not start a fresh activation scope.");
        }
        finally
        {
            gate1.TrySetCanceled();
            gate2.TrySetCanceled();
        }
    }

    private static async Task CheckDebouncedSearchSuggestionsAsync(IUiDispatcher dispatcher)
    {
        var errors = new List<ErrorReport>();
        await using var lifetime = new LifetimeScope(errors.Add);
        var entry = Gtk.SearchEntry.New();
        var label = Gtk.Label.New("");
        var errorLabel = Gtk.Label.New("");
        var spinner = Gtk.Spinner.New();

        var executedQueries = new List<string>();
        var loadingHistory = new List<bool>();
        var gateAbc = NewSignal<string>();
        var gateAbcd = NewSignal<string>();
        var startedAbc = NewSignal<CancellationToken>();
        var startedAbcd = NewSignal();

        var scope = new BindingScope(lifetime, dispatcher);
        scope.Bind(label, l => l.Label_)
            .FromAsync(entry, e => e.Text_, (query, ct) =>
            {
                var q = query ?? string.Empty;
                executedQueries.Add(q);
                if (q == "cached")
                    return ValueTask.FromResult("Cached hit");
                if (q == "boom")
                    throw new InvalidOperationException("Search failed");
                if (q == "abc")
                {
                    startedAbc.TrySetResult(ct);
                    return new ValueTask<string>(gateAbc.Task);
                }
                if (q == "abcd")
                {
                    startedAbcd.TrySetResult();
                    return new ValueTask<string>(gateAbcd.Task);
                }
                return ValueTask.FromResult($"Results:{q}");
            })
            .Debounce(TimeSpan.FromMilliseconds(35))
            .PendingValue("Loading...")
            .Fallback("Search error fallback")
            .LoadingTo(spinner, s => s.Spinning)
            .OnLoadingChanged(loadingHistory.Add)
            .ErrorTo(errorLabel, l => l.Label_)
            .ErrorStyle(entry);
        scope.Commit();

        try
        {
            // Initial empty query runs immediately (debounceInitial = false).
            await DrainAsync(dispatcher);
            Require(label.GetLabel() == "Results:", $"Expected initial search result, got '{label.GetLabel()}'.");
            Require(loadingHistory.Count == 0, "Synchronous completion unexpectedly toggled loading state.");

            // Rapid burst within debounce window: only "abc" executes.
            entry.SetText("a");
            entry.SetText("ab");
            entry.SetText("abc");
            var abcToken = await startedAbc.Task.WaitAsync(Timeout);
            Require(executedQueries.SequenceEqual(["", "abc"]),
                $"Debounce did not coalesce rapid search input: [{string.Join(", ", executedQueries)}].");
            Require(spinner.GetSpinning() && label.GetLabel() == "Loading...",
                "Pending async search did not activate spinner and PendingValue.");

            // User types "abcd" while "abc" is in-flight: "abc" cancels on the UI dispatch turn even during debounce!
            entry.SetText("abcd");
            await DrainAsync(dispatcher);
            Require(abcToken.IsCancellationRequested, "New search input did not cancel in-flight search during debounce.");
            gateAbc.SetResult("Stale abc");
            await DrainAsync(dispatcher);
            Require(label.GetLabel() != "Stale abc", "Stale in-flight result published during debounce window.");

            await startedAbcd.Task.WaitAsync(Timeout);
            gateAbcd.SetResult("Results:abcd");
            await DrainAsync(dispatcher);
            Require(label.GetLabel() == "Results:abcd" && !spinner.GetSpinning(),
                "Latest debounced search result did not publish and clear spinner.");

            // Error state presentation + recovery without leaking unhandled errors.
            entry.SetText("boom");
            await WaitUntilAsync(dispatcher, () => label.GetLabel() == "Search error fallback");
            Require(errorLabel.GetLabel() == "Search failed" && entry.HasCssClass("error"),
                "Async binding error state did not update ErrorTo and ErrorStyle.");
            Require(errors.Count == 0, "Handled async binding error unexpectedly reported to LifetimeScope.");

            entry.SetText("cached");
            await WaitUntilAsync(dispatcher, () => label.GetLabel() == "Cached hit");
            Require(errorLabel.GetLabel() == string.Empty && !entry.HasCssClass("error"),
                "Successful async result did not clear error state.");
        }
        finally
        {
            gateAbc.TrySetCanceled();
            gateAbcd.TrySetCanceled();
        }
    }

    private static async Task CheckAsyncPathValidationAsync(IUiDispatcher dispatcher)
    {
        var errors = new List<ErrorReport>();
        await using var lifetime = new LifetimeScope(errors.Add);
        var model = new PathSettingsModel("/initial");
        var entry = Gtk.Entry.New();
        var status = Gtk.Label.New("");
        var spinner = Gtk.Spinner.New();

        var gateOne = NewSignal<string?>();
        var startedOne = NewSignal<CancellationToken>();
        var gateTwo = NewSignal<string?>();
        var startedTwo = NewSignal();
        var asyncCheckCount = 0;

        var scope = new BindingScope(lifetime, dispatcher).For(model);
        scope.Bind(entry, e => e.Text_)
            .From(vm => vm.Path)
            .TwoWay()
            .Validate(p => !string.IsNullOrWhiteSpace(p), "Path is required")
            .ValidateAsync((path, ct) =>
            {
                asyncCheckCount++;
                if (path == "/initial")
                    return ValueTask.FromResult<string?>(null);
                if (path == "/slow-one")
                {
                    startedOne.TrySetResult(ct);
                    return new ValueTask<string?>(gateOne.Task);
                }
                if (path == "/bad-path")
                {
                    startedTwo.TrySetResult();
                    return new ValueTask<string?>(gateTwo.Task);
                }
                return ValueTask.FromResult<string?>(path.StartsWith('/') ? null : "Must start with '/'");
            })
            .ValidatingTo(spinner, s => s.Spinning)
            .ValidationStyle(entry)
            .ValidationTo(status, l => l.Label_, err => err ?? "Valid");
        scope.Commit();

        try
        {
            Require(entry.GetText() == "/initial" && status.GetLabel() == "Valid" && !spinner.GetSpinning(),
                "Initial synchronous ValidateAsync did not settle cleanly.");

            // 1. Sync validation failure short-circuits async validation.
            var beforeSyncFail = asyncCheckCount;
            entry.SetText("   ");
            await DrainAsync(dispatcher);
            Require(asyncCheckCount == beforeSyncFail && status.GetLabel() == "Path is required" && entry.HasCssClass("error"),
                "Sync validation failure did not short-circuit async validation.");
            Require(model.Path == "/initial", "Sync validation failure mutated model.");

            // 2. Slow non-cooperative validation superseded by newer edit.
            entry.SetText("/slow-one");
            var slowToken = await startedOne.Task.WaitAsync(Timeout);
            Require(spinner.GetSpinning() && model.Path == "/initial",
                "Pending async validation did not show validating indicator or mutated model prematurely.");

            entry.SetText("/bad-path");
            await startedTwo.Task.WaitAsync(Timeout);
            Require(slowToken.IsCancellationRequested, "Newer edit did not cancel previous async validation.");

            // Complete slow-one with valid (null) AFTER bad-path superseded it: must NOT commit "/slow-one"!
            gateOne.SetResult(null);
            await DrainAsync(dispatcher);
            Require(model.Path == "/initial", "Stale non-cooperative validation committed superseded value to model.");

            // Complete bad-path with validation error.
            gateTwo.SetResult("Directory does not exist");
            await DrainAsync(dispatcher);
            Require(model.Path == "/initial" && status.GetLabel() == "Directory does not exist" && !spinner.GetSpinning() && entry.HasCssClass("error"),
                "Failed async validation did not reject write and present error.");

            // 3. Valid edit commits to model and clears error.
            entry.SetText("/valid-dir");
            await DrainAsync(dispatcher);
            Require(model.Path == "/valid-dir" && status.GetLabel() == "Valid" && !entry.HasCssClass("error"),
                "Passing async validation did not commit to model and clear error.");
            Require(errors.Count == 0, "Handled validation errors leaked to LifetimeScope.");
        }
        finally
        {
            gateOne.TrySetCanceled();
            gateTwo.TrySetCanceled();
        }
    }

    private static async Task CheckExclusivePaginationAndPoliciesAsync(IUiDispatcher dispatcher)
    {
        await using var lifetime = new LifetimeScope();
        var asyncScope = new AsyncScope(lifetime, dispatcher);

        // 1. PagedItems observable state + Exclusive + error retry + Reset during non-cooperative fetch.
        var model = new CollectionModel<VideoCardItem, int>(lifetime, static x => x.Id);
        var failNext = true;
        var pageGate = NewSignal<PagedItemsPage<VideoCardItem>>();
        var pageStarted = NewSignal();
        var pager = new PagedItems<VideoCardItem, int>(lifetime, dispatcher, model, async (offset, size, _) =>
        {
            if (failNext)
            {
                await Task.Yield();
                throw new InvalidOperationException("Page fetch error");
            }
            if (offset == 0)
            {
                pageStarted.TrySetResult();
                return await pageGate.Task;
            }
            return new PagedItemsPage<VideoCardItem>([new(2, "Page 2", 1, 2, 3)], false);
        }, pageSize: 1);

        try
        {
            var caughtPageError = false;
            try { await pager.LoadMoreAsync(); }
            catch (InvalidOperationException) { caughtPageError = true; }
            Require(caughtPageError && !pager.IsLoading && pager.HasError && pager.CanLoadMore,
                "Failed page did not preserve exception, clear IsLoading, expose HasError, or allow retry.");

            failNext = false;
            var firstAttempt = pager.LoadMoreAsync();
            await pageStarted.Task.WaitAsync(Timeout);
            Require(pager.IsLoading && !pager.CanLoadMore, "In-flight page did not update IsLoading/CanLoadMore.");
            Require(await pager.LoadMoreAsync() == OperationDisposition.Rejected,
                "Exclusive PagedItems allowed simultaneous next-page request.");

            pager.Reset();
            Require(!pager.IsLoading && pager.CanLoadMore, "Reset did not immediately release PagedItems state.");
            pageGate.SetResult(new PagedItemsPage<VideoCardItem>([new(99, "Stale", 0, 0, 0)], true));
            Require(await firstAttempt == OperationDisposition.Cancelled && model.Count == 0,
                "Stale page completed after Reset.");
        }
        finally
        {
            pageGate.TrySetCanceled();
        }

        // 2. Non-generic ScopedOperation & ScopedOperation<TResult> INotifyPropertyChanged + Trigger.
        var counter = 0;
        var seqGate1 = NewSignal();
        var seqGate2 = NewSignal();
        var seqOrder = new List<int>();
        var seqOp = asyncScope.Sequential(async ct =>
        {
            var id = ++counter;
            seqOrder.Add(id);
            if (id == 1) await seqGate1.Task.WaitAsync(ct);
            else await seqGate2.Task.WaitAsync(ct);
        });

        var runningChanges = new List<bool>();
        seqOp.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ScopedOperation.IsRunning))
                runningChanges.Add(seqOp.IsRunning);
        };

        try
        {
            seqOp.Trigger();
            seqOp.Trigger();
            Require(seqOp.IsRunning && seqOp.ActiveCount == 2 && seqOrder.SequenceEqual([1]),
                "Sequential operation did not queue second trigger.");
            seqGate1.SetResult();
            await WaitUntilAsync(dispatcher, () => seqOrder.SequenceEqual([1, 2]) && seqOp.IsRunning);
            seqGate2.SetResult();
            await WaitUntilAsync(dispatcher, () => !seqOp.IsRunning);
            Require(seqOp.IsSucceeded && runningChanges.SequenceEqual([true, false]),
                "Sequential operation did not transition IsRunning/IsSucceeded cleanly.");
        }
        finally
        {
            seqGate1.TrySetCanceled();
            seqGate2.TrySetCanceled();
        }
    }

    private static async Task CheckThrottledPlaybackAndOsdDelayAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        await using var lifetime = new LifetimeScope();
        var asyncScope = new AsyncScope(lifetime, dispatcher);

        // 1. Throttled high-frequency playback binding from background thread.
        var playback = new TelemetryModel();
        var progressBar = Gtk.ProgressBar.New();
        var bindingScope = new BindingScope(lifetime, dispatcher).For(playback);
        bindingScope.Bind(progressBar, p => p.Fraction)
            .From(vm => vm.Progress)
            .Throttle(TimeSpan.FromMilliseconds(25));
        bindingScope.Commit();

        await Task.Run(() =>
        {
            for (var i = 1; i <= 50; i++)
                playback.Progress = i / 50.0;
        });
        await WaitUntilAsync(dispatcher, () => Math.Abs(progressBar.GetFraction() - 1.0) < 0.001);

        // 2. OSD resettable delay.
        var osdFired = 0;
        var firedSignal = NewSignal();
        var osdDelay = asyncScope.CreateDelay(TimeSpan.FromMilliseconds(50), () =>
        {
            osdFired++;
            firedSignal.TrySetResult();
        });
        Require(!osdDelay.IsPending, "CreateDelay started before Restart().");

        osdDelay.Restart();
        Require(osdDelay.IsPending, "Restart() did not arm ScopedDelay.");
        await Task.Delay(25);
        osdDelay.Restart(); // reset countdown!
        await Task.Delay(30);
        Require(osdFired == 0, "Restart() did not reset the OSD delay.");
        await firedSignal.Task.WaitAsync(Timeout);
        Require(osdFired == 1 && !osdDelay.IsPending, "OSD delay did not fire after reset quiet interval.");

        osdDelay.Restart();
        osdDelay.Cancel();
        await Task.Delay(70);
        Require(osdFired == 1, "Cancelled OSD delay fired anyway.");

        // 3. DelayAsync & RepeatAsync & Frames on realized widget.
        await asyncScope.DelayAsync(TimeSpan.FromMilliseconds(5)).WaitAsync(Timeout);

        var repeatTicks = 0;
        var repeatDone = NewSignal();
        using (asyncScope.RepeatAsync(TimeSpan.FromMilliseconds(5), async ct =>
        {
            await Task.Delay(5, ct);
            if (++repeatTicks >= 2)
            {
                repeatDone.TrySetResult();
                return false;
            }
            return true;
        }))
        {
            await repeatDone.Task.WaitAsync(Timeout);
        }
        Require(repeatTicks == 2, "RepeatAsync did not run expected iterations.");

        var frameSignal = NewSignal();
        var frameWidget = Gtk.Label.New("frames");
        var frameWindow = Gtk.Window.New();
        frameWindow.SetTransientFor(window);
        frameWindow.SetChild(frameWidget);
        frameWindow.Present();
        try
        {
            using (asyncScope.Frames(frameWidget, _ =>
            {
                frameSignal.TrySetResult();
                return false;
            }))
            {
                await frameSignal.Task.WaitAsync(Timeout);
            }
        }
        finally
        {
            frameWindow.Close();
        }
    }

    private static async Task CheckErrorAndShutdownGatingAsync(IUiDispatcher dispatcher)
    {
        var reports = new List<ErrorReport>();
        var scope = new LifetimeScope(reports.Add);
        var asyncScope = new AsyncScope(scope, dispatcher);

        // Unhandled FromAsync failure without fallback or ErrorTo must report once.
        var model = new UrlModel("fail");
        var label = Gtk.Label.New("");
        var bindings = new BindingScope(scope, dispatcher).For(model);
        bindings.Bind(label, l => l.Label_)
            .FromAsync(vm => vm.Url, async (_, _) =>
            {
                await Task.Yield();
                return await Task.FromException<string>(new InvalidOperationException("unhandled-async-binding"));
            });
        bindings.Commit();

        await WaitUntilAsync(dispatcher, () => reports.Count == 1);
        Require(reports[0].Subsystem == ErrorSubsystem.Binding &&
                reports[0].Exception.Message == "unhandled-async-binding",
            "Unhandled FromAsync error was not reported to LifetimeScope.");

        // Queued AsyncScope.Post must not run after Retire().
        var postRan = false;
        asyncScope.Post(() => postRan = true);
        scope.Retire();
        await DrainAsync(dispatcher);
        Require(!postRan, "AsyncScope.Post executed after its LifetimeScope retired.");
        await scope.DisposeAsync().AsTask().WaitAsync(Timeout);
    }

    private static async Task WaitUntilAsync(IUiDispatcher dispatcher, Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for async presentation condition.");
            await Task.Delay(10);
            await DrainAsync(dispatcher);
        }
    }

    private static Task DrainAsync(IUiDispatcher dispatcher) =>
        dispatcher.InvokeAsync(static () => { });

    private static TaskCompletionSource<T> NewSignal<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    internal sealed class UrlModel(string url) : INotifyPropertyChanged
    {
        private string url = url;
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Url
        {
            get => url;
            set
            {
                if (url == value) return;
                url = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Url)));
            }
        }
    }

    internal sealed class PathSettingsModel(string path) : INotifyPropertyChanged
    {
        private string path = path;
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Path
        {
            get => path;
            set
            {
                if (path == value) return;
                path = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Path)));
            }
        }
    }

    internal sealed class TestAsyncCardView : View<Gtk.Box, UrlModel>
    {
        private readonly Func<string, CancellationToken, Task<string>> loader;

        public TestAsyncCardView(UrlModel initial, Func<string, CancellationToken, Task<string>> loader)
            : base(initial)
        {
            this.loader = loader;
            StatusLabel = Gtk.Label.New("");
        }

        public Gtk.Label StatusLabel { get; }
        public int ActivatedCount { get; private set; }
        public int DeactivatedCount { get; private set; }
        public CancellationToken LastActivationToken { get; private set; }

        protected override ViewBlueprint Blueprint =>
            new(typeof(ChildPanel).Assembly, "/giral/Giral.Gallery/ChildPanel.ui", "child_panel");

        protected override void BindBlueprint(Gtk.Builder builder) { }
        protected override void ClearBlueprint() { }

        protected override void OnViewModelBound()
        {
            Bind(StatusLabel, l => l.Label_)
                .FromAsync(vm => vm.Url, (url, ct) => loader(url, ct));
        }

        protected override void OnActivated()
        {
            ActivatedCount++;
            LastActivationToken = ActivationAsync.Lifetime.CancellationToken;
        }

        protected override void OnDeactivated()
        {
            DeactivatedCount++;
        }
    }

    private sealed class EmptyServices : IServiceProvider
    {
        internal static EmptyServices Instance { get; } = new();
        public object? GetService(Type serviceType) => null;
    }
}
