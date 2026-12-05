namespace Giral.Adwaita;

public static class AdwaitaApplication
{
    public static ApplicationBuilder CreateBuilder(string applicationId, string[] args) =>
        new(applicationId, args, static (id, flags) => Adw.Application.New(id, flags));
}

