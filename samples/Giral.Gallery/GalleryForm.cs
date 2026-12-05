using System.ComponentModel;
using System.Runtime.CompilerServices;

public sealed class GalleryForm : INotifyPropertyChanged
{
    private string query = string.Empty;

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

    public string Summary => $"Query: {Query}";

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
