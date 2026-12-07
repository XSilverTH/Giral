using Giral;
using Giral.Controls;
using Microsoft.Extensions.DependencyInjection;

internal static class CompositionChecks
{
    internal static async Task RunAsync(IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();

        await CheckLegacyChildViewHostAsync(dispatcher);
        await CheckDeclarativeDualFeatureWorkspacesAsync(dispatcher);
        await CheckNativeHostTransparencyAsync(dispatcher);
        await CheckInitializationOrderAndFailureCleanupAsync(dispatcher);
        await CheckContextualDiShadowingAndIsolationAsync(dispatcher);
    }

    private static async Task CheckLegacyChildViewHostAsync(IUiDispatcher dispatcher)
    {
        var firstServices = new ServiceCollection().AddScoped<CompositionProbe>().BuildServiceProvider();
        var secondServices = new ServiceCollection().AddScoped<CompositionProbe>().BuildServiceProvider();
        var firstScope = firstServices.CreateScope();
        var secondScope = secondServices.CreateScope();
        var firstLifetime = new LifetimeScope();
        var secondLifetime = new LifetimeScope();
        var firstSlot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        var secondSlot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        var firstContext = new ViewContext(firstScope.ServiceProvider, firstLifetime, dispatcher)
            .With(new CompositionWindowMarker("window-one"))
            .With(new CompositionMarker("child-one"));
        var secondContext = new ViewContext(secondScope.ServiceProvider, secondLifetime, dispatcher)
            .With(new CompositionMarker("child-two"));
        var firstHost = new ChildViewHost(firstSlot, firstContext);
        var secondHost = new ChildViewHost(secondSlot, secondContext);

        try
        {
            await CheckSelfReplacementAndClearAsync(dispatcher);
            Require(firstSlot.GetFirstChild() is null && secondSlot.GetFirstChild() is null,
                "A managed child was created before its host was activated.");

            var first = await firstHost.ShowAsync<ChildPanel>();
            var firstProbe = firstScope.ServiceProvider.GetRequiredService<CompositionProbe>();
            Require(firstSlot.GetFirstChild() == first.Root && firstProbe.InitializedCount == 1,
                "The child view was not lazily created and mounted into its native slot.");
            Require(first.Root.GetFirstChild() is Gtk.Label firstLabel &&
                    firstLabel.GetLabel() == firstProbe.Format("child-one", "window-one"),
                "The child did not receive its attached context and constructor-injected service.");

            var replacement = await firstHost.ShowAsync<ChildPanel>();
            Require(!ReferenceEquals(first, replacement) && firstProbe.ReleasedCount == 1,
                "Replacing a managed child did not drain the previous view lifetime.");
            Require(firstSlot.GetFirstChild() == replacement.Root,
                "Replacing a managed child did not mount the new native root.");

            var second = await secondHost.ShowAsync<ChildPanel>();
            var secondProbe = secondScope.ServiceProvider.GetRequiredService<CompositionProbe>();
            Require(secondSlot.GetFirstChild() == second.Root && secondProbe.InitializedCount == 1,
                "An independent context did not create and mount its own child view.");
            Require(second.Root.GetFirstChild() is Gtk.Label secondLabel &&
                    secondLabel.GetLabel() == secondProbe.Format("child-two", null) &&
                    !ReferenceEquals(firstProbe, secondProbe),
                "Independent child hosts shared context data or a scoped constructor service.");

            await firstHost.ClearAsync();
            Require(firstSlot.GetFirstChild() is null && firstProbe.ReleasedCount == 2,
                "Clearing a child host did not detach its root and drain its lifetime.");
            await secondHost.DisposeAsync();
            Require(secondSlot.GetFirstChild() is null && secondProbe.ReleasedCount == 1,
                "Disposing a child host did not detach and release its managed child.");
        }
        finally
        {
            await firstHost.DisposeAsync();
            await secondHost.DisposeAsync();
            await firstLifetime.DisposeAsync();
            await secondLifetime.DisposeAsync();
            firstScope.Dispose();
            secondScope.Dispose();
            await firstServices.DisposeAsync();
            await secondServices.DisposeAsync();
        }
    }

