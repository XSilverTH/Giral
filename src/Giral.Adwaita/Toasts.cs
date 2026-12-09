namespace Giral.Adwaita;

/// <summary>Declarative configuration for an <see cref="Adw.Toast"/> presented through <see cref="Toasts"/>.</summary>
public sealed record ToastOptions
{
    /// <summary>Auto-dismiss timeout in seconds. Defaults to 5; pass 0 for a persistent toast until dismissed.</summary>
    public uint Timeout { get; init; } = 5;

    /// <summary>Toast priority controlling queue ordering. Defaults to <see cref="Adw.ToastPriority.Normal"/>.</summary>
    public Adw.ToastPriority Priority { get; init; } = Adw.ToastPriority.Normal;

    /// <summary>Whether the toast title interprets Pango markup. Defaults to true (matching Libadwaita).</summary>
    public bool UseMarkup { get; init; } = true;

    /// <summary>Optional label for the toast's action button.</summary>
    public string? ButtonLabel { get; init; }

    /// <summary>Optional Gio action name (e.g. "win.undo") invoked when the button is clicked.</summary>
    public string? ActionName { get; init; }

    /// <summary>Optional target value passed to <see cref="ActionName"/> when the button is clicked.</summary>
    public GLib.Variant? ActionTargetValue { get; init; }

    /// <summary>Optional detailed action name (e.g. "win.open('id')") combining action name and target.</summary>
    public string? DetailedActionName { get; init; }

    /// <summary>Optional custom title widget replacing the plain text title.</summary>
    public Gtk.Widget? CustomTitle { get; init; }

    /// <summary>
    /// Optional scoped callback invoked when the toast's button is clicked. Automatically detached when the
    /// toast is dismissed or the owning <see cref="ViewContext"/> retires so retired views are never retained.
    /// </summary>
    public Action? OnButtonClicked { get; init; }

    /// <summary>
    /// Optional scoped callback invoked when the toast is dismissed while the owning <see cref="ViewContext"/> is active.
    /// </summary>
    public Action? OnDismissed { get; init; }

    /// <summary>Optional native escape hatch invoked on the <see cref="Adw.Toast"/> immediately before presentation.</summary>
    public Action<Adw.Toast>? Configure { get; init; }
}

/// <summary>Shows scoped toast notifications in a borrowed Adwaita toast overlay.</summary>
public sealed class Toasts : IDisposable
{
    private readonly Adw.ToastOverlay overlay;
    private readonly ViewContext context;
    private readonly Dictionary<Adw.Toast, ToastRelay> outstanding = new();
    private readonly IDisposable release;
    private bool disposed;

    public Toasts(Adw.ToastOverlay overlay, ViewContext context)
    {
        this.overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        release = context.Lifetime.OnRetire(Dispose);
    }

    public Adw.Toast Show(string title, uint timeout = 5) =>
        Show(title, new ToastOptions { Timeout = timeout });

