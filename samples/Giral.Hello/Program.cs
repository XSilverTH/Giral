using Giral;

var builder = Giral.GtkApplication.CreateBuilder("org.giral.Hello", args)
    .UseMainWindow<HelloWindow>()
    .UseCommandLine((application, commandArgs) =>
    {
        if (commandArgs is ["--smoke"])
        {
            try
            {
                var window = application.OpenWindow();
                if (window.Title != HelloWindow.WindowTitle || window.GetChild() is not Gtk.Label)
                    throw new InvalidOperationException("GTK smoke window assertion failed.");

                window.Close();
                Console.WriteLine("gtk: smoke ok");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                application.RequestStop();
                return 1;
            }
        }

        return 2;
    });

return builder.Build().Run();

sealed class HelloWindow : IWindowSource
{
    public const string WindowTitle = "Giral.Hello";

    public Gtk.Window CreateWindow()
    {
        var window = Gtk.Window.New();
        window.Title = WindowTitle;
        window.SetChild(Gtk.Label.New("Hello from Giral GTK!"));
        return window;
    }
}
