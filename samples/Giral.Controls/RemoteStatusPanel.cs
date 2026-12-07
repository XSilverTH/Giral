using Giral;

namespace Giral.Controls;

[View(Composable = true)]
public sealed partial class RemoteStatusPanel(ICompositionSession session) : View<Gtk.Box>
{
    public ICompositionSession Session => session;
    public Gtk.Label StatusText => StatusLabel;
    public Gtk.Button TriggerButton => ActionButton;
    public int ActivatedCount { get; private set; }
    public int DeactivatedCount { get; private set; }

    protected override void OnInitialized()
    {
        UpdateLabel();
        session.Changed += OnSessionChanged;
        Lifetime.OnRetire(() => session.Changed -= OnSessionChanged);
    }

    protected override void OnActivated() => ActivatedCount++;

    protected override void OnDeactivated() => DeactivatedCount++;

    private void OnActionClicked() => session.RecordEvent("remote-assembly");

    private void OnSessionChanged(object? sender, EventArgs e) => UpdateLabel();

    private void UpdateLabel() =>
        StatusLabel.SetLabel($"Remote[{session.SessionId}]: {session.EventCount}");
}
