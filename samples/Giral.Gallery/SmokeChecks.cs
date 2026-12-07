using Giral;

internal static class SmokeChecks
{
    internal static void Start(RunningApplication app, Gtk.Window window, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        if (window is not Adw.ApplicationWindow adwaitaWindow || window.Title != "Giral Gallery" ||
            adwaitaWindow.GetContent() is not Adw.ToolbarView toolbar ||
            toolbar.GetContent() is not Adw.ToastOverlay overlay || overlay.GetChild() is not Gtk.Box box ||
            box.GetFirstChild() is not Gtk.Button button ||
            button.GetNextSibling() is not Gtk.Entry entry ||
            entry.GetNextSibling() is not Gtk.Label summary ||
            box.GetLastChild() is not Gtk.Label label ||
            label.GetLabel() != "Giral Gallery · Blueprint view ready")
        {
            Fail(app, new InvalidOperationException("The Gallery Blueprint did not initialize its native widgets."));
            return;
        }

        _ = RunGuardedAsync(app, window, dispatcher, button, entry, summary, label);
    }

    private static RunningApplication? pendingQuitWhileRetiringApp;

    internal static void StartQuitWhileRetiring(RunningApplication app)
    {
        app.Dispatcher.VerifyAccess();
        pendingQuitWhileRetiringApp = app;
        app.OpenWindow();
    }

    internal static RunningApplication? ConsumeQuitWhileRetiringApp()
    {
        var app = pendingQuitWhileRetiringApp;
        pendingQuitWhileRetiringApp = null;
        return app;
    }

