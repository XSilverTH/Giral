namespace Giral;

/// <summary>Launches URIs through the desktop's native URI handler.</summary>
public sealed class UriLauncher
{
    private readonly Gtk.Window parent;
    private readonly ViewContext context;

    public UriLauncher(Gtk.Window parent, ViewContext context)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        this.context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public async Task LaunchAsync(Uri uri, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
            throw new ArgumentException("The URI must be absolute.", nameof(uri));

        context.Dispatcher.VerifyAccess();
        if (!context.Lifetime.IsActive)
            throw new ObjectDisposedException(nameof(LifetimeScope));

        var launcher = Gtk.UriLauncher.New(uri.AbsoluteUri);
        await DesktopAsync.Run(context, token,
            (cancellable, callback) => Gtk.Internal.UriLauncher.Launch(
                launcher.Handle.DangerousGetHandle(), parent.Handle.DangerousGetHandle(),
                cancellable.Handle.DangerousGetHandle(), callback, 0),
            result => Finish(launcher, result));
    }

    private static bool Finish(Gtk.UriLauncher launcher, Gio.AsyncResult result)
    {
        var launched = Gtk.Internal.UriLauncher.LaunchFinish(
            launcher.Handle.DangerousGetHandle(),
            result.Handle.DangerousGetHandle(),
            out var error);
        if (!error.IsInvalid)
            throw new GLib.GException(error);
        if (!launched)
            throw new InvalidOperationException("The desktop could not launch the URI.");
        return true;
    }
}
