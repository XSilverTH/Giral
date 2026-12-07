using System;

namespace Giral;

/// <summary>Marks a native GObject subclass as a Blueprint composite-template component.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ComponentAttribute : Attribute
{
    public ComponentAttribute()
    {
    }

    public ComponentAttribute(string file) => File = file ?? throw new ArgumentNullException(nameof(file));

    public ComponentAttribute(string file, string nativeNamespace, string nativeName)
        : this(file)
    {
        NativeNamespace = nativeNamespace ?? throw new ArgumentNullException(nameof(nativeNamespace));
        NativeName = nativeName ?? throw new ArgumentNullException(nameof(nativeName));
    }

    /// <summary>The Blueprint source file associated with this component, or <c>null</c> to use <c>{ClassName}.blp</c>.</summary>
    public string? File { get; set; }
    /// <summary>The GIR namespace for the registered native type, when explicitly specified.</summary>
    public string? NativeNamespace { get; set; }
    /// <summary>The GIR name for the registered native type, when explicitly specified.</summary>
    public string? NativeName { get; set; }
}
