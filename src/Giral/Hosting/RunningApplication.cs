using Microsoft.Extensions.DependencyInjection;

namespace Giral;

public sealed class RunningApplication
{
    private sealed record PendingCommand(string[]? Arguments, Action<int>? Complete);
    private enum State { Created, Starting, Running, Stopping, Stopped }
    private sealed record OwnedWindow(AsyncServiceScope Scope, IWindowSource Controller, LifetimeScope Lifetime);
    private sealed class SignalRelay(RunningApplication target)
    {
        public RunningApplication? Target { get; set; } = target;
    }

    private readonly ApplicationBuilder builder;
    private readonly Dictionary<Gtk.Window, OwnedWindow> windows = new();
    private readonly Queue<PendingCommand> pendingCommands = new();
    private LifetimeScope? lifetime;
    private LifetimeScope? startupLifetime;
    private ViewContext? startupContext;
    private bool startupComplete;
    private readonly List<Task> windowClosures = new();
    private Gtk.Application? application;
    private SignalRelay? relay;
    private GObject.SignalHandler<Gio.Application>? startupHandler;
    private GObject.SignalHandler<Gio.Application>? activateHandler;
    private GObject.ReturningSignalHandler<Gio.Application, Gio.Application.CommandLineSignalArgs, int>? commandLineHandler;
    private GObject.SignalHandler<Gtk.Application, Gtk.Application.WindowRemovedSignalArgs>? windowRemovedHandler;
    private GObject.SignalHandler<Gio.Application>? shutdownHandler;
    private UiDispatcher? dispatcher;
    private ServiceProvider? root;
    private State state;
    private bool held;
    private bool runFailed;
    private int exitCode;
    private bool hasExitCode;

    internal RunningApplication(ApplicationBuilder builder) => this.builder = builder;

    public ApplicationMetadata Metadata => builder.Metadata;
    public LifetimeScope Lifetime => lifetime ?? throw new InvalidOperationException("The application lifetime is available after the primary application has started.");
    public ViewContext StartupContext => startupContext ?? throw new InvalidOperationException("The startup context is available after the primary application has started.");
    public Gtk.Application NativeApplication => application ?? throw new InvalidOperationException("The application has not been run.");
    public IUiDispatcher Dispatcher => state is State.Running or State.Stopping
        ? dispatcher!
        : throw new InvalidOperationException("The UI dispatcher is available after application startup.");

    public int Run()
    {
        if (state != State.Created)
            throw new InvalidOperationException("A running application can only be run once.");
        state = State.Starting;
        var previousContext = SynchronizationContext.Current;
        try
        {
            application = builder.ApplicationFactory(builder.ApplicationId, builder.Flags | Gio.ApplicationFlags.HandlesCommandLine);
            if (GLib.Functions.CheckVersion(2, 80, 0) is { } versionError)
                throw new PlatformNotSupportedException($"Giral command forwarding requires GLib 2.80: {versionError}");
            relay = new SignalRelay(this);
            var target = relay;
            startupHandler = (_, _) => target.Target?.OnStartup();
            activateHandler = (_, _) => target.Target?.OnActivate();
            commandLineHandler = (sender, args) => target.Target?.OnCommandLine(args) ?? 1;
            windowRemovedHandler = (sender, args) => target.Target?.OnWindowRemoved(args);
            shutdownHandler = (_, _) => target.Target?.OnShutdown();
            application.OnStartup += startupHandler;
            application.OnActivate += activateHandler;
            application.OnCommandLine += commandLineHandler;
            application.OnWindowRemoved += windowRemovedHandler;
            application.OnShutdown += shutdownHandler;
            dispatcher = new UiDispatcher(Report);
            SynchronizationContext.SetSynchronizationContext(dispatcher.CreateContext());
            var args = Environment.GetCommandLineArgs();
            var nativeStatus = application.Run([args[0], .. builder.Args]);
            return runFailed ? 1 : hasExitCode ? exitCode : nativeStatus;
        }
        catch (Exception ex)
        {
            runFailed = true;
            Report(ex);
            return 1;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            dispatcher?.Seal();
            state = State.Stopped;
            DetachSignals();
        }
    }

