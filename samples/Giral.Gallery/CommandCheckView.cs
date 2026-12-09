using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Giral;

internal sealed class CommandCheckViewModel : INotifyPropertyChanged
{
    private bool showGrid;
    private ICommand? dynamicCommand;
    private int minValidTarget = 1;

    public CommandCheckViewModel(int tag)
    {
        Tag = tag;
        PickCommand = new ActionCommand<int>(
            id => PickedIds.Add(id),
            id => id >= minValidTarget);
    }

    public int Tag { get; }
    public int PingCount { get; private set; }
    public int AsyncCount { get; private set; }
    public int PlayToggleCount { get; private set; }
    public List<int> PickedIds { get; } = [];
    public ObservableCollection<string> MenuEntries { get; } = ["One", "Two"];

    public ICommand PickCommand { get; }

    public ICommand? DynamicCommand
    {
        get => dynamicCommand;
        set
        {
            if (ReferenceEquals(dynamicCommand, value)) return;
            dynamicCommand = value;
            OnPropertyChanged();
        }
    }

    [Action("view.show-grid")]
    public bool ShowGrid
    {
        get => showGrid;
        set
        {
            if (showGrid == value) return;
            showGrid = value;
            OnPropertyChanged();
        }
    }

    public void SetMinValidTarget(int min)
    {
        minValidTarget = min;
        ((ActionCommand<int>)PickCommand).RaiseCanExecuteChanged();
    }

    [Action("view.ping")]
    public void Ping() => PingCount++;

    [Action(
        "view.play-toggle",
        Title = "Play / Pause",
        Description = "Toggle media playback",
        Category = "Playback",
        CategoryOrder = 1,
        Order = 1,
        Shortcut = "space|k",
        ActiveOnly = true,
        AllowBareKeys = true,
        ContextGroup = "player")]
    public void TogglePlay() => PlayToggleCount++;

    [Action("view.run-async")]
    public async Task RunAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(120), ct);
        if (!ct.IsCancellationRequested)
            AsyncCount++;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

[View]
internal sealed partial class CommandCheckView(CommandCheckViewModel vm)
    : View<Gtk.Box, CommandCheckViewModel>(vm)
{
    internal Gtk.Entry EditorEntryControl => EditorEntry;
    internal Gtk.TextView EditorTextViewControl => EditorTextView;
    internal Gtk.Button PingButtonControl => PingButton;
    internal Gtk.Button TargetValidButtonControl => TargetValidButton;
    internal Gtk.Button TargetInvalidButtonControl => TargetInvalidButton;
    internal Gtk.ToggleButton GridToggleControl => GridToggleButton;
    internal Gio.Menu CheckMenuModel => CheckMenu;
    internal Gio.Menu DynamicItemsMenu => DynamicItemsSection;
    internal ActionScope ViewActionScope => Actions;

    protected override void OnViewModelBound()
    {
        BindMenuItems(
            DynamicItemsSection,
            ViewModel.MenuEntries,
            static (menu, label) => menu.Item(label, "view.ping"));
    }
}
