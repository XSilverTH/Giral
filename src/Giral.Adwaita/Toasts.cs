namespace Giral.Adwaita;

/// <summary>Shows toast notifications in a borrowed Adwaita toast overlay.</summary>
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

    public Adw.Toast Show(string title, uint timeout = 5)
    {
        ArgumentNullException.ThrowIfNull(title);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed || !context.Lifetime.IsActive, this);

        var toast = Adw.Toast.New(title);
        toast.SetTimeout(timeout);
        var relay = new ToastRelay(this, toast);
        toast.OnDismissed += relay.Dismissed;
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
            relay.Detach();
            try { toast.OnDismissed -= relay.Dismissed; } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { toast.Dismiss(); } catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        outstanding.Clear();
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private void OnDismissed(Adw.Toast toast) => outstanding.Remove(toast);

    private sealed class ToastRelay(Toasts owner, Adw.Toast toast)
    {
        private Toasts? owner = owner;
        private Adw.Toast? toast = toast;

        internal void Dismissed(Adw.Toast sender, EventArgs args)
        {
            var currentOwner = Volatile.Read(ref owner);
            try
            {
                if (currentOwner is not null && ReferenceEquals(sender, toast))
                    currentOwner.OnDismissed(sender);
                sender.OnDismissed -= Dismissed;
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
