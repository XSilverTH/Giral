namespace Giral;

/// <summary>A reusable, lifetime-scoped GLib delay timer that can be restarted or cancelled.</summary>
public sealed class ScopedDelay : IDisposable
{
    private LifetimeScope? lifetime;
    private Action? callback;
    private IDisposable? registration;
    private uint sourceId;
    private TimeSpan delay;
    private bool retired;
    private bool disposed;

    internal ScopedDelay(LifetimeScope lifetime, TimeSpan delay, Action callback, bool startImmediately)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(callback);
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay));
        lifetime.VerifyAccess();
        ScopedScheduler.VerifyActive(lifetime);

        this.lifetime = lifetime;
        this.delay = delay;
        this.callback = callback;
        registration = lifetime.OnRetire(Retire);
        if (startImmediately)
            ScheduleCore();
    }

    public TimeSpan Delay => delay;
    public bool IsPending => sourceId != 0 && !disposed && !retired;
    public bool IsDisposed => disposed || retired;

    /// <summary>Cancels any pending invocation and starts a fresh delay countdown.</summary>
    public void Restart()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (retired || lifetime is not { IsActive: true } owner)
            return;
        owner.VerifyAccess();
        CancelCore();
        ScheduleCore();
    }

    /// <summary>Updates the delay interval, cancels any pending invocation, and starts a fresh countdown.</summary>
    public void Restart(TimeSpan nextDelay)
    {
        if (nextDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(nextDelay));
        ObjectDisposedException.ThrowIf(disposed, this);
        delay = nextDelay;
        Restart();
    }

    /// <summary>Cancels the pending invocation without disposing this handle so it may be restarted later.</summary>
    public void Cancel()
    {
        if (disposed || retired || lifetime is not { } owner)
            return;
        owner.VerifyAccess();
        CancelCore();
    }

    public void Dispose()
    {
        if (disposed)
            return;
        var owner = lifetime;
        owner?.VerifyAccess();
        disposed = true;
        StopAndDetach();
    }

    private void Retire()
    {
        if (retired || disposed)
            return;
        retired = true;
        StopAndDetach();
    }

    private void StopAndDetach()
    {
        CancelCore();
        var reg = registration;
        registration = null;
        lifetime = null;
        callback = null;
        reg?.Dispose();
    }

    private void ScheduleCore()
    {
        if (disposed || retired || lifetime is not { IsActive: true })
            return;
        var ms = (uint)Math.Clamp(Math.Ceiling(delay.TotalMilliseconds), 1, uint.MaxValue);
        sourceId = GLib.Functions.TimeoutAdd(GLib.Constants.PRIORITY_DEFAULT, ms, Fire);
    }

    private void CancelCore()
    {
        var id = sourceId;
        if (id != 0)
        {
            sourceId = 0;
            GLib.Functions.SourceRemove(id);
        }
    }

    private bool Fire()
    {
        sourceId = 0;
        var owner = lifetime;
        var action = callback;
        if (disposed || retired || owner is null || !owner.IsActive || action is null)
            return false;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            owner.Report(ex, ErrorSubsystem.Dispatcher, "Delay");
        }
        return false;
    }
}

