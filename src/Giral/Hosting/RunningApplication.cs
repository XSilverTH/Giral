using System.Diagnostics.CodeAnalysis;
using System.Reflection;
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
    private readonly ErrorReporter errorReporter;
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
    private ActionScope? actions;
    private CommandRegistry? commands;
    private ApplicationResources? resources;
    private State state;
    private bool held;
    private bool runFailed;
    private int exitCode;
    private bool hasExitCode;

    internal RunningApplication(ApplicationBuilder builder)
    {
        this.builder = builder;
        errorReporter = new ErrorReporter(builder.ErrorHandling, OnErrorDisposition);
    }

    public ApplicationMetadata Metadata => builder.Metadata;
    public LifetimeScope Lifetime => lifetime ?? throw new InvalidOperationException("The application lifetime is available after the primary application has started.");
    public ViewContext StartupContext => startupContext ?? throw new InvalidOperationException("The startup context is available after the primary application has started.");
    public Gtk.Application NativeApplication => application ?? throw new InvalidOperationException("The application has not been run.");
    public IUiDispatcher Dispatcher => state is State.Running or State.Stopping
        ? dispatcher!
        : throw new InvalidOperationException("The UI dispatcher is available after application startup.");

    /// <summary>Application-scoped native Gio actions (<c>app.*</c>).</summary>
    public ActionScope Actions => actions ??= ActionScope.ForApplication(NativeApplication, Lifetime, dispatcher!, Commands);

    /// <summary>Application-wide discoverable command and shortcut registry.</summary>
    public CommandRegistry Commands => commands ?? throw new InvalidOperationException("The command registry is available after the primary application has started.");

    /// <summary>Application-wide GResource loader for CSS stylesheets, icons, and assets.</summary>
    public ApplicationResources Resources => resources ??= new ApplicationResources(
        DefaultResourceAssembly,
        DefaultResourcePrefix,
        Lifetime);

    internal Assembly DefaultResourceAssembly =>
        builder.ResourceAssembly ?? builder.MainWindowAssembly ?? Assembly.GetEntryAssembly() ?? typeof(RunningApplication).Assembly;

    internal string DefaultResourcePrefix =>
        builder.ResourcePrefix ?? "/giral/" + (DefaultResourceAssembly.GetName().Name ?? "App");

    /// <summary>Registers GTK application-level accelerators for a detailed action name (for example <c>app.quit</c>).</summary>
    public void SetAccelerator(string detailedAction, params string[] accelerators)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        ArgumentNullException.ThrowIfNull(accelerators);
        VerifyAppAccess();
        NativeApplication.SetAccelsForAction(detailedAction, accelerators);
    }

    /// <summary>Removes all GTK application-level accelerators for a detailed action name.</summary>
    public void ClearAccelerator(string detailedAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        VerifyAppAccess();
        NativeApplication.SetAccelsForAction(detailedAction, []);
    }

    /// <summary>Gets the GTK application-level accelerators currently bound to a detailed action name.</summary>
    public string[] GetAccelerators(string detailedAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        VerifyAppAccess();
        return NativeApplication.GetAccelsForAction(detailedAction);
    }

    private void VerifyAppAccess()
    {
        if (application is null || dispatcher is null)
            throw new InvalidOperationException("The application has not been started.");
        dispatcher.VerifyAccess();
    }

    public int Run()
    {
        if (state != State.Created)
            throw new InvalidOperationException("A running application can only be run once.");
        state = State.Starting;
        var previousContext = SynchronizationContext.Current;
        using var ambient = ErrorReporter.PushAmbient(errorReporter);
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
            dispatcher = new UiDispatcher(errorReporter);
            SynchronizationContext.SetSynchronizationContext(dispatcher.CreateContext());
            var args = Environment.GetCommandLineArgs();
            var nativeStatus = application.Run([args[0], .. builder.Args]);
            return runFailed ? 1 : hasExitCode ? exitCode : nativeStatus;
        }
        catch (Exception ex)
        {
            runFailed = true;
            errorReporter.Report(ex, ErrorSubsystem.Host, "Run", ErrorPhase.Startup);
            return 1;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            dispatcher?.Seal();
            state = State.Stopped;
            DetachSignals();
            errorReporter.DetachServices();
        }
    }

    public Gtk.Window OpenWindow()
    {
        dispatcher!.VerifyAccess();
        if (state != State.Running)
            throw new InvalidOperationException("Windows can only be opened while the application is running.");
        var factory = builder.WindowFactory ?? throw new InvalidOperationException("No main window has been configured.");
        var (window, _) = OpenOwnedWindowCore(startupContext!, factory, parentWindow: null, closeWithParent: false);
        return window;
    }

    public TWindow OpenWindow<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TWindow>(
        Gtk.Window? transientParent = null,
        Action<TWindow>? configure = null)
        where TWindow : class, IWindowSource
    {
        dispatcher!.VerifyAccess();
        if (state != State.Running)
            throw new InvalidOperationException("Windows can only be opened while the application is running.");
        return OpenOwnedWindow(startupContext!, transientParent, closeWithParent: false, configure);
    }

    internal TWindow OpenOwnedWindow<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TWindow>(
        ViewContext parentContext,
        Gtk.Window? parentWindow,
        bool closeWithParent,
        Action<TWindow>? configure)
        where TWindow : class, IWindowSource
    {
        TWindow? created = null;
        OpenOwnedWindowCore(
            parentContext,
            baseContext =>
            {
                var effectiveContext = FeatureScopeRegistry.PrepareViewContext(baseContext, typeof(TWindow));
                created = ActivatorUtilities.CreateInstance<TWindow>(effectiveContext.Services);
                configure?.Invoke(created);
                return (created, effectiveContext);
            },
            parentWindow,
            closeWithParent);
        return created!;
    }

    private (Gtk.Window Window, IWindowSource Controller) OpenOwnedWindowCore(
        ViewContext parentContext,
        Func<ViewContext, (IWindowSource Controller, ViewContext EffectiveContext)> factory,
        Gtk.Window? parentWindow,
        bool closeWithParent)
    {
        var scope = parentContext.Services.CreateAsyncScope();
        var windowLifetime = parentContext.Lifetime.CreateChild();
        Gtk.Window? window = null;
        IWindowSource? controller = null;
        IDisposable? parentRegistration = null;
        try
        {
            var baseContext = new ViewContext(parentContext, scope.ServiceProvider, windowLifetime);
            var (created, effectiveContext) = factory(baseContext);
            controller = created;
            var managed = controller as IManagedView;
            managed?.AttachContext(effectiveContext);
            window = controller.CreateWindow();
            if (parentWindow is not null)
                window.SetTransientFor(parentWindow);
            managed?.Activate();
            if (Metadata.IconId is { Length: > 0 } iconId)
                window.SetIconName(iconId);
            windows.Add(window, new OwnedWindow(scope, controller, windowLifetime));
            if (closeWithParent && !ReferenceEquals(parentContext.Lifetime, lifetime))
            {
                var trackedWindow = window;
                parentRegistration = parentContext.Lifetime.OnRetire(() =>
                {
                    if (windows.ContainsKey(trackedWindow))
                        trackedWindow.Destroy();
                });
                windowLifetime.OnRetire(() => parentRegistration?.Dispose());
            }
            window.Application = application;
            window.Present();
            return (window, controller);
        }
        catch
        {
            parentRegistration?.Dispose();
            if (window is not null)
            {
                windows.Remove(window);
                try { window.Destroy(); }
                catch (Exception ex) { errorReporter.Report(ex, ErrorSubsystem.Host, "DestroyWindow", ErrorPhase.Teardown); }
            }
            windowLifetime.RetireSupervised();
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
        dispatcher.Defer(() => _ = StopAsync(), "Stop");
    }

    private void OnStartup()
    {
        Guard(() =>
        {
            application!.Hold();
            held = true;
            builder.Services.AddSingleton<IUiDispatcher>(dispatcher!);
            builder.Services.AddSingleton<CommandRegistry>(sp =>
            {
                var store = builder.ShortcutOverrideStoreFactory?.Invoke(sp) ?? sp.GetService<IShortcutOverrideStore>();
                return new CommandRegistry(store, includeCatalog: true, errorReporter);
            });
            root = builder.Services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });
            errorReporter.AttachServices(root);
            commands = root.GetRequiredService<CommandRegistry>();
            lifetime = new LifetimeScope(errorReporter);
            startupContext = new ViewContext(root, lifetime, dispatcher!)
                .WithRuntimeFeature(this)
                .With(commands);
            if (root.GetService<NativeLocalization>() is { } localization)
                startupContext = startupContext.With(localization);
            if (!string.Equals(Metadata.ApplicationName, builder.ApplicationId, StringComparison.Ordinal))
                GLib.Functions.SetApplicationName(Metadata.ApplicationName);
            foreach (var configureResource in builder.ResourceConfigurators)
                configureResource(this);
            builder.CommandConfigurator?.Invoke(commands, startupContext);
            builder.ActionConfigurator?.Invoke(Actions, startupContext);
            builder.AcceleratorConfigurator?.Invoke(this);
            startupLifetime = lifetime.CreateChild();
            if (builder.Startup is null)
                CompleteStartup(null);
            else
                RunStartupAsync(builder.Startup);
        }, "Startup", ErrorPhase.Startup);
    }

    private void OnActivate()
    {
        if (!startupComplete)
        {
            pendingCommands.Enqueue(new PendingCommand(null, null));
            return;
        }

        try
        {
            Activate();
        }
        catch (Exception ex)
        {
            errorReporter.Report(ex, ErrorSubsystem.Host, "Activate", ErrorPhase.Execution);
            if (windows.Count == 0 && state == State.Running)
            {
                runFailed = true;
                RequestStop();
            }
        }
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
            errorReporter.Report(ex, ErrorSubsystem.Host, "CommandLine", ErrorPhase.Execution);
            if (command.IsRemote)
            {
                try { command.SetExitStatus(1); command.Done(); }
                catch (Exception completionError) { errorReporter.Report(completionError, ErrorSubsystem.Host, "CompleteCommand", ErrorPhase.Execution); }
            }
            else
            {
                runFailed = true;
                if (windows.Count == 0 && state is not (State.Stopping or State.Stopped))
                    RequestStop();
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
                Fail(ex, "Startup", ErrorPhase.Startup);
                CompleteStartup(ex);
            }
        }, ErrorSubsystem.Host, "Startup");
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
            errorReporter.Report(ex, ErrorSubsystem.Host, "CommandLine", ErrorPhase.Execution);
            status = 1;
            if (pending.Complete is null)
                runFailed = true;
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
        catch (Exception ex)
        {
            errorReporter.Report(ex, ErrorSubsystem.Host, "CompleteCommand", ErrorPhase.Execution);
            if (pending.Complete is null)
            {
                runFailed = true;
                if (state == State.Running && windows.Count == 0)
                    RequestStop();
            }
        }
    }

    private void OnWindowRemoved(Gtk.Application.WindowRemovedSignalArgs args) => Guard(() =>
    {
        if (!windows.Remove(args.Window, out var owned)) return;
        owned.Lifetime.RetireSupervised();
        windowClosures.RemoveAll(task => task.IsCompleted);
        windowClosures.Add(CloseWindowAsync(owned.Scope, owned.Controller, owned.Lifetime));
        if (windows.Count == 0) RequestStop();
    }, "WindowRemoved", ErrorPhase.Teardown);

    private async Task CloseWindowAsync(AsyncServiceScope scope, IWindowSource? controller, LifetimeScope windowLifetime)
    {
        await Task.Yield();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var phase = state is State.Stopping or State.Stopped ? ErrorPhase.Shutdown : ErrorPhase.Teardown;

        // Retire and drain the managed lifetime and view on the GTK context before Microsoft DI
        // disposes subsequent services (which may resume on a worker thread after an async await).
        if (controller is IManagedView managed)
        {
            try
            {
                await managed.DeactivateAsync();
            }
            catch (Exception ex)
            {
                ReportDeduplicated(ex, ErrorSubsystem.View, "Deactivate", phase, seen);
            }
        }

        try
        {
            await windowLifetime.WaitForCompletionAsync();
        }
        catch (Exception ex)
        {
            ReportDeduplicated(ex, ErrorSubsystem.Lifetime, "WindowTeardown", phase, seen);
        }

        try
        {
            if (controller is IAsyncDisposable asynchronous)
                await asynchronous.DisposeAsync();
            else if (controller is IDisposable synchronous)
                synchronous.Dispose();
        }
        catch (Exception ex)
        {
            ReportDeduplicated(ex, ErrorSubsystem.View, "Dispose", phase, seen);
        }

        try
        {
            await scope.DisposeAsync();
        }
        catch (Exception ex)
        {
            ReportDeduplicated(ex, ErrorSubsystem.Host, "ServiceScopeDispose", phase, seen);
        }
    }

    private void ReportDeduplicated(
        Exception exception,
        ErrorSubsystem subsystem,
        string operation,
        ErrorPhase phase,
        HashSet<Exception> seen)
    {
        var novel = FilterNovelExceptions(exception, seen);
        if (novel is null)
            return;
        if (phase == ErrorPhase.Shutdown)
            runFailed = true;
        errorReporter.Report(novel, subsystem, operation, phase);
    }

    internal static Exception? FilterNovelExceptions(Exception exception, HashSet<Exception> seen)
    {
        if (exception is not AggregateException aggregate)
            return seen.Add(exception) ? exception : null;

        var flattened = aggregate.Flatten().InnerExceptions;
        List<Exception>? novel = null;
        foreach (var inner in flattened)
        {
            if (seen.Add(inner))
                (novel ??= []).Add(inner);
        }

        if (novel is null)
            return null;
        return novel.Count == 1 ? novel[0] : new AggregateException(novel);
    }

    private async Task StopAsync()
    {
        try
        {
            while (pendingCommands.TryDequeue(out var pending))
            {
                var status = !runFailed && pending.Complete is null && pending.Arguments is { Length: 0 } ? 0 : 1;
                CompleteCommand(pending, status);
            }

            if (startupLifetime is not null)
            {
                try { await startupLifetime.DisposeAsync(); }
                catch (Exception ex) { ReportShutdownFailure(ex, ErrorSubsystem.Lifetime, "StartupTeardown"); }
                startupLifetime = null;
            }
            foreach (var window in windows.Keys.ToArray())
            {
                try { window.Destroy(); }
                catch (Exception ex) { ReportShutdownFailure(ex, ErrorSubsystem.Host, "DestroyWindow"); }
            }
            foreach (var (window, owned) in windows.ToArray())
            {
                windows.Remove(window);
                try { owned.Lifetime.RetireSupervised(); }
                catch (Exception ex) { ReportShutdownFailure(ex, ErrorSubsystem.Lifetime, "RetireWindow"); }
                windowClosures.Add(CloseWindowAsync(owned.Scope, owned.Controller, owned.Lifetime));
            }
            try { await Task.WhenAll(windowClosures.ToArray()); }
            catch (Exception ex) { ReportShutdownFailure(ex, ErrorSubsystem.Host, "CloseWindows"); }

            if (builder.Shutdown is not null && startupContext is not null)
            {
                try { await builder.Shutdown(startupContext); }
                catch (Exception ex) { ReportShutdownFailure(ex, ErrorSubsystem.Host, "Shutdown"); }
            }
            if (lifetime is not null)
            {
                try { await lifetime.DisposeAsync(); }
                catch (Exception ex) { ReportShutdownFailure(ex, ErrorSubsystem.Lifetime, "ApplicationTeardown"); }
                lifetime = null;
                actions = null;
                commands = null;
                resources = null;
                startupContext = null;
            }
            if (root is not null)
            {
                try { await root.DisposeAsync(); }
                catch (Exception ex) { ReportShutdownFailure(ex, ErrorSubsystem.Host, "ServiceProviderDispose"); }
                finally
                {
                    errorReporter.DetachServices();
                    root = null;
                }
            }
        }
        catch (Exception ex)
        {
            ReportShutdownFailure(ex, ErrorSubsystem.Host, "Shutdown");
        }
        finally
        {
            state = State.Stopped;
            dispatcher!.Seal();
            if (held)
            {
                held = false;
                try { application!.Release(); }
                catch (Exception ex) { ReportShutdownFailure(ex, ErrorSubsystem.Host, "ReleaseApplication"); }
            }
        }
    }

    private void OnShutdown()
    {
        if (state == State.Stopped) return;
        runFailed = true;
        errorReporter.Report(
            new InvalidOperationException("Native shutdown bypassed managed cleanup."),
            ErrorSubsystem.Host,
            "NativeShutdown",
            ErrorPhase.Shutdown);
    }

    private void ReportShutdownFailure(Exception exception, ErrorSubsystem subsystem, string operation)
    {
        runFailed = true;
        errorReporter.Report(exception, subsystem, operation, ErrorPhase.Shutdown);
    }

    private void Fail(Exception exception, string operation, ErrorPhase phase)
    {
        runFailed = true;
        errorReporter.Report(exception, ErrorSubsystem.Host, operation, phase);
        if (dispatcher?.CheckAccess() == true && state is not (State.Stopping or State.Stopped))
            RequestStop();
    }

    private void Guard(Action action, string operation, ErrorPhase phase)
    {
        try { action(); }
        catch (Exception ex) { Fail(ex, operation, phase); }
    }

    private void OnErrorDisposition(ErrorDisposition disposition, ErrorReport report)
    {
        if (report.Subsystem == ErrorSubsystem.Host && report.Phase is ErrorPhase.Startup or ErrorPhase.Shutdown)
            runFailed = true;

        if (errorReporter.FailExitCodeOnUnhandledError)
            runFailed = true;

        if (disposition != ErrorDisposition.StopApplication)
            return;

        runFailed = true;
        if (state is State.Stopping or State.Stopped)
            return;

        if (dispatcher?.CheckAccess() == true)
        {
            RequestStop();
        }
        else if (dispatcher is not null)
        {
            try { dispatcher.Post(RequestStop); }
            catch { }
        }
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
}

