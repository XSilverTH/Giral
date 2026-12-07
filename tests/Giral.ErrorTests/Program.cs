using System.ComponentModel;
using Giral;
using Giral.ErrorTests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

[assembly: ProjectModel(typeof(ProbeModel), "ErrorModels", "ProbeModel")]

var mode = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("GIRAL_ERROR_MODE") ?? "";
var appArgs = args.Length > 1 ? args[1..] : [];

return mode switch
{
    "no-app-fallback" => RunNoAppFallback(),
    "startup-sync" => RunStartupSync(appArgs),
    "startup-async" => RunStartupAsync(appArgs),
    "startup-di" => RunStartupDiFailure(appArgs),
    "startup-cancel" => RunStartupCancellation(appArgs),
    "command-local" => RunCommandLocal(appArgs),
    "command-remote-continue" => RunCommandRemote(appArgs, stopOnError: false),
    "command-remote-stop" => RunCommandRemote(appArgs, stopOnError: true),
    "runtime-callbacks" => RunRuntimeCallbacks(appArgs),
    "teardown-errors" => RunTeardownErrors(appArgs),
    _ => ThrowUnknownMode(mode)
};

static int ThrowUnknownMode(string mode)
{
    Console.Error.WriteLine($"Unknown test mode: '{mode}'");
    return 2;
}

static int RunNoAppFallback()
{
    Gtk.Module.Initialize();
    Gtk.Functions.Init();
    ErrorBadge.ThrowInClick = true;
    ErrorBadge.ThrowInFormatter = false;
    using var caption = new GObject.Value("ok");
    var badge = ErrorBadge.Create([new GObject.ConstructArgument("caption-text", caption)]);
    var button = (Gtk.Button)badge.GetFirstChild()!;

    var originalErr = Console.Error;
    using var capture = new StringWriter();
    Console.SetError(capture);
    try
    {
        ClickButton(button);
        ErrorBadge.ThrowInFormatter = true;
        badge.CaptionText = "trigger-computed";
        NativeProjectionInterop.Report(new InvalidOperationException("standalone-native-boom"), "StandaloneNative");
    }
    finally
    {
        Console.SetError(originalErr);
        ErrorBadge.ThrowInClick = false;
        ErrorBadge.ThrowInFormatter = false;
    }

    var text = capture.ToString();
    Require(text.Contains("component-callback-boom", StringComparison.Ordinal), "Missing template callback fallback stderr output.");
    Require(text.Contains("computed-closure-boom", StringComparison.Ordinal), "Missing computed closure fallback stderr output.");
    Require(text.Contains("standalone-native-boom", StringComparison.Ordinal), "Missing standalone interop fallback stderr output.");
    Require(text.Contains("[Interop/Execution:", StringComparison.Ordinal), "Missing structured subsystem context in fallback stderr.");
    Console.WriteLine("no-app-fallback: ok");
    return 0;
}

static int RunStartupSync(string[] appArgs)
{
    var reports = new List<ErrorReport>();
    var logged = new List<LoggedError>();
    using var loggerFactory = new RecordingLoggerFactory(logged);

    var builder = GtkApplication.CreateBuilder("org.giral.ErrorTests.StartupSync", appArgs)
        .UseMainWindow<ErrorWindow>()
        .UseErrorHandling(errors => errors
            .UseLogger(loggerFactory)
            .OnError(reports.Add))
        .UseStartup((_, _) => throw new InvalidOperationException("startup-sync-boom"));

    var status = builder.Build().Run();
    Require(status == 1, $"Expected exit code 1, got {status}.");
    Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Host && reports[0].Phase == ErrorPhase.Startup,
        $"Expected 1 startup report, got {reports.Count}.");
    Require(logged.Count == 1 && logged[0].Category == "Giral.Host",
        $"Expected 1 logged host error, got {logged.Count}.");
    Console.WriteLine("startup-sync: ok");
    return 0;
}

static int RunStartupAsync(string[] appArgs)
{
    var reports = new List<ErrorReport>();
    var builder = GtkApplication.CreateBuilder("org.giral.ErrorTests.StartupAsync", appArgs)
        .UseMainWindow<ErrorWindow>()
        .UseErrorHandler(reports.Add)
        .UseStartup(async (_, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("startup-async-boom");
        });

    var status = builder.Build().Run();
    Require(status == 1, $"Expected exit code 1, got {status}.");
    Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Host && reports[0].Phase == ErrorPhase.Startup &&
            reports[0].Exception.Message == "startup-async-boom",
        $"Expected 1 async startup report, got {reports.Count}.");
    Console.WriteLine("startup-async: ok");
    return 0;
}

