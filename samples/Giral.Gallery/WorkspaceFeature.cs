using System.ComponentModel;
using System.Runtime.CompilerServices;
using Giral;
using Giral.Controls;
using Microsoft.Extensions.DependencyInjection;

internal sealed class WorkspaceAppRegistry
{
    private int nextId;
    public string NextSessionId() => $"ws-{Interlocked.Increment(ref nextId)}";
}

internal sealed class WorkspaceWindowCounter
{
    public int TotalEvents { get; private set; }
    public void Increment() => TotalEvents++;
}

internal sealed class WorkspaceSession(
    WorkspaceAppRegistry appRegistry,
    WorkspaceWindowCounter windowCounter) : ICompositionSession, INotifyPropertyChanged, IAsyncDisposable
{
    private int eventCount;
    private string lastMessage = "ready";

    public string SessionId { get; } = appRegistry.NextSessionId();
    public WorkspaceAppRegistry AppRegistry => appRegistry;
    public WorkspaceWindowCounter WindowCounter => windowCounter;
    public bool Disposed { get; private set; }

    public int EventCount
    {
        get => eventCount;
        private set
        {
            if (eventCount == value) return;
            eventCount = value;
            OnPropertyChanged();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public string LastMessage
    {
        get => lastMessage;
        private set
        {
            if (lastMessage == value) return;
            lastMessage = value;
            OnPropertyChanged();
        }
    }

    public event EventHandler? Changed;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void RecordEvent(string source)
    {
        windowCounter.Increment();
        LastMessage = $"{SessionId}:{source}";
        EventCount++;
    }

    public async ValueTask DisposeAsync()
    {
        await Task.Yield();
        Disposed = true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

[View(Composable = true)]
internal sealed partial class PlayerWorkspaceView(
    WorkspaceSession session,
    WorkspaceWindowCounter windowCounter,
    WorkspaceAppRegistry appRegistry) : View<Gtk.Box>, IFeatureScope
{
    public WorkspaceSession Session => session;
    public WorkspaceWindowCounter WindowCounter => windowCounter;
    public WorkspaceAppRegistry AppRegistry => appRegistry;
    public Giral.Generated.GiralGallery.WorkspaceSurfaceViewHost Surface => SurfaceHost;
    public Giral.Generated.GiralGallery.WorkspaceInspectorViewHost Inspector => LazyInspector;
    public NativeHostCard TemplateCardControl => TemplateCard;
    public Gtk.Overlay OverlayControl => WorkspaceOverlay;
    public int ActivatedCount { get; private set; }
    public int DeactivatedCount { get; private set; }

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<WorkspaceSession>();
        services.AddScoped<ICompositionSession>(static sp => sp.GetRequiredService<WorkspaceSession>());
    }

    protected override void OnInitialized()
    {
        Bind(WorkspaceTitle, l => l.Label_)
            .From(session, s => $"Workspace {s.SessionId} · events: {s.EventCount} ({s.LastMessage})");
    }

    protected override void OnActivated() => ActivatedCount++;

    protected override void OnDeactivated() => DeactivatedCount++;

    private void OnLoadInspector() => _ = LazyInspector.LoadAsync();

    private void OnSwapInspector() => _ = LazyInspector.ShowAsync<AlternateInspectorView>();
}

[View(Composable = true)]
internal sealed partial class WorkspaceSurfaceView(WorkspaceSession session) : View<Gtk.Box>
{
    public WorkspaceSession Session => session;
    public Gtk.Label SurfaceStatus => SurfaceLabel;
    internal LifetimeScope ViewLifetime => Lifetime;
    public int ActivatedCount { get; private set; }
    public int DeactivatedCount { get; private set; }

    protected override void OnInitialized()
    {
        Bind(SurfaceLabel, l => l.Label_)
            .From(session, s => $"Surface[{s.SessionId}]: {s.LastMessage}");
    }

    protected override void OnActivated() => ActivatedCount++;

    protected override void OnDeactivated() => DeactivatedCount++;
}

[View(Composable = true)]
internal sealed partial class WorkspaceBadgeView(WorkspaceSession session) : View<Gtk.Box>
{
    public WorkspaceSession Session => session;
    public Gtk.Label BadgeText => BadgeLabel;

    protected override void OnInitialized()
    {
        Bind(BadgeLabel, l => l.Label_)
            .From(session, s => $"NestedBadge[{s.SessionId}]: {s.EventCount}");
    }
}

[View(Composable = true)]
internal sealed partial class WorkspaceControlsView(WorkspaceSession session) : View<Gtk.Box>
{
    public WorkspaceSession Session => session;
    public Gtk.Button PingControl => PingButton;

    private void OnPingClicked() => session.RecordEvent("controls");
}

[View(Composable = true)]
internal sealed partial class WorkspaceInspectorView(WorkspaceSession session) : View<Gtk.Box>
{
    public WorkspaceSession Session => session;
    public Gtk.Label InspectorText => InspectorLabel;
    public int ActivatedCount { get; private set; }
    public int DeactivatedCount { get; private set; }

    protected override void OnInitialized()
    {
        Bind(InspectorLabel, l => l.Label_)
            .From(session, s => $"Inspector[{s.SessionId}]: {s.EventCount}");
    }

    protected override void OnActivated() => ActivatedCount++;

    protected override void OnDeactivated() => DeactivatedCount++;
}

[View(Composable = true)]
internal sealed partial class AlternateInspectorView(WorkspaceSession session) : View<Gtk.Box>
{
    public WorkspaceSession Session => session;
    public Gtk.Label AlternateText => AlternateLabel;
    public int ActivatedCount { get; private set; }
    public int DeactivatedCount { get; private set; }

    protected override void OnInitialized()
    {
        Bind(AlternateLabel, l => l.Label_)
            .From(session, s => $"Alternate[{s.SessionId}]: {s.EventCount}");
    }

    protected override void OnActivated() => ActivatedCount++;

    protected override void OnDeactivated() => DeactivatedCount++;
}

[View(Composable = true)]
internal sealed partial class DualWorkspaceView : View<Gtk.Box>
{
    public Giral.Generated.GiralGallery.PlayerWorkspaceViewHost Primary => PrimaryWorkspace;
    public Giral.Generated.GiralGallery.PlayerWorkspaceViewHost Secondary => SecondaryWorkspace;
}
