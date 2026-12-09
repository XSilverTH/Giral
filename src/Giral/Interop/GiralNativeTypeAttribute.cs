using System.ComponentModel;

namespace Giral.Internal;

/// <summary>Identifies the generated/native kind exported by an assembly for Blueprint and Roslyn tooling.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum GiralNativeTypeKind
{
    Component = 0,
    Projection = 1,
    TemplateFactory = 2,
    ViewHost = 3
}

/// <summary>Assembly-level metadata emitted by <c>Giral.Generator</c> so downstream projects discover native types at design time.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class GiralNativeTypeAttribute(
    string girNamespace,
    string girName,
    string nativeType,
    string managedType,
    GiralNativeTypeKind kind) : Attribute
{
    public string GirNamespace { get; } = girNamespace;
    public string GirName { get; } = girName;
    public string NativeType { get; } = nativeType;
    public string ManagedType { get; } = managedType;
    public GiralNativeTypeKind Kind { get; } = kind;
}
