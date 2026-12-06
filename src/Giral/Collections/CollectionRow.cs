namespace Giral;

[GObject.Subclass<GObject.Object>("GiralCollectionRow")]
internal sealed partial class CollectionRow : GObject.Object
{
    internal object Item { get; private set; } = null!;

    internal event Action? Changed;

    internal static CollectionRow Create(object item)
    {
        var row = NewWithProperties([]);
        row.Item = item;
        return row;
    }

    internal void SetItem(object item) => Item = item;

    internal void NotifyChanged() => Changed?.Invoke();

    internal void Clear()
    {
        Changed = null;
        Item = null!;
    }
}
