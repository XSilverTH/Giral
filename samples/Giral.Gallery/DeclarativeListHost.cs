using Giral;

[View]
internal sealed partial class DeclarativeListHost(GalleryCollectionModel catalog) : View<Gtk.Box, GalleryCollectionModel>(catalog)
{
    internal Gtk.ListView ListControl => DeclarativeList;
    internal ItemsBinding<GalleryRecord>? Binding { get; private set; }

    protected override void OnViewModelBound()
    {
        Binding = BindItems(DeclarativeList)
            .ItemsSource(vm => vm.Records)
            .Key(r => r.Id)
            .Action("toggle-pin", ViewModel.TogglePin)
            .Connect();
    }
}
