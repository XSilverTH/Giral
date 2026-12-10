using System.Text;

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

/// <summary>Options configuring scope, bare-key allowance, editing-focus safety, and GTK propagation phase for a shortcut.</summary>
public sealed record ShortcutOptions(
    Gtk.ShortcutScope Scope = Gtk.ShortcutScope.Local,
    bool AllowBareKeys = false,
    ShortcutEditingPolicy EditingPolicy = ShortcutEditingPolicy.Auto,
    Gtk.PropagationPhase PropagationPhase = Gtk.PropagationPhase.Bubble)
{
    public static ShortcutOptions Default { get; } = new();
    public static ShortcutOptions Playback { get; } = new(Gtk.ShortcutScope.Local, AllowBareKeys: true, ShortcutEditingPolicy.IgnoreWhenEditing, Gtk.PropagationPhase.Capture);
    public static ShortcutOptions ActiveView { get; } = new(Gtk.ShortcutScope.Managed, AllowBareKeys: false, ShortcutEditingPolicy.Auto);
    public static ShortcutOptions ActivePlayback { get; } = new(Gtk.ShortcutScope.Managed, AllowBareKeys: true, ShortcutEditingPolicy.IgnoreWhenEditing, Gtk.PropagationPhase.Capture);
}

/// <summary>Event arguments raised when a shortcut mapping changes.</summary>
public sealed class ShortcutChangedEventArgs(string key, string? oldTrigger, string? newTrigger) : EventArgs
{
    public string Key { get; } = key;
    public string? OldTrigger { get; } = oldTrigger;
    public string? NewTrigger { get; } = newTrigger;
}

internal readonly record struct CanonicalShortcutKey(uint Keyval, Gdk.ModifierType Modifiers);

internal readonly record struct ParsedShortcutLeaf(
    Gtk.ShortcutTrigger NativeTrigger,
    uint Keyval,
    Gdk.ModifierType Modifiers,
    CanonicalShortcutKey CanonicalKey,
    string? DisplayText,
    bool IsNever,
    bool HasNonShiftModifier,
    bool IsFunctionKey,
    bool IsBareKey);

/// <summary>
/// Owns GTK keyboard shortcuts for a widget, supporting multi-alternative GTK triggers, runtime remapping,
/// command registry integration, parameterized targets, active-view managed scopes, and per-alternative
/// focus-aware protection against stealing text entry input.
/// </summary>
public sealed class Shortcuts : IDisposable
{
    private const Gdk.ModifierType NonShiftModifiers =
        Gdk.ModifierType.ControlMask |
        Gdk.ModifierType.AltMask |
        Gdk.ModifierType.SuperMask |
        Gdk.ModifierType.MetaMask |
        Gdk.ModifierType.HyperMask;

    private const Gdk.ModifierType RelevantModifiers = NonShiftModifiers | Gdk.ModifierType.ShiftMask;

    private const uint GdkKeyF1 = 0xFFBE;
    private const uint GdkKeyF35 = 0xFFE0;

    private Gtk.Widget? widget;
    private readonly int ownerThread;
    private readonly Gtk.ShortcutScope defaultScope;
    private readonly CommandRegistry? registry;
    private readonly CommandScopeKind defaultScopeKind;
    private readonly Type? ownerType;
    private readonly Dictionary<string, ShortcutEntry> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<(Gtk.ShortcutScope Scope, Gtk.PropagationPhase Phase), Gtk.ShortcutController> controllers = new();
    private Gtk.ShortcutController? rootCaptureController;
    private Gtk.Widget? attachedCaptureRoot;
    private GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs>? rootNotifyHandler;
    private readonly IDisposable release;
    private bool disposed;

    internal bool IsDisposed => disposed;

    public Shortcuts(Gtk.Widget widget, LifetimeScope lifetime)
        : this(widget, lifetime, Gtk.ShortcutScope.Local, null, CommandScopeKind.View, null)
    {
    }

