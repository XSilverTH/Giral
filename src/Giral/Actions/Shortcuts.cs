namespace Giral;

/// <summary>Controls how a keyboard shortcut interacts with focused text input widgets.</summary>
public enum ShortcutEditingPolicy
{
    /// <summary>Blocks unmodified/Shift-only/playback keys while a text input widget has focus, while permitting modifier shortcuts in bubble phase.</summary>
    Auto,

    /// <summary>Never fires this shortcut while a text entry or text view has focus.</summary>
    IgnoreWhenEditing,

    /// <summary>Allows this shortcut in bubble phase even when a text entry has focus (still yielding keys consumed by the text widget).</summary>
    AllowWhenEditing
}

/// <summary>Options configuring scope, bare-key allowance, and editing-focus safety for a shortcut.</summary>
public sealed record ShortcutOptions(
    Gtk.ShortcutScope Scope = Gtk.ShortcutScope.Local,
    bool AllowBareKeys = false,
    ShortcutEditingPolicy EditingPolicy = ShortcutEditingPolicy.Auto)
{
    public static ShortcutOptions Default { get; } = new();
    public static ShortcutOptions Playback { get; } = new(Gtk.ShortcutScope.Local, AllowBareKeys: true, ShortcutEditingPolicy.IgnoreWhenEditing);
    public static ShortcutOptions ActiveView { get; } = new(Gtk.ShortcutScope.Managed, AllowBareKeys: false, ShortcutEditingPolicy.Auto);
    public static ShortcutOptions ActivePlayback { get; } = new(Gtk.ShortcutScope.Managed, AllowBareKeys: true, ShortcutEditingPolicy.IgnoreWhenEditing);
}

/// <summary>
/// Owns GTK keyboard shortcuts for a widget, supporting runtime remapping, parameterized targets,
/// active-view managed scopes, and focus-aware protection against stealing text entry input.
/// </summary>
public sealed class Shortcuts : IDisposable
{
    private Gtk.Widget? widget;
    private readonly int ownerThread;
    private readonly Gtk.ShortcutScope defaultScope;
    private readonly Dictionary<string, ShortcutEntry> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<Gtk.ShortcutScope, Gtk.ShortcutController> controllers = new();
    private readonly IDisposable release;
    private bool disposed;

    internal bool IsDisposed => disposed;

    public Shortcuts(Gtk.Widget widget, LifetimeScope lifetime)
        : this(widget, lifetime, Gtk.ShortcutScope.Local)
    {
    }

