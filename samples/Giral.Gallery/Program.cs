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

internal sealed class MainWindow(GalleryScope scope) : IWindowSource
{
    private readonly GalleryScope scope = scope;

    public Gtk.Window CreateWindow()
    {
        _ = scope;
        var window = Adw.Window.New();
        window.Title = "Giral Gallery";
        window.SetDefaultSize(640, 480);
        window.SetContent(Gtk.Label.New("Giral Gallery"));
        Console.WriteLine("window: opened");
        return window;
    }
}
