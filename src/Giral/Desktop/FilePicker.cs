namespace Giral;

/// <summary>Presents native file and folder selection dialogs for a window.</summary>
public sealed class FilePicker
{
    private readonly Gtk.Window parent;
    private readonly ViewContext context;

    public FilePicker(Gtk.Window parent, ViewContext context)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        this.context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public Task<Gio.File?> OpenAsync(string? title = null, CancellationToken token = default)
    {
        var dialog = CreateDialog(title);
        return DesktopAsync.Run(context, token,
            (cancellable, callback) => Gtk.Internal.FileDialog.Open(
                dialog.Handle.DangerousGetHandle(), parent.Handle.DangerousGetHandle(),
                cancellable.Handle.DangerousGetHandle(), callback, 0),
            result => Finish(dialog, result, Gtk.Internal.FileDialog.OpenFinish));
    }

    public Task<Gio.File?> SaveAsync(
        string? title = null,
        string? suggestedName = null,
        CancellationToken token = default)
    {
        var dialog = CreateDialog(title);
        if (suggestedName is not null)
            dialog.InitialName = suggestedName;
        return DesktopAsync.Run(context, token,
            (cancellable, callback) => Gtk.Internal.FileDialog.Save(
                dialog.Handle.DangerousGetHandle(), parent.Handle.DangerousGetHandle(),
                cancellable.Handle.DangerousGetHandle(), callback, 0),
            result => Finish(dialog, result, Gtk.Internal.FileDialog.SaveFinish));
    }

    public Task<Gio.File?> SelectFolderAsync(string? title = null, CancellationToken token = default)
    {
        var dialog = CreateDialog(title);
        return DesktopAsync.Run(context, token,
            (cancellable, callback) => Gtk.Internal.FileDialog.SelectFolder(
                dialog.Handle.DangerousGetHandle(), parent.Handle.DangerousGetHandle(),
                cancellable.Handle.DangerousGetHandle(), callback, 0),
            result => Finish(dialog, result, Gtk.Internal.FileDialog.SelectFolderFinish));
    }

    private Gtk.FileDialog CreateDialog(string? title)
    {
        context.Dispatcher.VerifyAccess();
        if (!context.Lifetime.IsActive)
            throw new ObjectDisposedException(nameof(LifetimeScope));
        var dialog = Gtk.FileDialog.New();
        if (title is not null)
            dialog.Title = title;
        return dialog;
    }

    private static Gio.File? Finish(Gtk.FileDialog dialog, Gio.AsyncResult result, FileFinish finish)
    {
        var pointer = finish(
            dialog.Handle.DangerousGetHandle(),
            result.Handle.DangerousGetHandle(),
            out var error);
        if (!error.IsInvalid)
        {
            if (DesktopAsync.IsIoCancellation(error))
            {
                error.Dispose();
                return null;
            }
            throw new GLib.GException(error);
        }

        return pointer == 0 ? null : Gio.FileHelper.NewFromPointer(pointer, true);
    }

    private delegate nint FileFinish(nint dialog, nint result, out GLib.Internal.ErrorOwnedHandle error);
}