    private static async Task RunGuardedAsync(
        RunningApplication app,
        Gtk.Window window,
        IUiDispatcher dispatcher,
        Gtk.Button button,
        Gtk.Entry entry,
        Gtk.Label summary,
        Gtk.Label label)
    {
        try
        {
            await BindingChecks.RunAsync(dispatcher);
            entry.SetText("Smoke query");
            if (summary.GetLabel() != "Query: Smoke query")
                throw new InvalidOperationException("Gtk.Entry changes did not update the Gallery model summary.");
            await dispatcher.InvokeAsync(dispatcher.VerifyAccess);
            if (summary.GetNextSibling() is not Gtk.Label presentation ||
                presentation.GetLabel() != "Formatted: Smoke query")
                throw new InvalidOperationException("The managed binding did not observe the native edit.");
            if (presentation.GetNextSibling() is not Gtk.Button replace)
                throw new InvalidOperationException("The Gallery form has no replacement control.");
            await WaitForLabelAsync(summary, "Query: Replacement", replace.Activate);
            if (entry.GetText() != "Replacement" || presentation.GetLabel() != "Formatted: Replacement")
                throw new InvalidOperationException("Replacing the model did not refresh both bindings.");
            entry.SetText("After replacement");
            await dispatcher.InvokeAsync(dispatcher.VerifyAccess);
            if (summary.GetLabel() != "Query: After replacement" || presentation.GetLabel() != "Formatted: After replacement")
                throw new InvalidOperationException("The replaced model no longer receives native edits.");
            if (replace.GetNextSibling() is not Gtk.Label asyncPreview ||
                asyncPreview.GetNextSibling() is not Gtk.Button previewButton ||
                previewButton.GetNextSibling() is not Gtk.Box limitBox ||
                limitBox.GetFirstChild() is not Gtk.Entry limitEntry ||
                limitEntry.GetNextSibling() is not Gtk.Label limitValidation)
                throw new InvalidOperationException("The Gallery async preview or limit controls are missing.");
            if (limitEntry.GetText() != "50" || limitValidation.GetLabel() != "Limit: 50")
                throw new InvalidOperationException($"Replacing the model did not refresh the managed two-way limit binding: text='{limitEntry.GetText()}', validation='{limitValidation.GetLabel()}'.");
            limitEntry.SetText("bad");
            await dispatcher.InvokeAsync(dispatcher.VerifyAccess);
            if (limitEntry.GetText() != "bad" || limitValidation.GetLabel() == "Limit: 50")
                throw new InvalidOperationException("The Gallery limit binding did not preserve invalid conversion input or report an error.");
            limitEntry.SetText("0");
            await dispatcher.InvokeAsync(dispatcher.VerifyAccess);
            if (limitValidation.GetLabel() != "Limit must be positive")
                throw new InvalidOperationException($"The Gallery limit binding did not report validation failure: '{limitValidation.GetLabel()}'.");
            limitEntry.SetText("250");
            await dispatcher.InvokeAsync(dispatcher.VerifyAccess);
            if (limitEntry.GetText() != "100" || limitValidation.GetLabel() != "Limit: 100")
                throw new InvalidOperationException($"The Gallery limit binding did not reconcile clamped model normalization: text='{limitEntry.GetText()}', validation='{limitValidation.GetLabel()}'.");
            await WaitForLabelAsync(asyncPreview, "Preview: After replacement");

            var deferred = false;
            var returned = false;
            dispatcher.Post(() =>
            {
                if (!returned)
                    throw new InvalidOperationException("Posted UI work ran inline.");
                dispatcher.VerifyAccess();
                deferred = true;
            });
            returned = true;
            await dispatcher.InvokeAsync(() => dispatcher.VerifyAccess());
            if (!deferred)
                throw new InvalidOperationException("Posted UI work was not deferred to the UI thread.");

            var workerAccess = await Task.Run(async () =>
            {
                var onUi = false;
                await dispatcher.InvokeAsync(() => onUi = dispatcher.CheckAccess());
                return onUi;
            });
            if (!workerAccess)
                throw new InvalidOperationException("Worker dispatch did not run on the UI thread.");

            using (var cancellation = new CancellationTokenSource())
            {
                var consumed = false;
                var dispatch = dispatcher.InvokeAsync(() => consumed = true, cancellation.Token);
                if (dispatch.IsCompleted)
                    throw new InvalidOperationException("UI-thread dispatch was not queued.");

                cancellation.Cancel();
                try
                {
                    await dispatch;
                    throw new InvalidOperationException("Canceled dispatch unexpectedly completed.");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    if (consumed)
                        throw new InvalidOperationException("Canceled dispatch was consumed.");
                }
            }
            var expected = new InvalidOperationException("dispatch-error-propagation");
            try
            {
                await dispatcher.InvokeAsync(() => throw expected);
                throw new InvalidOperationException("Dispatch callback error was not propagated.");
            }
            catch (InvalidOperationException ex) when (ReferenceEquals(ex, expected))
            {
            }

            var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var afterSeen = false;
            GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> changed = (_, _) =>
            {
                switch (label.GetLabel())
                {
                    case "Increment 1 handled":
                        afterSeen = true;
                        break;
                    case "Increment 1 complete" when afterSeen:
                        handled.TrySetResult();
                        break;
                }
            };
            GObject.Object.NotifySignal.Connect(label, changed, detail: "label");
            try
            {
                if (!button.Activate())
                    throw new InvalidOperationException("GTK refused to activate the Gallery button.");
                await handled.Task.WaitAsync(TimeSpan.FromSeconds(2));
                if (button.GetTooltipText() != "Increment 1 complete")
                    throw new InvalidOperationException("The detailed label notification did not update the button.");
            }
            finally
            {
                GObject.Object.NotifySignal.Disconnect(label, changed);
            }

            await WaitForLabelAsync(label, "Action preview: After replacement", previewButton.Activate);

            await LifetimeChecks.RunAsync(dispatcher);
            await OperationChecks.RunAsync(dispatcher);
            await AsyncPresentationChecks.RunAsync(window, dispatcher);
            await ActionChecks.RunAsync(window, dispatcher);
            await CollectionChecks.RunAsync(window, dispatcher);
            ComponentChecks.Run(label, dispatcher);
            await CompositionChecks.RunAsync(dispatcher);
            await NavigationChecks.RunAsync(dispatcher);
            await CheckGalleryNavigationAsync(label);
            await FeatureChecks.RunAsync(dispatcher);
            await DesktopChecks.RunAsync(window, dispatcher);
            await ErrorChecks.RunAsync(window, dispatcher);
            CheckGalleryLocalization(button, previewButton);

            Console.WriteLine("smoke: ui-dispatch");
            window.Close();
        }
        catch (Exception ex)
        {
            Fail(app, ex);
        }
    }

