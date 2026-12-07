using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace Giral;

/// <summary>Configures a gettext domain and resolves translated strings through native gettext with source-language fallbacks.</summary>
public sealed partial class NativeLocalization : IDisposable
{
    // Linux libc's LC_MESSAGES category. Gtk/Gio desktop applications are Linux-native.
    private const int LocaleMessages = 5;

    private sealed record RegisteredSourceCatalog(
        Func<string?, string, string?> SingularLookup,
        Func<string?, string, IReadOnlyList<string>?> PluralLookup,
        Func<long, int> PluralIndexSelector,
        string? SampleLookupKey);

    private static readonly ConcurrentDictionary<string, NativeLocalization> ActiveByDomain = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, RegisteredSourceCatalog> SourceCatalogs = new(StringComparer.Ordinal);

    private readonly MoCatalog? sourceMoCatalog;
    private readonly bool isCLocale;
    private bool disposed;

    public NativeLocalization(
        string domain,
        string? localeDirectory = null,
        string? sourceLocale = null,
        System.Reflection.Assembly? resourceAssembly = null,
        bool embedTranslations = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        if (domain.Contains('/') || domain.Contains('\\'))
            throw new ArgumentException("A gettext domain must be a name, not a path.", nameof(domain));
        if (sourceLocale is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceLocale);

        Domain = domain;
        SourceLocale = sourceLocale;

        var activeLocale = Marshal.PtrToStringUTF8(SetLocale(LocaleMessages, ""));
        ActiveLocale = activeLocale ?? "C";
        isCLocale = IsFallbackOnlyLocaleName(ActiveLocale);

        var effectiveDirectory = localeDirectory;
        if (effectiveDirectory is null && embedTranslations)
        {
            var assembly = resourceAssembly ?? System.Reflection.Assembly.GetEntryAssembly() ?? typeof(NativeLocalization).Assembly;
            effectiveDirectory = ExtractEmbeddedCatalogs(assembly, domain);
        }

        LocaleDirectory = effectiveDirectory;
        if (effectiveDirectory is not null)
            BindTextDomain(domain, effectiveDirectory);
        BindTextDomainCodeset(domain, "UTF-8");

        if (sourceLocale is not null && effectiveDirectory is not null)
        {
            var sourceMoPath = Path.Combine(effectiveDirectory, sourceLocale, "LC_MESSAGES", domain + ".mo");
            sourceMoCatalog = MoCatalog.TryLoad(sourceMoPath);
        }

        ActiveByDomain[domain] = this;
    }

    /// <summary>The gettext domain used for lookups and Gtk.Builder translation domains.</summary>
    public string Domain { get; }

    /// <summary>The base directory containing compiled <c>&lt;lang&gt;/LC_MESSAGES/&lt;domain&gt;.mo</c> catalogs, if configured.</summary>
    public string? LocaleDirectory { get; }

    /// <summary>The source locale identifier used for disk-based fallback lookups when configured.</summary>
    public string? SourceLocale { get; }

    /// <summary>The active <c>LC_MESSAGES</c> locale reported by libc.</summary>
    public string ActiveLocale { get; }

    /// <summary>Gets the active <see cref="NativeLocalization"/> instance registered for <paramref name="domain"/>, if any.</summary>
    public static NativeLocalization? GetActive(string domain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        return ActiveByDomain.TryGetValue(domain, out var instance) ? instance : null;
    }

