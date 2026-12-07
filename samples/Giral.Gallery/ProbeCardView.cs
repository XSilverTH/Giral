using System.ComponentModel;
using System.Runtime.CompilerServices;
using Giral;

internal sealed class ProbeItem(int id, string name, string group, int score) : INotifyPropertyChanged
{
    private string name = name;
    private string group = group;
    private int score = score;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Id { get; } = id;

    public string Name
    {
        get => name;
        set
        {
            if (name == value) return;
            name = value;
            OnPropertyChanged();
        }
    }

    public string Group
    {
        get => group;
        set
        {
            if (group == value) return;
            group = value;
            OnPropertyChanged();
        }
    }

    public int Score
    {
        get => score;
        set
        {
            if (score == value) return;
            score = value;
            OnPropertyChanged();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

internal sealed class ProbeTracker
{
    public int CreatedCount;
    public int BoundCount;
    public int ActivatedCount;
    public int DeactivatedCount;
    public int RetiredCount;
    public int PermanentContextUpdates;
    public Func<ProbeItem, CancellationToken, ValueTask<Gdk.MemoryTexture?>>? AsyncLoader;
    public Action<CancellationToken>? OnBoundToken { get; set; }
    public readonly List<WeakReference<ProbeCardView>> Views = [];
}

[View]
internal sealed partial class ProbeCardView(ProbeTracker tracker) : View<Gtk.Box, ProbeItem>
{
    internal Gtk.Label PosControl => PosLabel;
    internal Gtk.Label NameControl => NameLabel;
    internal Gtk.Picture ThumbControl => ThumbPicture;
    internal Gtk.Button ActionControl => ActionButton;
    internal ItemContext? LiveItemContext => ItemContext;
    internal ProbeItem? BoundItem => HasViewModel ? ViewModel : null;

    protected override void OnInitialized()
    {
        Interlocked.Increment(ref tracker.CreatedCount);
        tracker.Views.Add(new WeakReference<ProbeCardView>(this));
        Lifetime.OnRetire(() => Interlocked.Increment(ref tracker.RetiredCount));

        if (ItemContext is { } ctx)
        {
            ViewBindings.Bind(PosLabel, l => l.Label_)
                .From(ctx, c => $"{c.DisplayIndex}/{c.Count}:{(c.IsSelected ? "S" : "-")}");
            ctx.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ItemContext.Position))
                    Interlocked.Increment(ref tracker.PermanentContextUpdates);
            };
        }
    }

    protected override void OnViewModelBound()
    {
        Interlocked.Increment(ref tracker.BoundCount);
        tracker.OnBoundToken?.Invoke(BindingLifetime.CancellationToken);

        Bind(NameLabel, l => l.Label_)
            .From(item => item.Name);

        if (tracker.AsyncLoader is { } loader)
        {
            Bind(ThumbPicture, p => p.Paintable)
                .FromAsync(item => item, (item, ct) => loader(item, ct))
                .PendingValue(null)
                .Owned();
        }
    }

    protected override void OnActivated() => Interlocked.Increment(ref tracker.ActivatedCount);

    protected override void OnDeactivated() => Interlocked.Increment(ref tracker.DeactivatedCount);
}