static int RunStartupDiFailure(string[] appArgs)
{
    var reports = new List<ErrorReport>();
    var logged = new List<LoggedError>();
    using var loggerFactory = new RecordingLoggerFactory(logged);

    var builder = GtkApplication.CreateBuilder("org.giral.ErrorTests.StartupDi", appArgs)
        .UseMainWindow<MissingServiceWindow>()
        .UseErrorHandling(errors => errors
            .UseLogger(loggerFactory)
            .OnError(reports.Add));

    // Register MissingServiceWindow with an unregistered dependency so BuildServiceProvider(ValidateOnBuild)
    // or activation fails during startup/activate.
    builder.Services.AddScoped<BrokenScopedService>();

    var status = builder.Build().Run();
    Require(status == 1, $"Expected exit code 1, got {status}.");
    Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Host && reports[0].Phase == ErrorPhase.Startup,
        $"Expected 1 DI startup report, got {reports.Count}.");
    Require(logged.Count == 1, $"Expected 1 logged DI startup error, got {logged.Count}.");
    Console.WriteLine("startup-di: ok");
    return 0;
}

static int RunStartupCancellation(string[] appArgs)
{
    var reports = new List<ErrorReport>();
    RunningApplication? app = null;
    var builder = GtkApplication.CreateBuilder("org.giral.ErrorTests.StartupCancel", appArgs)
        .UseMainWindow<ErrorWindow>()
        .UseErrorHandler(reports.Add)
        .UseStartup(async (_, token) =>
        {
            await Task.Yield();
            app!.RequestStop();
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        });

    app = builder.Build();
    var status = app.Run();
    Require(status == 0, $"Expected exit code 0 on expected startup cancellation, got {status}.");
    Require(reports.Count == 0, $"Expected 0 error reports on expected startup cancellation, got {reports.Count}.");
    Console.WriteLine("startup-cancel: ok");
    return 0;
}

static int RunCommandLocal(string[] appArgs)
{
    var reports = new List<ErrorReport>();
    var builder = GtkApplication.CreateBuilder("org.giral.ErrorTests.CommandLocal", appArgs)
        .UseMainWindow<ErrorWindow>()
        .UseErrorHandler(reports.Add)
        .UseCommandLine((_, commandArgs) =>
        {
            if (commandArgs is ["--boom"])
                throw new InvalidOperationException("local-command-boom");
            return 0;
        });

    var status = builder.Build().Run();
    Require(status == 1, $"Expected exit code 1 for failing local command, got {status}.");
    Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Host &&
            reports[0].Operation == "CommandLine" && reports[0].Exception.Message == "local-command-boom",
        $"Expected 1 local command report, got {reports.Count}.");
    Console.WriteLine("command-local: ok");
    return 0;
}

static int RunCommandRemote(string[] appArgs, bool stopOnError)
{
    var reports = new List<ErrorReport>();
    var logged = new List<LoggedError>();
    using var loggerFactory = new RecordingLoggerFactory(logged);

    var builder = GtkApplication.CreateBuilder(
        stopOnError ? "org.giral.ErrorTests.CommandRemoteStop" : "org.giral.ErrorTests.CommandRemoteContinue",
        appArgs);
    builder.Services.AddSingleton<ILoggerFactory>(loggerFactory);
    builder.Services.AddSingleton<ProbeModel>();
    builder.UseMainWindow<ErrorWindow>()
        .UseErrorHandling(errors =>
        {
            errors.OnError(reports.Add);
            if (stopOnError)
                errors.StopOnUnhandledErrors();
        })
        .UseCommandLine((application, commandArgs) =>
        {
            switch (commandArgs)
            {
                case ["--open"]:
                    application.OpenWindow();
                    Console.WriteLine("remote-host: ready");
                    Console.Out.Flush();
                    return 0;
                case ["--boom"]:
                    throw new InvalidOperationException("remote-command-boom");
                case ["--alive"]:
                    Console.WriteLine("remote-host: alive");
                    Console.Out.Flush();
                    return 42;
                case ["--quit"]:
                    application.RequestStop();
                    return 0;
                default:
                    return 2;
            }
        });

    var status = builder.Build().Run();
    if (appArgs is ["--open"])
    {
        Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Host &&
                reports[0].Operation == "CommandLine" && reports[0].Exception.Message == "remote-command-boom",
            $"Expected 1 command error report in primary, got {reports.Count}.");
        Require(logged.Count == 1 && logged[0].Category == "Giral.Host",
            $"Expected DI logger to log command error once, got {logged.Count}.");
        if (stopOnError)
            Require(status == 1, $"Expected primary exit status 1 with StopOnUnhandledErrors, got {status}.");
        else
            Require(status == 0, $"Expected primary exit status 0 with Continue policy, got {status}.");
        Console.WriteLine("remote-host: done");
    }
    return status;
}

