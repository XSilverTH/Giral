using Giral;
using Microsoft.Extensions.DependencyInjection;

internal static class CompositionChecks
{
    internal static async Task RunAsync(IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();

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
