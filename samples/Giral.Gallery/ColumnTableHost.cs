using System.ComponentModel;
using System.Runtime.CompilerServices;
using Giral;

internal sealed class ColumnTableViewModel : INotifyPropertyChanged
{
    private IReadOnlyList<ProbeItem> items = [];
    private int minScore;

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<ProbeItem> Items
    {
        get => items;
        set { items = value; OnPropertyChanged(); }
    }

    public int MinScore
    {
        get => minScore;
        set { minScore = value; OnPropertyChanged(); }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

[View]
internal sealed partial class ColumnTableHost(ColumnTableViewModel viewModel) : View<Gtk.Box, ColumnTableViewModel>(viewModel)
{
    internal Gtk.ColumnView TableControl => TableView;
    internal Gtk.ColumnViewColumn NameColumnControl => NameColumn;
    internal Gtk.ColumnViewColumn ScoreColumnControl => ScoreColumn;
    internal ItemsBinding<ProbeItem>? Binding { get; private set; }

    protected override void OnViewModelBound()
    {
        Binding = BindItems(TableView)
            .ItemsSource(vm => vm.Items)
            .Key(item => item.Id)
            .Filter(vm => vm.MinScore, static (item, min) => item.Score >= min)
            .TextColumn(NameColumn, static i => i.Name,
                sortBy: static (a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal))
            .TextColumn(GroupColumn, static i => i.Group)
            .Column<ProbeCardView>(ScoreColumn, sortBy: static (a, b) => a.Score.CompareTo(b.Score))
            .Connect();
    }
}
