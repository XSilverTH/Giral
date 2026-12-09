using Giral;
using Giral.Adwaita;
using Microsoft.Extensions.DependencyInjection;

internal static class DesktopChecks
{
    internal static async Task RunAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(dispatcher);

        var overlay = FindWidget<Adw.ToastOverlay>(window)
            ?? throw new InvalidOperationException("The isolated desktop check window has no Adw.ToastOverlay.");
        var services = EmptyServices.Instance;
        await using var lifetime = new LifetimeScope();
        var context = new ViewContext(services, lifetime, dispatcher);

        await CheckTypedDialogAsync(window, context, dispatcher);
        await CheckManagedAdwaitaDialogsAsync(window, dispatcher);
        await CheckWindowStateStoreAsync(context);
        await CheckToastLifetimeAsync(overlay, context);
        await CheckAppearanceLifetimeAsync(context);
        await CheckCancelledNativeOperationsAsync(window, context);
        Require(GLib.Functions.GetApplicationName() == "Giral Gallery",
            "Primary application startup did not set native display metadata.");
        if (Environment.GetEnvironmentVariable("GDK_BACKEND") == "broadway")
            await CheckClipboardAsync(window, context);
    }

    private static async Task CheckTypedDialogAsync(Gtk.Window window, ViewContext context, IUiDispatcher dispatcher)
    {
        var dialogs = new AdwaitaDialogs(window, context);
        var response = new DialogResponse<int>("accept", "Accept", 47, Adw.ResponseAppearance.Suggested);
        var pending = dialogs.ShowAsync("Desktop integration check", "Select the native response button.", [response]);
        dispatcher.VerifyAccess();
        if (window is not Adw.ApplicationWindow { } shell ||
            shell.GetVisibleDialog() is not Adw.AlertDialog dialog ||
            FindWidget<Gtk.Button>(dialog, static button => button.GetLabel() == "Accept") is not { } accept)
            throw new InvalidOperationException("The Adwaita alert dialog did not expose its native response button.");
        ComponentChecks.Click(accept);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Require(result.HasResponse && result.Value == 47, "The native Adwaita response did not preserve its typed value.");

        var closed = dialogs.ShowAsync("Close without a result", null, [response]);
        (shell.GetVisibleDialog() ?? throw new InvalidOperationException("The second dialog was not presented.")).Close();
        Require(!(await closed.WaitAsync(TimeSpan.FromSeconds(2))).HasResponse,
            "Dismissing a dialog did not produce an empty result.");

        using var cancellation = new CancellationTokenSource();
        var cancelled = dialogs.ShowAsync("Cancelable dialog", null, [response], cancellation.Token);
        await Task.Run(cancellation.Cancel);
        try
        {
            await cancelled.WaitAsync(TimeSpan.FromSeconds(2));
            throw new InvalidOperationException("Canceling an open modal did not cancel its result.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private static async Task CheckManagedAdwaitaDialogsAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var timeout = TimeSpan.FromSeconds(5);
        await using var parentLifetime = new LifetimeScope();
        await using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .BuildServiceProvider();
        var context = new ViewContext(services, parentLifetime, dispatcher);

        // 1. Blueprint-backed Adw.PreferencesDialog with IFeatureScope, activation, programmatic close & async cleanup
        var prefHandle = window.PresentDialog<GalleryPreferencesDialog>(context);
        await dispatcher.InvokeAsync(static () => { });
        Require(prefHandle.View.ActivatedCount == 1 && !prefHandle.IsClosed && !prefHandle.View.FeatureDependency.Disposed,
            "Managed PreferencesDialog did not activate or initialize its IFeatureScope.");
        Require(prefHandle.Close(), "Managed PreferencesDialog.Close() did not succeed.");
        await prefHandle.Closed.WaitAsync(timeout);
        for (var i = 0; i < 20 && !prefHandle.View.FeatureDependency.Disposed; i++)
        {
            await Task.Delay(10);
            await dispatcher.InvokeAsync(static () => { });
        }
        Require(prefHandle.IsClosed && prefHandle.View.DeactivatedCount == 1 && prefHandle.View.FeatureDependency.Disposed,
            "Managed PreferencesDialog did not deactivate and dispose its IFeatureScope after close.");

        // 2. Parameterized Blueprint-backed Adw.Dialog returning typed result + close veto (CanClose = false)
        ExportOptionsDialog? activeExport = null;
        var exportTask = window.ShowDialogAsync<ExportOptionsDialog, ExportRequest, ExportSelection>(
            context,
            new ExportRequest("mkv", "Select container format"),
            configure: d => activeExport = d);
        await dispatcher.InvokeAsync(static () => { });
        Require(activeExport is not null && activeExport.FormatEntryControl.GetText() == "mkv",
            "Parameterized ExportOptionsDialog did not receive contextual ExportRequest.");

        // Native close veto: CanClose = false prevents close & clears tentative result
        activeExport!.Root.SetCanClose(false);
        ComponentChecks.Click(activeExport.ConfirmButtonControl);
        await dispatcher.InvokeAsync(static () => { });
        Require(!exportTask.IsCompleted && activeExport.CloseAttemptCount == 1 && !activeExport.ResourceReleased,
            "CanClose = false did not veto dialog close or prematurely released resources.");

        // Now allow close and confirm via Blueprint action button
        activeExport.Root.SetCanClose(true);
        activeExport.FormatEntryControl.SetText("webm");
        ComponentChecks.Click(activeExport.ConfirmButtonControl);
        var exportResult = await exportTask.WaitAsync(timeout);
        Require(exportResult.HasResponse && exportResult.Value?.Format == "webm",
            $"ExportOptionsDialog did not return typed result 'webm' (hasResponse={exportResult.HasResponse}, value='{exportResult.Value?.Format}').");
        for (var i = 0; i < 20 && !activeExport.FeatureDependency.Disposed; i++)
        {
            await Task.Delay(10);
            await dispatcher.InvokeAsync(static () => { });
        }
        Require(activeExport.ResourceReleased && activeExport.FeatureDependency.Disposed,
            "ExportOptionsDialog did not release view and feature scope after completion.");

        // 3. Self-closing dialog command with in-flight draining work (no deadlock, no premature release!)
        ExportOptionsDialog? drainingDialog = null;
        var drainTask = window.ShowDialogAsync<ExportOptionsDialog, ExportRequest, ExportSelection>(
            context,
            new ExportRequest("flac", "Drain test"),
            configure: d => drainingDialog = d);
        await dispatcher.InvokeAsync(static () => { });
        drainingDialog!.StartTrackedWorkAndSelfClose("opus");
        var drainResult = await drainTask.WaitAsync(timeout);
        Require(drainResult.HasResponse && drainResult.Value?.Format == "opus",
            "Self-closing dialog command did not complete with typed result.");
        await dispatcher.InvokeAsync(static () => { });
        Require(!drainingDialog.ResourceReleased && !drainingDialog.FeatureDependency.Disposed,
            "Dialog resources were released prematurely while dialog-owned work was still draining!");
        drainingDialog.AllowDrainToFinish.TrySetResult(true);
        await drainingDialog.DrainCompleted.Task.WaitAsync(timeout);
        for (var i = 0; i < 20 && !drainingDialog.FeatureDependency.Disposed; i++)
        {
            await Task.Delay(10);
            await dispatcher.InvokeAsync(static () => { });
        }
        Require(drainingDialog.ResourceStillAliveDuringDrain && drainingDialog.ResourceReleased && drainingDialog.FeatureDependency.Disposed,
            "Dialog drain did not preserve resources during work or release them afterward.");

        // 4. Native dismissal (without result) & CancellationToken cancellation
        ExportOptionsDialog? dismissedDialog = null;
        var dismissedTask = window.ShowDialogAsync<ExportOptionsDialog, ExportRequest, ExportSelection>(
            context,
            new ExportRequest("mp4", "Dismiss test"),
            configure: d => dismissedDialog = d);
        await dispatcher.InvokeAsync(static () => { });
        dismissedDialog!.Root.Close();
        var dismissedResult = await dismissedTask.WaitAsync(timeout);
        Require(!dismissedResult.HasResponse, "Native dismissal should return HasResponse = false.");

        using var cts = new CancellationTokenSource();
        var cancelTask = window.ShowDialogAsync<ExportOptionsDialog, ExportRequest, ExportSelection>(
            context,
            new ExportRequest("mp4", "Cancel test"),
            cancellationToken: cts.Token);
        await dispatcher.InvokeAsync(static () => { });
        await Task.Run(cts.Cancel);
        var canceled = false;
        try { await cancelTask.WaitAsync(timeout); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { canceled = true; }
        Require(canceled, "Canceling ShowDialogAsync did not cancel the dialog task.");

        // 5. Parent lifetime retirement force-closes open dialog cleanly & awaits drain
        var childParent = parentLifetime.CreateChild();
        var childContext = new ViewContext(services, childParent, dispatcher);
        var orphanHandle = window.PresentDialog<GalleryPreferencesDialog>(childContext);
        await dispatcher.InvokeAsync(static () => { });
        await childParent.DisposeAsync().AsTask().WaitAsync(timeout);
        Require(orphanHandle.IsClosed && orphanHandle.View.FeatureDependency.Disposed,
            "Parent retirement did not force-close and drain managed dialog.");

        // 6. Initialization failure cleans up DI scope and rethrows cleanly
        var initFailed = false;
        try
        {
            window.PresentDialog<GalleryPreferencesDialog>(context, configure: _ => throw new InvalidOperationException("dialog-init-boom"));
        }
        catch (InvalidOperationException ex) when (ex.Message == "dialog-init-boom")
        {
            initFailed = true;
        }
        Require(initFailed, "Initialization failure in managed dialog did not propagate cleanly.");
    }

    private static async Task CheckWindowStateStoreAsync(ViewContext context)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"giral-desktop-check-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "window-state.json");
        try
        {
            var store = new JsonWindowStateStore(path);
            var expected = new WindowState(913, 617, true, false);
            store.Save("gallery", expected);
            Require(store.Load("gallery") == expected, "Window state did not survive a JSON store round trip.");
            Require(store.Load("another window") is null, "An unknown key resolved to an empty window size.");

            store.Save("native", new WindowState(520, 360, false, false));
            using var native = Gtk.Window.New();
            var owner = context.Lifetime.CreateChild();
            WindowStateTracking.Attach(native, new ViewContext(context.Services, owner, context.Dispatcher), store, "native");
            native.GetDefaultSize(out var width, out var height);
            Require(width == 520 && height == 360, "The saved size was not restored into GTK before presentation.");
            await owner.DisposeAsync();
            native.Destroy();

            // GIRAL-009: Excluding fullscreen state must not restore previously persisted fullscreen,
            // must not persist transient fullscreen, and must not overwrite normal geometry with fullscreen size.
            store.Save("player", new WindowState(840, 520, Maximized: false, Fullscreen: true));
            using (var playerWindow = Gtk.Window.New())
            {
                var playerOwner = context.Lifetime.CreateChild();
                WindowStateTracking.Attach(
                    playerWindow,
                    new ViewContext(context.Services, playerOwner, context.Dispatcher),
                    store,
                    "player",
                    WindowStateOptions.WithoutFullscreen);

                playerWindow.GetDefaultSize(out var pw, out var ph);
                Require(pw == 840 && ph == 520, "Normal size was not restored when TrackFullscreen is false.");
                Require(!playerWindow.IsFullscreen(), "Previously persisted fullscreen state was restored despite TrackFullscreen=false.");

                playerWindow.Present();
                await context.Dispatcher.InvokeAsync(static () => { });

                // Enter fullscreen, exit fullscreen, then enter fullscreen again and close while fullscreen
                playerWindow.Fullscreen();
                await context.Dispatcher.InvokeAsync(static () => { });
                playerWindow.Unfullscreen();
                await context.Dispatcher.InvokeAsync(static () => { });
                playerWindow.SetDefaultSize(860, 540);
                await context.Dispatcher.InvokeAsync(static () => { });
                playerWindow.Fullscreen();
                await context.Dispatcher.InvokeAsync(static () => { });

                await playerOwner.DisposeAsync();
                playerWindow.Destroy();
            }

            var savedAfterFullscreen = store.Load("player");
            Require(savedAfterFullscreen is { Fullscreen: false },
                $"Transient fullscreen state was persisted despite TrackFullscreen=false: {savedAfterFullscreen}.");
            Require(savedAfterFullscreen is { Width: > 0 and <= 900, Height: > 0 and <= 600 },
                $"Fullscreen dimensions overwrote normal window geometry: {savedAfterFullscreen}.");

            // Subsequent window restoration with WithoutFullscreen starts in normal mode with saved normal size
            using (var restoredWindow = Gtk.Window.New())
            {
                var restoredOwner = context.Lifetime.CreateChild();
                WindowStateTracking.Attach(
                    restoredWindow,
                    new ViewContext(context.Services, restoredOwner, context.Dispatcher),
                    store,
                    "player",
                    WindowStateOptions.WithoutFullscreen);
                restoredWindow.GetDefaultSize(out var rw, out var rh);
                Require(rw == savedAfterFullscreen!.Value.Width && rh == savedAfterFullscreen.Value.Height && !restoredWindow.IsFullscreen(),
                    "Subsequent restoration did not restore saved normal geometry without fullscreen.");
                await restoredOwner.DisposeAsync();
                restoredWindow.Destroy();
            }

            File.WriteAllText(path, "{ invalid json");
            Require(store.Load("gallery") is null, "A corrupt window state file produced a saved state.");
            var corruptContent = File.ReadAllText(path);
            try
            {
                store.Save("gallery", expected);
                throw new InvalidOperationException("Saving unexpectedly overwrote a corrupt window state file.");
            }
            catch (InvalidDataException)
            {
                Require(File.ReadAllText(path) == corruptContent, "A failed save modified the corrupt window state file.");
            }
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task CheckToastLifetimeAsync(Adw.ToastOverlay overlay, ViewContext context)
    {
        var owner = context.Lifetime.CreateChild();
        var scopedContext = new ViewContext(context.Services, owner, context.Dispatcher);
        var toasts = new Toasts(overlay, scopedContext);

        // 1. Simple toast dismissed on lifetime retirement
        var toast = toasts.Show("Lifetime check", timeout: 0);
        var dismissed = false;
        toast.OnDismissed += (_, _) => dismissed = true;

        // 2. Declarative ToastOptions + native configure hook (applied before presentation)
        var configuredBeforeReturn = false;
        var targetVariant = GLib.Variant.NewString("item-42");
        var actionToast = toasts.Show("Archived <b>item</b>", new ToastOptions
        {
            Timeout = 0,
            Priority = Adw.ToastPriority.High,
            UseMarkup = true,
            ButtonLabel = "Undo",
            ActionName = "win.undo-archive",
            ActionTargetValue = targetVariant,
            Configure = t => configuredBeforeReturn = t.GetButtonLabel() == "Undo"
        });
        Require(configuredBeforeReturn &&
                actionToast.GetButtonLabel() == "Undo" &&
                actionToast.GetActionName() == "win.undo-archive" &&
                actionToast.GetActionTargetValue()?.GetString(out _) == "item-42" &&
                actionToast.GetPriority() == Adw.ToastPriority.High &&
                actionToast.GetUseMarkup(),
            "Configured toast options were not applied to native Adw.Toast before presentation.");

        // 3. Scoped ShowAction callback fires while active, detaches on retirement, and never retains retired objects
        var callbackCount = new int[1];
        var callbackScope = context.Lifetime.CreateChild();
        var weakSentinel = AttachScopedCallbackToast(overlay, context, callbackScope, callbackCount);
        await callbackScope.DisposeAsync();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Require(!weakSentinel.TryGetTarget(out _),
            "Toast action callback retained a retired view/sentinel object after scope disposal.");
        Require(callbackCount[0] == 0,
            "Toast action callback invoked after scope retirement.");

        await owner.DisposeAsync();
        Require(dismissed, "Releasing a toast owner's lifetime did not dismiss its native toast.");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference<object> AttachScopedCallbackToast(
        Adw.ToastOverlay overlay,
        ViewContext parentContext,
        LifetimeScope scope,
        int[] callbackCount)
    {
        var toasts = new Toasts(overlay, new ViewContext(parentContext.Services, scope, parentContext.Dispatcher));
        var sentinel = new object();
        toasts.ShowAction("Queued", "Undo", () =>
        {
            GC.KeepAlive(sentinel);
            callbackCount[0]++;
        }, timeout: 0);
        return new WeakReference<object>(sentinel);
    }

    private static async Task CheckAppearanceLifetimeAsync(ViewContext context)
    {
        var owner = context.Lifetime.CreateChild();
        var scopedContext = new ViewContext(context.Services, owner, context.Dispatcher);
        var appearance = new Appearance(scopedContext);
        var notifications = 0;
        using var watch = appearance.Watch(() => notifications++);
        var original = appearance.Scheme;
        try
        {
            appearance.Scheme = original == Adw.ColorScheme.ForceDark ? Adw.ColorScheme.ForceLight : Adw.ColorScheme.ForceDark;
            await context.Dispatcher.InvokeAsync(static () => { });
            Require(notifications > 0, "An appearance watch did not receive a native scheme change.");
            await owner.DisposeAsync();
            var previousNotifications = notifications;
            new Appearance(context).Scheme = original;
            await context.Dispatcher.InvokeAsync(static () => { });
            Require(notifications == previousNotifications, "A disposed appearance watch received a native scheme change.");
        }
        finally { new Appearance(context).Scheme = original; }
    }

    private static async Task CheckCancelledNativeOperationsAsync(Gtk.Window window, ViewContext context)
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var picker = new FilePicker(window, context);
        try
        {
            await picker.OpenAsync("Must not open", cancelled.Token);
            throw new InvalidOperationException("A pre-cancelled file picker operation unexpectedly succeeded.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
        {
        }

        // Verify FilePicker native Gtk.FileDialog configuration (filters, default filter, initial folder/file/name, accept label)
        // using pre-cancelled tokens (actual portal file selection UI requires interactive desktop testing).
        var tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        var sampleFile = Path.Combine(tempDir, "giral-sample.mkv");
        var videoFilter = FileFilterSpec.ForPatterns("Video files", "*.mkv", "*.mp4");
        var allFilter = FileFilterSpec.ForPatterns("All files", "*");

        Gtk.FileDialog? openDialog = null;
        try
        {
            await picker.OpenAsync(new FileOpenOptions
            {
                Title = "Open Media",
                AcceptLabel = "Load",
                InitialFolderPath = tempDir,
                InitialFilePath = sampleFile,
                Filters = [videoFilter, allFilter],
                DefaultFilter = videoFilter,
                Configure = d => openDialog = d
            }, cancelled.Token);
            throw new InvalidOperationException("Pre-cancelled OpenAsync with options unexpectedly succeeded.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }

        Require(openDialog is not null &&
                openDialog.GetTitle() == "Open Media" &&
                openDialog.GetAcceptLabel() == "Load" &&
                openDialog.GetInitialFolder()?.GetPath() == Path.GetFullPath(tempDir) &&
                openDialog.GetInitialName() == "giral-sample.mkv" &&
                openDialog.GetFilters()?.GetNItems() == 2 &&
                openDialog.GetDefaultFilter()?.GetName() == "Video files",
            $"FilePicker OpenAsync mismatch: title='{openDialog?.GetTitle()}', accept='{openDialog?.GetAcceptLabel()}', " +
            $"folder='{openDialog?.GetInitialFolder()?.GetPath()}', name='{openDialog?.GetInitialName()}', " +
            $"filters={openDialog?.GetFilters()?.GetNItems()}, defaultFilter='{openDialog?.GetDefaultFilter()?.GetName()}'.");

        Gtk.FileDialog? saveDialog = null;
        try
        {
            await picker.SaveAsync(new FileSaveOptions
            {
                Title = "Export Playlist",
                AcceptLabel = "Export",
                InitialFolderPath = tempDir,
                InitialName = "queue.m3u8",
                Filters = [FileFilterSpec.ForSuffixes("Playlists", "m3u8", "pls")],
                Configure = d => saveDialog = d
            }, cancelled.Token);
            throw new InvalidOperationException("Pre-cancelled SaveAsync with options unexpectedly succeeded.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }

        Require(saveDialog is not null &&
                saveDialog.GetTitle() == "Export Playlist" &&
                saveDialog.GetAcceptLabel() == "Export" &&
                saveDialog.GetInitialName() == "queue.m3u8" &&
                saveDialog.GetInitialFolder()?.GetPath() == Path.GetFullPath(tempDir) &&
                saveDialog.GetFilters()?.GetNItems() == 1,
            "FilePicker SaveAsync did not configure native Gtk.FileDialog save options.");

        Gtk.FileDialog? folderDialog = null;
        try
        {
            await picker.SelectFolderAsync(new FolderPickerOptions
            {
                Title = "Choose Library Folder",
                AcceptLabel = "Select",
                InitialFolderPath = tempDir,
                Configure = d => folderDialog = d
            }, cancelled.Token);
            throw new InvalidOperationException("Pre-cancelled SelectFolderAsync with options unexpectedly succeeded.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }

        Require(folderDialog is not null &&
                folderDialog.GetTitle() == "Choose Library Folder" &&
                folderDialog.GetAcceptLabel() == "Select" &&
                folderDialog.GetInitialFolder()?.GetPath() == Path.GetFullPath(tempDir) &&
                folderDialog.GetFilters() is null,
            "FilePicker SelectFolderAsync did not configure folder options cleanly.");

        // Conflicting folder arguments must be rejected immediately
        var rejectedConflict = false;
        try
        {
            await picker.SelectFolderAsync(new FolderPickerOptions
            {
                InitialFolderPath = tempDir,
                InitialFolder = Gio.FileHelper.NewForPath(tempDir)
            }, cancelled.Token);
        }
        catch (ArgumentException) { rejectedConflict = true; }
        Require(rejectedConflict, "FilePicker did not reject conflicting InitialFolder and InitialFolderPath.");

        var launcher = new UriLauncher(window, context);
        try
        {
            await launcher.LaunchAsync(new Uri("https://example.invalid/"), cancelled.Token);
            throw new InvalidOperationException("A pre-cancelled URI launch unexpectedly succeeded.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
        {
        }
    }

    private static async Task CheckClipboardAsync(Gtk.Window window, ViewContext context)
    {
        var clipboard = new TextClipboard(window, context);
        const string text = "Giral clipboard · GTK";
        clipboard.SetText(text);
        Require(await clipboard.ReadTextAsync().WaitAsync(TimeSpan.FromSeconds(2)) == text,
            "The native clipboard read did not return the original UTF-8 text.");
    }

    private static T? FindWidget<T>(Gtk.Widget root, Func<T, bool>? predicate = null) where T : Gtk.Widget
    {
        if (root is T match && (predicate is null || predicate(match)))
            return match;
        for (var child = root.GetFirstChild(); child is not null; child = child.GetNextSibling())
        {
            if (FindWidget<T>(child, predicate) is { } found)
                return found;
        }
        return null;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class EmptyServices : IServiceProvider
    {
        internal static EmptyServices Instance { get; } = new();
        public object? GetService(Type serviceType) => null;
    }
}
