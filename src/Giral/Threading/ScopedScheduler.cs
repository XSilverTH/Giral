namespace Giral;

/// <summary>Schedules callbacks on the GLib main loop, owned by a lifetime scope.</summary>
public static class ScopedScheduler
{
    public static IDisposable Delay(LifetimeScope lifetime, TimeSpan delay, Action callback)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(callback);
        VerifyActive(lifetime);
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        return new Source(lifetime, (uint)Math.Clamp(Math.Ceiling(delay.TotalMilliseconds), 1, uint.MaxValue), 0, callback);
    }

    public static IDisposable Repeat(LifetimeScope lifetime, TimeSpan interval, Func<bool> callback)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(callback);
        VerifyActive(lifetime);
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        return new Source(lifetime, (uint)Math.Clamp(Math.Ceiling(interval.TotalMilliseconds), 1, uint.MaxValue), 1, callback);
    }

    public static IDisposable Idle(LifetimeScope lifetime, Action callback)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(callback);
        VerifyActive(lifetime);
        return new Source(lifetime, 0, 2, callback);
    }

    public static IDisposable Frames(LifetimeScope lifetime, Gtk.Widget widget, Func<Gdk.FrameClock, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(callback);
        VerifyActive(lifetime);
        return new FrameSource(lifetime, widget, callback);
    }

    public static ScopedCoalescer<T> Debounce<T>(LifetimeScope lifetime, IUiDispatcher dispatcher, TimeSpan delay, Action<T> callback)
    {
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        return new ScopedCoalescer<T>(lifetime, dispatcher, delay, true, callback);
    }

    public static ScopedCoalescer<T> Throttle<T>(LifetimeScope lifetime, IUiDispatcher dispatcher, TimeSpan interval, Action<T> callback)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        return new ScopedCoalescer<T>(lifetime, dispatcher, interval, false, callback);
    }

    internal static void VerifyActive(LifetimeScope lifetime)
    {
        if (!lifetime.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
    }

    private sealed class Source : IDisposable
    {
        private LifetimeScope? lifetime;
        private IDisposable? registration;
        private uint id;
        private Action? callback;
        private Func<bool>? repeat;
        private readonly int mode;
        private bool stopped;

        internal Source(LifetimeScope owner, uint milliseconds, int mode, Action callback)
            : this(owner, milliseconds, mode, callback, null) { }

        internal Source(LifetimeScope owner, uint milliseconds, int mode, Func<bool> callback)
            : this(owner, milliseconds, mode, null, callback) { }

        private Source(LifetimeScope owner, uint milliseconds, int mode, Action? callback, Func<bool>? repeat)
        {
            owner.VerifyAccess();
            lifetime = owner;
            this.mode = mode;
            this.callback = callback;
            this.repeat = repeat;
            try
            {
                registration = owner.OnRetire(Dispose);
                id = mode == 2
                    ? GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, Fire)
                    : GLib.Functions.TimeoutAdd(GLib.Constants.PRIORITY_DEFAULT, milliseconds, Fire);
                if (id == 0) Stop(false);
            }
            catch
            {
                Stop(false);
                throw;
            }
        }

        private bool Fire()
        {
            var owner = lifetime;
            if (owner is null || !owner.IsActive) { Stop(false); return false; }
            try
            {
                if (repeat is not null)
                {
                    if (repeat()) return true;
                }
                else callback!();
            }
            catch (Exception ex)
            {
                owner.Report(ex, ErrorSubsystem.Dispatcher, mode == 2 ? "Idle" : mode == 1 ? "Repeat" : "Delay");
            }
            Stop(false);
            return false;
        }

        public void Dispose() => Stop(true);

        private void Stop(bool remove)
        {
            if (stopped) return;
            var owner = lifetime;
            if (owner is null) { stopped = true; return; }
            owner.VerifyAccess();
            stopped = true;
            lifetime = null;
            var registration = this.registration; this.registration = null;
            var source = id; id = 0;
            callback = null; repeat = null;
            registration?.Dispose();
            if (remove && source != 0) GLib.Functions.SourceRemove(source);
        }
    }

    private sealed class FrameSource : IDisposable
    {
        private LifetimeScope? lifetime;
        private Gtk.Widget? widget;
        private Func<Gdk.FrameClock, bool>? callback;
        private IDisposable? registration;
        private uint id;
        private bool stopped;

        internal FrameSource(LifetimeScope owner, Gtk.Widget target, Func<Gdk.FrameClock, bool> action)
        {
            owner.VerifyAccess();
            lifetime = owner; widget = target; callback = action;
            try
            {
                registration = owner.OnRetire(Dispose);
                id = target.AddTickCallback(Tick);
                if (id == 0) Stop();
            }
            catch
            {
                Stop();
                throw;
            }
        }

        private bool Tick(Gtk.Widget target, Gdk.FrameClock clock)
        {
            var owner = lifetime;
            if (owner is null || !owner.IsActive) { Stop(); return false; }
            try { if (callback!(clock)) return true; }
            catch (Exception ex) { owner.Report(ex, ErrorSubsystem.Dispatcher, "Frames"); }
            Stop();
            return false;
        }

        public void Dispose() => Stop();

        private void Stop()
        {
            if (stopped) return;
            var owner = lifetime;
            if (owner is null) { stopped = true; return; }
            owner.VerifyAccess();
            stopped = true;
            lifetime = null;
            var registration = this.registration; this.registration = null;
            var target = widget; widget = null;
            var source = id; id = 0;
            callback = null;
            registration?.Dispose();
            if (source != 0) target?.RemoveTickCallback(source);
        }
    }
}
