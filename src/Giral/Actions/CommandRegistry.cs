using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;

namespace Giral;

/// <summary>Describes a keyboard shortcut conflict between two commands whose activation scopes overlap.</summary>
public sealed record CommandConflict(
    string CommandId,
    CommandDefinition ConflictingCommand,
    string Trigger,
    bool IsLiveOverlap);

/// <summary>Result of attempting to assign or update a command's keyboard shortcut.</summary>
public sealed record ShortcutUpdateResult(
    bool Succeeded,
    string? ErrorMessage,
    IReadOnlyList<CommandConflict> Conflicts)
{
    public static ShortcutUpdateResult Ok(IReadOnlyList<CommandConflict>? conflicts = null) =>
        new(true, null, conflicts ?? []);

    public static ShortcutUpdateResult Failure(string errorMessage, IReadOnlyList<CommandConflict>? conflicts = null) =>
        new(false, errorMessage, conflicts ?? []);
}

/// <summary>Event arguments raised when a command's effective shortcut changes.</summary>
public sealed class CommandShortcutChangedEventArgs(
    CommandDefinition command,
    string? oldShortcut,
    string? newShortcut,
    bool isOverride) : EventArgs
{
    public CommandDefinition Command { get; } = command;
    public string? OldShortcut { get; } = oldShortcut;
    public string? NewShortcut { get; } = newShortcut;
    public bool IsOverride { get; } = isOverride;
}

/// <summary>Optional persistence adapter for user-customized keyboard shortcut overrides.</summary>
public interface IShortcutOverrideStore
{
    /// <summary>
    /// Loads persisted shortcut overrides keyed by command/shortcut ID.
    /// A <see langword="null"/> or empty value means the user explicitly cleared/unassigned the shortcut.
    /// Absent keys use the command's declared default shortcut.
    /// </summary>
    IReadOnlyDictionary<string, string?> Load();

    /// <summary>Persists the current user shortcut overrides.</summary>
    void Save(IReadOnlyDictionary<string, string?> overrides);
}

/// <summary>NativeAOT-safe JSON file store for user shortcut overrides using atomic file replacement.</summary>
public sealed class JsonShortcutOverrideStore(string path) : IShortcutOverrideStore
{
    private readonly string path = Path.GetFullPath(path ?? throw new ArgumentNullException(nameof(path)));
    private readonly object gate = new();

    public IReadOnlyDictionary<string, string?> Load()
    {
        lock (gate)
        {
            if (!File.Exists(path))
                return new Dictionary<string, string?>(StringComparer.Ordinal);
            try
            {
                return ReadOverrides(File.ReadAllBytes(path));
            }
            catch (JsonException)
            {
                return new Dictionary<string, string?>(StringComparer.Ordinal);
            }
            catch (InvalidDataException)
            {
                return new Dictionary<string, string?>(StringComparer.Ordinal);
            }
        }
    }

    public void Save(IReadOnlyDictionary<string, string?> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        lock (gate)
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    foreach (var pair in overrides.OrderBy(static p => p.Key, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(pair.Key);
                        if (pair.Value is null)
                            writer.WriteNullValue();
                        else
                            writer.WriteStringValue(pair.Value);
                    }
                    writer.WriteEndObject();
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporaryPath, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }
    }

    private static Dictionary<string, string?> ReadOverrides(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Shortcut override file root must be a JSON object.");

        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Null)
                result[property.Name] = null;
            else if (property.Value.ValueKind == JsonValueKind.String)
                result[property.Name] = property.Value.GetString();
            else
                throw new InvalidDataException($"Shortcut override '{property.Name}' must be a string or null.");
        }
        return result;
    }
}

