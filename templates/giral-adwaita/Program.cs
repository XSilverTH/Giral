using Giral;
using Giral.Adwaita;

var builder = AdwaitaApplication.CreateBuilder("org.giral.Application", args)
    .UseMainWindow<MainWindow>();

return builder.Build().Run();

[View]
sealed partial class MainWindow : Window<Adw.ApplicationWindow>
{
}
