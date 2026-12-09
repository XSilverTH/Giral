namespace Giral.Adwaita;

/// <summary>Adapts an Adwaita <see cref="Adw.ViewStack"/> to the navigation host contract, exposing native <see cref="Adw.ViewStackPage"/> metadata.</summary>
public sealed class AdwaitaViewStackHost : INavigationHost
{
    private sealed class Relay(AdwaitaViewStackHost owner)
    {
        internal AdwaitaViewStackHost? Owner { get; set; } = owner;
        internal void Select(Gtk.SelectionModel sender, Gtk.SelectionModel.SelectionChangedSignalArgs args) => Owner?.OnSelectionChanged(sender, args);
    }

    private sealed record Entry(NavigationPage Page, Adw.ViewStackPage NativePage);

    private readonly Adw.ViewStack _stack;
    private readonly Gtk.SelectionModel _pages;
    private readonly Relay _relay;
    private readonly Dictionary<string, Entry> _entriesById = new(StringComparer.Ordinal);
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

    public Adw.ViewStack Stack => _stack;

    public event Action<string>? Selected;

    public bool TryGetPage(string id, out Adw.ViewStackPage? page)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (_entriesById.TryGetValue(id, out var entry))
        {
            page = entry.NativePage;
            return true;
        }
        page = null;
        return false;
    }

    public Adw.ViewStackPage GetPage(string id) =>
        TryGetPage(id, out var page) && page is not null
            ? page
            : throw new KeyNotFoundException($"No view stack page with id '{id}' is registered.");

    public void Add(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (string.IsNullOrEmpty(page.Id))
            throw new ArgumentException("A navigation page must have an ID.", nameof(page));
        if (_entriesById.ContainsKey(page.Id))
            throw new ArgumentException($"A page with id '{page.Id}' already exists.", nameof(page));
        if (_idsBySlot.ContainsKey(page.Slot))
            throw new ArgumentException("The page slot is already hosted.", nameof(page));

        _changingSelection = true;
        try
        {
            var nativePage = !string.IsNullOrWhiteSpace(page.IconName)
                ? _stack.AddTitledWithIcon(page.Slot, page.Id, page.Title, page.IconName)
                : _stack.AddTitled(page.Slot, page.Id, page.Title);

            if (!page.VisibleInSwitcher)
                nativePage.SetVisible(false);
            if (page.UseUnderline)
                nativePage.SetUseUnderline(true);
            if (page.BadgeNumber != 0)
                nativePage.SetBadgeNumber(page.BadgeNumber);
            if (page.NeedsAttention)
                nativePage.SetNeedsAttention(true);

            _entriesById.Add(page.Id, new Entry(page, nativePage));
            _idsBySlot.Add(page.Slot, page.Id);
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
        if (!_entriesById.TryGetValue(page.Id, out var hosted) || !ReferenceEquals(hosted.Page, page))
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
        if (!_entriesById.TryGetValue(page.Id, out var hosted) || !ReferenceEquals(hosted.Page, page))
            return;

        _changingSelection = true;
        try
        {
            _stack.Remove(page.Slot);
            _entriesById.Remove(page.Id);
            _idsBySlot.Remove(page.Slot);
        }
        finally
        {
            _changingSelection = false;
        }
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
            foreach (var entry in _entriesById.Values)
            {
                try { _stack.Remove(entry.Page.Slot); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            _entriesById.Clear();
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

    /// <summary>Gets the native <see cref="Adw.ViewStackPage"/> for a destination hosted in an <see cref="AdwaitaViewStackHost"/>.</summary>
    public static Adw.ViewStackPage GetViewStackPage(this DestinationSelector selector, string id)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (selector.Host is not AdwaitaViewStackHost viewStackHost)
            throw new InvalidOperationException("The selector is not backed by an AdwaitaViewStackHost.");
        return viewStackHost.GetPage(id);
    }

    /// <summary>Configures native <see cref="Adw.ViewStackPage"/> metadata (badge, needs-attention, icon, switcher visibility) for a destination.</summary>
    public static void ConfigureViewStackPage(this DestinationSelector selector, string id, Action<Adw.ViewStackPage> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(selector.GetViewStackPage(id));
    }
}