internal static class ManagedWindowHost
{
    internal static TWindow OpenWindow<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TWindow>(
        ViewContext parentContext,
        Gtk.Window? parentWindow,
        bool closeWithParent,
        Action<TWindow>? configure)
        where TWindow : class, IWindowSource
    {
        ArgumentNullException.ThrowIfNull(parentContext);
        parentContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!parentContext.Lifetime.IsActive, parentContext.Lifetime);

        if (parentContext.TryGet<RunningApplication>(out var app))
            return app.OpenOwnedWindow(parentContext, parentWindow, closeWithParent, configure);

        var scope = parentContext.Services.CreateAsyncScope();
        var windowLifetime = parentContext.Lifetime.CreateChild();
        Gtk.Window? window = null;
        TWindow? controller = null;
        GObject.ReturningSignalHandler<Gtk.Window, bool>? closeHandler = null;
        IDisposable? retireReg = null;
        var closing = false;
        try
        {
            var baseContext = new ViewContext(parentContext, scope.ServiceProvider, windowLifetime);
            var effectiveContext = FeatureScopeRegistry.PrepareViewContext(baseContext, typeof(TWindow));
            controller = ActivatorUtilities.CreateInstance<TWindow>(effectiveContext.Services);
            configure?.Invoke(controller);
            var managed = controller as IManagedView;
            managed?.AttachContext(effectiveContext);
            window = controller.CreateWindow();
            if (parentWindow is not null)
                window.SetTransientFor(parentWindow);
            managed?.Activate();

            windowLifetime.OnReleaseAsync(async () =>
            {
                if (managed is not null)
                    await managed.DeactivateAsync();
                await scope.DisposeAsync();
            });

            var trackedWindow = window;
            closeHandler = (_, _) =>
            {
                if (closeHandler is not null)
                    trackedWindow.OnCloseRequest -= closeHandler;
                closing = true;
                windowLifetime.RetireSupervised();
                return false;
            };
            window.OnCloseRequest += closeHandler;
            retireReg = windowLifetime.OnRetire(() =>
            {
                if (!closing)
                {
                    if (closeHandler is not null)
                        trackedWindow.OnCloseRequest -= closeHandler;
                    trackedWindow.Destroy();
                }
            });

            window.Present();
            return controller;
        }
        catch
        {
            retireReg?.Dispose();
            if (window is not null)
            {
                if (closeHandler is not null)
                    window.OnCloseRequest -= closeHandler;
                window.Destroy();
            }
            windowLifetime.RetireSupervised();
            throw;
        }
    }
}
