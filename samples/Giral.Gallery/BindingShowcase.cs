using System.ComponentModel;
using System.Runtime.CompilerServices;
using Giral;
using Giral.Adwaita;
using Giral.Controls;
using Microsoft.Extensions.DependencyInjection;

internal enum GalleryTheme
{
    System,
    Light,
    Dark
}

internal sealed class AccountSettings : INotifyPropertyChanged
{
    private string displayName = "Ada Lovelace";
    private string apiKey = "dev-key-001";
    private string workspacePath = "/var/tmp";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string DisplayName
    {
        get => displayName;
        set => SetField(ref displayName, value);
    }

    public string ApiKey
    {
        get => apiKey;
        set => SetField(ref apiKey, value);
    }

    public string WorkspacePath
    {
        get => workspacePath;
        set => SetField(ref workspacePath, value);
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

internal sealed class AppearanceSettings : INotifyPropertyChanged
{
    private GalleryTheme theme = GalleryTheme.System;
    private int opacityPercent = 90;

    public event PropertyChangedEventHandler? PropertyChanged;

    public GalleryTheme Theme
    {
        get => theme;
        set => SetField(ref theme, value);
    }

    public int OpacityPercent
    {
        get => opacityPercent;
        set
        {
            var clamped = Math.Clamp(value, 10, 100);
            SetField(ref opacityPercent, clamped);
        }
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

internal sealed class PreferencesModel : INotifyPropertyChanged
{
    private AccountSettings account = new();
    private AppearanceSettings appearance = new();
    private bool notificationsEnabled = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public AccountSettings Account
    {
        get => account;
        set
        {
            if (ReferenceEquals(account, value)) return;
            account = value;
            OnPropertyChanged();
        }
    }

    public AppearanceSettings Appearance
    {
        get => appearance;
        set
        {
            if (ReferenceEquals(appearance, value)) return;
            appearance = value;
            OnPropertyChanged();
        }
    }

    public bool NotificationsEnabled
    {
        get => notificationsEnabled;
        set
        {
            if (notificationsEnabled == value) return;
            notificationsEnabled = value;
            OnPropertyChanged();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

[View(Composable = true)]
internal sealed partial class PreferencesView(PreferencesModel model) : View<Gtk.Box, PreferencesModel>(model)
{
    private BindingHandle? apiKeyBinding;

    internal Adw.EntryRow DisplayNameControl => DisplayNameRow;
    internal Adw.SwitchRow NotificationsControl => NotificationsRow;
    internal Adw.SpinRow OpacityControl => OpacityRow;
    internal Adw.ComboRow ThemeControl => ThemeRow;
    internal Adw.EntryRow ApiKeyControl => ApiKeyRow;
    internal Adw.EntryRow WorkspacePathControl => WorkspacePathRow;
    internal Gtk.Spinner PathCheckSpinnerControl => PathCheckSpinner;
    internal Gtk.Label ValidationControl => ValidationLabel;
    internal Gtk.Label PathValidationControl => PathValidationLabel;
    internal Gtk.Label SummaryControl => SummaryLabel;

    protected override void OnViewModelBound()
    {
        Bind(DisplayNameRow, r => r.Text_)
            .From(vm => vm.Account.DisplayName)
            .TwoWay()
            .Validate(name => !string.IsNullOrWhiteSpace(name), "Display name is required")
            .ValidationStyle()
            .ValidationTo(ValidationLabel, l => l.Label_, error => error ?? "Preferences valid");

        Bind(WorkspacePathRow, r => r.Text_)
            .From(vm => vm.Account.WorkspacePath)
            .TwoWay()
            .Validate(path => !string.IsNullOrWhiteSpace(path), "Path is required")
            .ValidateAsync(ValidateWorkspacePathAsync, TimeSpan.FromMilliseconds(120))
            .ValidatingTo(PathCheckSpinner, s => s.Spinning)
            .ValidationStyle()
            .ValidationTo(PathValidationLabel, l => l.Label_, error => error ?? "Path verified");

        Bind(NotificationsRow, r => r.Active)
            .From(vm => vm.NotificationsEnabled)
            .TwoWay();

        Bind(OpacityRow, r => r.Value)
            .From(vm => vm.Appearance.OpacityPercent)
            .TwoWay()
            .Convert(static pct => (double)pct, static val => (int)Math.Round(val));

        Bind(ThemeRow.AsEnum<GalleryTheme>(FormatTheme))
            .From(vm => vm.Appearance.Theme)
            .TwoWay();

        apiKeyBinding = Bind(ApiKeyRow, r => r.Text_)
            .From(vm => vm.Account.ApiKey)
            .TwoWay()
            .OnExplicitUpdate()
            .Connect();

        Bind(SummaryLabel, l => l.Label_)
            .From(vm => $"{vm.Account.DisplayName} · {FormatTheme(vm.Appearance.Theme)} · {vm.Appearance.OpacityPercent}% · {(vm.NotificationsEnabled ? "Alerts on" : "Muted")}");
    }

    internal void ApplyApiKey() => apiKeyBinding?.UpdateSource();

    private void OnApplyApiKey() => ApplyApiKey();

    private static async ValueTask<string?> ValidateWorkspacePathAsync(string path, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(40), cancellationToken);
        return path.StartsWith('/') ? null : "Path must be absolute (start with '/')";
    }

    private static string FormatTheme(GalleryTheme theme) => theme switch
    {
        GalleryTheme.System => "Follow System",
        GalleryTheme.Light => "Light Mode",
        GalleryTheme.Dark => "Dark Mode",
        _ => theme.ToString()
    };
}

internal sealed record TrackSnapshot(string Title, string Artist, TimeSpan Duration);

internal sealed record PlayerPresentationState(
    TrackSnapshot? CurrentTrack,
    TimeSpan Position,
    bool IsPlaying,
    double Volume);

[View(Composable = true)]
internal sealed partial class PlayerView(PlayerPresentationState initial)
    : View<Gtk.Box, PlayerPresentationState>(initial)
{
    internal Gtk.Label NowPlayingControl => NowPlayingLabel;
    internal Gtk.Label TitleControl => TrackTitleLabel;
    internal Gtk.Label ArtistControl => TrackArtistLabel;
    internal Gtk.Label PositionControl => PositionLabel;
    internal Gtk.Label DurationControl => DurationLabel;
    internal Gtk.Label PlayingBadgeControl => PlayingBadge;
    internal Gtk.ProgressBar ProgressControl => ProgressBar;

    protected override void OnViewModelBound()
    {
        Bind(NowPlayingLabel, l => l.Label_)
            .From(vm => vm.CurrentTrack is { } track
                ? $"{(vm.IsPlaying ? "Playing" : "Paused")}: {track.Title} — {track.Artist}"
                : "Player idle");

        Bind(TrackTitleLabel, l => l.Label_)
            .From(vm => vm.CurrentTrack!.Title)
            .Fallback("No track");

        Bind(TrackArtistLabel, l => l.Label_)
            .From(vm => vm.CurrentTrack!.Artist)
            .Fallback("Unknown artist");

        Bind(PositionLabel, l => l.Label_)
            .From(vm => vm.Position)
            .Convert(FormatDuration);

        Bind(DurationLabel, l => l.Label_)
            .From(vm => vm.CurrentTrack!.Duration)
            .Convert(FormatDuration)
            .Fallback("--:--");

        Bind(PlayingBadge, w => w.Visible)
            .From(vm => vm.IsPlaying);

        Bind(ProgressBar, p => p.Fraction)
            .From(vm => vm.CurrentTrack is { Duration.Ticks: > 0 } track
                ? Math.Clamp((double)vm.Position.Ticks / track.Duration.Ticks, 0d, 1d)
                : 0d);

        Bind(ProgressBar, p => p.Text)
            .From(vm => vm.CurrentTrack is { } track
                ? $"{FormatDuration(vm.Position)} / {FormatDuration(track.Duration)} · Vol {vm.Volume:P0}"
                : "Idle");
    }

    internal static string FormatDuration(TimeSpan value) =>
        value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:D2}:{value.Seconds:D2}"
            : $"{value.Minutes}:{value.Seconds:D2}";
}

internal sealed class InspectorItem(string name, string category, int score) : INotifyPropertyChanged
{
    private string name = name;
    private string category = category;
    private int score = score;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name
    {
        get => name;
        set
        {
            if (name == value) return;
            name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    public string Category
    {
        get => category;
        set
        {
            if (category == value) return;
            category = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Category)));
        }
    }

    public int Score
    {
        get => score;
        set
        {
            if (score == value) return;
            score = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Score)));
        }
    }
}

[View(Composable = true)]
internal sealed partial class InspectorCardView(InspectorItem? initial = null)
    : View<Gtk.Box, InspectorItem?>(initial)
{
    internal Gtk.Label TitleControl => InspectorTitle;
    internal Gtk.Label DetailControl => InspectorDetail;

    protected override void OnViewModelBound()
    {
        Bind(InspectorTitle, l => l.Label_)
            .From(vm => vm!.Name)
            .Fallback("No item selected");

        Bind(InspectorDetail, l => l.Label_)
            .From(vm => vm is not null ? $"{vm.Category} · score {vm.Score}" : "Pick an item to inspect")
            .Fallback("Pick an item to inspect");
    }
}

internal sealed class ShowcaseViewModel : INotifyPropertyChanged
{
    private InspectorItem? selectedItem;

