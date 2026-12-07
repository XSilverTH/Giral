namespace Giral.Controls;

/// <summary>Shared contextual session contract consumed across assemblies via constructor injection.</summary>
public interface ICompositionSession
{
    string SessionId { get; }
    int EventCount { get; }
    event EventHandler? Changed;
    void RecordEvent(string source);
}
