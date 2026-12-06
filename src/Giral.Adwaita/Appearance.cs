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
        watch.Attach(context.Lifetime.OnRelease(watch.Dispose));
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
            if (context is not { } owner || changed is null || !owner.Lifetime.IsActive)
                return;

            owner.Dispatcher.Post(() =>
            {
                var current = Volatile.Read(ref changed);
                if (current is not null && owner.Lifetime.IsActive)
                    current();
            });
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
            GObject.Object.NotifySignal.Disconnect(native, NotifyScheme);
            GObject.Object.NotifySignal.Disconnect(native, NotifyDark);
            GObject.Object.NotifySignal.Disconnect(native, NotifyHighContrast);
            release?.Dispose();
            release = null;
        }
    }
}