/// <summary>Schedules callbacks on the GLib main loop, owned by a lifetime scope.</summary>
public static class ScopedScheduler
{
    public static ScopedDelay Delay(LifetimeScope lifetime, TimeSpan delay, Action callback)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(callback);
        VerifyActive(lifetime);
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        return new ScopedDelay(lifetime, delay, callback, startImmediately: true);
    }

    public static ScopedDelay CreateDelay(LifetimeScope lifetime, TimeSpan delay, Action callback)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(callback);
        VerifyActive(lifetime);
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        return new ScopedDelay(lifetime, delay, callback, startImmediately: false);
    }

    public static Task DelayAsync(LifetimeScope lifetime, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        VerifyActive(lifetime);
        lifetime.VerifyAccess();
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);
        if (!lifetime.IsActive)
            return Task.FromCanceled(lifetime.CancellationToken);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = UiDispatcher.TryFromCurrentSynchronizationContext();
        ScopedDelay? timer = null;
        IDisposable? retireReg = null;
        CancellationTokenRegistration tokenReg = default;
        var completed = 0;

        void Cleanup()
        {
            retireReg?.Dispose();
            retireReg = null;
            tokenReg.Dispose();
            if (timer is { } activeTimer)
            {
                timer = null;
                if (dispatcher is null || dispatcher.CheckAccess())
                {
                    if (lifetime.IsActive)
                        activeTimer.Dispose();
                }
                else
                {
                    try { dispatcher.Post(activeTimer.Dispose); }
                    catch (InvalidOperationException) { }
                }
            }
        }

        retireReg = lifetime.OnRetire(() =>
        {
            if (Interlocked.Exchange(ref completed, 1) == 0)
            {
                tcs.TrySetCanceled(lifetime.CancellationToken);
                Cleanup();
            }
        });

        if (cancellationToken.CanBeCanceled)
        {
            tokenReg = cancellationToken.Register(() =>
            {
                if (Interlocked.Exchange(ref completed, 1) == 0)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    Cleanup();
                }
            });
        }

        timer = Delay(lifetime, delay, () =>
        {
            if (Interlocked.Exchange(ref completed, 1) == 0)
            {
                Cleanup();
                tcs.TrySetResult();
            }
        });

        return tcs.Task;
    }

    public static IDisposable Repeat(LifetimeScope lifetime, TimeSpan interval, Func<bool> callback)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(callback);
        VerifyActive(lifetime);
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        return new Source(lifetime, (uint)Math.Clamp(Math.Ceiling(interval.TotalMilliseconds), 1, uint.MaxValue), 1, callback);
    }

    public static IDisposable Repeat(LifetimeScope lifetime, TimeSpan interval, Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Repeat(lifetime, interval, () =>
        {
            callback();
            return true;
        });
    }

    public static IDisposable RepeatAsync(LifetimeScope lifetime, TimeSpan interval, Func<CancellationToken, ValueTask<bool>> callback)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(callback);
        VerifyActive(lifetime);
        lifetime.VerifyAccess();
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        return new AsyncRepeatSource(lifetime, interval, callback);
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

    public static ScopedCoalescer Debounce(LifetimeScope lifetime, IUiDispatcher dispatcher, TimeSpan delay, Action callback)
    {
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        return new ScopedCoalescer(lifetime, dispatcher, delay, true, callback);
    }

    public static ScopedCoalescer<T> Throttle<T>(LifetimeScope lifetime, IUiDispatcher dispatcher, TimeSpan interval, Action<T> callback)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        return new ScopedCoalescer<T>(lifetime, dispatcher, interval, false, callback);
    }

    public static ScopedCoalescer Throttle(LifetimeScope lifetime, IUiDispatcher dispatcher, TimeSpan interval, Action callback)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        return new ScopedCoalescer(lifetime, dispatcher, interval, false, callback);
    }

    internal static void VerifyActive(LifetimeScope lifetime)
    {
        if (!lifetime.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
    }

    private sealed class AsyncRepeatSource : IDisposable
    {
        private LifetimeScope? lifetime;
        private readonly TimeSpan interval;
        private Func<CancellationToken, ValueTask<bool>>? callback;
        private CancellationTokenSource? cancelSource;
        private IDisposable? registration;
        private ScopedDelay? delay;
        private bool stopped;

        internal AsyncRepeatSource(LifetimeScope owner, TimeSpan interval, Func<CancellationToken, ValueTask<bool>> callback)
        {
            owner.VerifyAccess();
            lifetime = owner;
            this.interval = interval;
            this.callback = callback;
            cancelSource = CancellationTokenSource.CreateLinkedTokenSource(owner.CancellationToken);
            registration = owner.OnRetire(Dispose);
            ScheduleNext();
        }

        private void ScheduleNext()
        {
            if (stopped || lifetime is not { IsActive: true } owner)
                return;
            delay = Delay(owner, interval, OnTick);
        }

        private void OnTick()
        {
            delay = null;
            if (stopped || lifetime is not { IsActive: true } owner || callback is null || cancelSource is null)
                return;
            owner.Run(async _ =>
            {
                var currentCallback = callback;
                var cts = cancelSource;
                if (stopped || currentCallback is null || cts is null || cts.IsCancellationRequested)
                    return;

                bool continueLoop;
                try
                {
                    continueLoop = await currentCallback(cts.Token);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested || !owner.IsActive)
                {
                    return;
                }
                catch (Exception ex)
                {
                    owner.Report(ex, ErrorSubsystem.Dispatcher, "RepeatAsync");
                    Dispose();
                    return;
                }

                if (continueLoop && !stopped && owner.IsActive && !cts.IsCancellationRequested)
                    ScheduleNext();
                else
                    Dispose();
            }, ErrorSubsystem.Dispatcher, "RepeatAsync");
        }

        public void Dispose()
        {
            if (stopped)
                return;
            var owner = lifetime;
            owner?.VerifyAccess();
            stopped = true;
            lifetime = null;
            callback = null;
            var activeDelay = delay;
            delay = null;
            var reg = registration;
            registration = null;
            var cts = cancelSource;
            cancelSource = null;

            try { cts?.Cancel(); } catch { }
            cts?.Dispose();
            activeDelay?.Dispose();
            reg?.Dispose();
        }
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
