using System;

namespace Giral;

/// <summary>Declares a native zero-argument signal on a component.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class ComponentSignalAttribute : Attribute
{
    public ComponentSignalAttribute(string name) =>
        Name = name ?? throw new ArgumentNullException(nameof(name));

    /// <summary>The native GObject signal name.</summary>
    public string Name { get; }
}