    private static async Task CheckDeclarativeDualFeatureWorkspacesAsync(IUiDispatcher dispatcher)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<WorkspaceAppRegistry>()
            .AddScoped<WorkspaceWindowCounter>()
            .BuildServiceProvider();
        await using var windowScope = services.CreateAsyncScope();
        var windowLifetime = new LifetimeScope();
        var windowSlot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        var host = new ChildViewHost(windowSlot, new ViewContext(windowScope.ServiceProvider, windowLifetime, dispatcher));
        var testWindow = Gtk.Window.New();
        testWindow.SetChild(windowSlot);
        testWindow.Present();

        try
        {
            var dual = await host.ShowAsync<DualWorkspaceView>();
            var primary = dual.Primary.View ?? throw new InvalidOperationException("Primary workspace was not mounted.");
            var secondary = dual.Secondary.View ?? throw new InvalidOperationException("Secondary workspace was not mounted.");

            Require(!ReferenceEquals(primary.Session, secondary.Session),
                "Two independent copies of PlayerWorkspaceView shared the same feature session.");
            Require(ReferenceEquals(primary.WindowCounter, secondary.WindowCounter),
                "Feature instances in the same window did not share window-scoped dependencies.");
            Require(ReferenceEquals(primary.AppRegistry, secondary.AppRegistry),
                "Feature instances did not share singleton dependencies.");

            // Verify overlay children (named surface, anonymous controls, cross-assembly remote panel)
            // and nested badge inside surface all share their owning feature session.
            var surface1 = primary.Surface.View ?? throw new InvalidOperationException("Primary surface was not mounted.");
            var surface2 = secondary.Surface.View ?? throw new InvalidOperationException("Secondary surface was not mounted.");
            Require(ReferenceEquals(surface1.Session, primary.Session),
                "Primary surface did not inject primary's WorkspaceSession.");
            Require(ReferenceEquals(surface2.Session, secondary.Session),
                "Secondary surface did not inject secondary's WorkspaceSession.");
            Require(primary.ActivatedCount == 1 && surface1.ActivatedCount == 1 &&
                    secondary.ActivatedCount == 1 && surface2.ActivatedCount == 1,
                "Composed children were not automatically activated alongside their parent.");

            // Find anonymous WorkspaceControlsViewHost, anonymous cross-assembly RemoteStatusPanelHost,
            // nested WorkspaceBadgeViewHost, and template-nested RemoteStatusPanelHost.
            var primaryControls = FindDescendant<Giral.Generated.GiralGallery.WorkspaceControlsViewHost>(primary.OverlayControl)
                ?.View ?? throw new InvalidOperationException("Anonymous WorkspaceControlsView was not mounted.");
            var primaryRemote = FindDescendant<Giral.Generated.GiralControls.RemoteStatusPanelHost>(primary.OverlayControl)
                ?.View ?? throw new InvalidOperationException("Anonymous cross-assembly RemoteStatusPanel was not mounted.");
            var primaryNestedBadge = FindDescendant<Giral.Generated.GiralGallery.WorkspaceBadgeViewHost>(surface1.Root)
                ?.View ?? throw new InvalidOperationException("Nested WorkspaceBadgeView was not mounted.");
            var primaryTemplateRemote = FindDescendant<Giral.Generated.GiralControls.RemoteStatusPanelHost>(primary.TemplateCardControl)
                ?.View ?? throw new InvalidOperationException("Cross-assembly host inside native [Component] template was not mounted.");

            var secondaryRemote = FindDescendant<Giral.Generated.GiralControls.RemoteStatusPanelHost>(secondary.OverlayControl)
                ?.View ?? throw new InvalidOperationException("Secondary cross-assembly RemoteStatusPanel was not mounted.");

            Require(ReferenceEquals(primaryControls.Session, primary.Session) &&
                    ReferenceEquals(primaryRemote.Session, primary.Session) &&
                    ReferenceEquals(primaryNestedBadge.Session, primary.Session) &&
                    ReferenceEquals(primaryTemplateRemote.Session, primary.Session),
                "Composed descendants (anonymous, nested, cross-assembly, and template-nested) did not share primary's feature session.");
            Require(ReferenceEquals(secondaryRemote.Session, secondary.Session),
                "Secondary's cross-assembly child did not receive secondary's isolated feature session.");

            // Verify dynamic native [Component] template attachment via GtkWidget.root when added in C#.
            var dynamicCard = NativeHostCard.Create();
            primary.Root.Append(dynamicCard);
            var dynamicRemote = FindDescendant<Giral.Generated.GiralControls.RemoteStatusPanelHost>(dynamicCard)
                ?.View ?? throw new InvalidOperationException("Dynamically appended native template card did not mount its embedded ViewHost.");
            Require(ReferenceEquals(dynamicRemote.Session, primary.Session) && dynamicRemote.ActivatedCount == 1,
                "Dynamically appended native template card did not inherit primary's feature context and activate.");

            // Verify lazy loading.
            Require(!primary.Inspector.IsLoaded && primary.Inspector.View is null &&
                    !secondary.Inspector.IsLoaded && secondary.Inspector.View is null,
                "Lazy ViewHost eagerly constructed its child before LoadAsync.");

            var inspector1 = await primary.Inspector.LoadAsync();
            var inspector1Again = await primary.Inspector.LoadAsync();
            Require(ReferenceEquals(inspector1, inspector1Again),
                "Repeated LoadAsync on a lazy ViewHost did not return the already-mounted view.");
            Require(ReferenceEquals(inspector1.Session, primary.Session) && inspector1.ActivatedCount == 1,
                "Lazy-loaded child did not receive primary's feature session and auto-activate.");

            // Interact with primary's children and verify secondary remains completely isolated.
            ComponentChecks.Click(primaryControls.PingControl);
            ComponentChecks.Click(primaryRemote.TriggerButton);
            await dispatcher.InvokeAsync(static () => { });

            Require(primary.Session.EventCount == 2 && secondary.Session.EventCount == 0,
                "Feature session events leaked across isolated feature instances.");
            Require(primary.WindowCounter.TotalEvents == 2,
                "Window-scoped counter did not aggregate across feature invocations.");
            Require(surface1.SurfaceStatus.GetLabel().Contains("remote-assembly", StringComparison.Ordinal) &&
                    primaryNestedBadge.BadgeText.GetLabel().EndsWith(": 2", StringComparison.Ordinal) &&
                    primaryRemote.StatusText.GetLabel().EndsWith(": 2", StringComparison.Ordinal) &&
                    inspector1.InspectorText.GetLabel().EndsWith(": 2", StringComparison.Ordinal) &&
                    secondaryRemote.StatusText.GetLabel().EndsWith(": 0", StringComparison.Ordinal),
                "Composed children did not reactively reflect isolated feature session updates.");

            // Verify child replacement preserves the enclosing feature session and retires only the replaced child.
            var alternate = await primary.Inspector.ShowAsync<AlternateInspectorView>();
            Require(inspector1.IsRetired && inspector1.DeactivatedCount == 1,
                "Replacing a child view did not deactivate and retire the previous child.");
            Require(!primary.Session.Disposed && ReferenceEquals(alternate.Session, primary.Session) && alternate.ActivatedCount == 1,
                "Replacing a child view prematurely disposed the feature session or failed to inject it into the replacement.");
            Require(alternate.AlternateText.GetLabel() == $"Alternate[{primary.Session.SessionId}]: 2",
                "Replacement view did not bind to the shared feature session.");

            // Verify parent deactivation propagates bottom-up.
            await dual.DeactivateAsync();
            Require(alternate.DeactivatedCount == 1 && surface1.DeactivatedCount == 1 &&
                    primaryRemote.DeactivatedCount == 1 && primary.DeactivatedCount == 1 &&
                    secondary.DeactivatedCount == 1,
                "Deactivating the parent did not propagate deactivation to composed children.");

            // Verify retiring one feature drains children before disposing its feature session and leaves sibling/window services intact.
            var pendingDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drainedBeforeDispose = false;
            try
            {
                primary.Surface.View!.ViewLifetime.Run(async _ =>
                {
                    await pendingDrain.Task;
                    drainedBeforeDispose = !primary.Session.Disposed;
                });

                var disposePrimaryTask = dual.Primary.DisposeAsync().AsTask();
                await dispatcher.InvokeAsync(static () => { });
                Require(!disposePrimaryTask.IsCompleted && !primary.Session.Disposed,
                    "Feature session disposed before child async work finished draining.");

                pendingDrain.SetResult();
                await disposePrimaryTask;
                await dispatcher.InvokeAsync(static () => { });

                Require(drainedBeforeDispose && primary.Session.Disposed,
                    "Primary feature session was not disposed after child work drained.");
                Require(!secondary.Session.Disposed,
                    "Disposing primary feature affected secondary feature session.");
            }
            finally
            {
                pendingDrain.TrySetResult();
            }
        }
        finally
        {
            testWindow.Destroy();
            await host.DisposeAsync();
            await windowLifetime.DisposeAsync();
            await windowScope.DisposeAsync();
        }
    }

    private static async Task CheckNativeHostTransparencyAsync(IUiDispatcher dispatcher)
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var owner = new LifetimeScope();
        var window = Gtk.Window.New();
        var container = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        window.SetChild(container);
        window.Present();

        var host = Giral.Generated.GiralGallery.FocusChildViewHost.Create();
        container.Append(host);

        try
        {
            Require(host.GetLayoutManager() is Gtk.BinLayout,
                "ViewHost did not configure Gtk.BinLayout.");
            Require(host.GetAccessibleRole() == Gtk.AccessibleRole.Generic,
                "ViewHost did not configure Gtk.AccessibleRole.Generic.");

            host.AttachContext(new ViewContext(services, owner, dispatcher));
            var child = host.View ?? throw new InvalidOperationException("FocusChildView was not mounted.");

            Require(host.ComputeExpand(Gtk.Orientation.Horizontal) && host.ComputeExpand(Gtk.Orientation.Vertical),
                "ViewHost did not transparently propagate child hexpand/vexpand.");

            host.Measure(Gtk.Orientation.Horizontal, -1, out var hostMinW, out var hostNatW, out _, out _);
            child.Root.Measure(Gtk.Orientation.Horizontal, -1, out var childMinW, out var childNatW, out _, out _);
            Require(hostMinW == childMinW && hostNatW == childNatW,
                "ViewHost measurement differed from its mounted child root.");

            await dispatcher.InvokeAsync(static () => { });
            var focused = host.GrabFocus();
            var focusWidget = window.GetFocus();
            Require(focused && focusWidget is not null &&
                    (ReferenceEquals(focusWidget, child.FocusEntryControl) || focusWidget.IsAncestor(child.FocusEntryControl)),
                $"ViewHost.GrabFocus() did not forward focus to the mounted child's focusable control (focused={focused}, focus={focusWidget?.GetType().FullName ?? "null"}).");
        }
        finally
        {
            window.Destroy();
            await host.DisposeAsync();
            await owner.DisposeAsync();
        }
    }

    private static async Task CheckInitializationOrderAndFailureCleanupAsync(IUiDispatcher dispatcher)
    {
        var log = new List<string>();
        await using var services = new ServiceCollection()
            .AddSingleton(log)
            .BuildServiceProvider();
        var owner = new LifetimeScope();
        var context = new ViewContext(services, owner, dispatcher);

        // 1. Initialization, activation, deactivation, and release ordering
        var parent = new OrderParentView(log);
        parent.AttachContext(context);
        _ = parent.CreateWidget();
        Require(string.Join(",", log) == "child:init,parent:init",
            $"Unexpected initialization order: {string.Join(",", log)}");

        parent.Activate();
        Require(string.Join(",", log) == "child:init,parent:init,parent:activate,child:activate",
            $"Unexpected activation order: {string.Join(",", log)}");

        await parent.DeactivateAsync();
        Require(string.Join(",", log) == "child:init,parent:init,parent:activate,child:activate,child:deactivate,parent:deactivate",
            $"Unexpected deactivation order: {string.Join(",", log)}");

        await parent.DisposeAsync();
        Require(log.Contains("child:release") && log.Contains("parent:release") && log.Contains("feature:dispose"),
            $"Release callbacks did not run during disposal: {string.Join(",", log)}");
        Require(log.IndexOf("child:release") < log.IndexOf("feature:dispose"),
            $"Feature scope disposed before child release: {string.Join(",", log)}");

        // 2. Construction/initialization failure cleanup
        log.Clear();
        var failingParent = new FailureParentView();
        failingParent.AttachContext(context);
        var failed = false;
        try
        {
            _ = failingParent.CreateWidget();
        }
        catch (InvalidOperationException ex) when (ex.Message == "simulated child init failure")
        {
            failed = true;
        }
        Require(failed, "Expected FailureParentView construction to propagate child failure.");
        Require(failingParent.IsRetired, "Failed parent view was not retired.");
        Require(log.Contains("child:init") && log.Contains("child:release") && log.Contains("feature:dispose"),
            $"Partially initialized sibling or feature scope was not cleaned up on child failure: {string.Join(",", log)}");

        await failingParent.DisposeAsync();
        await owner.DisposeAsync();
    }

    private static async Task CheckContextualDiShadowingAndIsolationAsync(IUiDispatcher dispatcher)
    {
        await using var rootProvider = new ServiceCollection()
            .AddScoped(_ => new ShadowedDep("window"))
            .AddScoped<OuterDepConsumer>()
            .BuildServiceProvider();
        await using var windowScope = rootProvider.CreateAsyncScope();
        var owner = new LifetimeScope();
        var parentContext = new ViewContext(windowScope.ServiceProvider, owner, dispatcher);

        var parentDep = windowScope.ServiceProvider.GetRequiredService<ShadowedDep>();
        var outerConsumer = windowScope.ServiceProvider.GetRequiredService<OuterDepConsumer>();
        Require(outerConsumer.Dep.Origin == "window", "Parent consumer did not start with window dependency.");

        var featureContext = parentContext.CreateFeature(services =>
        {
            services.AddScoped(_ => new ShadowedDep("feature"));
            services.AddScoped<FeatureLocalConsumer>();
        });

        var featureConsumer = featureContext.Services.GetRequiredService<FeatureLocalConsumer>();
        var featureOuter = featureContext.Services.GetRequiredService<OuterDepConsumer>();

        Require(featureConsumer.Shadowed.Origin == "feature",
            "Feature-scoped service did not receive shadowed dependency.");
        Require(ReferenceEquals(featureOuter, outerConsumer) && featureOuter.Dep.Origin == "window",
            "Parent-registered service lost its parent dependency graph or was duplicated inside feature scope.");
        Require(ReferenceEquals(featureConsumer.Outer, outerConsumer),
            "Feature service did not inherit parent-scoped dependency.");

        await featureContext.Lifetime.DisposeAsync();
        Require(featureConsumer.Shadowed.Disposed && featureConsumer.Disposed,
            "Feature-owned services were not disposed when feature lifetime ended.");
        Require(!parentDep.Disposed && !outerConsumer.Disposed,
            "Feature scope illegally disposed inherited parent services.");

        await owner.DisposeAsync();
    }

    private static T? FindDescendant<T>(Gtk.Widget root) where T : Gtk.Widget
    {
        for (var child = root.GetFirstChild(); child is not null; child = child.GetNextSibling())
        {
            if (child is T match)
                return match;
            if (FindDescendant<T>(child) is { } nested)
                return nested;
        }
        return null;
    }

    private static async Task CheckSelfReplacementAndClearAsync(IUiDispatcher dispatcher)
    {
        var timeout = TimeSpan.FromSeconds(5);
        var services = new ServiceCollection().AddScoped<CompositionProbe>().BuildServiceProvider();
        var owner = new LifetimeScope();
        var slot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        var host = new ChildViewHost(slot, new ViewContext(services, owner, dispatcher).With(new CompositionMarker("self-replace")));

        try
        {
            var first = await host.ShowAsync<SelfReplacingChildView>().AsTask().WaitAsync(timeout);
            ComponentChecks.Click(first.Button);
            await first.ReplacementReturned.Task.WaitAsync(timeout);

            Require(first.ReplacementSucceeded && first.IsRetired && !first.ViewLifetime.IsActive && !first.ResourceDisposed,
                "Child self-replacement deadlocked or prematurely released owned resources.");
            Require(slot.GetFirstChild() is Gtk.Box nextRoot && !ReferenceEquals(nextRoot, first.Root),
                "Child self-replacement did not mount the new child root.");

            first.FinishCleanup.TrySetResult(true);
            await first.HandlerCompleted.Task.WaitAsync(timeout);
            await dispatcher.InvokeAsync(static () => { }).WaitAsync(timeout);
            Require(first.ResourceDisposed && first.ResourceUsedInCleanup,
                "Child self-replacement did not complete cleanup before final resource release.");

            // Also test a child view requesting ClearAsync on itself.
            var clearCandidate = await host.ShowAsync<SelfReplacingChildView>().AsTask().WaitAsync(timeout);
            clearCandidate.ClearInstead = true;
            ComponentChecks.Click(clearCandidate.Button);
            await clearCandidate.ReplacementReturned.Task.WaitAsync(timeout);
            Require(clearCandidate.ReplacementSucceeded && slot.GetFirstChild() is null &&
                    clearCandidate.IsRetired && !clearCandidate.ResourceDisposed,
                "Child self-clear deadlocked or prematurely released owned resources.");
            clearCandidate.FinishCleanup.TrySetResult(true);
            await clearCandidate.HandlerCompleted.Task.WaitAsync(timeout);
            await dispatcher.InvokeAsync(static () => { }).WaitAsync(timeout);
            Require(clearCandidate.ResourceDisposed && clearCandidate.ResourceUsedInCleanup,
                "Child self-clear did not complete cleanup before final resource release.");
        }
        finally
        {
            await host.DisposeAsync().AsTask().WaitAsync(timeout);
            await owner.DisposeAsync().AsTask().WaitAsync(timeout);
            await services.DisposeAsync();
            slot.Dispose();
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

internal sealed record CompositionMarker(string Text);
internal sealed record CompositionWindowMarker(string Text);

internal sealed class SelfReplacingChildView : View<Gtk.Box>
{
    public SelfReplacingChildView() { }

    protected override ViewBlueprint Blueprint =>
        new(typeof(ChildPanel).Assembly, "/giral/Giral.Gallery/ChildPanel.ui", "child_panel");

    public Gtk.Button Button { get; private set; } = null!;
    public LifetimeScope ViewLifetime => Lifetime;
    public bool ClearInstead { get; set; }
    public TaskCompletionSource<bool> ReplacementReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> FinishCleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> HandlerCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool ReplacementSucceeded { get; private set; }
    public bool ResourceDisposed { get; private set; }
    public bool ResourceUsedInCleanup { get; private set; }

    protected override void BindBlueprint(Gtk.Builder builder)
    {
        Button = Gtk.Button.New();
        Root.Append(Button);
        ConnectSignalAsync(Button, Gtk.Button.ClickedSignal, OnClickedAsync);
        Lifetime.OnRelease(() => ResourceDisposed = true);
    }

    protected override void ClearBlueprint() => Button = null!;

    private async Task OnClickedAsync(Gtk.Button sender, EventArgs args, CancellationToken cancellationToken)
    {
        try
        {
            var host = Context.Get<ChildViewHost>();
            if (ClearInstead)
            {
                await host.ClearAsync();
                ReplacementSucceeded = true;
            }
            else
            {
                var next = await host.ShowAsync<ChildPanel>();
                ReplacementSucceeded = next is not null;
            }
            ReplacementReturned.TrySetResult(true);
            await FinishCleanup.Task;
            if (!ResourceDisposed && cancellationToken.IsCancellationRequested)
                ResourceUsedInCleanup = true;
        }
        finally
        {
            HandlerCompleted.TrySetResult(true);
        }
    }
}

internal sealed class CompositionProbe
{
    private int initializedCount;
    private int releasedCount;

    public CompositionProbe() { }

    public int InitializedCount => Volatile.Read(ref initializedCount);
    public int ReleasedCount => Volatile.Read(ref releasedCount);

    public string Format(string text, string? windowText) =>
        windowText is null ? $"{text} · {GetType().Name}" : $"{text} · {windowText} · {GetType().Name}";

    public void MarkInitialized() => Interlocked.Increment(ref initializedCount);
    public void MarkReleased() => Interlocked.Increment(ref releasedCount);
}

[View(Composable = true)]
internal sealed partial class FocusChildView : View<Gtk.Box>
{
    public Gtk.Entry FocusEntryControl => FocusEntry;
}

internal sealed class OrderFeatureService(List<string> log) : IDisposable
{
    public void Dispose() => log.Add("feature:dispose");
}

[View]
internal sealed partial class OrderParentView(List<string> log) : View<Gtk.Box>
{
    protected override void OnInitialized()
    {
        log.Add("parent:init");
        Lifetime.OnRelease(() => log.Add("parent:release"));
    }

    protected override void OnActivated() => log.Add("parent:activate");

    protected override void OnDeactivated() => log.Add("parent:deactivate");
}

[View(Composable = true)]
internal sealed partial class OrderChildView(List<string> log, OrderFeatureService feature) : View<Gtk.Box>, IFeatureScope
{
    public static void ConfigureServices(IServiceCollection services) =>
        services.AddScoped<OrderFeatureService>();

    protected override void OnInitialized()
    {
        _ = feature;
        log.Add("child:init");
        Lifetime.OnRelease(() => log.Add("child:release"));
    }

    protected override void OnActivated() => log.Add("child:activate");

    protected override void OnDeactivated() => log.Add("child:deactivate");
}

[View]
internal sealed partial class FailureParentView : View<Gtk.Box>;

[View(Composable = true)]
internal sealed partial class FailingChildView : View<Gtk.Box>
{
    protected override void OnInitialized() =>
        throw new InvalidOperationException("simulated child init failure");
}

internal sealed class ShadowedDep(string origin) : IDisposable
{
    public string Origin { get; } = origin;
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
}

internal sealed class OuterDepConsumer(ShadowedDep dep) : IDisposable
{
    public ShadowedDep Dep { get; } = dep;
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
}

internal sealed class FeatureLocalConsumer(ShadowedDep shadowed, OuterDepConsumer outer) : IDisposable
{
    public ShadowedDep Shadowed { get; } = shadowed;
    public OuterDepConsumer Outer { get; } = outer;
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
}
