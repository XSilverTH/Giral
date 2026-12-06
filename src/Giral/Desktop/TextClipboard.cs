namespace Giral;

/// <summary>Reads and writes text on the clipboard associated with a widget's display.</summary>
public sealed class TextClipboard(Gtk.Widget owner, ViewContext context)
{
    private readonly Gtk.Widget owner = owner ?? throw new ArgumentNullException(nameof(owner));
    private readonly ViewContext context = context ?? throw new ArgumentNullException(nameof(context));

    public void SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);
        owner.GetDisplay().GetClipboard().SetText(text);
    }

    public Task<string?> ReadTextAsync(CancellationToken token = default)
    {
        context.Dispatcher.VerifyAccess();
        var clipboard = owner.GetDisplay().GetClipboard();
        return DesktopAsync.Run(context, token,
            (cancellable, callback) => Gdk.Internal.Clipboard.ReadTextAsync(clipboard.Handle.DangerousGetHandle(),
                cancellable.Handle.DangerousGetHandle(), callback, 0),
            result =>
            {
                using var text = Gdk.Internal.Clipboard.ReadTextFinish(clipboard.Handle.DangerousGetHandle(),
                    result.Handle.DangerousGetHandle(), out var error);
                using (error)
                {
                    if (!error.IsInvalid)
                        throw new GLib.GException(error);
                    return text.ConvertToString();
                }
            });
    }
}
