using Giral;
using Giral.Adwaita;
using Microsoft.Extensions.DependencyInjection;

var builder = AdwaitaApplication.CreateBuilder("org.giral.Gallery", args);
builder.Services.AddScoped<GalleryScope>();
builder.UseMainWindow<MainWindow>().UseCommandLine(RouteCommand);
return builder.Build().Run();

static int RouteCommand(RunningApplication app, string[] arguments)
{
    switch (arguments)
    {
        case ["--new-window"]:
            app.OpenWindow();
            return 0;
        case ["--quit"]:
            app.RequestStop();
            return 0;
        case ["--ping"]:
            return 23;
        case ["--smoke"]:
            SmokeChecks.Start(app, app.OpenWindow(), app.Dispatcher);
            return 0;
        default:
            return 2;
    }
}

[View]
internal sealed partial class MainWindow(GalleryScope scope) : Window<Adw.ApplicationWindow>
{
    private int incrementCount;

    protected override void OnInitialized()
    {
        _ = scope;
        GalleryStatus.SetLabel("Giral Gallery · Blueprint view ready");
        Console.WriteLine("window: opened");
    }

    private void OnIncrement()
    {
        incrementCount++;
        GalleryStatus.SetLabel($"Incremented {incrementCount} times");
    }

    private void OnIncrementAfter(Gtk.Label status, Gtk.Button sender)
    {
        if (!ReferenceEquals(sender, IncrementButton) || !ReferenceEquals(status, GalleryStatus))
            throw new InvalidOperationException("GTK supplied the wrong signal sender.");
        status.SetLabel($"Increment {incrementCount} handled");
    }

    private async Task OnIncrementAsync(Gtk.Button sender, Gtk.Label status, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(sender, IncrementButton) || !ReferenceEquals(status, GalleryStatus))
            throw new InvalidOperationException("GTK supplied the wrong signal objects.");
        var count = incrementCount;
        await Task.Yield();
        if (!cancellationToken.IsCancellationRequested)
            status.SetLabel($"Increment {count} complete");
    }

    private void OnStatusChanged(Gtk.Label sender, GObject.Object.NotifySignalArgs args)
    {
        if (args.Pspec.GetName() == "label")
            IncrementButton.SetTooltipText(sender.GetLabel());
    }

    private bool OnCloseRequest()
    {
        Console.WriteLine("signal: close-request");
        return false;
    }
}
