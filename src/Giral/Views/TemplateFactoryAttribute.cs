namespace Giral;

/// <summary>Marks a Blueprint-backed item template view to also emit a native <see cref="Gtk.SignalListItemFactory"/> subclass.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class TemplateFactoryAttribute : Attribute
{
    public TemplateFactoryAttribute()
    {
    }

    public TemplateFactoryAttribute(string nativeName) =>
        NativeName = nativeName ?? throw new ArgumentNullException(nameof(nativeName));

    public TemplateFactoryAttribute(string nativeNamespace, string nativeName)
    {
        NativeNamespace = nativeNamespace ?? throw new ArgumentNullException(nameof(nativeNamespace));
        NativeName = nativeName ?? throw new ArgumentNullException(nameof(nativeName));
    }

    public string? NativeNamespace { get; set; }
    public string? NativeName { get; set; }
}