/// <summary>Deduplicated metadata and live status for a declared application, window, view, or item command.</summary>
public sealed class CommandDefinition : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs EffectiveShortcutArgs = new(nameof(EffectiveShortcut));
    private static readonly PropertyChangedEventArgs HasOverrideArgs = new(nameof(HasOverride));
    private static readonly PropertyChangedEventArgs PrimaryDisplayAcceleratorArgs = new(nameof(PrimaryDisplayAccelerator));
    private static readonly PropertyChangedEventArgs DisplayAcceleratorsArgs = new(nameof(DisplayAccelerators));
    private static readonly PropertyChangedEventArgs InstantiatedScopeCountArgs = new(nameof(InstantiatedScopeCount));
    private static readonly PropertyChangedEventArgs HasLiveScopeArgs = new(nameof(HasLiveScope));
    private static readonly PropertyChangedEventArgs ActiveShortcutCountArgs = new(nameof(ActiveShortcutCount));
    private static readonly PropertyChangedEventArgs IsShortcutActiveArgs = new(nameof(IsShortcutActive));
    private static readonly PropertyChangedEventArgs TitleArgs = new(nameof(Title));
    private static readonly PropertyChangedEventArgs DescriptionArgs = new(nameof(Description));
    private static readonly PropertyChangedEventArgs CategoryArgs = new(nameof(Category));
    private static readonly PropertyChangedEventArgs DefaultShortcutArgs = new(nameof(DefaultShortcut));

    private string? title;
    private string? description;
    private string? category;
    private int categoryOrder;
    private int order;
    private string? defaultShortcut;
    private string? effectiveShortcut;
    private bool hasOverride;
    private bool remappable;
    private bool visibleInOverview;
    private bool allowBareKeys;
    private ShortcutEditingPolicy editingPolicy;
    private Gtk.ShortcutScope shortcutScope;
    private Gtk.PropagationPhase propagationPhase;
    private bool activeOnly;
    private string? contextGroup;
    private bool syncMenuAccelerator;
    private Type? ownerType;
    private int instantiatedScopeCount;
    private int activeShortcutCount;

    internal CommandDefinition(
        string id,
        string actionName,
        CommandScopeKind scopeKind,
        CommandMetadata metadata,
        Type? ownerType)
    {
        Id = id;
        ActionName = actionName;
        ScopeKind = scopeKind;
        this.ownerType = ownerType;
        title = metadata.Title;
        description = metadata.Description;
        category = metadata.Category;
        categoryOrder = metadata.CategoryOrder;
        order = metadata.Order;
        defaultShortcut = NormalizeTriggerOrNull(metadata.DefaultShortcut);
        effectiveShortcut = defaultShortcut;
        remappable = metadata.Remappable;
        visibleInOverview = metadata.VisibleInOverview;
        allowBareKeys = metadata.AllowBareKeys;
        editingPolicy = metadata.EditingPolicy;
        shortcutScope = metadata.ShortcutScope;
        propagationPhase = metadata.PropagationPhase;
        activeOnly = metadata.ActiveOnly || scopeKind == CommandScopeKind.Activation;
        contextGroup = metadata.ContextGroup;
        syncMenuAccelerator = metadata.SyncMenuAccelerator;
    }

    public string Id { get; }
    public string ActionName { get; }
    public CommandScopeKind ScopeKind { get; internal set; }
    public Type? OwnerType => ownerType;

    public string? Title => title;
    public string? Description => description;
    public string? Category => category;
    public int CategoryOrder => categoryOrder;
    public int Order => order;
    public string? DefaultShortcut => defaultShortcut;
    public string? EffectiveShortcut => effectiveShortcut;
    public bool HasOverride => hasOverride;
    public bool Remappable => remappable;
    public bool VisibleInOverview => visibleInOverview;
    public bool AllowBareKeys => allowBareKeys;
    public ShortcutEditingPolicy EditingPolicy => editingPolicy;
    public Gtk.ShortcutScope ShortcutScope => shortcutScope;
    public Gtk.PropagationPhase PropagationPhase => propagationPhase;
    public bool ActiveOnly => activeOnly;
    public string? ContextGroup => contextGroup;
    public bool SyncMenuAccelerator => syncMenuAccelerator;

    /// <summary>Number of currently live <see cref="ActionScope"/> instances exposing this command's action.</summary>
    public int InstantiatedScopeCount => instantiatedScopeCount;

    /// <summary>Whether at least one live <see cref="ActionScope"/> currently exposes this command's action.</summary>
    public bool HasLiveScope => instantiatedScopeCount > 0;

    /// <summary>Number of currently active native shortcut bindings attached for this command.</summary>
    public int ActiveShortcutCount => activeShortcutCount;

    /// <summary>Whether at least one active shortcut binding is currently attached for this command.</summary>
    public bool IsShortcutActive => activeShortcutCount > 0;

    /// <summary>Primary accelerator formatted for native menu <c>accel</c> attributes (first alternative of <see cref="EffectiveShortcut"/>).</summary>
    public string? PrimaryDisplayAccelerator => Shortcuts.GetPrimaryAccelerator(effectiveShortcut);

    /// <summary>Space-separated accelerators formatted for <c>Adw.ShortcutLabel</c> and <c>Adw.ShortcutsItem</c>.</summary>
    public string DisplayAccelerators => Shortcuts.FormatForShortcutLabel(effectiveShortcut);

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void MergeMetadata(CommandMetadata metadata, CommandScopeKind? scopeKind, Type? owner)
    {
        if (scopeKind is { } nextScope &&
            (ScopeKind == CommandScopeKind.Custom || (nextScope == CommandScopeKind.Activation && ScopeKind == CommandScopeKind.View)))
        {
            ScopeKind = nextScope;
        }
        if (ownerType is null && owner is not null)
            ownerType = owner;

        if (!string.IsNullOrWhiteSpace(metadata.Title) && title != metadata.Title)
        {
            title = metadata.Title;
            OnPropertyChanged(TitleArgs);
        }
        if (!string.IsNullOrWhiteSpace(metadata.Description) && description != metadata.Description)
        {
            description = metadata.Description;
            OnPropertyChanged(DescriptionArgs);
        }
        if (!string.IsNullOrWhiteSpace(metadata.Category) && category != metadata.Category)
        {
            category = metadata.Category;
            OnPropertyChanged(CategoryArgs);
        }
        if (metadata.CategoryOrder != 0 && categoryOrder == 0)
            categoryOrder = metadata.CategoryOrder;
        if (metadata.Order != 0 && order == 0)
            order = metadata.Order;

        var incomingDefault = NormalizeTriggerOrNull(metadata.DefaultShortcut);
        if (incomingDefault is not null && defaultShortcut is null)
        {
            defaultShortcut = incomingDefault;
            OnPropertyChanged(DefaultShortcutArgs);
            if (!hasOverride)
            {
                effectiveShortcut = defaultShortcut;
                NotifyShortcutProperties();
            }
        }

        if (!metadata.Remappable)
            remappable = false;
        if (!metadata.VisibleInOverview)
            visibleInOverview = false;
        if (metadata.AllowBareKeys)
            allowBareKeys = true;
        if (metadata.EditingPolicy != ShortcutEditingPolicy.Auto)
            editingPolicy = metadata.EditingPolicy;
        if (metadata.ShortcutScope != Gtk.ShortcutScope.Local)
            shortcutScope = metadata.ShortcutScope;
        if (metadata.PropagationPhase != Gtk.PropagationPhase.Bubble)
            propagationPhase = metadata.PropagationPhase;
        if (metadata.ActiveOnly)
            activeOnly = true;
        if (!string.IsNullOrWhiteSpace(metadata.ContextGroup) && string.IsNullOrWhiteSpace(contextGroup))
            contextGroup = metadata.ContextGroup;
        if (!metadata.SyncMenuAccelerator)
            syncMenuAccelerator = false;
    }

    internal bool SetOverride(string? trigger)
    {
        var normalized = NormalizeTriggerOrNull(trigger);
        if (hasOverride && string.Equals(effectiveShortcut, normalized, StringComparison.Ordinal))
            return false;
        hasOverride = true;
        effectiveShortcut = normalized;
        OnPropertyChanged(HasOverrideArgs);
        NotifyShortcutProperties();
        return true;
    }

    internal bool ResetOverride()
    {
        if (!hasOverride)
            return false;
        var changed = !string.Equals(effectiveShortcut, defaultShortcut, StringComparison.Ordinal);
        hasOverride = false;
        effectiveShortcut = defaultShortcut;
        OnPropertyChanged(HasOverrideArgs);
        if (changed)
            NotifyShortcutProperties();
        return true;
    }

    internal void AdjustScopeCount(int delta)
    {
        var previousHas = HasLiveScope;
        instantiatedScopeCount = Math.Max(0, instantiatedScopeCount + delta);
        OnPropertyChanged(InstantiatedScopeCountArgs);
        if (previousHas != HasLiveScope)
            OnPropertyChanged(HasLiveScopeArgs);
    }

    internal void AdjustActiveShortcutCount(int delta)
    {
        var previousActive = IsShortcutActive;
        activeShortcutCount = Math.Max(0, activeShortcutCount + delta);
        OnPropertyChanged(ActiveShortcutCountArgs);
        if (previousActive != IsShortcutActive)
            OnPropertyChanged(IsShortcutActiveArgs);
    }

    private void NotifyShortcutProperties()
    {
        OnPropertyChanged(EffectiveShortcutArgs);
        OnPropertyChanged(PrimaryDisplayAcceleratorArgs);
        OnPropertyChanged(DisplayAcceleratorsArgs);
    }

    private void OnPropertyChanged(PropertyChangedEventArgs args) =>
        PropertyChanged?.Invoke(this, args);

    internal static string? NormalizeTriggerOrNull(string? trigger) =>
        string.IsNullOrWhiteSpace(trigger) ? null : trigger.Trim();
}

