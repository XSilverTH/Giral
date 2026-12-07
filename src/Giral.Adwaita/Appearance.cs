namespace Giral.Adwaita;

/// <summary>Reads and controls the process-wide Adwaita appearance settings.</summary>
public sealed class Appearance
{
    private readonly ViewContext context;
    private readonly Adw.StyleManager manager;

    public Appearance(ViewContext context)
    {
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, this);
        manager = Adw.StyleManager.GetDefault();
    }

    public Adw.ColorScheme Scheme
    {
        get
        {
            context.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, this);
            return manager.ColorScheme;
        }
        set
        {
            context.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, this);
            manager.ColorScheme = value;
        }
    }

    public bool Dark
    {
        get
        {
            context.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, this);
            return manager.Dark;
        }
    }

    public bool HighContrast
    {
        get
        {
            context.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, this);
            return manager.HighContrast;
        }
    }

    /// <summary>Invokes <paramref name="changed"/> when the effective appearance changes.</summary>
    public IDisposable Watch(Action changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, this);

        var watch = new AppearanceWatch(context, manager, changed);
        watch.Attach(context.Lifetime.OnRetire(watch.Dispose));
        return watch;
    }

    private sealed class AppearanceWatch(ViewContext context, Adw.StyleManager manager, Action changed) : IDisposable
    {
        private Action? changed = changed;
        private ViewContext? context = context;
        private Adw.StyleManager? manager = manager;
        private IDisposable? release;
        private bool disposed;

        internal void Attach(IDisposable release)
        {
            this.release = release;
            GObject.Object.NotifySignal.Connect(manager!, NotifyScheme, detail: "color-scheme");
            GObject.Object.NotifySignal.Connect(manager!, NotifyDark, detail: "dark");
            GObject.Object.NotifySignal.Connect(manager!, NotifyHighContrast, detail: "high-contrast");
        }

        private void NotifyScheme(GObject.Object sender, GObject.Object.NotifySignalArgs args) => Notify();
        private void NotifyDark(GObject.Object sender, GObject.Object.NotifySignalArgs args) => Notify();
        private void NotifyHighContrast(GObject.Object sender, GObject.Object.NotifySignalArgs args) => Notify();

        private void Notify()
        {
            var owner = context;
            if (owner is null || changed is null || !owner.Lifetime.IsActive)
                return;

            try
            {
                owner.Dispatcher.Post(() =>
                {
                    var current = Volatile.Read(ref changed);
                    if (current is null || !owner.Lifetime.IsActive)
                        return;
                    try { current(); }
                    catch (Exception ex) { owner.Lifetime.Report(ex, ErrorSubsystem.Desktop, "AppearanceChanged"); }
                });
            }
            catch (InvalidOperationException) when (!owner.Lifetime.IsActive)
            {
            }
            catch (Exception ex)
            {
                owner.Lifetime.Report(ex, ErrorSubsystem.Desktop, "AppearanceNotify");
            }
        }


        public void Dispose()
        {
            if (disposed)
                return;
            context!.Dispatcher.VerifyAccess();
            disposed = true;
            context = null;
            changed = null;
            var native = manager!;
            manager = null;
            List<Exception>? errors = null;
            try { GObject.Object.NotifySignal.Disconnect(native, NotifyScheme); } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { GObject.Object.NotifySignal.Disconnect(native, NotifyDark); } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { GObject.Object.NotifySignal.Disconnect(native, NotifyHighContrast); } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { release?.Dispose(); } catch (Exception ex) { (errors ??= []).Add(ex); }
            release = null;
            if (errors is { Count: 1 }) throw errors[0];
            if (errors is { Count: > 1 }) throw new AggregateException(errors);
        }
    }
}