    public Shortcuts(Gtk.Widget widget, LifetimeScope lifetime, Gtk.ShortcutScope defaultScope)
        : this(widget, lifetime, defaultScope, null, defaultScope == Gtk.ShortcutScope.Managed ? CommandScopeKind.Activation : CommandScopeKind.View, null)
    {
    }

    public Shortcuts(
        Gtk.Widget widget,
        LifetimeScope lifetime,
        Gtk.ShortcutScope defaultScope,
        CommandRegistry? registry,
        CommandScopeKind defaultScopeKind = CommandScopeKind.View,
        Type? ownerType = null)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(lifetime);
        ownerThread = Environment.CurrentManagedThreadId;
        this.widget = widget;
        this.defaultScope = defaultScope;
        this.registry = registry;
        this.defaultScopeKind = defaultScopeKind;
        this.ownerType = ownerType;
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);
        release = lifetime.OnRetire(Dispose);
        GetOrCreateController(defaultScope, Gtk.PropagationPhase.Bubble);
    }

    /// <summary>Raised when a shortcut mapping in this collection is added, replaced, remapped, or removed.</summary>
    public event EventHandler<ShortcutChangedEventArgs>? Changed;

    public IReadOnlyDictionary<string, string> Mappings =>
        entries
            .Where(static pair => !string.IsNullOrEmpty(pair.Value.Trigger))
            .ToDictionary(static pair => pair.Key, static pair => pair.Value.Trigger!, StringComparer.Ordinal);

    /// <summary>Returns <see langword="true"/> if <paramref name="trigger"/> is a valid GTK shortcut trigger string.</summary>
    public static bool IsValidTrigger(string? trigger)
    {
        if (string.IsNullOrWhiteSpace(trigger))
            return false;
        return TryParseLeaves(trigger, out _, out _);
    }

    /// <summary>Validates and splits a GTK shortcut trigger into its individual alternative trigger strings.</summary>
    public static IReadOnlyList<string> ParseAlternatives(string trigger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trigger);
        var leaves = ParseLeaves(trigger);
        var result = new List<string>(leaves.Count);
        foreach (var leaf in leaves)
        {
            if (leaf.DisplayText is { Length: > 0 } text)
                result.Add(text);
        }
        return result;
    }

    /// <summary>
    /// Converts a GTK shortcut trigger (pipe-separated alternatives such as <c>"space|k"</c>) into
    /// the space-separated accelerator format accepted by <c>Adw.ShortcutLabel</c> and <c>Adw.ShortcutsItem</c>.
    /// </summary>
    public static string FormatForShortcutLabel(string? trigger)
    {
        if (string.IsNullOrWhiteSpace(trigger))
            return string.Empty;
        if (!TryParseLeaves(trigger, out var leaves, out _))
            return trigger.Trim();
        var sb = new StringBuilder();
        foreach (var leaf in leaves)
        {
            if (leaf.IsNever || string.IsNullOrEmpty(leaf.DisplayText))
                continue;
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(leaf.DisplayText);
        }
        return sb.ToString();
    }

    /// <summary>Returns the primary single GTK accelerator for menu display (the first alternative of a multi-trigger).</summary>
    public static string? GetPrimaryAccelerator(string? trigger)
    {
        if (string.IsNullOrWhiteSpace(trigger))
            return null;
        if (!TryParseLeaves(trigger, out var leaves, out _))
            return null;
        foreach (var leaf in leaves)
        {
            if (!leaf.IsNever && !string.IsNullOrEmpty(leaf.DisplayText))
                return leaf.DisplayText;
        }
        return null;
    }

    public bool TryGetTrigger(string key, out string? trigger)
    {
        VerifyAccess();
        if (entries.TryGetValue(key, out var entry) && !string.IsNullOrEmpty(entry.Trigger))
        {
            trigger = entry.Trigger;
            return true;
        }
        trigger = null;
        return false;
    }

    /// <summary>Set or atomically replace a shortcut after its GTK trigger and action parse successfully.</summary>
    public void Set(string key, string trigger, string detailedAction) =>
        Set(key, trigger, detailedAction, new ShortcutOptions(defaultScope), metadata: null);

    /// <summary>Set or atomically replace a playback shortcut (allows bare keys like <c>space</c> or <c>k</c>, captures before child/window focus navigation, and guards text entries).</summary>
    public void SetPlayback(string key, string trigger, string detailedAction, Gtk.ShortcutScope? scope = null) =>
        Set(key, trigger, detailedAction, new ShortcutOptions(scope ?? defaultScope, AllowBareKeys: true, ShortcutEditingPolicy.IgnoreWhenEditing, Gtk.PropagationPhase.Capture), metadata: null);

    /// <summary>Set or atomically replace a shortcut with explicit scope and editing-focus options.</summary>
    public void Set(string key, string trigger, string detailedAction, ShortcutOptions options) =>
        Set(key, trigger, detailedAction, options, metadata: null);

    /// <summary>Set or atomically replace a shortcut with explicit options and optional command presentation metadata.</summary>
    public void Set(string key, string trigger, string detailedAction, ShortcutOptions options, CommandMetadata? metadata)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(trigger);
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        ArgumentNullException.ThrowIfNull(options);

        var (actionName, targetVariant) = ParseDetailedAction(detailedAction);
        SetCore(key, trigger, detailedAction.Trim(), actionName, targetVariant, ownsVariant: targetVariant is not null, options, metadata);
    }

    /// <summary>Set or atomically replace a typed parameterized shortcut target.</summary>
    public void Set<T>(
        string key,
        string trigger,
        string actionName,
        ActionParameter<T> parameter,
        T target,
        ShortcutOptions? options = null,
        CommandMetadata? metadata = null)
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
            SetCore(key, trigger, actionName.Trim(), actionName.Trim(), encoded, ownsVariant: true, options ?? new ShortcutOptions(defaultScope), metadata);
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
        var oldTrigger = entry.Trigger;
        DetachEntryShortcuts(entry);
        entry.Dispose();
        Changed?.Invoke(this, new ShortcutChangedEventArgs(key, oldTrigger, null));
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
            if (rootNotifyHandler is not null)
            {
                try { GObject.Object.NotifySignal.Disconnect(nativeWidget, rootNotifyHandler); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
                rootNotifyHandler = null;
            }
            foreach (var controller in controllers.Values)
            {
                try { nativeWidget.RemoveController(controller); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
        }
        if (attachedCaptureRoot is not null && rootCaptureController is not null)
        {
            try { attachedCaptureRoot.RemoveController(rootCaptureController); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        attachedCaptureRoot = null;
        rootCaptureController = null;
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

    internal static bool IsFocusInForeignOverlay(Gtk.Widget contextWidget)
    {
        var root = contextWidget.GetRoot();
        if (root is not Gtk.Window window)
            return false;
        var focus = window.GetFocus();
        if (focus is null)
            return false;

        for (var current = focus; current is not null; current = current.GetParent())
        {
            if (ReferenceEquals(current, contextWidget))
                return false;
            if (current is Gtk.Popover || IsDialogOverlayWidget(current))
                return !contextWidget.IsAncestor(current);
            if (ReferenceEquals(current, root))
                break;
        }

        return false;
    }

    private static bool IsDialogOverlayWidget(Gtk.Widget widget)
    {
        for (var type = widget.GetType(); type is not null; type = type.BaseType)
        {
            if (string.Equals(type.FullName, "Adw.Dialog", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static List<ParsedShortcutLeaf> ParseLeaves(string trigger)
    {
        if (!TryParseLeaves(trigger, out var leaves, out var error))
            throw new ArgumentException(error ?? $"Invalid GTK shortcut trigger: {trigger}", nameof(trigger));
        return leaves;
    }

    internal static bool TryParseLeaves(string? trigger, out List<ParsedShortcutLeaf> leaves, out string? error)
    {
        leaves = [];
        error = null;
        if (string.IsNullOrWhiteSpace(trigger))
        {
            error = "Shortcut trigger cannot be empty.";
            return false;
        }

        var trimmed = trigger.Trim();
        var rawParts = trimmed.Split('|');
        var collected = new List<ParsedShortcutLeaf>(rawParts.Length);
        foreach (var rawPart in rawParts)
        {
            var part = rawPart.Trim();
            if (part.Length == 0)
            {
                error = $"Invalid GTK shortcut trigger '{trigger}': empty alternative segment.";
                return false;
            }

            Gtk.ShortcutTrigger parsed;
            try
            {
                parsed = ParseTriggerRaw(part);
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }

            if (!FlattenTrigger(parsed, collected, out error))
                return false;
        }

        if (collected.Count == 0)
        {
            error = $"Invalid GTK shortcut trigger: {trigger}";
            return false;
        }

        leaves = collected;
        return true;
    }

    internal static void ValidateLeavesForBareKeys(List<ParsedShortcutLeaf> leaves, bool allowBareKeys, string paramName = "trigger")
    {
        if (allowBareKeys)
            return;
        foreach (var leaf in leaves)
        {
            if (leaf.IsBareKey)
            {
                throw new ArgumentException(
                    $"Shortcut trigger '{leaf.DisplayText}' must include an explicit non-Shift modifier (or enable AllowBareKeys); bare keys can consume text input.",
                    paramName);
            }
        }
    }

    internal static bool RequiresEditingGuard(ParsedShortcutLeaf leaf, ShortcutEditingPolicy policy) => policy switch
    {
        ShortcutEditingPolicy.IgnoreWhenEditing => true,
        ShortcutEditingPolicy.AllowWhenEditing => false,
        _ => !leaf.IsNever && !leaf.HasNonShiftModifier && !leaf.IsFunctionKey
    };

    private static bool FlattenTrigger(Gtk.ShortcutTrigger trigger, List<ParsedShortcutLeaf> result, out string? error)
    {
        error = null;
        if (trigger is Gtk.AlternativeTrigger alt)
        {
            return FlattenTrigger(alt.GetFirst(), result, out error) &&
                   FlattenTrigger(alt.GetSecond(), result, out error);
        }

        if (trigger is Gtk.NeverTrigger)
        {
            result.Add(new ParsedShortcutLeaf(
                trigger,
                Keyval: 0,
                Modifiers: Gdk.ModifierType.NoModifierMask,
                CanonicalKey: default,
                DisplayText: null,
                IsNever: true,
                HasNonShiftModifier: false,
                IsFunctionKey: false,
                IsBareKey: false));
            return true;
        }

        if (trigger is Gtk.KeyvalTrigger kv)
        {
            var keyval = kv.GetKeyval();
            if (keyval == 0 || keyval == 0xFFFFFF)
            {
                error = $"Invalid GTK shortcut trigger '{kv.ToString()}': missing keyval.";
                return false;
            }
            var mods = kv.GetModifiers() & RelevantModifiers;
            var hasNonShift = (mods & NonShiftModifiers) != 0;
            var isFunctionKey = keyval is >= GdkKeyF1 and <= GdkKeyF35;
            var unicode = Gdk.Functions.KeyvalToUnicode(keyval);
            var isPrintable = unicode != 0 && !char.IsControl((char)unicode);
            var isBare = !hasNonShift && !isFunctionKey && isPrintable;

            var lower = Gdk.Functions.KeyvalToLower(keyval);
            var upper = Gdk.Functions.KeyvalToUpper(keyval);
            var canonicalKeyval = keyval;
            var canonicalMods = mods;
            if (lower != upper && keyval == upper)
            {
                canonicalKeyval = lower;
                canonicalMods |= Gdk.ModifierType.ShiftMask;
            }

            result.Add(new ParsedShortcutLeaf(
                trigger,
                keyval,
                mods,
                new CanonicalShortcutKey(canonicalKeyval, canonicalMods),
                kv.ToString(),
                IsNever: false,
                HasNonShiftModifier: hasNonShift,
                IsFunctionKey: isFunctionKey,
                IsBareKey: isBare));
            return true;
        }

        if (trigger is Gtk.MnemonicTrigger mnemonic)
        {
            var keyval = mnemonic.GetKeyval();
            if (keyval == 0 || keyval == 0xFFFFFF)
            {
                error = $"Invalid GTK mnemonic shortcut trigger '{mnemonic}': missing keyval.";
                return false;
            }
            var lower = Gdk.Functions.KeyvalToLower(keyval);
            result.Add(new ParsedShortcutLeaf(
                trigger,
                keyval,
                Gdk.ModifierType.AltMask,
                new CanonicalShortcutKey(lower, Gdk.ModifierType.AltMask),
                mnemonic.ToString(),
                IsNever: false,
                HasNonShiftModifier: true,
                IsFunctionKey: false,
                IsBareKey: false));
            return true;
        }

        result.Add(new ParsedShortcutLeaf(
            trigger,
            Keyval: 0,
            Modifiers: Gdk.ModifierType.NoModifierMask,
            CanonicalKey: default,
            DisplayText: trigger.ToString(),
            IsNever: false,
            HasNonShiftModifier: false,
            IsFunctionKey: false,
            IsBareKey: false));
        return true;
    }

    private void SetCore(
        string key,
        string trigger,
        string detailedAction,
        string actionName,
        GLib.Variant? targetVariant,
        bool ownsVariant,
        ShortcutOptions options,
        CommandMetadata? metadata)
    {
        List<ParsedShortcutLeaf> defaultLeaves;
        try
        {
            defaultLeaves = ParseLeaves(trigger);
            ValidateLeavesForBareKeys(defaultLeaves, options.AllowBareKeys);
        }
        catch
        {
            if (ownsVariant)
                targetVariant?.Dispose();
            throw;
        }

        var commandId = metadata?.Id ?? key;
        var effectiveTrigger = trigger;
        var effectiveLeaves = defaultLeaves;
        if (registry is not null)
        {
            var effectiveMetadata = (metadata ?? new CommandMetadata()) with
            {
                Id = commandId,
                DefaultShortcut = metadata?.DefaultShortcut ?? trigger,
                AllowBareKeys = metadata?.AllowBareKeys ?? options.AllowBareKeys,
                EditingPolicy = metadata is not null ? metadata.EditingPolicy : options.EditingPolicy,
                ShortcutScope = options.Scope,
                PropagationPhase = options.PropagationPhase,
                ActiveOnly = metadata?.ActiveOnly ?? (defaultScopeKind == CommandScopeKind.Activation)
            };
            var scopeKind = effectiveMetadata.ActiveOnly ? CommandScopeKind.Activation : defaultScopeKind;
            var definition = registry.RegisterDefinition(detailedAction, effectiveMetadata, scopeKind, ownerType);
            if (definition.HasOverride)
            {
                effectiveTrigger = definition.EffectiveShortcut;
                if (string.IsNullOrWhiteSpace(effectiveTrigger))
                {
                    effectiveTrigger = null;
                    effectiveLeaves = [];
                }
                else if (TryParseLeaves(effectiveTrigger, out var overrideLeaves, out _))
                {
                    effectiveLeaves = overrideLeaves;
                }
            }
        }

        var entry = new ShortcutEntry(
            key,
            commandId,
            actionName,
            targetVariant,
            ownsVariant,
            options);

        AttachLeaves(entry, effectiveTrigger, effectiveLeaves);

        string? oldTrigger = null;
        if (entries.TryGetValue(key, out var previous))
        {
            oldTrigger = previous.Trigger;
            DetachEntryShortcuts(previous);
            previous.Dispose();
            entries[key] = entry;
        }
        else
        {
            entries.Add(key, entry);
        }

        if (registry is not null)
        {
            entry.RegistryHandle = registry.RegisterLiveShortcut(
                commandId,
                widget!,
                options,
                newTrigger => ApplyRegistryOverride(key, entry, newTrigger));
        }

        Changed?.Invoke(this, new ShortcutChangedEventArgs(key, oldTrigger, entry.Trigger));
    }

    private void ApplyRegistryOverride(string key, ShortcutEntry entry, string? newTrigger)
    {
        if (disposed || widget is null || !entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry))
            return;

        var oldTrigger = entry.Trigger;
        List<ParsedShortcutLeaf> leaves = [];
        string? normalized = null;
        if (!string.IsNullOrWhiteSpace(newTrigger))
        {
            leaves = ParseLeaves(newTrigger);
            ValidateLeavesForBareKeys(leaves, entry.Options.AllowBareKeys);
            normalized = newTrigger.Trim();
        }

        DetachEntryShortcuts(entry);
        AttachLeaves(entry, normalized, leaves);
        Changed?.Invoke(this, new ShortcutChangedEventArgs(key, oldTrigger, normalized));
    }

    private void AttachLeaves(ShortcutEntry entry, string? trigger, List<ParsedShortcutLeaf> leaves)
    {
        entry.Trigger = trigger;
        if (leaves.Count == 0 || widget is null)
            return;

        var isRootCapture = UsesRootCapture(entry.Options);
        var controller = isRootCapture
            ? GetOrCreateRootCaptureController()
            : GetOrCreateController(entry.Options.Scope, entry.Options.PropagationPhase);
        foreach (var leaf in leaves)
        {
            var namedAction = Gtk.NamedAction.New(entry.ActionName);
            var blockWhileEditing = RequiresEditingGuard(leaf, entry.Options.EditingPolicy);
            var relay = new ActivationRelay(widget, namedAction, entry.TargetVariant, blockWhileEditing, isRootCapture);
            var callbackAction = Gtk.CallbackAction.New(relay.Activate);
            var shortcut = Gtk.Shortcut.New(leaf.NativeTrigger, callbackAction);
            if (entry.TargetVariant is not null)
                shortcut.SetArguments(entry.TargetVariant);
            entry.AddBinding(shortcut, relay);
            controller.AddShortcut(shortcut);
        }
    }

    private void DetachEntryShortcuts(ShortcutEntry entry)
    {
        var controller = UsesRootCapture(entry.Options)
            ? rootCaptureController
            : controllers.GetValueOrDefault((entry.Options.Scope, entry.Options.PropagationPhase));
        if (controller is not null)
        {
            foreach (var shortcut in entry.Shortcuts)
                controller.RemoveShortcut(shortcut);
        }
        entry.ClearBindings();
    }

    private static bool UsesRootCapture(ShortcutOptions options) =>
        options.PropagationPhase == Gtk.PropagationPhase.Capture && options.Scope != Gtk.ShortcutScope.Local;

    private Gtk.ShortcutController GetOrCreateController(Gtk.ShortcutScope scope, Gtk.PropagationPhase phase)
    {
        var key = (scope, phase);
        if (controllers.TryGetValue(key, out var existing))
            return existing;
        var controller = Gtk.ShortcutController.New();
        controller.SetPropagationPhase(phase);
        controller.SetScope(scope);
        widget!.AddController(controller);
        controllers.Add(key, controller);
        return controller;
    }

    private Gtk.ShortcutController GetOrCreateRootCaptureController()
    {
        if (rootCaptureController is not null)
        {
            SyncCaptureRoot();
            return rootCaptureController;
        }

        rootCaptureController = Gtk.ShortcutController.New();
        rootCaptureController.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        rootCaptureController.SetScope(Gtk.ShortcutScope.Local);
        rootNotifyHandler = OnWidgetNotify;
        GObject.Object.NotifySignal.Connect(widget!, rootNotifyHandler);
        SyncCaptureRoot();
        return rootCaptureController;
    }

    private void OnWidgetNotify(GObject.Object sender, GObject.Object.NotifySignalArgs args)
    {
        if (string.Equals(args.Pspec.GetName(), "root", StringComparison.Ordinal))
            SyncCaptureRoot();
    }

    private void SyncCaptureRoot()
    {
        if (disposed || widget is null || rootCaptureController is null)
            return;

        var currentRoot = widget.GetRoot() as Gtk.Widget;
        if (ReferenceEquals(currentRoot, attachedCaptureRoot))
            return;

        if (attachedCaptureRoot is not null)
        {
            try { attachedCaptureRoot.RemoveController(rootCaptureController); }
            catch { }
            attachedCaptureRoot = null;
        }

        if (currentRoot is not null)
        {
            currentRoot.AddController(rootCaptureController);
            attachedCaptureRoot = currentRoot;
        }
    }

    internal static (string ActionName, GLib.Variant? Target) ParseDetailedAction(string detailedAction)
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

    private static Gtk.ShortcutTrigger ParseTriggerRaw(string trigger)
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
            var nativeController = UsesRootCapture(entry.Options)
                ? rootCaptureController
                : controllers.GetValueOrDefault((entry.Options.Scope, entry.Options.PropagationPhase));
            if (nativeController is not null)
            {
                foreach (var shortcut in entry.Shortcuts)
                {
                    try { nativeController.RemoveShortcut(shortcut); }
                    catch (Exception ex) { (errors ??= []).Add(ex); }
                }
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

    private sealed class ActivationRelay(
        Gtk.Widget widget,
        Gtk.NamedAction namedAction,
        GLib.Variant? target,
        bool blockWhileEditing,
        bool isRootCapture)
    {
        private Gtk.Widget? widget = widget;
        private Gtk.NamedAction? namedAction = namedAction;
        private GLib.Variant? target = target;

        public bool Activate(Gtk.Widget _, GLib.Variant? __)
        {
            var currentWidget = widget;
            var action = namedAction;
            if (currentWidget is null || action is null)
                return false;
            if (isRootCapture)
            {
                if (!currentWidget.GetMapped())
                    return false;
                if (IsFocusInForeignOverlay(currentWidget))
                    return false;
            }
            if (blockWhileEditing && IsTextInputFocused(currentWidget))
                return false;
            return action.Activate((Gtk.ShortcutActionFlags)0, currentWidget, target);
        }

        public void Clear()
        {
            widget = null;
            namedAction = null;
            target = null;
        }
    }

    private sealed class ShortcutEntry(
        string key,
        string commandId,
        string actionName,
        GLib.Variant? targetVariant,
        bool ownsVariant,
        ShortcutOptions options) : IDisposable
    {
        private readonly List<Gtk.Shortcut> shortcuts = [];
        private readonly List<ActivationRelay> relays = [];
        private GLib.Variant? targetVariant = targetVariant;

        public string Key { get; } = key;
        public string CommandId { get; } = commandId;
        public string ActionName { get; } = actionName;
        public GLib.Variant? TargetVariant => targetVariant;
        public ShortcutOptions Options { get; } = options;
        public string? Trigger { get; set; }
        public IDisposable? RegistryHandle { get; set; }
        public IReadOnlyList<Gtk.Shortcut> Shortcuts => shortcuts;

        public void AddBinding(Gtk.Shortcut shortcut, ActivationRelay relay)
        {
            shortcuts.Add(shortcut);
            relays.Add(relay);
        }

        public void ClearBindings()
        {
            foreach (var relay in relays)
                relay.Clear();
            relays.Clear();
            shortcuts.Clear();
        }

        public void Dispose()
        {
            RegistryHandle?.Dispose();
            RegistryHandle = null;
            ClearBindings();
            var oldTarget = Interlocked.Exchange(ref targetVariant, null);
            if (ownsVariant)
                oldTarget?.Dispose();
        }
    }
}
