using Giral;
using Giral.Adwaita;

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
        var toast = toasts.Show("Lifetime check", timeout: 0);
        var dismissed = false;
        toast.OnDismissed += (_, _) => dismissed = true;
        await owner.DisposeAsync();
        Require(dismissed, "Releasing a toast owner's lifetime did not dismiss its native toast.");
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
