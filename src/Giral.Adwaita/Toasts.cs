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
        release = context.Lifetime.OnRelease(Dispose);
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
        release.Dispose();

        foreach (var (toast, relay) in outstanding.ToArray())
        {
            relay.Detach();
            toast.OnDismissed -= relay.Dismissed;
            toast.Dismiss();
        }
        outstanding.Clear();
    }

    private void OnDismissed(Adw.Toast toast) => outstanding.Remove(toast);

    private sealed class ToastRelay(Toasts owner, Adw.Toast toast)
    {
        private Toasts? owner = owner;
        private Adw.Toast? toast = toast;

        internal void Dismissed(Adw.Toast sender, EventArgs args)
        {
            var currentOwner = Volatile.Read(ref owner);
            if (currentOwner is not null && ReferenceEquals(sender, toast))
                currentOwner.OnDismissed(sender);
            sender.OnDismissed -= Dismissed;
            Detach();
        }


        internal void Detach()
        {
            Interlocked.Exchange(ref owner, null);
            Interlocked.Exchange(ref toast, null);
        }
    }
}
