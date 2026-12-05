namespace Giral;

/// <summary>Declares a managed model to be projected as a native GObject type.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class ProjectModelAttribute(Type modelType, string modelNamespace, string modelName) : Attribute
{
    public Type ModelType { get; } = modelType ?? throw new ArgumentNullException(nameof(modelType));
    public string ModelNamespace { get; } = modelNamespace ?? throw new ArgumentNullException(nameof(modelNamespace));
    public string ModelName { get; } = modelName ?? throw new ArgumentNullException(nameof(modelName));
}
