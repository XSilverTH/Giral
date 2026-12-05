using Giral;

internal static class SmokeChecks
{
    internal static void Start(RunningApplication app, Gtk.Window window, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        if (window is not Adw.ApplicationWindow adwaitaWindow || window.Title != "Giral Gallery" ||
            adwaitaWindow.GetContent() is not Adw.ToolbarView toolbar ||
            toolbar.GetContent() is not Gtk.Box box ||
            box.GetFirstChild() is not Gtk.Button button ||
            box.GetLastChild() is not Gtk.Label label ||
            label.GetLabel() != "Giral Gallery · Blueprint view ready")
        {
            Fail(app, new InvalidOperationException("The Gallery Blueprint did not initialize its native widgets."));
            return;
        }

        _ = RunGuardedAsync(app, window, dispatcher, button, label);
    }

    private static async Task RunGuardedAsync(RunningApplication app, Gtk.Window window, IUiDispatcher dispatcher, Gtk.Button button, Gtk.Label label)
    {
        try
        {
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
                // InvokeAsync from the GTK thread must queue, not run inline. Cancel while
                // the queued operation is still pending, before yielding to the loop.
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

            await LifetimeChecks.RunAsync();

            Console.WriteLine("smoke: ui-dispatch");
            window.Close();
        }
        catch (Exception ex)
        {
            Fail(app, ex);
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
