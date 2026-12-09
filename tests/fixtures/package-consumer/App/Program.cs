using Giral;
using Giral.Adwaita;
using PackageConsumer.Controls;

var builder = AdwaitaApplication.CreateBuilder("org.giral.PackageConsumer", args)
    .UseMainWindow<PackageWindow>()
    .UseCss("Assets/default.css")
    .UseCss("Styles/custom.css")
    .UseCommandLine((application, commandArgs) =>
    {
        if (commandArgs is not ["--smoke"])
            return 2;

        try
        {
            var window = application.OpenWindow();
            if (window is not Adw.ApplicationWindow shell || shell.GetContent() is not PackageBadge badge ||
                badge.CaptionText != "Package binding works")
                throw new InvalidOperationException("Packaged Blueprint component/property binding failed.");
            if (badge.GetFirstChild() is not Gtk.Label label || label.GetLabel() != "Package binding works")
                throw new InvalidOperationException("Packaged Blueprint template did not bind the GTK label.");
            // Verify removed default asset was NOT packed into Giral.gresource
            var removedStillPresent = false;
            try
            {
                using var _ = Gio.Functions.ResourcesLookupData("/giral/App/Assets/excluded.txt", Gio.ResourceLookupFlags.None);
                removedStillPresent = true;
            }
            catch
            {
                // Expected: Assets/excluded.txt was removed via <GiralAsset Remove=... />
            }
            if (removedStillPresent)
                throw new InvalidOperationException("Removed default asset 'Assets/excluded.txt' was unexpectedly packaged.");
            window.Close();
            Console.WriteLine("package: ok");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            application.RequestStop();
            return 1;
        }
    });

return builder.Build().Run();

[View]
sealed partial class PackageWindow : Window<Adw.ApplicationWindow>
{
}
