namespace Giral;

/// <summary>Declares a managed model to be projected as a native GObject type.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class ProjectModelAttribute : Attribute
{
    public ProjectModelAttribute()
    {
    }

    public ProjectModelAttribute(string modelName) =>
        ModelName = modelName ?? throw new ArgumentNullException(nameof(modelName));

    public ProjectModelAttribute(string modelNamespace, string modelName)
    {
        ModelNamespace = modelNamespace ?? throw new ArgumentNullException(nameof(modelNamespace));
        ModelName = modelName ?? throw new ArgumentNullException(nameof(modelName));
    }

    public ProjectModelAttribute(Type modelType, string modelNamespace, string modelName)
    {
        ModelType = modelType ?? throw new ArgumentNullException(nameof(modelType));
        ModelNamespace = modelNamespace ?? throw new ArgumentNullException(nameof(modelNamespace));
        ModelName = modelName ?? throw new ArgumentNullException(nameof(modelName));
    }

    public Type? ModelType { get; }

    public string? ModelNamespace { get; set; }

    public string? ModelName { get; set; }

    public string? NativeNamespace
    {
        get => ModelNamespace;
        set => ModelNamespace = value;
    }

    public string? NativeName
    {
        get => ModelName;
        set => ModelName = value;
    }
}
