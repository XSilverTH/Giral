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
    protected override void OnInitialized()
    {
        _ = scope;
        GalleryStatus.SetLabel("Giral Gallery · Blueprint view ready");
        Console.WriteLine("window: opened");
    }
}
