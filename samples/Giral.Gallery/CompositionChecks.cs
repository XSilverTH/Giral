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

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

internal sealed record CompositionMarker(string Text);
internal sealed record CompositionWindowMarker(string Text);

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
