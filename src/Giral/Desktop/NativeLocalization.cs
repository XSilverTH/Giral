using System.Runtime.InteropServices;

namespace Giral;

/// <summary>Configures a gettext domain and resolves translated strings through native gettext.</summary>
public sealed partial class NativeLocalization
{
    // Linux libc's LC_MESSAGES category. Gtk/Gio desktop applications are Linux-native.
    private const int LocaleMessages = 5;

    public NativeLocalization(string domain, string? localeDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        if (domain.Contains('/') || domain.Contains('\\'))
            throw new ArgumentException("A gettext domain must be a name, not a path.", nameof(domain));

        Domain = domain;
        SetLocale(LocaleMessages, "");
        if (localeDirectory is not null)
            BindTextDomain(domain, localeDirectory);
        BindTextDomainCodeset(domain, "UTF-8");
    }

    /// <summary>The gettext domain used for lookups and Gtk.Builder translation domains.</summary>
    public string Domain { get; }

    /// <summary>Returns the translated message, or the original when no translation is available.</summary>
    public string Gettext(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return Marshal.PtrToStringUTF8(DGettext(Domain, message)) ?? message;
    }

    /// <summary>Returns the singular or plural translation selected for <paramref name="count"/>.</summary>
    public string Plural(string singular, string plural, ulong count)
    {
        ArgumentNullException.ThrowIfNull(singular);
        ArgumentNullException.ThrowIfNull(plural);
        return Marshal.PtrToStringUTF8(
            DNGettext(Domain, singular, plural, checked((nuint)count)))
            ?? (count == 1 ? singular : plural);
    }

    [LibraryImport("libc.so.6", EntryPoint = "setlocale", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SetLocale(int category, string locale);

    [LibraryImport("libc.so.6", EntryPoint = "bindtextdomain", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint BindTextDomain(string domain, string directory);

    [LibraryImport("libc.so.6", EntryPoint = "bind_textdomain_codeset", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint BindTextDomainCodeset(string domain, string codeset);

    [LibraryImport("libc.so.6", EntryPoint = "dgettext", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint DGettext(string domain, string message);

    [LibraryImport("libc.so.6", EntryPoint = "dngettext", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint DNGettext(string domain, string singular, string plural, nuint count);
}
