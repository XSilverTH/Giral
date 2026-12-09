using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

public sealed class ApplicationBuilder
{
    private Func<ViewContext, (IWindowSource Controller, ViewContext EffectiveContext)>? windowFactory;
    private readonly ErrorHandlingBuilder errorHandling = new();
    private readonly List<Action<RunningApplication>> resourceConfigurators = [];

    public ApplicationBuilder(string applicationId, string[] args, Func<string, Gio.ApplicationFlags, Gtk.Application> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(factory);
        ApplicationId = applicationId;
        Args = args;
        ApplicationFactory = factory;
        Metadata = new ApplicationMetadata(applicationId);
        Services.AddSingleton(Metadata);
    }

    public IServiceCollection Services { get; } = new ServiceCollection();

    internal string ApplicationId { get; }
    internal string[] Args { get; }
    internal Func<string, Gio.ApplicationFlags, Gtk.Application> ApplicationFactory { get; }
    internal Func<ViewContext, (IWindowSource Controller, ViewContext EffectiveContext)>? WindowFactory => windowFactory;
    internal Assembly? MainWindowAssembly { get; private set; }
    internal Assembly? ResourceAssembly { get; private set; }
    internal string? ResourcePrefix { get; private set; }
    internal IReadOnlyList<Action<RunningApplication>> ResourceConfigurators => resourceConfigurators;
    internal Func<RunningApplication, string[], int>? CommandLineHandler { get; private set; }
    internal ApplicationMetadata Metadata { get; private set; }
    internal Func<ViewContext, CancellationToken, Task>? Startup { get; private set; }
    internal Func<ViewContext, Task>? Shutdown { get; private set; }
    internal Action<ActionScope, ViewContext>? ActionConfigurator { get; private set; }
    internal Action<CommandRegistry, ViewContext>? CommandConfigurator { get; private set; }
    internal Action<RunningApplication>? AcceleratorConfigurator { get; private set; }
    internal Func<IServiceProvider, IShortcutOverrideStore?>? ShortcutOverrideStoreFactory { get; private set; }
    internal ErrorHandlingBuilder ErrorHandling => errorHandling;
    internal Gio.ApplicationFlags Flags { get; private set; }

    public ApplicationBuilder UseMainWindow<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
        where T : class, IWindowSource
    {
        MainWindowAssembly = typeof(T).Assembly;
        windowFactory = static context =>
        {
            var effectiveContext = FeatureScopeRegistry.PrepareViewContext(context, typeof(T));
            var window = ActivatorUtilities.CreateInstance<T>(effectiveContext.Services);
            return (window, effectiveContext);
        };
        return this;
    }

    public ApplicationBuilder UseCommandLine(Func<RunningApplication, string[], int> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        CommandLineHandler = handler;
        return this;
    }

    public ApplicationBuilder UseMetadata(ApplicationMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        Metadata = metadata;
        Services.AddSingleton(metadata);
        return this;
    }

    public ApplicationBuilder UseMetadata(string applicationName, string? version = null, string? iconId = null) =>
        UseMetadata(new ApplicationMetadata(applicationName, version, iconId));

    public ApplicationBuilder UseLocalization(
        string translationsDirectory,
        string sourcePoFile = "en.po",
        string? domain = null,
        string? localeDirectory = null,
        bool embedTranslations = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(translationsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePoFile);

        var effectiveDomain = string.IsNullOrWhiteSpace(domain) ? ApplicationId : domain;
        var resolvedSourcePo = ResolveSourcePoPath(translationsDirectory, sourcePoFile);
        var normalizedDir = NormalizeRelativePath(translationsDirectory);
        var resolvedDirectory = localeDirectory ??
            (embedTranslations
                ? null
                : Path.IsPathRooted(translationsDirectory)
                    ? translationsDirectory
                    : ResolveStandardLocaleDirectory(effectiveDomain, normalizedDir));
        var sourceLocale = DeriveSourceLocale(resolvedSourcePo);

        Services.AddSingleton(_ =>
        {
            var resourceAssembly = MainWindowAssembly ?? ResourceAssembly ?? Assembly.GetEntryAssembly();
            var localization = new NativeLocalization(effectiveDomain, resolvedDirectory, sourceLocale, resourceAssembly, embedTranslations);
            localization.BindAsDefaultTextDomain();
            return localization;
        });
        return this;
    }

    private static string ResolveSourcePoPath(string translationsDirectory, string sourcePoFile)
    {
        if (Path.IsPathRooted(sourcePoFile) || sourcePoFile.Contains('/') || sourcePoFile.Contains('\\'))
            return sourcePoFile;
        return Path.Combine(translationsDirectory, sourcePoFile);
    }