/// <summary>Compile-time registration sink populated by generated <c>[ModuleInitializer]</c> stubs for declared view commands.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class CommandCatalog
{
    internal sealed record Entry(string DetailedAction, CommandMetadata Metadata, CommandScopeKind ScopeKind, Type OwnerType);

    private static readonly ConcurrentQueue<Entry> Entries = new();

    public static void Register(
        string detailedAction,
        CommandMetadata metadata,
        CommandScopeKind scopeKind,
        Type ownerType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(ownerType);
        Entries.Enqueue(new Entry(detailedAction, metadata, scopeKind, ownerType));
    }

    internal static IReadOnlyList<Entry> Snapshot() => Entries.ToArray();
}

/// <summary>
/// Application-wide discoverable registry of command definitions, live action scopes, active shortcut bindings,
/// user shortcut overrides, conflict detection, and menu/accelerator synchronization.
/// Native Gio actions remain authoritative for command execution.
/// </summary>
public sealed class CommandRegistry
{
    private readonly Dictionary<string, CommandDefinition> definitions = new(StringComparer.Ordinal);
    private readonly List<CommandDefinition> orderedDefinitions = [];
    private readonly Dictionary<string, string?> userOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LiveShortcutBinding>> liveShortcuts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Action<string?>>> liveAppAccelerators = new(StringComparer.Ordinal);
    private readonly IShortcutOverrideStore? overrideStore;
    private readonly ErrorReporter? errorReporter;