    public Shortcuts(Gtk.Widget widget, LifetimeScope lifetime, Gtk.ShortcutScope defaultScope)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(lifetime);
        ownerThread = Environment.CurrentManagedThreadId;
        this.widget = widget;
        this.defaultScope = defaultScope;
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);
        release = lifetime.OnRetire(Dispose);
        GetOrCreateController(defaultScope);
    }

    public IReadOnlyDictionary<string, string> Mappings =>
        entries.ToDictionary(static pair => pair.Key, static pair => pair.Value.Trigger, StringComparer.Ordinal);

    public bool TryGetTrigger(string key, out string? trigger)
    {
        VerifyAccess();
        if (entries.TryGetValue(key, out var entry))
        {
            trigger = entry.Trigger;
            return true;
        }
        trigger = null;
        return false;
    }

    /// <summary>Set or atomically replace a shortcut after its GTK trigger and action parse successfully.</summary>
    public void Set(string key, string trigger, string detailedAction) =>
        Set(key, trigger, detailedAction, new ShortcutOptions(defaultScope));

    /// <summary>Set or atomically replace a playback shortcut (allows bare keys like <c>space</c> or <c>k</c> while guarding text entries).</summary>
    public void SetPlayback(string key, string trigger, string detailedAction, Gtk.ShortcutScope? scope = null) =>
        Set(key, trigger, detailedAction, new ShortcutOptions(scope ?? defaultScope, AllowBareKeys: true, ShortcutEditingPolicy.IgnoreWhenEditing));

    /// <summary>Set or atomically replace a shortcut with explicit scope and editing-focus options.</summary>
    public void Set(string key, string trigger, string detailedAction, ShortcutOptions options)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(trigger);
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        ArgumentNullException.ThrowIfNull(options);

        var (actionName, targetVariant) = ParseDetailedAction(detailedAction);
        SetCore(key, trigger, actionName, targetVariant, ownsVariant: targetVariant is not null, options);
    }

    /// <summary>Set or atomically replace a typed parameterized shortcut target.</summary>
    public void Set<T>(
        string key,
        string trigger,
        string actionName,
        ActionParameter<T> parameter,
        T target,
        ShortcutOptions? options = null)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(trigger);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionName);
        ArgumentNullException.ThrowIfNull(parameter);

        var encoded = parameter.Encode(target);
        try
        {
            SetCore(key, trigger, actionName, encoded, ownsVariant: true, options ?? new ShortcutOptions(defaultScope));
        }
        catch
        {
            encoded.Dispose();
            throw;
        }
    }

    public void Set(string key, string trigger, string actionName, string target, ShortcutOptions? options = null) =>
        Set(key, trigger, actionName, ActionParameter.String, target, options);

    public void Set(string key, string trigger, string actionName, bool target, ShortcutOptions? options = null) =>
        Set(key, trigger, actionName, ActionParameter.Boolean, target, options);

    public void Set(string key, string trigger, string actionName, int target, ShortcutOptions? options = null) =>
        Set(key, trigger, actionName, ActionParameter.Int32, target, options);

    public void Set(string key, string trigger, string actionName, long target, ShortcutOptions? options = null) =>
        Set(key, trigger, actionName, ActionParameter.Int64, target, options);

    public void Set(string key, string trigger, string actionName, uint target, ShortcutOptions? options = null) =>
        Set(key, trigger, actionName, ActionParameter.UInt32, target, options);

    public void Set(string key, string trigger, string actionName, double target, ShortcutOptions? options = null) =>
        Set(key, trigger, actionName, ActionParameter.Double, target, options);

    public void Set<TEnum>(string key, string trigger, string actionName, TEnum target, ShortcutOptions? options = null)
        where TEnum : struct, Enum =>
        Set(key, trigger, actionName, ActionParameter.Enum<TEnum>(), target, options);

    /// <summary>Remove a mapping by its caller-defined key.</summary>
    public bool Remove(string key)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(key);
        if (!entries.Remove(key, out var entry))
            return false;
        if (controllers.TryGetValue(entry.Scope, out var controller))
            controller.RemoveShortcut(entry.Shortcut);
        entry.Dispose();
        return true;
    }

    /// <summary>Dispose the owned shortcut controllers and their mappings.</summary>
    public void Dispose()
    {
        VerifyAccess();
        if (disposed)
            return;
        disposed = true;
        List<Exception>? errors = null;
        try { release.Dispose(); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        try { ClearNative(ref errors); }
        catch (Exception ex) { (errors ??= []).Add(ex); }

        var nativeWidget = widget;
        widget = null;
        if (nativeWidget is not null)
        {
            foreach (var controller in controllers.Values)
            {
                try { nativeWidget.RemoveController(controller); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
        }
        controllers.Clear();
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is { Count: > 1 }) throw new AggregateException(errors);
    }

    internal static bool IsTextInputFocused(Gtk.Widget contextWidget)
    {
        var root = contextWidget.GetRoot();
        Gtk.Widget? focus = root switch
        {
            Gtk.Window window => window.GetFocus(),
            _ => null
        };

        for (var current = focus; current is not null; current = current.GetParent())
        {
            if (current is Gtk.Editable or Gtk.TextView)
                return true;
            if (ReferenceEquals(current, root))
                break;
        }

        return false;
    }

    private void SetCore(
        string key,
        string trigger,
        string actionName,
        GLib.Variant? targetVariant,
        bool ownsVariant,
        ShortcutOptions options)
    {
        if (!options.AllowBareKeys && IsBareAlphanumeric(trigger))
        {
            if (ownsVariant)
                targetVariant?.Dispose();
            throw new ArgumentException("Shortcut triggers must include an explicit modifier; bare alphanumerics can consume text input.", nameof(trigger));
        }

        Gtk.ShortcutTrigger parsed;
        try
        {
            parsed = ParseTrigger(trigger);
        }
        catch
        {
            if (ownsVariant)
                targetVariant?.Dispose();
            throw;
        }

        var controller = GetOrCreateController(options.Scope);
        var namedAction = Gtk.NamedAction.New(actionName);
        var relay = new ActivationRelay(widget!, namedAction, targetVariant, ownsVariant, trigger, options.EditingPolicy);
        var callbackAction = Gtk.CallbackAction.New(relay.Activate);
        var shortcut = Gtk.Shortcut.New(parsed, callbackAction);
        if (targetVariant is not null)
            shortcut.SetArguments(targetVariant);

        var entry = new ShortcutEntry(trigger, options.Scope, shortcut, relay);
        if (entries.TryGetValue(key, out var previous))
        {
            if (controllers.TryGetValue(previous.Scope, out var prevController))
                prevController.RemoveShortcut(previous.Shortcut);
            previous.Dispose();
            entries[key] = entry;
        }
        else
        {
            entries.Add(key, entry);
        }
        controller.AddShortcut(shortcut);
    }

    private Gtk.ShortcutController GetOrCreateController(Gtk.ShortcutScope scope)
    {
        if (controllers.TryGetValue(scope, out var existing))
            return existing;
        var controller = Gtk.ShortcutController.New();
        controller.SetPropagationPhase(Gtk.PropagationPhase.Bubble);
        controller.SetScope(scope);
        widget!.AddController(controller);
        controllers.Add(scope, controller);
        return controller;
    }

    private static (string ActionName, GLib.Variant? Target) ParseDetailedAction(string detailedAction)
    {
        var trimmed = detailedAction.Trim();
        var openParen = trimmed.IndexOf('(');
        if (openParen < 0)
        {
            if (!Gio.Functions.ActionNameIsValid(trimmed))
                throw new ArgumentException($"Invalid Gio action name '{detailedAction}'.", nameof(detailedAction));
            return (trimmed, null);
        }

        if (!trimmed.EndsWith(')') || openParen == 0)
            throw new ArgumentException($"Invalid detailed action syntax '{detailedAction}'.", nameof(detailedAction));

        var actionName = trimmed[..openParen];
        if (!Gio.Functions.ActionNameIsValid(actionName))
            throw new ArgumentException($"Invalid Gio action name '{actionName}' in '{detailedAction}'.", nameof(detailedAction));

        var argText = trimmed[(openParen + 1)..^1];
        if (argText.Length == 0)
            return (actionName, null);

        var parsed = GLib.Variant.Parse(null, argText, null, null);
        return (actionName, parsed);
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

    private void ClearNative(ref List<Exception>? errors)
    {
        foreach (var entry in entries.Values.ToArray())
        {
            if (controllers.TryGetValue(entry.Scope, out var nativeController))
            {
                try { nativeController.RemoveShortcut(entry.Shortcut); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            try { entry.Dispose(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        entries.Clear();
    }

    private void VerifyAccess()
    {
        if (Environment.CurrentManagedThreadId != ownerThread)
            throw new InvalidOperationException("GTK shortcuts must be used on their owning UI thread.");
    }

    private static bool IsBareAlphanumeric(string trigger)
    {
        var value = trigger.Trim();
        return value.Length > 0 && !IsFunctionKey(value) && value.All(char.IsLetterOrDigit);
    }

    private static bool RequiresEditingGuard(string trigger, ShortcutEditingPolicy policy) => policy switch
    {
        ShortcutEditingPolicy.IgnoreWhenEditing => true,
        ShortcutEditingPolicy.AllowWhenEditing => false,
        _ => !HasNonShiftModifier(trigger) && !IsFunctionKey(trigger)
    };

    private static bool HasNonShiftModifier(string trigger) =>
        trigger.Contains("<Control>", StringComparison.OrdinalIgnoreCase) ||
        trigger.Contains("<Primary>", StringComparison.OrdinalIgnoreCase) ||
        trigger.Contains("<Ctrl>", StringComparison.OrdinalIgnoreCase) ||
        trigger.Contains("<Alt>", StringComparison.OrdinalIgnoreCase) ||
        trigger.Contains("<Super>", StringComparison.OrdinalIgnoreCase) ||
        trigger.Contains("<Meta>", StringComparison.OrdinalIgnoreCase);

    private static bool IsFunctionKey(string trigger)
    {
        var trimmed = trigger.Trim();
        return trimmed.Length is >= 2 and <= 3 &&
               (trimmed[0] == 'F' || trimmed[0] == 'f') &&
               int.TryParse(trimmed[1..], out var num) &&
               num is >= 1 and <= 24;
    }

    private sealed class ActivationRelay(
        Gtk.Widget widget,
        Gtk.NamedAction namedAction,
        GLib.Variant? target,
        bool ownsVariant,
        string trigger,
        ShortcutEditingPolicy editingPolicy)
    {
        private Gtk.Widget? widget = widget;
        private Gtk.NamedAction? namedAction = namedAction;
        private GLib.Variant? target = target;
        private readonly bool blockWhileEditing = RequiresEditingGuard(trigger, editingPolicy);

        public bool Activate(Gtk.Widget _, GLib.Variant? __)
        {
            var currentWidget = widget;
            var action = namedAction;
            if (currentWidget is null || action is null)
                return false;
            if (blockWhileEditing && IsTextInputFocused(currentWidget))
                return false;
            return action.Activate((Gtk.ShortcutActionFlags)0, currentWidget, target);
        }

        public void Clear()
        {
            widget = null;
            namedAction = null;
            var oldTarget = Interlocked.Exchange(ref target, null);
            if (ownsVariant)
                oldTarget?.Dispose();
        }
    }

    private sealed class ShortcutEntry(string trigger, Gtk.ShortcutScope scope, Gtk.Shortcut shortcut, ActivationRelay relay) : IDisposable
    {
        public string Trigger { get; } = trigger;
        public Gtk.ShortcutScope Scope { get; } = scope;
        public Gtk.Shortcut Shortcut { get; } = shortcut;

        public void Dispose() => relay.Clear();
    }
}