    public Adw.Toast Show(string title, Action<Adw.Toast> configure, uint timeout = 5)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Show(title, new ToastOptions { Timeout = timeout, Configure = configure });
    }

    public Adw.Toast ShowAction(
        string title,
        string buttonLabel,
        string actionName,
        GLib.Variant? actionTarget = null,
        uint timeout = 5,
        Adw.ToastPriority priority = Adw.ToastPriority.Normal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(buttonLabel);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionName);
        return Show(title, new ToastOptions
        {
            Timeout = timeout,
            Priority = priority,
            ButtonLabel = buttonLabel,
            ActionName = actionName,
            ActionTargetValue = actionTarget
        });
    }

    public Adw.Toast ShowAction(
        string title,
        string buttonLabel,
        Action onButtonClicked,
        uint timeout = 5,
        Adw.ToastPriority priority = Adw.ToastPriority.Normal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(buttonLabel);
        ArgumentNullException.ThrowIfNull(onButtonClicked);
        return Show(title, new ToastOptions
        {
            Timeout = timeout,
            Priority = priority,
            ButtonLabel = buttonLabel,
            OnButtonClicked = onButtonClicked
        });
    }

    public Adw.Toast Show(string title, ToastOptions options)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(options);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed || !context.Lifetime.IsActive, this);

        var toast = Adw.Toast.New(title);
        toast.SetTimeout(options.Timeout);
        toast.SetPriority(options.Priority);
        toast.SetUseMarkup(options.UseMarkup);
        if (options.CustomTitle is not null)
            toast.SetCustomTitle(options.CustomTitle);
        if (options.ButtonLabel is not null)
            toast.SetButtonLabel(options.ButtonLabel);
        if (!string.IsNullOrWhiteSpace(options.DetailedActionName))
        {
            toast.SetDetailedActionName(options.DetailedActionName);
        }
        else
        {
            if (options.ActionName is not null)
                toast.SetActionName(options.ActionName);
            if (options.ActionTargetValue is not null)
                toast.SetActionTargetValue(options.ActionTargetValue);
        }

        options.Configure?.Invoke(toast);

        var relay = new ToastRelay(this, toast, options.OnButtonClicked, options.OnDismissed);
        toast.OnDismissed += relay.Dismissed;
        if (options.OnButtonClicked is not null)
            toast.OnButtonClicked += relay.ButtonClicked;
        outstanding.Add(toast, relay);
        try
        {
            overlay.AddToast(toast);
            return toast;
        }
        catch
        {
            outstanding.Remove(toast);
            relay.Detach();
            toast.OnDismissed -= relay.Dismissed;
            if (options.OnButtonClicked is not null)
                toast.OnButtonClicked -= relay.ButtonClicked;
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        context.Dispatcher.VerifyAccess();
        disposed = true;
        List<Exception>? errors = null;
        try { release.Dispose(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }

        foreach (var (toast, relay) in outstanding.ToArray())
        {
            var hadButton = relay.HasButtonHandler;
            relay.Detach();
            try { toast.OnDismissed -= relay.Dismissed; } catch (Exception ex) { (errors ??= []).Add(ex); }
            if (hadButton)
            {
                try { toast.OnButtonClicked -= relay.ButtonClicked; } catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            try { toast.Dismiss(); } catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        outstanding.Clear();
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private void OnDismissed(Adw.Toast toast) => outstanding.Remove(toast);

    private sealed class ToastRelay(Toasts owner, Adw.Toast toast, Action? onButtonClicked, Action? onDismissed)
    {
        private Toasts? owner = owner;
        private Adw.Toast? toast = toast;
        private Action? onButtonClicked = onButtonClicked;
        private Action? onDismissed = onDismissed;

        internal bool HasButtonHandler { get; } = onButtonClicked is not null;

        internal void ButtonClicked(Adw.Toast sender, EventArgs args)
        {
            var currentOwner = Volatile.Read(ref owner);
            var callback = Volatile.Read(ref onButtonClicked);
            if (currentOwner is null || callback is null || currentOwner.disposed || !currentOwner.context.Lifetime.IsActive)
                return;
            try
            {
                callback();
            }
            catch (Exception ex)
            {
                currentOwner.context.Lifetime.Report(ex, ErrorSubsystem.Desktop, "ToastButtonClicked");
            }
        }

        internal void Dismissed(Adw.Toast sender, EventArgs args)
        {
            var currentOwner = Volatile.Read(ref owner);
            var dismissCallback = Interlocked.Exchange(ref onDismissed, null);
            try
            {
                if (currentOwner is not null && ReferenceEquals(sender, toast))
                    currentOwner.OnDismissed(sender);
                sender.OnDismissed -= Dismissed;
                if (HasButtonHandler)
                    sender.OnButtonClicked -= ButtonClicked;

                if (dismissCallback is not null && currentOwner is not null &&
                    !currentOwner.disposed && currentOwner.context.Lifetime.IsActive)
                {
                    dismissCallback();
                }
            }
            catch (Exception ex)
            {
                if (currentOwner is not null)
                    currentOwner.context.Lifetime.Report(ex, ErrorSubsystem.Desktop, "ToastDismissed");
                else
                    ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Desktop, "ToastDismissed");
            }
            finally
            {
                Detach();
            }
        }

        internal void Detach()
        {
            Interlocked.Exchange(ref owner, null);
            Interlocked.Exchange(ref toast, null);
            Interlocked.Exchange(ref onButtonClicked, null);
            Interlocked.Exchange(ref onDismissed, null);
        }
    }
}

public static class AdwaitaToastExtensions
{
    public static Toasts CreateToasts(this Adw.ToastOverlay overlay, ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(context);
        return new Toasts(overlay, context);
    }
}
