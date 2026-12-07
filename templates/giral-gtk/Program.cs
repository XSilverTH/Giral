using Giral;

var builder = GtkApplication.CreateBuilder("org.giral.Application", args)
    .UseMainWindow<MainWindow>();

return builder.Build().Run();

[View]
sealed partial class MainWindow : Window<Gtk.Window>
{
}