static int RunRuntimeCallbacks(string[] appArgs)
{
    var reports = new List<ErrorReport>();
    var logged = new List<LoggedError>();
    using var loggerFactory = new RecordingLoggerFactory(logged);
    RunningApplication? app = null;

    var builder = GtkApplication.CreateBuilder("org.giral.ErrorTests.RuntimeCallbacks", appArgs);
    builder.Services.AddSingleton<ILoggerFactory>(loggerFactory);
    builder.Services.AddSingleton<ProbeModel>();
    builder.UseMainWindow<ErrorWindow>()
        .UseErrorHandling(errors => errors
            .OnError(report =>
            {
                reports.Add(report);
                if (report.Exception.Message == "trigger-throwing-handler")
                    throw new InvalidOperationException("handler-threw");
            })
            .WithPolicy(report =>
            {
                if (report.Exception.Message == "trigger-throwing-handler")
                    throw new InvalidOperationException("policy-threw");
                return ErrorDisposition.Continue;
            }));

    builder.UseCommandLine((application, commandArgs) =>
    {
        if (commandArgs is not ["--run"])
            return 2;

        var rawWindow = application.OpenWindow();
        var window = ErrorWindow.LastCreated!;
        _ = RunChecksAsync(application, rawWindow, window, application.Dispatcher, reports);
        return 0;
    });

    app = builder.Build();
    var status = app.Run();
    Require(status == 0, $"Expected exit code 0 when Continue policy handles runtime callback errors, got {status}.");
    Require(reports.Any(r => r.Subsystem == ErrorSubsystem.Signal && r.Exception.Message == "async-signal-boom"), "Missing async signal error.");
    Require(reports.Any(r => r.Subsystem == ErrorSubsystem.Action && r.Exception.Message == "async-action-boom"), "Missing async action error.");
    Require(reports.Any(r => r.Subsystem == ErrorSubsystem.Dispatcher && r.Exception.Message == "dispatcher-post-boom"), "Missing dispatcher Post error.");
    Require(reports.Any(r => r.Subsystem == ErrorSubsystem.Dispatcher && r.Exception.Message == "idle-boom"), "Missing scheduler Idle error.");
    Require(reports.Any(r => r.Subsystem == ErrorSubsystem.Binding && r.Exception.Message == "async-binding-boom"), "Missing AsyncBinding error.");
    Require(reports.Any(r => r.Subsystem == ErrorSubsystem.Binding && r.Exception.Message == "sync-binding-boom"), "Missing Binding error.");
    Require(reports.Any(r => r.Subsystem == ErrorSubsystem.Interop && r.Exception.Message == "component-callback-boom"), "Missing component callback error.");
    Require(reports.Any(r => r.Subsystem == ErrorSubsystem.Interop && r.Exception.Message == "computed-closure-boom"), "Missing computed closure error.");
    Require(reports.Any(r => r.Subsystem == ErrorSubsystem.Interop && r.Exception.Message == "projection-setter-boom"), "Missing native projection setter error.");
    Require(reports.Any(r => r.Exception.Message == "trigger-throwing-handler"), "Missing error that triggered throwing handler/policy.");
    Require(logged.Count == reports.Count, $"DI ILoggerFactory logged {logged.Count} entries, expected {reports.Count}.");
    Console.WriteLine("runtime-callbacks: ok");
    return 0;

    static async Task RunChecksAsync(
        RunningApplication application,
        Gtk.Window rawWindow,
        ErrorWindow window,
        IUiDispatcher dispatcher,
        List<ErrorReport> reports)
    {
        try
        {
            // 1. Async signal callback error via Blueprint signal
            ClickButton(window.WindowAsyncButton);
            await window.AsyncSignalAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. Async ActionScope error
            var actions = ActionScope.ForWidget(rawWindow, "err", window.ViewLifetime, dispatcher);
            var actionRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failAction = actions.AddAsync("fail", async _ =>
            {
                await Task.Yield();
                actionRan.TrySetResult();
                throw new InvalidOperationException("async-action-boom");
            });
            failAction.Activate(null);
            await actionRan.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 3. Dispatcher Post + ScopedScheduler.Idle errors
            dispatcher.Post(() => throw new InvalidOperationException("dispatcher-post-boom"));
            ScopedScheduler.Idle(window.ViewLifetime, () => throw new InvalidOperationException("idle-boom"));

            // 4. AsyncBinding + synchronous Binding failures
            var src = new ObservableBox("1");
            AsyncBinding.Connect(
                window.ViewLifetime,
                dispatcher,
                BindingEndpoint<string>.ForProperty(src, x => x.Value, propertyName: nameof(ObservableBox.Value)),
                new BindingEndpoint<string>(() => "", static _ => { }),
                async (val, _) =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("async-binding-boom");
                });

            var syncSrc = new ObservableBox("init");
            Binding.Connect(
                window.ViewLifetime,
                dispatcher,
                BindingEndpoint<string>.ForProperty(syncSrc, x => x.Value, propertyName: nameof(ObservableBox.Value)),
                new BindingEndpoint<string>(() => "", value =>
                {
                    if (value == "boom")
                        throw new InvalidOperationException("sync-binding-boom");
                }),
                new BindingOptions<string, string> { Mode = BindingMode.OneWay });
            syncSrc.Value = "boom";

            // 5. Native callback trampolines (component template callback, computed expression, native model projection)
            ErrorBadge.ThrowInClick = true;
            ClickButton((Gtk.Button)window.WindowBadge.GetFirstChild()!);
            ErrorBadge.ThrowInClick = false;

            ErrorBadge.ThrowInFormatter = true;
            window.WindowBadge.CaptionText = "recompute";
            ErrorBadge.ThrowInFormatter = false;

            window.CurrentModel.ThrowOnSet = true;
            window.WindowModelEntry.SetText("bad-native-set");
            window.CurrentModel.ThrowOnSet = false;

            // 6. Handler & policy that throw must not crash GTK loop
            var originalErr = Console.Error;
            using (var sink = new StringWriter())
            {
                Console.SetError(sink);
                try
                {
                    dispatcher.Post(() => throw new InvalidOperationException("trigger-throwing-handler"));
                    await dispatcher.InvokeAsync(static () => { }).WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    Console.SetError(originalErr);
                }
            }

            await dispatcher.InvokeAsync(static () => { }).WaitAsync(TimeSpan.FromSeconds(5));
            rawWindow.Close();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"runtime-callbacks harness failed: {ex}");
            application.RequestStop();
        }
    }
}

