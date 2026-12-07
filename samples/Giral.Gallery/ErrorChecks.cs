using System.Windows.Input;
using Giral;
using Giral.Adwaita;
using Microsoft.Extensions.Logging;

internal static class ErrorChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        await CheckCancellationPolicyAsync(dispatcher);
        await CheckSignalAndActionBoundariesAsync(window, dispatcher);
        await CheckBindingErrorPoliciesAsync(dispatcher);
        await CheckNoDuplicateTeardownReportsAsync(dispatcher);
        await CheckCleanupContinuationAsync(window, dispatcher);
        await CheckThrowingErrorHandlerSafetyAsync(dispatcher);
        CheckErrorReportAndBuilderContract();
    }

    private static async Task CheckCancellationPolicyAsync(IUiDispatcher dispatcher)
    {
        var reports = new List<ErrorReport>();
        var scope = new LifetimeScope(reports.Add);
        var linkedObserved = NewSignal();
        var unexpectedObserved = NewSignal();

        using var externalCts = new CancellationTokenSource();
        scope.Run(async token =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, externalCts.Token);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), linked.Token);
            }
            finally
            {
                linkedObserved.TrySetResult(true);
            }
        });

        await Task.Delay(20);
        scope.Retire();
        await linkedObserved.Task.WaitAsync(Timeout);
        await scope.DisposeAsync().AsTask().WaitAsync(Timeout);
        Require(reports.Count == 0, $"Expected linked-token lifetime cancellation not to report errors, got {reports.Count}.");

        // Unexpected OperationCanceledException (when scope token is not cancelled) must be reported.
        var activeScope = new LifetimeScope(reports.Add);
        var expectedUnexpected = new OperationCanceledException("unexpected-cancel");
        activeScope.Run(_ =>
        {
            unexpectedObserved.TrySetResult(true);
            throw expectedUnexpected;
        });
        await unexpectedObserved.Task.WaitAsync(Timeout);
        await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);
        await activeScope.DisposeAsync().AsTask().WaitAsync(Timeout);
        Require(reports.Count == 1 && ReferenceEquals(reports[0].Exception, expectedUnexpected),
            "Unexpected OperationCanceledException was swallowed instead of reported.");

        // ScopedOperation preserves exception to awaiter without double-reporting to scope,
        // and recovers even if a task resumes off the UI synchronization context.
        reports.Clear();
        await using var opScope = new LifetimeScope(reports.Add);
        var opError = new InvalidOperationException("op-boom");
        var op = new ScopedOperation<int, int>(
            opScope,
            dispatcher,
            async (_, _) =>
            {
                await Task.Delay(5).ConfigureAwait(false);
                throw opError;
            },
            static _ => { });
        Exception? caught = null;
        try { await op.RunAsync(1).WaitAsync(Timeout); }
        catch (Exception ex) { caught = ex; }
        Require(ReferenceEquals(caught, opError), "ScopedOperation did not propagate exact exception to awaiter.");
        Require(reports.Count == 0, "ScopedOperation double-reported awaited exception to LifetimeScope.");
    }

    private static async Task CheckSignalAndActionBoundariesAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        var reports = new List<ErrorReport>();
        var asyncActionReported = NewSignal();
        await using var owner = new LifetimeScope(report =>
        {
            reports.Add(report);
            if (report.Subsystem == ErrorSubsystem.Action && report.Operation == "ExecuteAsync")
                asyncActionReported.TrySetResult(true);
        });
        var view = new ErrorProbeView();
        view.AttachContext(new ViewContext(EmptyServices.Instance, owner, dispatcher));
        view.CreateRoot();
        view.Activate();

        var button = Gtk.Button.New();
        view.Root.Append(button);
        var syncBoom = new InvalidOperationException("signal-sync-boom");
        var asyncBoom = new InvalidOperationException("signal-async-boom");
        var asyncDone = NewSignal();

        view.HookFailingSignals(button,
            () => throw syncBoom,
            async _ =>
            {
                await Task.Yield();
                asyncDone.TrySetResult(true);
                throw asyncBoom;
            });

        ComponentChecks.Click(button);
        await asyncDone.Task.WaitAsync(Timeout);
        await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);

        Require(reports.Count == 2 &&
                reports.Any(r => r.Subsystem == ErrorSubsystem.Signal && ReferenceEquals(r.Exception, syncBoom)) &&
                reports.Any(r => r.Subsystem == ErrorSubsystem.Signal && ReferenceEquals(r.Exception, asyncBoom)),
            $"Signal handlers did not report sync and async errors cleanly (count={reports.Count}).");

        reports.Clear();
        var actions = ActionScope.ForWidget(window, "error-checks", owner, dispatcher);
        var cmdBoom = new InvalidOperationException("command-boom");
        var asyncActionBoom = new InvalidOperationException("async-action-boom");
        var asyncActionRan = NewSignal();

        var syncAction = actions.Add("sync-fail", new ThrowingCommand(cmdBoom));
        var asyncAction = actions.AddAsync("async-fail", async _ =>
        {
            await Task.Yield();
            asyncActionRan.TrySetResult(true);
            throw asyncActionBoom;
        });

        syncAction.Activate(null);
        asyncAction.Activate(null);
        await asyncActionRan.Task.WaitAsync(Timeout);
        await asyncActionReported.Task.WaitAsync(Timeout);
        await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);

        Require(reports.Count == 2 &&
                reports.Any(r => r.Subsystem == ErrorSubsystem.Action && ReferenceEquals(r.Exception, cmdBoom)) &&
                reports.Any(r => r.Subsystem == ErrorSubsystem.Action && ReferenceEquals(r.Exception, asyncActionBoom)),
            $"ActionScope did not report sync command and async action errors cleanly (count={reports.Count}: {string.Join(", ", reports.Select(r => $"{r.Subsystem}:{r.Operation}:{r.Exception.Message}"))}).");

        actions.Dispose();
        await view.DisposeAsync().AsTask().WaitAsync(Timeout);
    }

    private static async Task CheckBindingErrorPoliciesAsync(IUiDispatcher dispatcher)
    {
        var reports = new List<ErrorReport>();
        await using var scope = new LifetimeScope(reports.Add);

        // 1. Validate throwing without ValidationChanged must NOT be swallowed.
        var source = new ErrorSourceModel("ok");
        var target = "";
        var validateBoom = new InvalidOperationException("validate-boom");
        var shouldThrow = false;
        using (Binding.Connect(
            scope,
            dispatcher,
            BindingEndpoint<string>.ForProperty(source, m => m.Value, (m, v) => m.Value = v, nameof(ErrorSourceModel.Value)),
            new BindingEndpoint<string>(() => target, v => target = v),
            new BindingOptions<string, string>
            {
                Mode = BindingMode.OneWay,
                Validate = _ => shouldThrow ? throw validateBoom : null
            }))
        {
            shouldThrow = true;
            source.Value = "next";
            await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);
        }
        Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Binding && ReferenceEquals(reports[0].Exception, validateBoom),
            "Unhandled Binding Validate exception was swallowed or misreported.");

        // 2. AsyncBinding: sync initial read failure throws from Connect; async execute failure reports once.
        reports.Clear();
        var readBoom = new InvalidOperationException("async-read-boom");
        Exception? connectError = null;
        try
        {
            using var _ = AsyncBinding.Connect(
                scope,
                dispatcher,
                new BindingEndpoint<int>(() => throw readBoom),
                new BindingEndpoint<int>(() => 0, static _ => { }),
                static (v, _) => ValueTask.FromResult(v));
        }
        catch (Exception ex) { connectError = ex; }
        Require(ReferenceEquals(connectError, readBoom) && reports.Count == 0,
            "AsyncBinding initial read failure did not propagate cleanly to Connect without double-reporting.");

        var asyncSource = new ErrorSourceModel("1");
        var execBoom = new InvalidOperationException("async-exec-boom");
        var execAttempted = NewSignal();
        using var asyncBinding = AsyncBinding.Connect(
            scope,
            dispatcher,
            BindingEndpoint<string>.ForProperty(asyncSource, m => m.Value, propertyName: nameof(ErrorSourceModel.Value)),
            new BindingEndpoint<string>(() => "", static _ => { }),
            async (input, token) =>
            {
                if (input == "1")
                {
                    await Task.Delay(50, token);
                    return "ok";
                }
                execAttempted.TrySetResult(true);
                throw execBoom;
            });
        asyncSource.Value = "fail"; // supersedes "1" (must NOT report cancellation for "1")
        await execAttempted.Task.WaitAsync(Timeout);
        await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);
        Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Binding && ReferenceEquals(reports[0].Exception, execBoom),
            $"AsyncBinding reported {reports.Count} errors instead of 1 for failed refresh + superseded cancellation.");
    }

    private static async Task CheckNoDuplicateTeardownReportsAsync(IUiDispatcher dispatcher)
    {
        // 1. ChildViewHost retiring view whose OnRelease throws: reported ONCE.
        var reports = new List<ErrorReport>();
        var owner = new LifetimeScope(reports.Add);
        var slot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        var host = new ChildViewHost(slot, new ViewContext(EmptyServices.Instance, owner, dispatcher));
        var childBoom = new InvalidOperationException("child-release-boom");

        var childView = await host.ShowAsync<ErrorProbeView>();
        childView.ViewLifetime.OnRelease(() => throw childBoom);
        await host.ClearAsync().AsTask().WaitAsync(Timeout);
        await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);
        Require(reports.Count == 1 && ReferenceEquals(reports[0].Exception, childBoom),
            $"ChildViewHost retirement reported {reports.Count} errors instead of 1.");
        await host.DisposeAsync().AsTask().WaitAsync(Timeout);
        await owner.DisposeAsync().AsTask().WaitAsync(Timeout);
        slot.Dispose();

        // 2. NavigationController retiring page whose OnRelease throws: reported ONCE.
        reports.Clear();
        var navOwner = new LifetimeScope(reports.Add);
        var stack = Gtk.Stack.New();
        var controller = new NavigationController(
            new ViewContext(EmptyServices.Instance, navOwner, dispatcher),
            new GtkStackNavigationHost(stack));
        var navBoom = new InvalidOperationException("nav-release-boom");
        var homeRoute = new NavigationRoute<string, int>("Home", (_, _) => new ErrorProbeView());
        var detailRoute = new NavigationRoute<string, int>("Detail", (_, _) =>
        {
            var v = new ErrorProbeView();
            v.AttachReleaseFailure(navBoom);
            return v;
        }, NavigationCachePolicy.Recreate);
        await controller.PushAsync(homeRoute, "h");
        await controller.PushAsync(detailRoute, "d");
        await controller.BackAsync();
        await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);
        Require(reports.Count == 1 && ReferenceEquals(reports[0].Exception, navBoom),
            $"NavigationController retirement reported {reports.Count} errors instead of 1.");
        await controller.DisposeAsync().AsTask().WaitAsync(Timeout);
        await navOwner.DisposeAsync().AsTask().WaitAsync(Timeout);
        stack.Dispose();

        // 3. Nested LifetimeScope Retire(): child fails, parent retires -> reported ONCE total.
        reports.Clear();
        var parent = new LifetimeScope(reports.Add);
        var child = parent.CreateChild();
        var nestedBoom = new InvalidOperationException("nested-retire-boom");
        child.OnRelease(() => throw nestedBoom);
        parent.Retire();
        Require(reports.Count == 1 && ReferenceEquals(reports[0].Exception, nestedBoom),
            $"Nested LifetimeScope.Retire reported {reports.Count} errors instead of 1.");
    }

    private static async Task CheckCleanupContinuationAsync(Gtk.Window window, IUiDispatcher dispatcher)
    {
        // ActionScope.Dispose continues releasing remaining routes even when one cleanup throws.
        var reports = new List<ErrorReport>();
        var scope = new LifetimeScope(reports.Add);
        var actions = ActionScope.ForWidget(window, "cleanup-checks", scope, dispatcher);
        var secondCleaned = false;
        var a1 = actions.AddAsync("one", _ => ValueTask.CompletedTask);
        var a2 = actions.AddAsync("two", _ => ValueTask.CompletedTask);
        // Register failing OnRetire on scope and verify ActionScope.Dispose runs all route cleanups.
        scope.OnRetire(() => throw new InvalidOperationException("scope-retire-1"));
        scope.OnRetire(() => secondCleaned = true);
        actions.Dispose();
        Require(actions.Group.LookupAction("one") is null && actions.Group.LookupAction("two") is null,
            "ActionScope.Dispose did not remove actions.");
        _ = a1;
        _ = a2;

        // EagerItems.Dispose continues removing all entries even when removing first throws.
        var model = new CollectionModel<ErrorSourceModel, ErrorSourceModel>(scope, static m => m);
        model.SetItems([new ErrorSourceModel("a"), new ErrorSourceModel("b")]);
        var removed = new List<string>();
        var eager = EagerItems.Attach(
            model,
            new ItemTemplate<ErrorSourceModel, Gtk.Label>(
                static () => Gtk.Label.New(""),
                (lbl, ctx) => lbl.SetLabel(ctx.Item.Value)),
            scope,
            _ => { },
            lbl =>
            {
                var text = lbl.GetLabel() ?? "";
                removed.Add(text);
                if (text == "a")
                    throw new InvalidOperationException("remove-a-boom");
            });

        Exception? eagerError = null;
        try { eager.Dispose(); }
        catch (Exception ex) { eagerError = ex; }
        Require(eagerError is not null && removed.SequenceEqual(["a", "b"]),
            "EagerItems.Dispose stopped cleaning up remaining items after a single removal failure.");

        // Verify View.ReleaseOwnedResources clears view state and completes scope disposal even when ClearBlueprint throws.
        var view = new ThrowingClearView();
        view.AttachContext(new ViewContext(EmptyServices.Instance, scope, dispatcher));
        view.CreateRoot();
        Exception? viewDisposeError = null;
        try { await view.DisposeAsync(); }
        catch (Exception ex) { viewDisposeError = ex; }
        var rootCleared = false;
        try { _ = view.Root; }
        catch (InvalidOperationException) { rootCleared = true; }
        Require(viewDisposeError is not null && view.ViewLifetime.IsDisposed && rootCleared,
            "View disposal did not release view state and finish scope disposal after ClearBlueprint failed.");

        Exception? scopeError = null;
        try { await scope.DisposeAsync(); }
        catch (Exception ex) { scopeError = ex; }
        Require(scopeError is not null && secondCleaned,
            "LifetimeScope did not run all cleanup callbacks when one failed.");
    }

    private static async Task CheckThrowingErrorHandlerSafetyAsync(IUiDispatcher dispatcher)
    {
        var originalErr = Console.Error;
        using var capture = new StringWriter();
        Console.SetError(capture);
        try
        {
            var throwingScope = new LifetimeScope(_ => throw new InvalidOperationException("handler-itself-failed"));
            var otherCleanupRan = false;
            throwingScope.OnRelease(() => otherCleanupRan = true);
            throwingScope.OnRelease(() => throw new InvalidOperationException("original-boom"));
            throwingScope.Retire();
            Require(otherCleanupRan && throwingScope.IsDisposed,
                "A throwing error handler prevented scope cleanup completion.");
            var stderr = capture.ToString();
            Require(stderr.Contains("original-boom", StringComparison.Ordinal) &&
                    stderr.Contains("handler-itself-failed", StringComparison.Ordinal),
                "Throwing error handler did not safely fall back to stderr with both errors.");

            await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);
        }
        finally
        {
            Console.SetError(originalErr);
        }
    }

    private static void CheckErrorReportAndBuilderContract()
    {
        var logged = new List<(LogLevel Level, string Category, EventId EventId, Exception? Exception, string Message)>();
        using var factory = new TestLoggerFactory(logged);
        var boom = new InvalidOperationException("report-boom");
        var report = new ErrorReport(boom, ErrorSubsystem.Binding, "UpdateTarget", ErrorPhase.Execution, "Limit");
        var formatted = report.ToString();
        Require(formatted.Contains("[Binding/Execution:UpdateTarget (Limit)]", StringComparison.Ordinal) &&
                formatted.Contains("report-boom", StringComparison.Ordinal),
            $"Unexpected ErrorReport formatting: '{formatted}'.");

        var builder = GtkApplication.CreateBuilder("org.giral.ErrorContract", [])
            .UseErrorHandling(errors => errors
                .UseLogger(factory)
                .OnError(static _ => { })
                .WithPolicy(static r => r.Phase == ErrorPhase.Startup ? ErrorDisposition.StopApplication : ErrorDisposition.Continue)
                .FailExitCodeOnError());
        _ = builder.Build();
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class EmptyServices : IServiceProvider
    {
        internal static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }

    private sealed class ErrorSourceModel(string value) : System.ComponentModel.INotifyPropertyChanged
    {
        private string value = value;
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public string Value
        {
            get => value;
            set
            {
                if (this.value == value) return;
                this.value = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Value)));
            }
        }
    }

    private sealed class ThrowingCommand(Exception error) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => throw error;
    }

    private sealed class ErrorProbeView : View<Gtk.Box>
    {
        private Exception? releaseFailure;
        protected override ViewBlueprint Blueprint =>
            new(typeof(ChildPanel).Assembly, "/giral/Giral.Gallery/ChildPanel.ui", "child_panel");

        public LifetimeScope ViewLifetime => Lifetime;

        public void AttachReleaseFailure(Exception error) => releaseFailure = error;

        public void HookFailingSignals(Gtk.Button button, Action syncFail, Func<CancellationToken, Task> asyncFail)
        {
            ConnectSignal(button, Gtk.Button.ClickedSignal, (_, _) => syncFail());
            ConnectSignalAsync(button, Gtk.Button.ClickedSignal, (_, _, token) => asyncFail(token));
        }

        protected override void BindBlueprint(Gtk.Builder builder)
        {
            if (releaseFailure is { } error)
                Lifetime.OnRelease(() => throw error);
        }

        protected override void ClearBlueprint() { }
    }

    private sealed class ThrowingClearView : View<Gtk.Box>
    {
        public LifetimeScope ViewLifetime => Lifetime;
        protected override ViewBlueprint Blueprint =>
            new(typeof(ChildPanel).Assembly, "/giral/Giral.Gallery/ChildPanel.ui", "child_panel");

        protected override void BindBlueprint(Gtk.Builder builder) { }

        protected override void ClearBlueprint() => throw new InvalidOperationException("clear-blueprint-boom");
    }

    private sealed class TestLoggerFactory(
        List<(LogLevel Level, string Category, EventId EventId, Exception? Exception, string Message)> entries)
        : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => new TestLogger(categoryName, entries);
        public void Dispose() { }

        private sealed class TestLogger(
            string category,
            List<(LogLevel Level, string Category, EventId EventId, Exception? Exception, string Message)> entries)
            : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Add((logLevel, category, eventId, exception, formatter(state, exception)));
        }
    }
}