    /// <summary>Registers compiled source-language fallback lookups for <paramref name="domain"/>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RegisterSourceCatalog(
        string domain,
        Func<string?, string, string?> singularLookup,
        Func<string?, string, IReadOnlyList<string>?> pluralLookup,
        Func<long, int> pluralIndexSelector,
        string? sampleLookupKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        ArgumentNullException.ThrowIfNull(singularLookup);
        ArgumentNullException.ThrowIfNull(pluralLookup);
        ArgumentNullException.ThrowIfNull(pluralIndexSelector);
        SourceCatalogs[domain] = new RegisteredSourceCatalog(singularLookup, pluralLookup, pluralIndexSelector, sampleLookupKey);
    }

    /// <summary>Evaluates a GNU gettext <c>Plural-Forms</c> expression for <paramref name="count"/>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static int EvaluatePluralIndex(string? pluralExpression, int nplurals, long count) =>
        MoCatalog.EvaluatePluralIndex(pluralExpression, nplurals, count);

    internal void BindAsDefaultTextDomain() => TextDomain(Domain);

    internal bool RequiresBuilderXmlFallback
    {
        get
        {
            if (isCLocale)
                return true;

            var sampleKey = GetSampleLookupKey();
            if (sampleKey is null)
                return false;

            var resolved = Marshal.PtrToStringUTF8(DGettext(Domain, sampleKey));
            return string.IsNullOrEmpty(resolved) || string.Equals(resolved, sampleKey, StringComparison.Ordinal);
        }
    }

    /// <summary>Returns the translated message, or the source-language fallback when unavailable.</summary>
    public string Gettext(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return Gettext(message, fallback: null, context: null);
    }

    /// <summary>Returns the translated message for <paramref name="key"/>, or <paramref name="fallback"/> / source-language text when missing or in the <c>C</c> locale.</summary>
    public string Gettext(string key, string? fallback, string? context = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var lookupKey = FormatLookupKey(context, key);

        if (!isCLocale)
        {
            var native = Marshal.PtrToStringUTF8(DGettext(Domain, lookupKey));
            if (native is not null && !string.Equals(native, lookupKey, StringComparison.Ordinal))
                return native;
        }

        return fallback ?? LookupSourceSingular(context, key, lookupKey) ?? key;
    }

    /// <summary>Returns the singular or plural translation selected for <paramref name="count"/>, falling back to source-language text when unavailable.</summary>
    public string Plural(string singular, string plural, ulong count) =>
        Plural(singular, plural, count, singularFallback: null, pluralFallback: null, context: null);

    /// <summary>Returns the singular or plural translation selected for <paramref name="count"/>, falling back to source-language text when unavailable.</summary>
    public string Plural(
        string singular,
        string plural,
        long count,
        string? singularFallback = null,
        string? pluralFallback = null,
        string? context = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return Plural(singular, plural, (ulong)count, singularFallback, pluralFallback, context);
    }

    /// <summary>Returns the singular or plural translation selected for <paramref name="count"/>, falling back to source-language text when unavailable.</summary>
    public string Plural(
        string singular,
        string plural,
        ulong count,
        string? singularFallback,
        string? pluralFallback = null,
        string? context = null)
    {
        ArgumentNullException.ThrowIfNull(singular);
        ArgumentNullException.ThrowIfNull(plural);

        var lookupSingular = FormatLookupKey(context, singular);
        var lookupPlural = FormatLookupKey(context, plural);

        if (!isCLocale)
        {
            var native = Marshal.PtrToStringUTF8(
                DNGettext(Domain, lookupSingular, lookupPlural, checked((nuint)count)));
            if (native is not null &&
                !string.Equals(native, lookupSingular, StringComparison.Ordinal) &&
                !string.Equals(native, lookupPlural, StringComparison.Ordinal))
            {
                return native;
            }
        }

        var clampedCount = count > long.MaxValue ? long.MaxValue : (long)count;
        if (singularFallback is not null && pluralFallback is not null)
            return SelectFallbackIndex(clampedCount) == 0 ? singularFallback : pluralFallback;

        if (LookupSourcePlural(context, singular, clampedCount) is { } catalogPlural)
            return catalogPlural;

        if (singularFallback is not null)
            return singularFallback;
        if (pluralFallback is not null)
            return pluralFallback;

        return count == 1 ? singular : plural;
    }

    /// <summary>Returns the plural translation selected for <paramref name="count"/> using an arbitrary list of source-language plural forms.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Plural(
        string singular,
        string plural,
        long count,
        IReadOnlyList<string> fallbackForms,
        string? context = null)
    {
        ArgumentNullException.ThrowIfNull(singular);
        ArgumentNullException.ThrowIfNull(plural);
        ArgumentNullException.ThrowIfNull(fallbackForms);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        var lookupSingular = FormatLookupKey(context, singular);
        var lookupPlural = FormatLookupKey(context, plural);

        if (!isCLocale)
        {
            var native = Marshal.PtrToStringUTF8(
                DNGettext(Domain, lookupSingular, lookupPlural, checked((nuint)count)));
            if (native is not null &&
                !string.Equals(native, lookupSingular, StringComparison.Ordinal) &&
                !string.Equals(native, lookupPlural, StringComparison.Ordinal))
            {
                return native;
            }
        }

        if (fallbackForms.Count == 0)
            return LookupSourcePlural(context, singular, count) ?? (count == 1 ? singular : plural);

        var idx = SelectFallbackIndex(count);
        if ((uint)idx >= (uint)fallbackForms.Count)
            idx = fallbackForms.Count - 1;
        return fallbackForms[idx];
    }

    internal string TranslateBuilderXml(string xml)
    {
        var document = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        if (document.Root is null)
            return xml;

        var changed = false;
        foreach (var element in document.Root.Descendants())
        {
            var translatable = (string?)element.Attribute("translatable");
            if (!string.Equals(translatable, "yes", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(translatable, "true", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var context = (string?)element.Attribute("context");
            var key = element.Value;
            var resolved = Gettext(key, fallback: null, context: context);
            if (!string.Equals(resolved, key, StringComparison.Ordinal))
            {
                element.Value = resolved;
                element.SetAttributeValue("translatable", null);
                element.SetAttributeValue("context", null);
                changed = true;
            }
        }

        return changed ? document.ToString(SaveOptions.DisableFormatting) : xml;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        ActiveByDomain.TryRemove(new KeyValuePair<string, NativeLocalization>(Domain, this));
    }

    private string? GetSampleLookupKey()
    {
        if (SourceCatalogs.TryGetValue(Domain, out var registered) && registered.SampleLookupKey is not null)
            return registered.SampleLookupKey;
        return sourceMoCatalog?.SampleKey;
    }

    private string? LookupSourceSingular(string? context, string key, string lookupKey)
    {
        if (SourceCatalogs.TryGetValue(Domain, out var registered) &&
            registered.SingularLookup(context, key) is { } found)
        {
            return found;
        }

        if (sourceMoCatalog is not null && sourceMoCatalog.TryGetSingular(lookupKey, out var moValue))
            return moValue;

        return null;
    }

    private string? LookupSourcePlural(string? context, string singularKey, long count)
    {
        if (SourceCatalogs.TryGetValue(Domain, out var registered) &&
            registered.PluralLookup(context, singularKey) is { Count: > 0 } forms)
        {
            var idx = registered.PluralIndexSelector(count);
            if ((uint)idx >= (uint)forms.Count)
                idx = forms.Count - 1;
            return forms[idx];
        }

        var lookupSingular = FormatLookupKey(context, singularKey);
        if (sourceMoCatalog is not null && sourceMoCatalog.TryGetPlural(lookupSingular, count, out var moValue))
            return moValue;

        return null;
    }

    private int SelectFallbackIndex(long count)
    {
        if (SourceCatalogs.TryGetValue(Domain, out var registered))
            return registered.PluralIndexSelector(count);
        if (sourceMoCatalog is not null)
            return sourceMoCatalog.SelectPluralIndex(count);
        return count == 1 ? 0 : 1;
    }

    private static string? ExtractEmbeddedCatalogs(System.Reflection.Assembly assembly, string domain)
    {
        var prefix = "Giral.Locales.";
        var suffix = "." + domain + ".mo";
        var resourceNames = assembly.GetManifestResourceNames();
        var matching = new List<(string ResourceName, string Locale)>();
        foreach (var name in resourceNames)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) &&
                name.EndsWith(suffix, StringComparison.Ordinal) &&
                name.Length > prefix.Length + suffix.Length)
            {
                var locale = name.Substring(prefix.Length, name.Length - prefix.Length - suffix.Length);
                if (!string.IsNullOrWhiteSpace(locale))
                    matching.Add((name, locale));
            }
        }

        if (matching.Count == 0)
            return null;

        var cacheBase = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (string.IsNullOrWhiteSpace(cacheBase))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            cacheBase = string.IsNullOrWhiteSpace(home)
                ? Path.GetTempPath()
                : Path.Combine(home, ".cache");
        }

        var targetRoot = Path.Combine(cacheBase, "giral", "locales", domain);
        foreach (var (resourceName, locale) in matching)
        {
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
                continue;

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();

            var moPath = Path.Combine(targetRoot, locale, "LC_MESSAGES", domain + ".mo");
            if (File.Exists(moPath) && File.ReadAllBytes(moPath).AsSpan().SequenceEqual(bytes))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(moPath)!);
            var temp = moPath + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, moPath, true);
        }

        return targetRoot;
    }

    private static string FormatLookupKey(string? context, string key) =>
        context is null ? key : string.Concat(context, "\u0004", key);

    private static bool IsFallbackOnlyLocaleName(string? locale) =>
        string.IsNullOrWhiteSpace(locale) ||
        string.Equals(locale, "C", StringComparison.Ordinal) ||
        string.Equals(locale, "POSIX", StringComparison.Ordinal) ||
        string.Equals(locale, "C.utf8", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(locale, "C.UTF-8", StringComparison.OrdinalIgnoreCase);

    [LibraryImport("libc.so.6", EntryPoint = "setlocale", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SetLocale(int category, string? locale);

    [LibraryImport("libc.so.6", EntryPoint = "bindtextdomain", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint BindTextDomain(string domain, string directory);

    [LibraryImport("libc.so.6", EntryPoint = "bind_textdomain_codeset", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint BindTextDomainCodeset(string domain, string codeset);

    [LibraryImport("libc.so.6", EntryPoint = "textdomain", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint TextDomain(string domain);

    [LibraryImport("libc.so.6", EntryPoint = "dgettext", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint DGettext(string domain, string message);

    [LibraryImport("libc.so.6", EntryPoint = "dngettext", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint DNGettext(string domain, string singular, string plural, nuint count);
}
