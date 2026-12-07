using System.Text.Json;

namespace Giral;

/// <summary>A window's restorable size and presentation state. Position is intentionally not persisted.</summary>
public readonly record struct WindowState(int Width, int Height, bool Maximized, bool Fullscreen);

public interface IWindowStateStore
{
    WindowState? Load(string key);
    void Save(string key, WindowState state);
}

/// <summary>Stores window states as a JSON object keyed by application-defined window IDs.</summary>
/// <remarks>
/// A malformed file is treated as having no saved state by <see cref="Load"/>. A subsequent
/// <see cref="Save"/> refuses to overwrite it, so corruption is not silently destroyed.
/// Writes replace the file atomically within its directory.
/// </remarks>
public sealed class JsonWindowStateStore(string path) : IWindowStateStore
{
    private readonly string path = Path.GetFullPath(path ?? throw new ArgumentNullException(nameof(path)));
    private readonly object gate = new();

    public WindowState? Load(string key)
    {
        ValidateKey(key);
        lock (gate)
        {
            if (!File.Exists(path))
                return null;

            try
            {
                return ReadStates(File.ReadAllBytes(path)).TryGetValue(key, out var state) ? state : null;
            }
            catch (JsonException)
            {
                return null;
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }
    }

    public void Save(string key, WindowState state)
    {
        ValidateKey(key);
        ValidateState(state);
        lock (gate)
        {
            var states = File.Exists(path) ? ReadStatesForSave() : new Dictionary<string, WindowState>(StringComparer.Ordinal);
            states[key] = state;

            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    foreach (var (entryKey, entryState) in states)
                    {
                        writer.WritePropertyName(entryKey);
                        writer.WriteStartObject();
                        writer.WriteNumber("width", entryState.Width);
                        writer.WriteNumber("height", entryState.Height);
                        writer.WriteBoolean("maximized", entryState.Maximized);
                        writer.WriteBoolean("fullscreen", entryState.Fullscreen);
                        writer.WriteEndObject();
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

    private Dictionary<string, WindowState> ReadStatesForSave()
    {
        try
        {
            return ReadStates(File.ReadAllBytes(path));
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"Window state file '{path}' is corrupt; refusing to overwrite it.", error);
        }
    }

    private static Dictionary<string, WindowState> ReadStates(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Window state file root must be an object.");

        var states = new Dictionary<string, WindowState>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var value = property.Value;
            if (value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("width", out var width) || width.ValueKind != JsonValueKind.Number ||
                !width.TryGetInt32(out var w) ||
                !value.TryGetProperty("height", out var height) || height.ValueKind != JsonValueKind.Number ||
                !height.TryGetInt32(out var h) ||
                !value.TryGetProperty("maximized", out var maximized) || maximized.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !value.TryGetProperty("fullscreen", out var fullscreen) || fullscreen.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                w <= 0 || h <= 0)
                throw new InvalidDataException($"Window state '{property.Name}' is invalid.");

            states[property.Name] = new WindowState(w, h, maximized.GetBoolean(), fullscreen.GetBoolean());
        }
        return states;
    }

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("A non-empty window state key is required.", nameof(key));
    }

    private static void ValidateState(WindowState state)
    {
        if (state.Width <= 0 || state.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(state), "Window dimensions must be positive.");
    }
}

/// <summary>Restores and persists a GTK window's size and state without requesting a screen position.</summary>
public static class WindowStateTracking
{
    /// <summary>Restores state immediately and tracks native maximize/fullscreen changes until the context releases.</summary>
    /// <remarks>Call before presenting the window. GTK/Wayland does not provide portable placement control.</remarks>
    public static void Attach(Gtk.Window window, ViewContext context, IWindowStateStore store, string key)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);

        var state = store.Load(key);
        var tracking = new Tracking(window, context, store, key, state);
        tracking.Restore();
        tracking.Connect();
        context.Lifetime.OnRetire(tracking.Release);
    }

    private sealed class Tracking(Gtk.Window window, ViewContext context, IWindowStateStore store, string key, WindowState? saved)
    {
        private int width = saved?.Width ?? 0;
        private int height = saved?.Height ?? 0;
        private bool maximized;
        private bool fullscreen;
        private bool released;
        private readonly Relay callbacks = new();

        internal void Restore()
        {
            if (saved is { } state)
            {
                width = state.Width;
                height = state.Height;
                maximized = state.Maximized;
                fullscreen = state.Fullscreen;
                window.SetDefaultSize(width, height);
                if (maximized)
                    window.Maximize();
                if (fullscreen)
                    window.Fullscreen();
            }
            else
            {
                window.GetDefaultSize(out width, out height);
            }
        }

        internal void Connect()
        {
            callbacks.Target = this;
            GObject.Object.NotifySignal.Connect(window, callbacks.Notify, detail: "maximized");
            GObject.Object.NotifySignal.Connect(window, callbacks.Notify, detail: "fullscreened");
            window.OnUnmap += callbacks.Unmap;
        }

        private sealed class Relay
        {
            internal Tracking? Target { get; set; }
            internal void Notify(GObject.Object sender, GObject.Object.NotifySignalArgs args)
            {
                try { Target?.OnWindowNotify(); }
                catch (Exception error) { Target?.Report(error, "WindowStateNotify", ErrorPhase.Execution); }
            }
            internal void Unmap(Gtk.Widget sender, EventArgs args)
            {
                try { Target?.CaptureNormalSize(); }
                catch (Exception error) { Target?.Report(error, "WindowUnmap", ErrorPhase.Execution); }
            }
        }

        private void OnWindowNotify()
        {
            if (released)
                return;

            maximized = window.IsMaximized();
            fullscreen = window.IsFullscreen();
        }

        internal void Release()
        {
            if (released)
                return;
            released = true;
            callbacks.Target = null;
            try { GObject.Object.NotifySignal.Disconnect(window, callbacks.Notify); }
            catch (Exception error) { Report(error, "DisconnectWindowState", ErrorPhase.Teardown); }
            try { window.OnUnmap -= callbacks.Unmap; }
            catch (Exception error) { Report(error, "DisconnectWindowUnmap", ErrorPhase.Teardown); }
            try { CaptureNormalSize(); }
            catch (Exception error) { Report(error, "CaptureWindowSize", ErrorPhase.Teardown); }
            Save();
        }

        private void CaptureNormalSize()
        {
            if (maximized || fullscreen)
                return;
            var currentWidth = window.GetWidth();
            var currentHeight = window.GetHeight();
            if (currentWidth > 0 && currentHeight > 0)
            {
                width = currentWidth;
                height = currentHeight;
            }
        }

        private void Save()
        {
            if (width <= 0 || height <= 0)
                return;
            try
            {
                store.Save(key, new WindowState(width, height, maximized, fullscreen));
            }
            catch (Exception error)
            {
                Report(error, "SaveWindowState", ErrorPhase.Teardown);
            }
        }

        private void Report(Exception error, string operation, ErrorPhase phase) =>
            context.Lifetime.Report(error, ErrorSubsystem.Desktop, operation, phase);
    }
}