    public Gtk.Window OpenWindow()
    {
        dispatcher!.VerifyAccess();
        if (state != State.Running)
            throw new InvalidOperationException("Windows can only be opened while the application is running.");
        var factory = builder.WindowFactory ?? throw new InvalidOperationException("No main window has been configured.");
        var scope = root!.CreateAsyncScope();
        var windowLifetime = lifetime!.CreateChild();
        Gtk.Window? window = null;
        IWindowSource? controller = null;
        try
        {
            controller = factory(scope.ServiceProvider);
            var managed = controller as IManagedView;
            managed?.AttachContext(new ViewContext(startupContext!, scope.ServiceProvider, windowLifetime));
            window = controller.CreateWindow();
            managed?.Activate();
            if (Metadata.IconId is { Length: > 0 } iconId)
                window.SetIconName(iconId);
            windows.Add(window, new OwnedWindow(scope, controller, windowLifetime));
            window.Application = application;
            window.Present();
            return window;
        }
        catch
        {
            if (window is not null)
            {
                windows.Remove(window);
                try { window.Destroy(); } catch (Exception ex) { Report(ex); }
            }
            windowLifetime.Retire();
            windowClosures.Add(CloseWindowAsync(scope, controller, windowLifetime));
            throw;
        }
    }

    public void Activate()
    {
        dispatcher!.VerifyAccess();
        if (state != State.Running)
            return;
        var window = application!.ActiveWindow ?? windows.Keys.LastOrDefault();
        if (window is null) OpenWindow();
        else window.Present();
    }

    public void RequestStop()
    {
        if (state is State.Stopping or State.Stopped) return;
        dispatcher!.VerifyAccess();
        state = State.Stopping;
        dispatcher.BeginStop();
        dispatcher.Defer(() => _ = StopAsync());
    }

