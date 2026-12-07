using System.Reflection;
using System.Text;

namespace Giral;

/// <summary>Reads and registers resources embedded in an application's Gio resource bundle.</summary>
public sealed class ApplicationResources
{
    private readonly Gio.Resource resource;
    private readonly string prefix;
    private readonly LifetimeScope lifetime;

    /// <summary>Retains the assembly's registered Gio resource until <paramref name="lifetime"/> ends.</summary>
    public ApplicationResources(ViewContext context, Assembly? assembly = null, string? prefix = null)
        : this(
            assembly ?? ResolveDefaultAssembly(),
            prefix ?? ResolveDefaultPrefix(assembly ?? ResolveDefaultAssembly()),
            (context ?? throw new ArgumentNullException(nameof(context))).Lifetime)
    {
    }

    public ApplicationResources(Assembly assembly, string prefix, LifetimeScope lifetime)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentNullException.ThrowIfNull(lifetime);
        lifetime.VerifyAccess();
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);

        var normalizedPrefix = prefix.Trim('/');
        if (normalizedPrefix.Length == 0 || normalizedPrefix.Split('/').Any(segment => segment is "." or ".." or ""))
            throw new ArgumentException("The resource prefix must identify a non-root resource directory.", nameof(prefix));
        this.prefix = "/" + normalizedPrefix;
        this.lifetime = lifetime;
        resource = BlueprintResources.Retain(assembly);
        try { lifetime.OnRelease(() => BlueprintResources.Release(assembly)); }
        catch
        {
            BlueprintResources.Release(assembly);
            throw;
        }
    }

    public byte[] GetBytes(string relativePath)
    {
        VerifyAccess();
        using var bytes = resource.LookupData(GetResourcePath(relativePath), Gio.ResourceLookupFlags.None);
        return bytes.GetRegionSpan<byte>(0, bytes.GetSize()).ToArray();
    }

    public string GetText(string relativePath)
    {
        VerifyAccess();
        using var bytes = resource.LookupData(GetResourcePath(relativePath), Gio.ResourceLookupFlags.None);
        return Encoding.UTF8.GetString(bytes.GetRegionSpan<byte>(0, bytes.GetSize()));
    }

    public Stream OpenRead(string relativePath) => new MemoryStream(GetBytes(relativePath), writable: false);

    /// <summary>Attaches resource CSS to a display until this lifetime ends.</summary>
    public void AddCss(string relativePath, uint priority = Gtk.Constants.STYLE_PROVIDER_PRIORITY_APPLICATION) =>
        AddCss(relativePath, GetDefaultDisplay(), priority);

    public void AddCss(string relativePath, Gdk.Display display,
        uint priority = Gtk.Constants.STYLE_PROVIDER_PRIORITY_APPLICATION)
    {
        ArgumentNullException.ThrowIfNull(display);
        VerifyAccess();
        var provider = Gtk.CssProvider.New();
        try
        {
            provider.LoadFromResource(GetResourcePath(relativePath));
            Gtk.StyleContext.AddProviderForDisplay(display, provider, priority);
        }
        catch
        {
            provider.Dispose();
            throw;
        }
        lifetime.OnRelease(() =>
        {
            Gtk.StyleContext.RemoveProviderForDisplay(display, provider);
            provider.Dispose();
        });
    }

    /// <summary>Adds a resource directory to the display's icon theme.</summary>
    /// <remarks>The search path belongs to GTK's display icon theme; the resource remains scoped.</remarks>
    public void AddIconPath(string relativePath) =>
        AddIconPath(relativePath, GetDefaultDisplay());

    public void AddIconPath(string relativePath, Gdk.Display display)
    {
        ArgumentNullException.ThrowIfNull(display);
        VerifyAccess();
        var path = GetResourcePath(relativePath);
        var theme = Gtk.IconTheme.GetForDisplay(display);
        if (theme.GetResourcePath()?.Contains(path, StringComparer.Ordinal) != true)
            theme.AddResourcePath(path);
    }

    private static Gdk.Display GetDefaultDisplay() =>
        Gdk.Display.GetDefault() ?? throw new InvalidOperationException("No default Gdk.Display is available.");

    private static Assembly ResolveDefaultAssembly() =>
        Assembly.GetEntryAssembly() ?? typeof(ApplicationResources).Assembly;

    private static string ResolveDefaultPrefix(Assembly assembly) =>
        "/giral/" + (assembly.GetName().Name ?? "App");

    private void VerifyAccess()
    {
        lifetime.VerifyAccess();
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);
    }

    private string GetResourcePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (relativePath[0] == '/' || relativePath.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException("A resource path must be relative and cannot contain empty or traversal segments.", nameof(relativePath));
        return prefix + "/" + relativePath;
    }
}
