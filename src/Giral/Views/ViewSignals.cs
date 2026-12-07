namespace Giral;

public abstract partial class View<TRoot> where TRoot : Gtk.Widget
{
    protected void ConnectSignal<TSender>(
        TSender sender,
        GObject.Signal<TSender> descriptor,
        GObject.SignalHandler<TSender> handler,
        bool after = false,
        string? detail = null)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
    {
        var relay = new SignalRelay<TSender, EventArgs>(Lifetime, (source, args) => handler(source, args));
        var forward = new GObject.SignalHandler<TSender>(relay.Invoke);
        RegisterSignal(sender, descriptor, relay.Clear, forward, after, detail);
    }

    protected void ConnectSignal<TSender, TArgs>(
        TSender sender,
        GObject.Signal<TSender, TArgs> descriptor,
        GObject.SignalHandler<TSender, TArgs> handler,
        bool after = false,
        string? detail = null)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
        where TArgs : GObject.SignalArgs, new()
    {
        var relay = new SignalRelay<TSender, TArgs>(Lifetime, handler.Invoke);
        var forward = new GObject.SignalHandler<TSender, TArgs>(relay.Invoke);
        RegisterSignal(sender, descriptor, relay.Clear, forward, after, detail);
    }

    protected void ConnectSignal<TSender, TResult>(
        TSender sender,
        GObject.ReturningSignal<TSender, TResult> descriptor,
        GObject.ReturningSignalHandler<TSender, TResult> handler,
        TResult fallback,
        bool after = false,
        string? detail = null)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
    {
        var relay = new ReturningSignalRelay<TSender, EventArgs, TResult>(Lifetime,
            (source, args) => handler(source, args), fallback);
        var forward = new GObject.ReturningSignalHandler<TSender, TResult>(relay.Invoke);
        RegisterSignal(sender, descriptor, relay.Clear, forward, after, detail);
    }

    protected void ConnectSignal<TSender, TArgs, TResult>(
        TSender sender,
        GObject.ReturningSignal<TSender, TArgs, TResult> descriptor,
        GObject.ReturningSignalHandler<TSender, TArgs, TResult> handler,
        TResult fallback,
        bool after = false,
        string? detail = null)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
        where TArgs : GObject.SignalArgs, new()
    {
        var relay = new ReturningSignalRelay<TSender, TArgs, TResult>(Lifetime, handler.Invoke, fallback);
        var forward = new GObject.ReturningSignalHandler<TSender, TArgs, TResult>(relay.Invoke);
        RegisterSignal(sender, descriptor, relay.Clear, forward, after, detail);
    }

    protected void ConnectSignalAsync<TSender>(
        TSender sender,
        GObject.Signal<TSender> descriptor,
        Func<TSender, EventArgs, CancellationToken, Task> handler,
        bool after = false,
        string? detail = null)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
    {
        var relay = new AsyncSignalRelay<TSender, EventArgs>(Lifetime, handler);
        var forward = new GObject.SignalHandler<TSender>(relay.Invoke);
        RegisterSignal(sender, descriptor, relay.Clear, forward, after, detail);
    }

    protected void ConnectSignalAsync<TSender, TArgs>(
        TSender sender,
        GObject.Signal<TSender, TArgs> descriptor,
        Func<TSender, TArgs, CancellationToken, Task> handler,
        bool after = false,
        string? detail = null)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
        where TArgs : GObject.SignalArgs, new()
    {
        var relay = new AsyncSignalRelay<TSender, TArgs>(Lifetime, handler);
        var forward = new GObject.SignalHandler<TSender, TArgs>(relay.Invoke);
        RegisterSignal(sender, descriptor, relay.Clear, forward, after, detail);
    }

    private void RegisterSignal<TSender>(
        TSender sender,
        GObject.Signal<TSender> descriptor,
        Action clear,
        GObject.SignalHandler<TSender> forward,
        bool after,
        string? detail)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
    {
        var registration = new SignalRegistration(Lifetime, clear,
            () => descriptor.Disconnect(sender, forward));
        descriptor.Connect(sender, forward, after, detail);
        Lifetime.OnRetire(registration.Release);
    }

    private void RegisterSignal<TSender, TArgs>(
        TSender sender,
        GObject.Signal<TSender, TArgs> descriptor,
        Action clear,
        GObject.SignalHandler<TSender, TArgs> forward,
        bool after,
        string? detail)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
        where TArgs : GObject.SignalArgs, new()
    {
        var registration = new SignalRegistration(Lifetime, clear,
            () => descriptor.Disconnect(sender, forward));
        descriptor.Connect(sender, forward, after, detail);
        Lifetime.OnRetire(registration.Release);
    }