    public event PropertyChangedEventHandler? PropertyChanged;

    public InspectorItem? SelectedItem
    {
        get => selectedItem;
        set
        {
            if (ReferenceEquals(selectedItem, value)) return;
            selectedItem = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedItem)));
        }
    }
}

[View]
internal sealed partial class ShowcaseWindow(
    ShowcaseViewModel showcaseModel,
    PlayerPresentationState initialPlayerState) : Window<Adw.Window>, IFeatureScope
{
    private readonly InspectorItem[] items =
    [
        new("Signal Pipeline", "Core", 98),
        new("Blueprint Compiler", "Tooling", 94),
        new("NativeAOT Publish", "Runtime", 99)
    ];

    private PlayerPresentationState playerState = initialPlayerState;
    private int trackStep;

    internal ShowcaseViewModel ShowcaseModel => showcaseModel;
    internal Giral.Generated.GiralGallery.InspectorCardViewHost InspectorHostControl => InspectorCardHost;
    internal Giral.Generated.GiralGallery.PlayerViewHost PlayerHostControl => PlayerViewHost;

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<PreferencesModel>();
        services.AddScoped<ShowcaseViewModel>();
        services.AddScoped<MediaBrowserViewModel>();
        services.AddScoped(static _ => new PlayerPresentationState(
            new TrackSnapshot("First Light", "Giral Ensemble", TimeSpan.FromSeconds(185)),
            TimeSpan.FromSeconds(42),
            IsPlaying: true,
            Volume: 0.75));
    }

    protected override void OnInitialized()
    {
        showcaseModel.SelectedItem = items[0];
        Bind(ItemPicker.AsSelection(items, item => item.Name))
            .From(showcaseModel, m => m.SelectedItem)
            .TwoWay();

        Bind(InspectorCardHost).From(showcaseModel, m => m.SelectedItem);

        var illustration = new AnimatedImage(OrbitPicture);
        Lifetime.OnRetire(illustration.Dispose);
        illustration.PlaybackFailed += (_, error) => ShowOrbitError(error);
        Lifetime.Run(async token =>
        {
            try { await illustration.LoadAsync(Path.Combine(AppContext.BaseDirectory, "Animations", "orbit.webp"), token); }
            catch (Exception error) when (!token.IsCancellationRequested) { ShowOrbitError(error); }
        });
    }

    private void ShowOrbitError(Exception error)
    {
        OrbitError.SetLabel($"Could not play the illustration: {error.Message}");
        OrbitError.SetVisible(true);
    }

    private void OnNextTrack()
    {
        trackStep++;
        playerState = trackStep % 2 == 1
            ? new PlayerPresentationState(
                new TrackSnapshot("Midnight Build", "Roslyn Quartet", TimeSpan.FromSeconds(240)),
                TimeSpan.FromSeconds(120),
                IsPlaying: true,
                Volume: 0.85)
            : new PlayerPresentationState(
                new TrackSnapshot("First Light", "Giral Ensemble", TimeSpan.FromSeconds(185)),
                TimeSpan.FromSeconds(42),
                IsPlaying: true,
                Volume: 0.75);
        PlayerViewHost.ViewModel = playerState;
    }

    private void OnTogglePlay()
    {
        playerState = playerState with { IsPlaying = !playerState.IsPlaying };
        PlayerViewHost.ViewModel = playerState;
    }

    private void OnClearTrack()
    {
        playerState = playerState with { CurrentTrack = null, IsPlaying = false, Position = TimeSpan.Zero };
        PlayerViewHost.ViewModel = playerState;
    }
}