    public CommandRegistry(IShortcutOverrideStore? overrideStore = null, bool includeCatalog = false)
        : this(overrideStore, includeCatalog, errorReporter: null)
    {
    }

    internal CommandRegistry(IShortcutOverrideStore? overrideStore, bool includeCatalog, ErrorReporter? errorReporter)
    {
        this.overrideStore = overrideStore;
        this.errorReporter = errorReporter;

        if (includeCatalog)
        {
            foreach (var entry in CommandCatalog.Snapshot())
                RegisterDefinition(entry.DetailedAction, entry.Metadata, entry.ScopeKind, entry.OwnerType);
        }

        if (overrideStore is not null)
            LoadOverridesFromStore();
    }

    /// <summary>All deduplicated command definitions known to the registry.</summary>
    public IReadOnlyList<CommandDefinition> Commands => orderedDefinitions;

    /// <summary>Raised when a command's effective shortcut is remapped, cleared, or reset.</summary>
    public event EventHandler<CommandShortcutChangedEventArgs>? ShortcutChanged;

    /// <summary>Raised when definitions, active scopes, or shortcuts change in the registry.</summary>
    public event EventHandler? Changed;

    /// <summary>Returns commands that currently have at least one live action scope or active shortcut binding.</summary>
    public IReadOnlyList<CommandDefinition> GetActiveCommands() =>
        orderedDefinitions.Where(static d => d.HasLiveScope || d.IsShortcutActive).ToArray();

    /// <summary>Looks up a command definition by its stable ID.</summary>
    public bool TryGetCommand(string id, out CommandDefinition? definition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return definitions.TryGetValue(id, out definition);
    }

    /// <summary>Looks up the first command definition associated with a qualified Gio action name (for example <c>"win.preferences"</c>).</summary>
    public CommandDefinition? FindByAction(string detailedAction)
    {
        if (string.IsNullOrWhiteSpace(detailedAction))
            return null;
        if (definitions.TryGetValue(detailedAction, out var exact) &&
            string.Equals(exact.ActionName, detailedAction, StringComparison.Ordinal))
        {
            return exact;
        }
        foreach (var def in orderedDefinitions)
        {
            if (string.Equals(def.ActionName, detailedAction, StringComparison.Ordinal))
                return def;
        }
        return null;
    }

    /// <summary>Registers or enriches a deduplicated command definition.</summary>
    public CommandDefinition RegisterDefinition(
        string detailedAction,
        CommandMetadata metadata,
        CommandScopeKind? scopeKind = null,
        Type? ownerType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        ArgumentNullException.ThrowIfNull(metadata);

        var trimmedAction = detailedAction.Trim();
        var id = string.IsNullOrWhiteSpace(metadata.Id) ? trimmedAction : metadata.Id.Trim();
        var resolvedScope = scopeKind ?? InferScopeKind(trimmedAction, metadata.ActiveOnly);

        if (definitions.TryGetValue(id, out var existing))
        {
            existing.MergeMetadata(metadata, resolvedScope, ownerType);
            return existing;
        }

        var created = new CommandDefinition(id, trimmedAction, resolvedScope, metadata, ownerType);
        if (userOverrides.TryGetValue(id, out var storedOverride))
        {
            if (IsOverrideValidForDefinition(created, storedOverride))
                created.SetOverride(storedOverride);
        }

        definitions.Add(id, created);
        orderedDefinitions.Add(created);
        Changed?.Invoke(this, EventArgs.Empty);
        return created;
    }

