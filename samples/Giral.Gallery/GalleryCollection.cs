using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Giral;

internal sealed class GalleryCollectionModel : INotifyPropertyChanged
{
    private readonly GalleryRecord[] initialRecords;
    private IReadOnlyList<GalleryRecord> records;
    private GalleryRecord? selectedRecord;
    private bool engineeringOnly;

    public GalleryCollectionModel()
    {
        initialRecords = Enumerable.Range(1, 2400)
            .Select(static id => new GalleryRecord(
                id,
                $"Record {id:D4}",
                (id % 4) switch
                {
                    0 => "Engineering",
                    1 => "Design",
                    2 => "Research",
                    _ => "Operations"
                },
                (id * 37) % 101))
            .ToArray();
        records = initialRecords;
        TogglePinCommand = new ActionCommand<GalleryRecord>(TogglePin, static record => record is not null);
    }

    public ICommand TogglePinCommand { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<GalleryRecord> Records
    {
        get => records;
        private set
        {
            if (ReferenceEquals(records, value)) return;
            records = value;
            OnPropertyChanged();
        }
    }

    public bool EngineeringOnly
    {
        get => engineeringOnly;
        set
        {
            if (engineeringOnly == value) return;
            engineeringOnly = value;
            OnPropertyChanged();
        }
    }

    public GalleryRecord? SelectedRecord
    {
        get => selectedRecord;
        set
        {
            if (ReferenceEquals(selectedRecord, value)) return;
            selectedRecord = value;
            OnPropertyChanged();
        }
    }

    public void Reset()
    {
        EngineeringOnly = false;
        Records = initialRecords;
    }

    public void ReplaceRecords()
    {
        EngineeringOnly = false;
        Records = Records
            .Select(static record => record with
            {
                Name = record.Name.StartsWith("Updated ", StringComparison.Ordinal)
                    ? record.Name
                    : $"Updated {record.Name}",
                Score = (record.Score + 19) % 101
            })
            .ToArray();
    }

    public void ToggleFilter() => EngineeringOnly = !EngineeringOnly;

    public void TogglePin(GalleryRecord record)
    {
        Records = Records
            .Select(item => item.Id == record.Id ? item with { Pinned = !item.Pinned } : item)
            .ToArray();
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