static int RunTeardownErrors(string[] appArgs)
{
    var reports = new List<ErrorReport>();
    var appReleaseRan = false;
    var diScopeDisposed = false;

    var builder = GtkApplication.CreateBuilder("org.giral.ErrorTests.Teardown", appArgs);
    builder.Services.AddSingleton<ProbeModel>();
    builder.Services.AddScoped(_ => new FailingDisposableService(() => diScopeDisposed = true));
    builder.UseMainWindow<TeardownWindow>()
        .UseErrorHandler(reports.Add)
        .UseStartup((context, _) =>
        {
            context.Lifetime.OnRelease(() => appReleaseRan = true);
            return Task.CompletedTask;
        })
        .UseShutdown(_ => throw new InvalidOperationException("shutdown-callback-boom"))
        .UseCommandLine((application, commandArgs) =>
        {
            if (commandArgs is not ["--run"])
                return 2;
            var window = application.OpenWindow();
            _ = CloseSoonAsync(window, application.Dispatcher);
            return 0;
        });

    var status = builder.Build().Run();
    Require(status == 1, $"Expected exit code 1 when shutdown/teardown errors occur, got {status}.");
    Require(appReleaseRan, "Application lifetime final OnRelease did not run after UseShutdown threw.");
    Require(diScopeDisposed, "Window DI scope did not dispose after window OnRelease threw.");

    var windowTeardownReports = reports.Count(r => r.Exception.Message == "window-release-boom");
    Require(windowTeardownReports == 1, $"Expected window release error once, got {windowTeardownReports}.");
    Require(reports.Any(r => r.Exception.Message == "di-dispose-boom" && r.Subsystem == ErrorSubsystem.Host),
        "Missing window DI scope disposal error.");
    Require(reports.Any(r => r.Exception.Message == "shutdown-callback-boom" && r.Subsystem == ErrorSubsystem.Host && r.Phase == ErrorPhase.Shutdown),
        "Missing UseShutdown error.");
    Console.WriteLine("teardown-errors: ok");
    return 0;

    static async Task CloseSoonAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        await dispatcher.InvokeAsync(static () => { });
        window.Close();
    }
}

