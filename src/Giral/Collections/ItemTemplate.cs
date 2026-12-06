namespace Giral;

/// <summary>Creates and binds a widget for one item in a GTK item view.</summary>
public sealed record ItemTemplate<T, TWidget>(
    Func<TWidget> Create,
    Action<TWidget, ItemContext<T>> Bind)
    where T : class
    where TWidget : Gtk.Widget;

/// <summary>The item and activation lifetime for one factory binding.</summary>
public sealed class ItemContext<T> where T : class
{
    private Func<uint>? position;
    private T? item;

    internal ItemContext(T item, Func<uint> position, LifetimeScope lifetime)
    {
        this.item = item;
        this.position = position;
        Lifetime = lifetime;
    }

    public T Item => item ?? throw new ObjectDisposedException(nameof(ItemContext<T>));

    public uint Position => position?.Invoke() ?? throw new ObjectDisposedException(nameof(ItemContext<T>));

    public LifetimeScope Lifetime { get; }

    public CancellationToken CancellationToken => Lifetime.CancellationToken;

    internal void Clear()
    {
        item = null;
        position = null;
    }
}
