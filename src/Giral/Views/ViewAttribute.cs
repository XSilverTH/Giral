namespace Giral;

[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class ViewAttribute : Attribute
{
    public ViewAttribute() { }

    public ViewAttribute(string path) => Path = path;

    public string? Path { get; }

    public string? Root { get; set; }

    /// <summary>Generates a native <see cref="ViewHost"/> subclass and Blueprint metadata so this view can be composed directly in Blueprint.</summary>
    public bool Composable { get; set; }

    /// <summary>Sets the default <see cref="ViewHost.Lazy"/> state for generated hosts of this view.</summary>
    public bool Lazy { get; set; }

    /// <summary>Overrides the Blueprint/GIR namespace exported for this composable view.</summary>
    public string? NativeNamespace { get; set; }

    /// <summary>Overrides the Blueprint/GIR type name exported for this composable view.</summary>
    public string? NativeName { get; set; }
}