static void ClickButton(Gtk.Button button)
{
    var type = Gtk.Button.GetGType();
    using var value = new GObject.Value(type);
    value.SetObject(button);
    NativeEmit.Emit(value.Handle, GObject.Functions.SignalLookup("clicked", type), 0, 0);
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

internal static partial class NativeEmit
{
    [System.Runtime.InteropServices.LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_signal_emitv")]
    internal static partial void Emit(GObject.Internal.ValueHandle values, uint signal, uint detail, nint result);
}

internal sealed class ProbeModel : INotifyPropertyChanged
{
    private string text = "initial";
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool ThrowOnSet { get; set; }

    public string Text
    {
        get => text;
        set
        {
            if (ThrowOnSet)
                throw new InvalidOperationException("projection-setter-boom");
            if (text == value) return;
            text = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
        }
    }
}

internal sealed class ObservableBox(string value) : INotifyPropertyChanged
{
    private string value = value;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Value
    {
        get => value;
        set
        {
            if (this.value == value) return;
            this.value = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        }
    }
}

internal sealed class MissingDependency;

internal sealed class BrokenScopedService(MissingDependency missing)
{
    public MissingDependency Missing { get; } = missing;
}

internal sealed class MissingServiceWindow(BrokenScopedService broken) : Window<Gtk.Window>
{
    protected override ViewBlueprint Blueprint => new(typeof(ErrorWindow).Assembly, "/giral/Giral.ErrorTests/TeardownWindow.ui", "window");
    protected override void BindBlueprint(Gtk.Builder builder) => _ = broken;
    protected override void ClearBlueprint() { }
}

internal sealed class FailingDisposableService(Action onDisposed) : IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        onDisposed();
        throw new InvalidOperationException("di-dispose-boom");
    }
}

[View]
internal sealed partial class ErrorWindow : Window<Gtk.Window, ProbeModel>
{
    internal static ErrorWindow? LastCreated { get; private set; }
    internal TaskCompletionSource AsyncSignalAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ErrorWindow(ProbeModel model) : base(model) => LastCreated = this;

    internal LifetimeScope ViewLifetime => Lifetime;
    internal ProbeModel CurrentModel => ViewModel;
    internal ErrorBadge WindowBadge => Badge;
    internal Gtk.Entry WindowModelEntry => ModelEntry;
    internal Gtk.Button WindowAsyncButton => AsyncButton;

    private async Task OnAsyncButtonClicked(Gtk.Button sender, CancellationToken cancellationToken)
    {
        await Task.Yield();
        AsyncSignalAttempted.TrySetResult();
        throw new InvalidOperationException("async-signal-boom");
    }
}

[View]
internal sealed partial class TeardownWindow : Window<Gtk.Window>
{
    private readonly FailingDisposableService service;

    public TeardownWindow(FailingDisposableService service) => this.service = service;

    protected override void OnInitialized()
    {
        _ = service;
        Lifetime.OnRelease(() => throw new InvalidOperationException("window-release-boom"));
    }
}

internal sealed record LoggedError(LogLevel Level, string Category, EventId EventId, Exception? Exception, string Message);

internal sealed class RecordingLoggerFactory(List<LoggedError> entries) : ILoggerFactory
{
    public void AddProvider(ILoggerProvider provider) { }
    public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, entries);
    public void Dispose() { }

    private sealed class RecordingLogger(string category, List<LoggedError> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (entries)
                entries.Add(new LoggedError(logLevel, category, eventId, exception, formatter(state, exception)));
        }
    }
}
