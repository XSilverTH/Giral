namespace Giral.Adwaita;

/// <summary>Adapts an Adwaita tab view to the navigation host contract.</summary>
public sealed class AdwaitaTabHost : INavigationHost
{
    private sealed record TabEntry(NavigationPage Model, Adw.TabPage Native);
    private sealed class Relay(AdwaitaTabHost owner)
    {
        internal AdwaitaTabHost? Owner { get; set; } = owner;
        internal bool Close(Adw.TabView sender, Adw.TabView.ClosePageSignalArgs args) => Owner?.OnClosePage(sender, args) ?? false;
        internal void Detached(Adw.TabView sender, Adw.TabView.PageDetachedSignalArgs args) => Owner?.OnPageDetached(sender, args);
        internal void Select(GObject.Object sender, GObject.Object.NotifySignalArgs args) => Owner?.OnSelectionChanged();
    }

    private readonly Adw.TabView _view;
    private readonly Relay _relay;
    private readonly Dictionary<string, TabEntry> _tabs = new(StringComparer.Ordinal);
    private readonly Dictionary<Adw.TabPage, string> _idsByTab = new();
    private bool _changingSelection;
    private Adw.TabPage? _removingPage;
    private bool _disposed;

    public AdwaitaTabHost(Adw.TabView view)
    {
        _view = view ?? throw new ArgumentNullException(nameof(view));
        _relay = new Relay(this);
        GObject.Object.NotifySignal.Connect(_view, _relay.Select, detail: "selected-page");
        _view.OnClosePage += _relay.Close;
        _view.OnPageDetached += _relay.Detached;
    }

    public event Action<string>? Selected;

    public void Add(NavigationPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        if (string.IsNullOrEmpty(page.Id))
            throw new ArgumentException("A navigation page must have an ID.", nameof(page));
        if (_tabs.ContainsKey(page.Id))
            throw new ArgumentException($"A page with id '{page.Id}' already exists.", nameof(page));

        _changingSelection = true;
        try
        {
            var native = _view.Append(page.Slot);
            native.Title = page.Title;
            if (!string.IsNullOrWhiteSpace(page.IconName))
            {
                using var icon = Gio.ThemedIcon.New(page.IconName);
                native.SetIcon(icon);
            }
            if (page.NeedsAttention)
                native.SetNeedsAttention(true);
            var entry = new TabEntry(page, native);
            _tabs.Add(page.Id, entry);
            _idsByTab.Add(native, page.Id);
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
        if (!_tabs.TryGetValue(page.Id, out var entry) || !ReferenceEquals(entry.Model, page))
            throw new ArgumentException("The page has not been added to this host.", nameof(page));

        _changingSelection = true;
        try
        {
            _view.SelectedPage = entry.Native;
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
        if (!_tabs.TryGetValue(page.Id, out var entry) || !ReferenceEquals(entry.Model, page))
            return;

        _removingPage = entry.Native;
        try
        {
            _view.ClosePage(entry.Native);
        }
        finally
        {
            _removingPage = null;
            _tabs.Remove(page.Id);
            _idsByTab.Remove(entry.Native);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        List<Exception>? errors = null;
        try { GObject.Object.NotifySignal.Disconnect(_view, _relay.Select); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        try { _view.OnPageDetached -= _relay.Detached; }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        _changingSelection = true;
        try
        {
            foreach (var entry in _tabs.Values)
            {
                _removingPage = entry.Native;
                try { _view.ClosePage(entry.Native); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            _tabs.Clear();
            _idsByTab.Clear();
        }
        finally
        {
            _removingPage = null;
            _changingSelection = false;
            _relay.Owner = null;
            try { _view.OnClosePage -= _relay.Close; }
            catch (Exception ex) { (errors ??= []).Add(ex); }
            Selected = null;
        }
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private bool OnClosePage(Adw.TabView sender, Adw.TabView.ClosePageSignalArgs args)
    {
        try
        {
            if (args.Page is { } page)
                _view.ClosePageFinish(page, ReferenceEquals(page, _removingPage));
        }
        catch (Exception ex)
        {
            ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Navigation, "ClosePage");
        }
        return true;
    }

    private void OnPageDetached(Adw.TabView sender, Adw.TabView.PageDetachedSignalArgs args)
    {
        try
        {
            if (!_idsByTab.Remove(args.Page, out var id))
                return;
            _tabs.Remove(id);
        }
        catch (Exception ex)
        {
            ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Navigation, "PageDetached");
        }
    }

    private void OnSelectionChanged()
    {
        try
        {
            if (_disposed || _changingSelection || _view.SelectedPage is not { } selected)
                return;

            if (_idsByTab.TryGetValue(selected, out var id))
                Selected?.Invoke(id);
        }
        catch (Exception ex)
        {
            ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Navigation, "NativeSelect");
        }
    }
}

public static class AdwaitaTabViewExtensions
{
    public static DestinationSelector CreateSelector(this Adw.TabView view, ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(context);
        return new DestinationSelector(context, new AdwaitaTabHost(view));
    }
}
