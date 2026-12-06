using System;

namespace Giral;

/// <summary>Declares a native GObject property on a component.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class ComponentPropertyAttribute : Attribute
{
    public ComponentPropertyAttribute(string nativeName) =>
        NativeName = nativeName ?? throw new ArgumentNullException(nameof(nativeName));

    /// <summary>The native GObject property name.</summary>
    public string NativeName { get; }

    /// <summary>Whether GObject applies this property during object construction.</summary>
    public bool Construct { get; set; }
}