    private void RegisterSignal<TSender, TResult>(
        TSender sender,
        GObject.ReturningSignal<TSender, TResult> descriptor,
        Action clear,
        GObject.ReturningSignalHandler<TSender, TResult> forward,
        bool after,
        string? detail)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
    {
        var registration = new SignalRegistration(Lifetime, clear,
            () => descriptor.Disconnect(sender, forward));
        descriptor.Connect(sender, forward, after, detail);
        Lifetime.OnRetire(registration.Release);
    }

    private void RegisterSignal<TSender, TArgs, TResult>(
        TSender sender,
        GObject.ReturningSignal<TSender, TArgs, TResult> descriptor,
        Action clear,
        GObject.ReturningSignalHandler<TSender, TArgs, TResult> forward,
        bool after,
        string? detail)
        where TSender : GObject.NativeObject, GObject.GTypeProvider
        where TArgs : GObject.SignalArgs, new()
    {
        var registration = new SignalRegistration(Lifetime, clear,
            () => descriptor.Disconnect(sender, forward));
        descriptor.Connect(sender, forward, after, detail);
        Lifetime.OnRetire(registration.Release);
    }

    private sealed class SignalRelay<TSender, TArgs>(
        LifetimeScope lifetime,
        Action<TSender, TArgs> target)
    {
        private LifetimeScope? lifetime = lifetime;
        private Action<TSender, TArgs>? target = target;

        public void Invoke(TSender sender, TArgs args)
        {
            var currentTarget = Volatile.Read(ref target);
            var currentLifetime = Volatile.Read(ref lifetime);
            if (currentTarget is null || currentLifetime is null || !currentLifetime.IsActive) return;
            try { currentTarget(sender, args); }
            catch (Exception error) { currentLifetime.Report(error, ErrorSubsystem.Signal, "Invoke"); }
        }

        public void Clear()
        {
            Interlocked.Exchange(ref target, null);
            Interlocked.Exchange(ref lifetime, null);
        }
    }

    private sealed class ReturningSignalRelay<TSender, TArgs, TResult>(
        LifetimeScope lifetime,
        Func<TSender, TArgs, TResult> target,
        TResult fallback)
    {
        private LifetimeScope? lifetime = lifetime;
        private Func<TSender, TArgs, TResult>? target = target;
        private readonly TResult fallback = fallback;

        public TResult Invoke(TSender sender, TArgs args)
        {
            var currentTarget = Volatile.Read(ref target);
            var currentLifetime = Volatile.Read(ref lifetime);
            if (currentTarget is null || currentLifetime is null || !currentLifetime.IsActive) return fallback;
            try { return currentTarget(sender, args); }
            catch (Exception error)
            {
                currentLifetime.Report(error, ErrorSubsystem.Signal, "InvokeReturning");
                return fallback;
            }
        }

        public void Clear()
        {
            Interlocked.Exchange(ref target, null);
            Interlocked.Exchange(ref lifetime, null);
        }
    }

    private sealed class AsyncSignalRelay<TSender, TArgs>(
        LifetimeScope lifetime,
        Func<TSender, TArgs, CancellationToken, Task> target)
    {
        private LifetimeScope? lifetime = lifetime;
        private Func<TSender, TArgs, CancellationToken, Task>? target = target;

        public void Invoke(TSender sender, TArgs args)
        {
            var currentTarget = Volatile.Read(ref target);
            var currentLifetime = Volatile.Read(ref lifetime);
            if (currentTarget is null || currentLifetime is null || !currentLifetime.IsActive) return;
            try { currentLifetime.Run(token => currentTarget(sender, args, token), ErrorSubsystem.Signal, "InvokeAsync"); }
            catch (Exception error) { currentLifetime.Report(error, ErrorSubsystem.Signal, "InvokeAsync"); }
        }

        public void Clear()
        {
            Interlocked.Exchange(ref target, null);
            Interlocked.Exchange(ref lifetime, null);
        }
    }

    private sealed class SignalRegistration(
        LifetimeScope lifetime,
        Action clear,
        Action disconnect)
    {
        private LifetimeScope? lifetime = lifetime;
        private Action? clear = clear;
        private Action? disconnect = disconnect;

        public void Release()
        {
            _ = Interlocked.Exchange(ref lifetime, null);
            var clearRoute = Interlocked.Exchange(ref clear, null);
            var detach = Interlocked.Exchange(ref disconnect, null);
            try { clearRoute?.Invoke(); }
            finally { detach?.Invoke(); }
        }
    }
}