    private void OnStartup()
    {
        Guard(() =>
        {
            application!.Hold();
            held = true;
            root = builder.Services.AddSingleton<IUiDispatcher>(dispatcher!).BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });
            lifetime = new LifetimeScope(Report);
            startupContext = new ViewContext(root, lifetime, dispatcher!);
            if (root.GetService<NativeLocalization>() is { } localization)
                startupContext = startupContext.With(localization);
            if (!string.Equals(Metadata.ApplicationName, builder.ApplicationId, StringComparison.Ordinal))
                GLib.Functions.SetApplicationName(Metadata.ApplicationName);
            startupLifetime = lifetime.CreateChild();
            if (builder.Startup is null)
                CompleteStartup(null);
            else
                RunStartupAsync(builder.Startup);
        });
    }

    private void OnActivate()
    {
        if (!startupComplete)
            pendingCommands.Enqueue(new PendingCommand(null, null));
        else
            Guard(Activate);
    }

    private int OnCommandLine(Gio.Application.CommandLineSignalArgs args)
    {
        var command = args.CommandLine;
        try
        {
            var argv = command.GetArguments(out _);
            var commandArgs = argv.Skip(1).ToArray();
            if (command.IsRemote)
            {
                void Complete(int status)
                {
                    command.SetExitStatus(status);
                    command.Done();
                }
                if (startupComplete)
                    DispatchCommand(new PendingCommand(commandArgs, Complete));
                else
                    pendingCommands.Enqueue(new PendingCommand(commandArgs, Complete));
                return 0;
            }

            if (startupComplete)
                DispatchCommand(new PendingCommand(commandArgs, null));
            else
                pendingCommands.Enqueue(new PendingCommand(commandArgs, null));
            return 0;
        }
        catch (Exception ex)
        {
            Fail(ex);
            if (command.IsRemote)
            {
                try { command.SetExitStatus(1); command.Done(); }
                catch (Exception completionError) { Report(completionError); }
            }
            return 1;
        }
    }

    private void RunStartupAsync(Func<ViewContext, CancellationToken, Task> startup)
    {
        startupLifetime!.Run(async token =>
        {
            try
            {
                await startup(startupContext!, token);
                CompleteStartup(null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && state == State.Stopping)
            {
                CompleteStartup(null);
            }
            catch (Exception ex)
            {
                Fail(ex);
                CompleteStartup(ex);
            }
        });
    }

    private void CompleteStartup(Exception? error)
    {
        if (startupComplete) return;
        startupComplete = true;
        if (error is not null || state is State.Stopping or State.Stopped)
        {
            while (pendingCommands.TryDequeue(out var failed))
                CompleteCommand(failed, 1);
            return;
        }
        state = State.Running;
        while (pendingCommands.TryDequeue(out var pending))
            DispatchCommand(pending);
    }

    private void DispatchCommand(PendingCommand pending)
    {
        if (state != State.Running)
        {
            CompleteCommand(pending, 1);
            return;
        }
        var status = 0;
        try
        {
            if (pending.Arguments is null || pending.Arguments.Length == 0)
                Activate();
            else
                status = builder.CommandLineHandler?.Invoke(this, pending.Arguments) ?? 2;
        }
        catch (Exception ex)
        {
            Fail(ex);
            status = 1;
        }
        CompleteCommand(pending, status);
    }

    private void CompleteCommand(PendingCommand pending, int status)
    {
        try
        {
            if (pending.Complete is not null)
                pending.Complete(status);
            else if (pending.Arguments is not null)
            {
                exitCode = status;
                hasExitCode = true;
                if (state == State.Running && windows.Count == 0)
                    RequestStop();
            }
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void OnWindowRemoved(Gtk.Application.WindowRemovedSignalArgs args) => Guard(() =>
    {
        if (!windows.Remove(args.Window, out var owned)) return;
        owned.Lifetime.Retire();
        windowClosures.RemoveAll(task => task.IsCompleted);
        windowClosures.Add(CloseWindowAsync(owned.Scope, owned.Controller, owned.Lifetime));
        if (windows.Count == 0) RequestStop();
    });

    private async Task CloseWindowAsync(AsyncServiceScope scope, IWindowSource? controller, LifetimeScope windowLifetime)
    {
        await Task.Yield();
        // Retire and drain the managed lifetime and view on the GTK context before Microsoft DI
        // disposes subsequent services (which may resume on a worker thread after an async await).
        try
        {
            if (controller is IManagedView managed)
                managed.Deactivate();
            await windowLifetime.WaitForCompletionAsync();
        }
        catch (Exception ex) { Fail(ex); }

        try
        {
            if (controller is IAsyncDisposable asynchronous)
                await asynchronous.DisposeAsync();
            else if (controller is IDisposable synchronous)
                synchronous.Dispose();
        }
        catch (Exception ex) { Fail(ex); }

        try { await scope.DisposeAsync(); }
        catch (Exception ex) { Fail(ex); }
    }

    private async Task StopAsync()
    {
        try
        {
            while (pendingCommands.TryDequeue(out var pending))
                CompleteCommand(pending, 1);

            if (startupLifetime is not null)
            {
                await startupLifetime.DisposeAsync();
                startupLifetime = null;
            }
            foreach (var window in windows.Keys.ToArray())
                try { window.Destroy(); } catch (Exception ex) { Fail(ex); }
            foreach (var (window, owned) in windows.ToArray())
            {
                windows.Remove(window);
                owned.Lifetime.Retire();
                windowClosures.Add(CloseWindowAsync(owned.Scope, owned.Controller, owned.Lifetime));
            }
            await Task.WhenAll(windowClosures.ToArray());
            if (builder.Shutdown is not null && startupContext is not null)
            {
                try { await builder.Shutdown(startupContext); }
                catch (Exception ex) { Fail(ex); }
            }
            if (lifetime is not null)
            {
                try { await lifetime.DisposeAsync(); }
                catch (Exception ex) { Fail(ex); }
                lifetime = null;
                startupContext = null;
            }
            if (root is not null)
            {
                try { await root.DisposeAsync(); }
                catch (Exception ex) { Fail(ex); }
                root = null;
            }
        }
        catch (Exception ex) { Fail(ex); }
        finally
        {
            state = State.Stopped;
            dispatcher!.Seal();
            if (held)
            {
                held = false;
                try { application!.Release(); } catch (Exception ex) { Report(ex); }
            }
        }
    }

    private void OnShutdown()
    {
        if (state == State.Stopped) return;
        runFailed = true;
        Report(new InvalidOperationException("Native shutdown bypassed managed cleanup."));
    }

    private void Fail(Exception exception)
    {
        runFailed = true;
        Report(exception);
        if (dispatcher?.CheckAccess() == true && state is not (State.Stopping or State.Stopped))
            RequestStop();
    }

    private void Guard(Action action)
    {
        try { action(); } catch (Exception ex) { Fail(ex); }
    }

    private void DetachSignals()
    {
        if (application is not null)
        {
            if (startupHandler is not null) application.OnStartup -= startupHandler;
            if (activateHandler is not null) application.OnActivate -= activateHandler;
            if (commandLineHandler is not null) application.OnCommandLine -= commandLineHandler;
            if (windowRemovedHandler is not null) application.OnWindowRemoved -= windowRemovedHandler;
            if (shutdownHandler is not null) application.OnShutdown -= shutdownHandler;
        }
        if (relay is not null) relay.Target = null;
    }

    private void Report(Exception exception)
    {
        if (builder.ErrorHandler is { } handler)
        {
            try { handler(exception); }
            catch (Exception handlerError)
            {
                try { Console.Error.WriteLine($"ERROR [host] {exception}\nError handler failed: {handlerError}"); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
            return;
        }
        try { Console.Error.WriteLine($"ERROR [host] {exception}"); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
