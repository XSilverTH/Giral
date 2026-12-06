using Giral;
using Giral.Adwaita;

internal sealed class GalleryDesktop
{
    private readonly LifetimeScope lifetime;
    private readonly AdwaitaDialogs dialogs;
    private readonly FilePicker filePicker;
    private readonly Toasts toasts;

    internal GalleryDesktop(Gtk.Window parent, Adw.ToastOverlay overlay, ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(context);

        lifetime = context.Lifetime.CreateChild();
        var scopedContext = new ViewContext(context.Services, lifetime, context.Dispatcher);
        dialogs = new AdwaitaDialogs(parent, scopedContext);
        filePicker = new FilePicker(parent, scopedContext);
        toasts = new Toasts(overlay, scopedContext);
    }

    public void ShowToast() => toasts.Show("Desktop toast from Giral Gallery");

    public async ValueTask ConfirmAsync()
    {
        var result = await dialogs.ShowAsync<bool>(
            "Continue?",
            "This confirmation is presented by the native Adwaita dialog service.",
            [
                new DialogResponse<bool>("cancel", "Cancel", false),
                new DialogResponse<bool>("continue", "Continue", true)
            ],
            lifetime.CancellationToken);
        toasts.Show(result is { HasResponse: true, Value: true } ? "Confirmed" : "Not confirmed");
    }

    public async ValueTask PickFileAsync()
    {
        var file = await filePicker.OpenAsync("Choose a file", lifetime.CancellationToken);
        toasts.Show(file is null ? "No file selected" : file.GetBasename() ?? "File selected");
    }
}
