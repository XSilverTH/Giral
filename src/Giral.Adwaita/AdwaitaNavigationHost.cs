using Adw;
using Giral;

namespace Giral.Adwaita;

/// <summary>Adapts an <see cref="NavigationView"/> to the managed navigation host contract.</summary>
public sealed class AdwaitaNavigationHost : INavigationHost
{
    private sealed record PageEntry(NavigationPage Model, Adw.NavigationPage Native);
    private sealed class Relay(AdwaitaNavigationHost owner)
    {
        internal AdwaitaNavigationHost? Owner { get; set; } = owner;
        internal void Notify(GObject.Object sender, GObject.Object.NotifySignalArgs args) => Owner?.HandleSelection();
    }

    private readonly NavigationView _view;
    private readonly Gio.ListModel _stack;
    private readonly Relay _relay;
    private readonly Dictionary<string, PageEntry> _pages = new(StringComparer.Ordinal);
    private bool _changing;
    private bool _disposed;

    public AdwaitaNavigationHost(NavigationView view)
    {
        _view = view ?? throw new ArgumentNullException(nameof(view));
        _stack = view.GetNavigationStack();
        if (_stack.GetNItems() != 0)
            throw new ArgumentException("The navigation view must start with an empty history.", nameof(view));
        _relay = new Relay(this);
        GObject.Object.NotifySignal.Connect(view, _relay.Notify, detail: "visible-page");
    }

    /// <inheritdoc />
    public event Action<string>? Selected;

    /// <inheritdoc />
    public void Add(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (_pages.ContainsKey(page.Id))
            throw new ArgumentException($"A page with id '{page.Id}' is already registered.", nameof(page));

        var native = Adw.NavigationPage.New(page.Slot, page.Title);
        native.Tag = page.Id;
        _pages.Add(page.Id, new PageEntry(page, native));
        _view.Add(native);
    }

    /// <inheritdoc />
    public void Show(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (!_pages.TryGetValue(page.Id, out var entry) || !ReferenceEquals(entry.Model, page))
            throw new ArgumentException("The page has not been added to this host.", nameof(page));

        if (ReferenceEquals(_view.VisiblePage, entry.Native))
            return;

        _changing = true;
        try
        {
            for (uint index = 0, count = _stack.GetNItems(); index < count; ++index)
            {
                if (!ReferenceEquals(_stack.GetObject(index), entry.Native))
                    continue;
                _view.PopToPage(entry.Native);
                return;
            }
            _view.Push(entry.Native);
        }
        finally
        {
            _changing = false;
        }
    }

    /// <inheritdoc />
    public void Remove(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (!_pages.TryGetValue(page.Id, out var entry) || !ReferenceEquals(entry.Model, page))
            return;

        _changing = true;
        try
        {
            _view.Remove(entry.Native);
            _pages.Remove(page.Id);
        }
        finally
        {
            _changing = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _relay.Owner = null;
        List<Exception>? errors = null;
        try { GObject.Object.NotifySignal.Disconnect(_view, _relay.Notify); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        _changing = true;
        try
        {
            try { _view.ReplaceWithTags([]); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
            foreach (var entry in _pages.Values)
            {
                try { _view.Remove(entry.Native); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            _pages.Clear();
        }
        finally
        {
            _changing = false;
            Selected = null;
        }
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private void HandleSelection()
    {
        try
        {
            if (_disposed || _changing)
                return;

            var visible = _view.GetVisiblePage();
            if (visible?.Tag is { } id && _pages.ContainsKey(id))
                Selected?.Invoke(id);
        }
        catch (Exception ex)
        {
            ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Navigation, "NativeSelect");
        }
    }
}

public static class AdwaitaNavigationExtensions
{
    public static NavigationController CreateNavigation(this NavigationView view, ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(context);
        return new NavigationController(context, new AdwaitaNavigationHost(view));
    }
}