    private static string ResolveStandardLocaleDirectory(string domain, string normalizedTranslationsDir)
    {
        var local = string.IsNullOrEmpty(normalizedTranslationsDir)
            ? AppContext.BaseDirectory
            : Path.Combine(AppContext.BaseDirectory, normalizedTranslationsDir);

        string[] candidates =
        [
            local,
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "share", "locale")),
            "/app/share/locale",
            "/usr/share/locale"
        ];

        foreach (var candidate in candidates)
        {
            if (!Directory.Exists(candidate))
                continue;
            try
            {
                if (Directory.EnumerateDirectories(candidate).Any(langDir =>
                        File.Exists(Path.Combine(langDir, "LC_MESSAGES", domain + ".mo"))))
                {
                    return candidate;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return local;
    }

    private static string NormalizeRelativePath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        return normalized == "." ? "" : normalized.Replace('/', Path.DirectorySeparatorChar);
    }

    private static string? DeriveSourceLocale(string sourcePoFile)
    {
        if (!sourcePoFile.EndsWith(".po", StringComparison.OrdinalIgnoreCase))
            return null;
        var stem = Path.GetFileNameWithoutExtension(sourcePoFile);
        return string.IsNullOrWhiteSpace(stem) ? null : stem;
    }

    public ApplicationBuilder UseResources(string? prefix = null, Assembly? assembly = null)
    {
        if (prefix is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ResourcePrefix = prefix;
        if (assembly is not null)
            ResourceAssembly = assembly;
        return this;
    }

    public ApplicationBuilder UseCss(
        string relativePath,
        string? prefix = null,
        Assembly? assembly = null,
        uint priority = Gtk.Constants.STYLE_PROVIDER_PRIORITY_APPLICATION)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (prefix is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        resourceConfigurators.Add(app =>
        {
            var targetAssembly = assembly ?? app.DefaultResourceAssembly;
            var targetPrefix = prefix ?? (assembly is null ? app.DefaultResourcePrefix : "/giral/" + (targetAssembly.GetName().Name ?? "App"));
            var res = ReferenceEquals(targetAssembly, app.DefaultResourceAssembly) &&
                      string.Equals(targetPrefix, app.DefaultResourcePrefix, StringComparison.Ordinal)
                ? app.Resources
                : new ApplicationResources(targetAssembly, targetPrefix, app.Lifetime);
            res.AddCss(relativePath, priority);
        });
        return this;
    }

    public ApplicationBuilder UseIconPath(string relativePath, string? prefix = null, Assembly? assembly = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (prefix is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        resourceConfigurators.Add(app =>
        {
            var targetAssembly = assembly ?? app.DefaultResourceAssembly;
            var targetPrefix = prefix ?? (assembly is null ? app.DefaultResourcePrefix : "/giral/" + (targetAssembly.GetName().Name ?? "App"));
            var res = ReferenceEquals(targetAssembly, app.DefaultResourceAssembly) &&
                      string.Equals(targetPrefix, app.DefaultResourcePrefix, StringComparison.Ordinal)
                ? app.Resources
                : new ApplicationResources(targetAssembly, targetPrefix, app.Lifetime);
            res.AddIconPath(relativePath);
        });
        return this;
    }

    public ApplicationBuilder UseStartup(Func<ViewContext, CancellationToken, Task> startup)
    {
        ArgumentNullException.ThrowIfNull(startup);
        Startup = startup;
        return this;
    }

    public ApplicationBuilder UseShutdown(Func<ViewContext, Task> shutdown)
    {
        ArgumentNullException.ThrowIfNull(shutdown);
        Shutdown = shutdown;
        return this;
    }

    public ApplicationBuilder UseErrorHandler(Action<ErrorReport> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        errorHandling.OnError(handler);
        return this;
    }

    public ApplicationBuilder UseErrorHandling(Action<ErrorHandlingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(errorHandling);
        return this;
    }

    public ApplicationBuilder UseFlags(Gio.ApplicationFlags flags)
    {
        Flags = flags;
        return this;
    }

    /// <summary>Configures application-level <c>app.*</c> actions once startup context is initialized.</summary>
    public ApplicationBuilder ConfigureActions(Action<ActionScope, ViewContext> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ActionConfigurator += configure;
        return this;
    }

    /// <summary>Configures application-level <c>app.*</c> actions once the primary application starts.</summary>
    public ApplicationBuilder ConfigureActions(Action<ActionScope> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ActionConfigurator += (actions, _) => configure(actions);
        return this;
    }

    /// <summary>Configures command metadata and defaults in the application's <see cref="CommandRegistry"/>.</summary>
    public ApplicationBuilder ConfigureCommands(Action<CommandRegistry, ViewContext> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        CommandConfigurator += configure;
        return this;
    }

    /// <summary>Configures command metadata and defaults in the application's <see cref="CommandRegistry"/>.</summary>
    public ApplicationBuilder ConfigureCommands(Action<CommandRegistry> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        CommandConfigurator += (commands, _) => configure(commands);
        return this;
    }

    /// <summary>Configures persistent user shortcut override storage for the application's <see cref="CommandRegistry"/>.</summary>
    public ApplicationBuilder UseShortcutOverrides(IShortcutOverrideStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        Services.AddSingleton(store);
        ShortcutOverrideStoreFactory = _ => store;
        return this;
    }

    /// <summary>Configures JSON-backed user shortcut override persistence at <paramref name="filePath"/>.</summary>
    public ApplicationBuilder UseShortcutOverrides(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return UseShortcutOverrides(new JsonShortcutOverrideStore(filePath));
    }

    /// <summary>Configures application-wide keyboard accelerators once the primary application starts.</summary>
    public ApplicationBuilder ConfigureAccelerators(Action<RunningApplication> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        AcceleratorConfigurator += configure;
        return this;
    }

    public RunningApplication Build() => new(this);
}

public interface IWindowSource
{
    Gtk.Window CreateWindow();
}

public static class GtkApplication
{
    public static ApplicationBuilder CreateBuilder(string applicationId, string[] args) =>
        new(applicationId, args, static (id, flags) => Gtk.Application.New(id, flags));
}