    /// <summary>Returns all shortcut conflicts that would occur if <paramref name="commandId"/> were assigned <paramref name="trigger"/>.</summary>
    public IReadOnlyList<CommandConflict> GetConflicts(string commandId, string? trigger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        if (string.IsNullOrWhiteSpace(trigger))
            return [];
        if (!definitions.TryGetValue(commandId, out var target))
            throw new KeyNotFoundException($"No command with ID '{commandId}' is registered.");

        if (!Shortcuts.TryParseLeaves(trigger, out var proposedLeaves, out _))
            return [];

        return FindConflicts(target, proposedLeaves);
    }

    /// <summary>Detects all active or overlapping-scope shortcut conflicts across currently registered commands.</summary>
    public IReadOnlyList<CommandConflict> GetAllConflicts()
    {
        var results = new List<CommandConflict>();
        var seenPairs = new HashSet<(string First, string Second, CanonicalShortcutKey Key)>();

        foreach (var def in orderedDefinitions)
        {
            if (string.IsNullOrWhiteSpace(def.EffectiveShortcut))
                continue;
            if (!Shortcuts.TryParseLeaves(def.EffectiveShortcut, out var leaves, out _))
                continue;

            foreach (var conflict in FindConflicts(def, leaves))
            {
                var a = string.CompareOrdinal(def.Id, conflict.ConflictingCommand.Id) <= 0 ? def.Id : conflict.ConflictingCommand.Id;
                var b = string.CompareOrdinal(def.Id, conflict.ConflictingCommand.Id) <= 0 ? conflict.ConflictingCommand.Id : def.Id;
                if (Shortcuts.TryParseLeaves(conflict.Trigger, out var conflictLeaves, out _) && conflictLeaves.Count > 0)
                {
                    if (!seenPairs.Add((a, b, conflictLeaves[0].CanonicalKey)))
                        continue;
                }
                results.Add(conflict);
            }
        }
        return results;
    }

    /// <summary>Attempts to remap or clear (<paramref name="trigger"/> = <see langword="null"/>/empty) a command's shortcut.</summary>
    public ShortcutUpdateResult TrySetShortcut(string commandId, string? trigger, bool allowConflicts = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        if (!definitions.TryGetValue(commandId, out var definition))
            return ShortcutUpdateResult.Failure($"No command with ID '{commandId}' is registered.");

        if (!definition.Remappable)
            return ShortcutUpdateResult.Failure($"Command '{commandId}' is not remappable.");

        var normalized = CommandDefinition.NormalizeTriggerOrNull(trigger);
        List<ParsedShortcutLeaf> leaves = [];
        if (normalized is not null)
        {
            if (!Shortcuts.TryParseLeaves(normalized, out leaves, out var parseError))
                return ShortcutUpdateResult.Failure(parseError ?? $"Invalid GTK shortcut trigger: {trigger}");

            if (!definition.AllowBareKeys)
            {
                foreach (var leaf in leaves)
                {
                    if (leaf.IsBareKey)
                    {
                        return ShortcutUpdateResult.Failure(
                            $"Shortcut trigger '{leaf.DisplayText}' must include an explicit non-Shift modifier (bare keys are not enabled for '{commandId}').");
                    }
                }
            }
        }

        var conflicts = normalized is not null ? FindConflicts(definition, leaves) : [];
        if (conflicts.Count > 0 && !allowConflicts)
            return ShortcutUpdateResult.Failure($"Shortcut '{normalized}' conflicts with '{conflicts[0].ConflictingCommand.Id}'.", conflicts);

        var oldShortcut = definition.EffectiveShortcut;
        var hadOverride = userOverrides.TryGetValue(commandId, out var previousOverride);

        if (string.Equals(normalized, definition.DefaultShortcut, StringComparison.Ordinal))
        {
            userOverrides.Remove(commandId);
            definition.ResetOverride();
        }
        else
        {
            userOverrides[commandId] = normalized;
            definition.SetOverride(normalized);
        }

        try
        {
            PersistOverrides();
        }
        catch (Exception ex)
        {
            // Roll back in-memory state if persistence failed
            if (hadOverride)
            {
                userOverrides[commandId] = previousOverride;
                definition.SetOverride(previousOverride);
            }
            else
            {
                userOverrides.Remove(commandId);
                definition.ResetOverride();
            }
            return ShortcutUpdateResult.Failure($"Failed to persist shortcut overrides: {ex.Message}", conflicts);
        }

        ApplyToLiveBindings(definition);
        ShortcutChanged?.Invoke(this, new CommandShortcutChangedEventArgs(definition, oldShortcut, definition.EffectiveShortcut, definition.HasOverride));
        Changed?.Invoke(this, EventArgs.Empty);
        return ShortcutUpdateResult.Ok(conflicts);
    }

