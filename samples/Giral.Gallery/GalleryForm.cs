using System.ComponentModel;
using System.Runtime.CompilerServices;

[Giral.ProjectModel("GalleryModels", "Form")]
public sealed class GalleryForm : INotifyPropertyChanged
{
    private string query = string.Empty;
    private int limit = 25;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Query
    {
        get => query;
        set
        {
            if (query == value)
                return;

            query = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Summary));
        }
    }

    public int Limit
    {
        get => limit;
        set
        {
            var clamped = Math.Clamp(value, 1, 100);
            if (limit == clamped)
                return;

            limit = clamped;
            OnPropertyChanged();
        }
    }

    public string Summary => $"Query: {Query}";

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
