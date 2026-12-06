using Gtk;

namespace Giral;

/// <summary>Hosts navigation pages in a borrowed GTK stack.</summary>
public sealed class GtkStackNavigationHost : INavigationHost
{
    private sealed class Relay(GtkStackNavigationHost owner)
    {
        internal GtkStackNavigationHost? Owner { get; set; } = owner;
        internal void Notify(GObject.Object sender, GObject.Object.NotifySignalArgs args) => Owner?.OnStackNotify();
    }
    private readonly Stack _stack;
    private readonly Relay _relay;
    private readonly Dictionary<string, NavigationPage> _pages = new(StringComparer.Ordinal);
    private bool _disposed;

    public GtkStackNavigationHost(Stack stack)
    {
        _stack = stack ?? throw new ArgumentNullException(nameof(stack));
        _relay = new Relay(this);
        GObject.Object.NotifySignal.Connect(_stack, _relay.Notify, detail: "visible-child");
    }

    public event Action<string>? Selected;

    public void Add(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (string.IsNullOrEmpty(page.Id))
            throw new ArgumentException("A navigation page must have an ID.", nameof(page));
        if (page.Slot is null)
            throw new ArgumentException("A navigation page must have a slot.", nameof(page));
        if (_pages.ContainsKey(page.Id))
            throw new ArgumentException($"A page with ID '{page.Id}' is already hosted.", nameof(page));

        if (page.Slot.GetParent() is not null)
            throw new ArgumentException("The page slot is already hosted.", nameof(page));

        _pages.Add(page.Id, page);
        try
        {
            _stack.AddTitled(page.Slot, page.Id, page.Title);
        }
        catch
        {
            _pages.Remove(page.Id);
            throw;
        }
    }

    public void Show(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (!_pages.TryGetValue(page.Id, out var hosted) || !ReferenceEquals(hosted, page))
            throw new ArgumentException("The page is not hosted by this navigation host.", nameof(page));

        _stack.SetVisibleChild(page.Slot);
    }

    public void Remove(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (!_pages.TryGetValue(page.Id, out var hosted) || !ReferenceEquals(hosted, page))
            return;

        _stack.Remove(page.Slot);
        _pages.Remove(page.Id);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _relay.Owner = null;
        GObject.Object.NotifySignal.Disconnect(_stack, _relay.Notify);
        foreach (var page in _pages.Values)
            _stack.Remove(page.Slot);
        _pages.Clear();
        Selected = null;
    }

    private void OnStackNotify()
    {
        if (!_disposed && _stack.GetVisibleChildName() is { } id && _pages.ContainsKey(id))
            Selected?.Invoke(id);
    }
}
