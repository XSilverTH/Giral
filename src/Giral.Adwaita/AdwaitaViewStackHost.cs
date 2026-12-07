namespace Giral.Adwaita;

/// <summary>Adapts an Adwaita view stack to the navigation host contract.</summary>
public sealed class AdwaitaViewStackHost : INavigationHost
{
    private sealed class Relay(AdwaitaViewStackHost owner)
    {
        internal AdwaitaViewStackHost? Owner { get; set; } = owner;
        internal void Select(Gtk.SelectionModel sender, Gtk.SelectionModel.SelectionChangedSignalArgs args) => Owner?.OnSelectionChanged(sender, args);
    }
    private readonly Adw.ViewStack _stack;
    private readonly Gtk.SelectionModel _pages;
    private readonly Relay _relay;
    private readonly Dictionary<string, NavigationPage> _pagesById = new(StringComparer.Ordinal);
    private readonly Dictionary<Gtk.Widget, string> _idsBySlot = new();
    private bool _changingSelection;
    private bool _disposed;

    public AdwaitaViewStackHost(Adw.ViewStack stack)
    {
        _stack = stack ?? throw new ArgumentNullException(nameof(stack));
        _pages = stack.Pages;
        _relay = new Relay(this);
        _pages.OnSelectionChanged += _relay.Select;
    }

    public event Action<string>? Selected;

    public void Add(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (string.IsNullOrEmpty(page.Id))
            throw new ArgumentException("A navigation page must have an ID.", nameof(page));
        if (_pagesById.ContainsKey(page.Id))
            throw new ArgumentException($"A page with id '{page.Id}' already exists.", nameof(page));
        if (_idsBySlot.ContainsKey(page.Slot))
            throw new ArgumentException("The page slot is already hosted.", nameof(page));

        _pagesById.Add(page.Id, page);
        _idsBySlot.Add(page.Slot, page.Id);
        _changingSelection = true;
        try
        {
            _stack.AddTitled(page.Slot, page.Id, page.Title);
        }
        catch
        {
            _pagesById.Remove(page.Id);
            _idsBySlot.Remove(page.Slot);
            throw;
        }
        finally
        {
            _changingSelection = false;
        }

    }
    public void Show(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (!_pagesById.TryGetValue(page.Id, out var hosted) || !ReferenceEquals(hosted, page))
            throw new ArgumentException("The page has not been added to this host.", nameof(page));

        _changingSelection = true;
        try
        {
            _stack.VisibleChild = page.Slot;
        }
        finally
        {
            _changingSelection = false;
        }
    }

    public void Remove(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (!_pagesById.TryGetValue(page.Id, out var hosted) || !ReferenceEquals(hosted, page))
            return;

        _stack.Remove(page.Slot);
        _pagesById.Remove(page.Id);
        _idsBySlot.Remove(page.Slot);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _relay.Owner = null;
        List<Exception>? errors = null;
        try { _pages.OnSelectionChanged -= _relay.Select; }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        _changingSelection = true;
        try
        {
            foreach (var page in _pagesById.Values)
            {
                try { _stack.Remove(page.Slot); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            _pagesById.Clear();
            _idsBySlot.Clear();
        }
        finally
        {
            _changingSelection = false;
            Selected = null;
        }
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private void OnSelectionChanged(Gtk.SelectionModel sender, Gtk.SelectionModel.SelectionChangedSignalArgs args)
    {
        try
        {
            if (_disposed || _changingSelection || _stack.VisibleChild is not { } child)
                return;

            if (_idsBySlot.TryGetValue(child, out var id))
                Selected?.Invoke(id);
        }
        catch (Exception ex)
        {
            ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Navigation, "NativeSelect");
        }
    }
}

public static class AdwaitaViewStackExtensions
{
    public static DestinationSelector CreateSelector(this Adw.ViewStack stack, ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(context);
        return new DestinationSelector(context, new AdwaitaViewStackHost(stack));
    }
}
