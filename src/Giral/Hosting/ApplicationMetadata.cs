namespace Giral;

/// <summary>Immutable display metadata for an application.</summary>
public sealed record ApplicationMetadata
{
    public ApplicationMetadata(string applicationName, string? version = null, string? iconId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        ApplicationName = applicationName;
        Version = version;
        IconId = iconId;
    }

    public string ApplicationName { get; }
    public string? Version { get; }
    public string? IconId { get; }
}
