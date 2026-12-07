namespace Giral;

/// <summary>
/// Owns local GTK keyboard shortcuts for a widget. Triggers are GTK accelerator strings
/// (for example <c>&lt;Control&gt;z</c>); actions are detailed GAction names such as
/// <c>win.undo</c>. Use explicit modifiers: bare alphanumeric triggers are deliberately
/// rejected so shortcuts do not steal text input. The controller uses GTK's local
/// bubble-phase shortcut handling so focused native controls take precedence.
/// </summary>
public sealed class Shortcuts : IDisposable
{
    private Gtk.Widget? widget;
    private readonly int ownerThread;
    private readonly Dictionary<string, Gtk.Shortcut> shortcuts = new(StringComparer.Ordinal);
    private Gtk.ShortcutController? controller;
    private readonly IDisposable release;
    private bool disposed;

    public Shortcuts(Gtk.Widget widget, LifetimeScope lifetime)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(lifetime);
        ownerThread = Environment.CurrentManagedThreadId;
        this.widget = widget;
        release = lifetime.OnRetire(Dispose);
        controller = Gtk.ShortcutController.New();
        controller.SetPropagationPhase(Gtk.PropagationPhase.Bubble);
        controller.SetScope(Gtk.ShortcutScope.Local);
        widget.AddController(controller);
    }

    /// <summary>Set or atomically replace a shortcut after its GTK trigger parses successfully.</summary>
    public void Set(string key, string trigger, string detailedAction)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(trigger);
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        if (IsBareAlphanumeric(trigger))
            throw new ArgumentException("Shortcut triggers must include an explicit modifier; bare alphanumerics can consume text input.", nameof(trigger));

        var parsed = ParseTrigger(trigger);
        var shortcut = Gtk.Shortcut.New(parsed, Gtk.NamedAction.New(detailedAction));
        if (shortcuts.TryGetValue(key, out var previous))
        {
            controller!.RemoveShortcut(previous);
            shortcuts[key] = shortcut;
        }
        else
        {
            shortcuts.Add(key, shortcut);
        }
        controller!.AddShortcut(shortcut);
    }

    private static Gtk.ShortcutTrigger ParseTrigger(string trigger)
    {
        // Gir.Core 0.8.1 wraps the null native result before checking it.
        using var text = GLib.Internal.NonNullableUtf8StringOwnedHandle.Create(trigger);
        var handle = Gtk.Internal.ShortcutTrigger.ParseString(text);
        if (handle == 0)
            throw new ArgumentException($"Invalid GTK shortcut trigger: {trigger}", nameof(trigger));
        return Gtk.ShortcutTrigger.NewFromPointer(handle, ownsHandle: true);
    }

    /// <summary>Remove a mapping by its caller-defined key.</summary>
    public bool Remove(string key)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(key);
        if (!shortcuts.Remove(key, out var shortcut)) return false;
        controller!.RemoveShortcut(shortcut);
        return true;
    }

    /// <summary>Dispose the owned shortcut controller and its mappings.</summary>
    public void Dispose()
    {
        VerifyAccess();
        if (disposed) return;
        disposed = true;
        List<Exception>? errors = null;
        try { release.Dispose(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        try { ClearNative(ref errors); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        var widget = this.widget;
        var controller = this.controller;
        this.widget = null;
        this.controller = null;
        if (widget is not null && controller is not null)
        {
            try { widget.RemoveController(controller); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    private void ClearNative(ref List<Exception>? errors)
    {
        if (controller is { } nativeController)
        {
            foreach (var shortcut in shortcuts.Values)
            {
                try { nativeController.RemoveShortcut(shortcut); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
        }
        shortcuts.Clear();
    }

    private void VerifyAccess()
    {
        if (Environment.CurrentManagedThreadId != ownerThread)
            throw new InvalidOperationException("GTK shortcuts must be used on their owning UI thread.");
    }

    private static bool IsBareAlphanumeric(string trigger)
    {
        var value = trigger.Trim();
        return value.Length > 0 && value.All(char.IsLetterOrDigit);
    }
}