    /// <summary>Remaps or clears a command's shortcut, throwing on validation failure or disallowed conflicts.</summary>
    public void SetShortcut(string commandId, string? trigger, bool allowConflicts = false)
    {
        var result = TrySetShortcut(commandId, trigger, allowConflicts);
        if (!result.Succeeded)
        {
            if (result.Conflicts.Count > 0)
                throw new InvalidOperationException(result.ErrorMessage);
            throw new ArgumentException(result.ErrorMessage, nameof(trigger));
        }
    }

    /// <summary>Explicitly unassigns/clears a remappable command's shortcut.</summary>
    public void ClearShortcut(string commandId) =>
        SetShortcut(commandId, null, allowConflicts: true);

    /// <summary>Resets a single command's shortcut back to its declared default.</summary>
    public bool ResetShortcut(string commandId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        if (!definitions.TryGetValue(commandId, out var definition))
            return false;

        var oldShortcut = definition.EffectiveShortcut;
        var removed = userOverrides.Remove(commandId);
        var changed = definition.ResetOverride();
        if (!removed && !changed)
            return false;

        PersistOverrides();
        ApplyToLiveBindings(definition);
        ShortcutChanged?.Invoke(this, new CommandShortcutChangedEventArgs(definition, oldShortcut, definition.EffectiveShortcut, isOverride: false));
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Resets all user shortcut overrides back to declared defaults.</summary>
    public void ResetAllShortcuts()
    {
        if (userOverrides.Count == 0)
            return;

        var affected = new List<(CommandDefinition Definition, string? OldShortcut)>();
        foreach (var id in userOverrides.Keys.ToArray())
        {
            userOverrides.Remove(id);
            if (definitions.TryGetValue(id, out var def))
            {
                var old = def.EffectiveShortcut;
                if (def.ResetOverride())
                    affected.Add((def, old));
            }
        }

        PersistOverrides();
        foreach (var (def, old) in affected)
        {
            ApplyToLiveBindings(def);
            ShortcutChanged?.Invoke(this, new CommandShortcutChangedEventArgs(def, old, def.EffectiveShortcut, isOverride: false));
        }
        if (affected.Count > 0)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Returns a snapshot of current user shortcut overrides.</summary>
    public IReadOnlyDictionary<string, string?> GetOverrides() =>
        new Dictionary<string, string?>(userOverrides, StringComparer.Ordinal);

    /// <summary>Replaces current overrides with <paramref name="overrides"/>, updating all active shortcuts and menus.</summary>
    public void ApplyOverrides(IReadOnlyDictionary<string, string?> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var oldEffective = definitions.ToDictionary(static p => p.Key, static p => p.Value.EffectiveShortcut, StringComparer.Ordinal);

        userOverrides.Clear();
        foreach (var def in orderedDefinitions)
            def.ResetOverride();

        foreach (var (id, rawTrigger) in overrides)
        {
            var normalized = CommandDefinition.NormalizeTriggerOrNull(rawTrigger);
            if (definitions.TryGetValue(id, out var def))
            {
                if (!def.Remappable || !IsOverrideValidForDefinition(def, normalized))
                    continue;
                if (!string.Equals(normalized, def.DefaultShortcut, StringComparison.Ordinal))
                {
                    userOverrides[id] = normalized;
                    def.SetOverride(normalized);
                }
            }
            else if (normalized is null || Shortcuts.IsValidTrigger(normalized))
            {
                userOverrides[id] = normalized;
            }
        }

        PersistOverrides();

        var anyChanged = false;
        foreach (var def in orderedDefinitions)
        {
            oldEffective.TryGetValue(def.Id, out var prev);
            if (!string.Equals(prev, def.EffectiveShortcut, StringComparison.Ordinal))
            {
                anyChanged = true;
                ApplyToLiveBindings(def);
                ShortcutChanged?.Invoke(this, new CommandShortcutChangedEventArgs(def, prev, def.EffectiveShortcut, def.HasOverride));
            }
        }

        if (anyChanged)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    internal IDisposable RegisterLiveActionScope(string commandId, string detailedAction, CommandScopeKind scopeKind, CommandMetadata? metadata, Type? ownerType)
    {
        var effectiveMeta = (metadata ?? new CommandMetadata()) with { Id = commandId };
        var def = RegisterDefinition(detailedAction, effectiveMeta, scopeKind, ownerType);
        def.AdjustScopeCount(+1);
        Changed?.Invoke(this, EventArgs.Empty);
        var disposed = false;
        return new CallbackDisposable(() =>
        {
            if (disposed)
                return;
            disposed = true;
            def.AdjustScopeCount(-1);
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    internal IDisposable RegisterLiveShortcut(
        string commandId,
        Gtk.Widget widget,
        ShortcutOptions options,
        Action<string?> applyEffectiveTrigger)
    {
        var binding = new LiveShortcutBinding(widget, options, applyEffectiveTrigger);
        if (!liveShortcuts.TryGetValue(commandId, out var list))
        {
            list = [];
            liveShortcuts.Add(commandId, list);
        }
        list.Add(binding);

        definitions.TryGetValue(commandId, out var def);
        def?.AdjustActiveShortcutCount(+1);
        Changed?.Invoke(this, EventArgs.Empty);

        var disposed = false;
        return new CallbackDisposable(() =>
        {
            if (disposed)
                return;
            disposed = true;
            if (liveShortcuts.TryGetValue(commandId, out var current))
            {
                current.Remove(binding);
                if (current.Count == 0)
                    liveShortcuts.Remove(commandId);
            }
            def?.AdjustActiveShortcutCount(-1);
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    internal IDisposable RegisterLiveAppAccelerator(string commandId, Action<string?> applyEffectiveTrigger)
    {
        if (!liveAppAccelerators.TryGetValue(commandId, out var list))
        {
            list = [];
            liveAppAccelerators.Add(commandId, list);
        }
        list.Add(applyEffectiveTrigger);

        definitions.TryGetValue(commandId, out var def);
        def?.AdjustActiveShortcutCount(+1);
        Changed?.Invoke(this, EventArgs.Empty);

        var disposed = false;
        return new CallbackDisposable(() =>
        {
            if (disposed)
                return;
            disposed = true;
            if (liveAppAccelerators.TryGetValue(commandId, out var current))
            {
                current.Remove(applyEffectiveTrigger);
                if (current.Count == 0)
                    liveAppAccelerators.Remove(commandId);
            }
            def?.AdjustActiveShortcutCount(-1);
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    private void ApplyToLiveBindings(CommandDefinition definition)
    {
        if (liveShortcuts.TryGetValue(definition.Id, out var bindings))
        {
            foreach (var binding in bindings.ToArray())
            {
                try { binding.ApplyEffectiveTrigger(definition.EffectiveShortcut); }
                catch (Exception ex)
                {
                    ReportError(ex, "UpdateShortcut", definition.Id);
                }
            }
        }

        if (liveAppAccelerators.TryGetValue(definition.Id, out var appCallbacks))
        {
            foreach (var callback in appCallbacks.ToArray())
            {
                try { callback(definition.EffectiveShortcut); }
                catch (Exception ex)
                {
                    ReportError(ex, "UpdateAppAccelerator", definition.Id);
                }
            }
        }
    }

    private List<CommandConflict> FindConflicts(CommandDefinition target, List<ParsedShortcutLeaf> proposedLeaves)
    {
        var results = new List<CommandConflict>();
        var targetKeys = new Dictionary<CanonicalShortcutKey, string>();
        foreach (var leaf in proposedLeaves)
        {
            if (!leaf.IsNever && leaf.DisplayText is { Length: > 0 } text)
                targetKeys[leaf.CanonicalKey] = text;
        }
        if (targetKeys.Count == 0)
            return results;

        foreach (var candidate in orderedDefinitions)
        {
            if (string.Equals(candidate.Id, target.Id, StringComparison.Ordinal))
                continue;
            if (string.IsNullOrWhiteSpace(candidate.EffectiveShortcut))
                continue;
            if (!Shortcuts.TryParseLeaves(candidate.EffectiveShortcut, out var candidateLeaves, out _))
                continue;

            var overlap = CheckScopeOverlap(target, candidate);
            if (!overlap.Overlaps)
                continue;

            foreach (var leaf in candidateLeaves)
            {
                if (leaf.IsNever)
                    continue;
                if (targetKeys.TryGetValue(leaf.CanonicalKey, out var triggerText))
                    results.Add(new CommandConflict(target.Id, candidate, triggerText, overlap.IsLiveOverlap));
            }
        }
        return results;
    }

    private (bool Overlaps, bool IsLiveOverlap) CheckScopeOverlap(CommandDefinition a, CommandDefinition b)
    {
        if (HasLiveOverlap(a, b))
            return (true, true);

        if (a.ScopeKind == CommandScopeKind.Application || b.ScopeKind == CommandScopeKind.Application)
            return (true, false);

        if (a.ScopeKind == CommandScopeKind.Window || b.ScopeKind == CommandScopeKind.Window)
        {
            if (!string.IsNullOrWhiteSpace(a.ContextGroup) &&
                !string.IsNullOrWhiteSpace(b.ContextGroup) &&
                !string.Equals(a.ContextGroup, b.ContextGroup, StringComparison.Ordinal))
            {
                return (false, false);
            }
            return (true, false);
        }

        if (!string.IsNullOrWhiteSpace(a.ContextGroup) && !string.IsNullOrWhiteSpace(b.ContextGroup))
            return (string.Equals(a.ContextGroup, b.ContextGroup, StringComparison.Ordinal), false);

        if ((a.ActiveOnly || a.ScopeKind == CommandScopeKind.Activation) &&
            (b.ActiveOnly || b.ScopeKind == CommandScopeKind.Activation))
        {
            if (a.OwnerType is not null && b.OwnerType is not null && a.OwnerType != b.OwnerType)
                return (false, false);
        }

        if (a.ScopeKind == CommandScopeKind.Item && b.ScopeKind == CommandScopeKind.Item &&
            a.OwnerType is not null && b.OwnerType is not null && a.OwnerType != b.OwnerType)
        {
            return (false, false);
        }

        return (true, false);
    }

    private bool HasLiveOverlap(CommandDefinition a, CommandDefinition b)
    {
        var aLive = liveShortcuts.TryGetValue(a.Id, out var aBindings) && aBindings.Count > 0;
        var bLive = liveShortcuts.TryGetValue(b.Id, out var bBindings) && bBindings.Count > 0;
        var aApp = liveAppAccelerators.ContainsKey(a.Id);
        var bApp = liveAppAccelerators.ContainsKey(b.Id);

        if ((aApp && (bApp || bLive)) || (bApp && aLive))
            return true;

        if (!aLive || !bLive)
            return false;

        foreach (var ab in aBindings!)
        {
            var aRoot = ab.Widget.GetRoot();
            foreach (var bb in bBindings!)
            {
                if (ReferenceEquals(ab.Widget, bb.Widget))
                    return true;
                var bRoot = bb.Widget.GetRoot();
                if (aRoot is not null && ReferenceEquals(aRoot, bRoot))
                    return true;
            }
        }
        return false;
    }

    private void LoadOverridesFromStore()
    {
        try
        {
            var loaded = overrideStore!.Load();
            foreach (var (id, raw) in loaded)
            {
                var normalized = CommandDefinition.NormalizeTriggerOrNull(raw);
                if (definitions.TryGetValue(id, out var def))
                {
                    if (!def.Remappable)
                        continue;
                    if (!IsOverrideValidForDefinition(def, normalized))
                    {
                        ReportError(new ArgumentException($"Ignored invalid persisted shortcut '{raw}' for command '{id}'."), "LoadOverrides", id);
                        continue;
                    }
                    if (!string.Equals(normalized, def.DefaultShortcut, StringComparison.Ordinal))
                    {
                        userOverrides[id] = normalized;
                        def.SetOverride(normalized);
                    }
                }
                else
                {
                    if (normalized is not null && !Shortcuts.IsValidTrigger(normalized))
                    {
                        ReportError(new ArgumentException($"Ignored invalid persisted shortcut '{raw}' for command '{id}'."), "LoadOverrides", id);
                        continue;
                    }
                    userOverrides[id] = normalized;
                }
            }
        }
        catch (Exception ex)
        {
            ReportError(ex, "LoadOverrides", null);
        }
    }

    private void PersistOverrides() =>
        overrideStore?.Save(new Dictionary<string, string?>(userOverrides, StringComparer.Ordinal));

    private void ReportError(Exception ex, string operation, string? context)
    {
        if (errorReporter is not null)
            errorReporter.Report(ex, ErrorSubsystem.Action, operation, ErrorPhase.Execution, context);
        else
            ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Action, operation, ErrorPhase.Execution, context);
    }

    private static bool IsOverrideValidForDefinition(CommandDefinition def, string? trigger)
    {
        if (trigger is null)
            return true;
        if (!Shortcuts.TryParseLeaves(trigger, out var leaves, out _))
            return false;
        if (!def.AllowBareKeys && leaves.Any(static l => l.IsBareKey))
            return false;
        return true;
    }

    internal static CommandScopeKind InferScopeKind(string detailedAction, bool activeOnly)
    {
        if (activeOnly)
            return CommandScopeKind.Activation;
        var dot = detailedAction.IndexOf('.');
        if (dot <= 0)
            return CommandScopeKind.Custom;
        return detailedAction[..dot] switch
        {
            "app" => CommandScopeKind.Application,
            "win" => CommandScopeKind.Window,
            "view" => CommandScopeKind.View,
            "item" => CommandScopeKind.Item,
            _ => CommandScopeKind.Custom
        };
    }

    private sealed class LiveShortcutBinding(
        Gtk.Widget widget,
        ShortcutOptions options,
        Action<string?> applyEffectiveTrigger)
    {
        public Gtk.Widget Widget { get; } = widget;
        public ShortcutOptions Options { get; } = options;
        public Action<string?> ApplyEffectiveTrigger { get; } = applyEffectiveTrigger;
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        private Action? onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref onDispose, null)?.Invoke();
    }
}