    private static async Task CheckGalleryNavigationAsync(Gtk.Label status)
    {
        if (status.GetPrevSibling()?.GetPrevSibling() is not Gtk.Box controls ||
            controls.GetFirstChild() is not Gtk.Button details ||
            details.GetNextSibling() is not Gtk.Button back ||
            back.GetNextSibling() is not Gtk.Stack stack)
            throw new InvalidOperationException("Gallery navigation controls are missing.");

        var overview = stack.GetVisibleChild();
        if (overview is not Gtk.Box { } overviewSlot || overviewSlot.GetFirstChild() is not Gtk.Label)
            throw new InvalidOperationException("The Gallery did not present the overview route.");

        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> visible = (_, _) => changed.TrySetResult();
        GObject.Object.NotifySignal.Connect(stack, visible, detail: "visible-child");
        try
        {
            if (!details.Activate())
                throw new InvalidOperationException("GTK refused to open Gallery details.");
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (stack.GetVisibleChild() is not Gtk.Box slot || slot.GetFirstChild() is not Gtk.Box panel ||
                panel.GetFirstChild() is not Gtk.Label heading || heading.GetLabel() != "Details")
                throw new InvalidOperationException("The Details control did not select its Blueprint route.");

            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!back.Activate())
                throw new InvalidOperationException("GTK refused to activate Gallery back navigation.");
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (!ReferenceEquals(stack.GetVisibleChild(), overview))
                throw new InvalidOperationException("The Back control did not restore the original route.");

            // Verify DetailPanel's own tracked async button handler can navigate back without deadlocking.
            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!details.Activate())
                throw new InvalidOperationException("GTK refused to reopen Gallery details.");
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (stack.GetVisibleChild() is not Gtk.Box reopenedSlot || reopenedSlot.GetFirstChild() is not Gtk.Box reopenedPanel ||
                reopenedPanel.GetLastChild() is not Gtk.Button detailBack)
                throw new InvalidOperationException("The Details panel Done button is missing.");

            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!detailBack.Activate())
                throw new InvalidOperationException("GTK refused to activate the Details Done button.");
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (!ReferenceEquals(stack.GetVisibleChild(), overview))
                throw new InvalidOperationException("The Details Done button did not navigate back cleanly.");
        }
        finally { GObject.Object.NotifySignal.Disconnect(stack, visible); }
    }

    private static async Task WaitForLabelAsync(Gtk.Label label, string expected, Func<bool>? start = null)
    {
        if (start is null && label.GetLabel() == expected)
            return;

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> notify = (sender, _) =>
        {
            if (((Gtk.Label)sender).GetLabel() == expected)
                ready.TrySetResult();
        };
        GObject.Object.NotifySignal.Connect(label, notify, detail: "label");
        try
        {
            if (start is not null && !start())
                throw new InvalidOperationException("GTK refused to activate the Gallery control.");
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            GObject.Object.NotifySignal.Disconnect(label, notify);
        }
    }

    private static void CheckGalleryLocalization(Gtk.Button incrementButton, Gtk.Button previewButton)
    {
        if (incrementButton.GetLabel() != "Increment" ||
            previewButton.GetLabel() != "Preview" ||
            Strings.Gallery.Window.Title != "Giral Gallery" ||
            Strings.Gallery.Status.ActionPreview("Test") != "Action preview: Test" ||
            Strings.Gallery.Status.Incremented(1) != "Incremented 1 time" ||
            Strings.Gallery.Status.Incremented(2) != "Incremented 2 times" ||
            Strings.Contexts.Gallery.Button.Gallery.Action.Preview != "Preview")
        {
            throw new InvalidOperationException("Gallery semantic-key localization check failed.");
        }
    }

    private static void Fail(RunningApplication app, Exception exception)
    {
        Console.Error.WriteLine(exception);
        app.RequestStop();
    }
}

internal sealed class GalleryScope(IUiDispatcher dispatcher) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        await Task.Yield();
        dispatcher.VerifyAccess();
        Console.WriteLine("smoke: async-disposed");
    }
}

internal sealed class RetiringQuitPanel : IManagedView
{
    private readonly Gtk.Box root = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
    private LifetimeScope? lifetime;

    public bool IsRetired => lifetime?.IsRetired == true;
    public bool ResourceDisposed { get; private set; }

    public Gtk.Widget CreateRoot() => root;
    public void Activate() { }
    public ValueTask DeactivateAsync() => ValueTask.CompletedTask;

    public void AttachContext(ViewContext context)
    {
        lifetime = context.Lifetime;
        lifetime.OnRelease(() =>
        {
            ResourceDisposed = true;
            Console.WriteLine("retiring: resource released");
        });
        lifetime.Run(async token =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = token.Register(() => gate.TrySetResult());
            await gate.Task;
            await Task.Delay(120, CancellationToken.None);
            if (ResourceDisposed)
                throw new InvalidOperationException("Owned resource was released before retiring async cleanup finished.");
            Console.WriteLine("retiring: resource used");
        });
    }

    public ValueTask DisposeAsync() => lifetime is null ? ValueTask.CompletedTask : lifetime.DisposeAsync();
}
