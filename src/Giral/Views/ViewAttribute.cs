namespace Giral;

[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class ViewAttribute : Attribute
{
    public ViewAttribute() { }

    public ViewAttribute(string path) => Path = path;

    public string? Path { get; }

    public string? Root { get; set; }
}
