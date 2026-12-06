using System.Diagnostics.CodeAnalysis;
using Giral;
using Giral.Adwaita;

internal static class NavigationChecks
{
    internal static async Task RunAsync(IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        await CheckGtkNavigationAsync(dispatcher);
        await CheckAdwaitaNativePopAsync(dispatcher);
        await CheckAdwaitaPrimaryHostsAsync(dispatcher);
    }

    private static async Task CheckGtkNavigationAsync(IUiDispatcher dispatcher)
    {
        var parent = new LifetimeScope();
        var feature = new NavigationFeature("inherited feature");
        var context = new ViewContext(EmptyServices.Instance, parent, dispatcher).With(feature);
        var stack = Gtk.Stack.New();
        var host = new GtkStackNavigationHost(stack);
        var controller = new NavigationController(context, host);
        var retainedViews = new List<NavigationFixture>();
        var recreateViews = new List<NavigationFixture>();
        var retained = new NavigationRoute<string, int>("Retained", (viewContext, parameter) =>
        {
            var view = new NavigationFixture(parameter);
            retainedViews.Add(view);
            return view;
        });
        var recreate = new NavigationRoute<string, int>("Recreated", (viewContext, parameter) =>
        {
            var view = new NavigationFixture(parameter);
            recreateViews.Add(view);
            return view;
        }, NavigationCachePolicy.Recreate);

        try
        {
            Require(retainedViews.Count == 0 && recreateViews.Count == 0,
                "Navigation eagerly created a view before its destination was selected.");
            var first = await controller.PushAsync(retained, "retained destination");
            Require(first is not null && retainedViews.Count == 1,
                "The typed retained destination was not lazily created.");
            var retainedView = retainedViews[0];
            Require(ReferenceEquals(retainedView.Feature, feature),
                "The navigation view did not inherit its parent context feature.");
            retainedView.GuardAllowsLeave = false;
            var veto = await controller.PushAsync(recreate, "recreated destination");
            Require(veto is null && recreateViews.Count == 0 && controller.CurrentId == first!.Id,
                "A navigation guard veto did not preserve the current destination.");

            retainedView.GuardAllowsLeave = true;
            var second = await controller.PushAsync(recreate, "recreated destination");
            Require(second is not null && recreateViews.Count == 1,
                "The guarded navigation did not create its destination.");
            recreateViews[0].State = "restored state";
            var temporary = await controller.PushAsync(retained, "temporary destination");
            Require(temporary is not null && retainedViews.Count == 2,
                "The temporary destination was not created.");
            Require(await controller.BackAsync(), "The controller did not navigate back to its inactive destination.");
            Require(controller.CurrentId == second!.Id && recreateViews.Count == 2 &&
                !ReferenceEquals(recreateViews[0], recreateViews[1]) && recreateViews[1].State == "restored state",
                "A recreated destination did not restore saved state into a new view.");

            Require(await second.CompleteAsync(73), "The typed navigation result could not be completed.");
            var result = await second.Result;
            Require(result.HasResult && result.Value == 73 && controller.CurrentId == first.Id,
                "The typed navigation ticket did not return its result while restoring its parent.");

            var completedChild = await controller.PushAsync(recreate, "result child");
            Require(completedChild is not null && await completedChild.CompleteAsync(19),
                "A typed child result could not be completed.");
            var childResult = await completedChild!.Result;
            Require(childResult.HasResult && childResult.Value == 19 && controller.Depth == 1,
                "The typed navigation result did not retire its child entry.");

            NavigationFixture? cachedView = null;
            var cacheCount = 0;
            var cachedRoute = new NavigationRoute<string, int>("Cached", (_, parameter) =>
            {
                cacheCount++;
                return cachedView = new NavigationFixture(parameter);
            }, NavigationCachePolicy.PerDestination);
            var cachedTicket = await controller.PushAsync(cachedRoute, "first");
            var cachedRoot = cachedView?.Root;
            Require(cachedTicket is not null && cachedRoot is not null && await controller.BackAsync() &&
                !((await cachedTicket.Result).HasResult), "Backing out did not retire the cached entry.");
            var restoredTicket = await controller.PushAsync(cachedRoute, "first");
            Require(restoredTicket is not null && restoredTicket.Id != cachedTicket.Id && cacheCount == 1 &&
                ReferenceEquals(cachedView?.Root, cachedRoot) && await controller.BackAsync(),
                "Caching a destination did not reuse the widget for a fresh matching entry.");
            Require(await controller.PushAsync(cachedRoute, "independent") is not null &&
                cacheCount == 2 && cachedView?.Parameter == "independent" && await controller.BackAsync(),
                "A cached destination reused a widget configured for a different parameter.");

            var afterParent = await controller.PushAsync(retained, "parent lifetime");
            Require(afterParent is not null && retainedViews[^1].ContextLifetimeToken.CanBeCanceled,
                "A navigation child view did not receive a child lifetime.");
            await parent.DisposeAsync();
            Require(retainedViews[^1].ContextLifetimeToken.IsCancellationRequested,
                "Disposing the parent lifetime did not cancel the navigation view lifetime.");
            await controller.DisposeAsync();
            Require(controller.Depth == 0 && retainedViews[^1].DisposeCount == 1,
                "Disposing navigation did not retire its pending view exactly once.");
            var invalidated = await afterParent!.Result;
            Require(!invalidated.HasResult,
                "Disposing the controller did not invalidate its pending result ticket.");
        }
        finally
        {
            if (parent.IsActive)
                await parent.DisposeAsync();
            await controller.DisposeAsync();
            stack.Dispose();
        }
    }

    private static async Task CheckAdwaitaNativePopAsync(IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var context = new ViewContext(EmptyServices.Instance, lifetime, dispatcher)
            .With(new NavigationFeature("native navigation feature"));
        var view = Adw.NavigationView.New();
        var controller = new NavigationController(context, new AdwaitaNavigationHost(view));
        var route = new NavigationRoute<string, int>("Native pop", (viewContext, parameter) =>
        {
            var fixture = new NavigationFixture(parameter);
            return fixture;
        });

        try
        {
            var first = await controller.PushAsync(route, "first");
            var second = await controller.PushAsync(route, "second");
            Require(first is not null && second is not null && controller.CurrentId == second.Id,
                "The Adwaita navigation host did not show the latest destination.");
            Require(view.Pop(), "The Adwaita navigation view refused to pop its visible destination.");
            var nativeResult = await second.Result.WaitAsync(TimeSpan.FromSeconds(2));
            Require(!nativeResult.HasResult, "A native Adwaita pop produced a managed result value.");
            Require(controller.CurrentId == first.Id && controller.Depth == 1,
                "A native Adwaita pop did not converge with managed navigation history.");
            await controller.DisposeAsync();
        }
        finally
        {
            if (lifetime.IsActive)
                await lifetime.DisposeAsync();
            await controller.DisposeAsync();
            view.Dispose();
        }
    }

    private static async Task CheckAdwaitaPrimaryHostsAsync(IUiDispatcher dispatcher)
    {
        var stack = Adw.ViewStack.New();
        await CheckHostAsync(new AdwaitaViewStackHost(stack), stack, dispatcher);
        var tabs = Adw.TabView.New();
        await CheckHostAsync(new AdwaitaTabHost(tabs), tabs, dispatcher);
    }

    private static async Task CheckHostAsync(INavigationHost host, Gtk.Widget native, IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var context = new ViewContext(EmptyServices.Instance, lifetime, dispatcher)
            .With(new NavigationFeature("primary navigation feature"));
        var selector = new DestinationSelector(context, host);
        var shown = new List<NavigationFixture>();
        IManagedView Create(ViewContext _, string parameter)
        {
            var page = new NavigationFixture(parameter);
            shown.Add(page);
            return page;
        }
        try
        {
            selector.Register("one", "First destination", "first", Create);
            selector.Register("two", "Second destination", "second", Create, retain: false);
            Require(shown.Count == 0, "Registering primary destinations built an inactive view.");
            Require(await selector.SelectAsync("one") && shown.Count == 1,
                "Selecting a primary destination did not mount it.");

            shown[0].GuardAllowsLeave = false;
            SelectNative(native, 1);
            await dispatcher.InvokeAsync(static () => { });
            Require(selector.SelectedId == "one" && NativeSelection(native) == 0 && shown.Count == 1,
                "Vetoing a native primary selection diverged from the committed destination.");

            shown[0].GuardAllowsLeave = true;
            SelectNative(native, 1);
            await dispatcher.InvokeAsync(static () => { });
            Require(selector.SelectedId == "two" && shown.Count == 2,
                "The primary host's native selection did not activate its destination.");
            shown[1].State = "tab state";
            Require(await selector.SelectAsync("one") && shown[1].DisposeCount == 1 &&
                await selector.SelectAsync("two") && shown.Count == 3 && shown[2].State == "tab state",
                "A recreated primary destination did not retain managed state without keeping its widget.");
        }
        finally
        {
            await selector.DisposeAsync();
            if (lifetime.IsActive)
                await lifetime.DisposeAsync();
            native.Dispose();
        }
    }

    private static void SelectNative(Gtk.Widget widget, int index)
    {
        if (widget is Adw.ViewStack stack)
            stack.SetVisibleChildName(index == 0 ? "one" : "two");
        else if (widget is Adw.TabView tabs)
            tabs.SetSelectedPage(tabs.GetNthPage(index));
    }

    private static int NativeSelection(Gtk.Widget widget) => widget switch
    {
        Adw.ViewStack stack => stack.GetVisibleChildName() == "one" ? 0 : 1,
        Adw.TabView tabs => tabs.GetSelectedPage() == tabs.GetNthPage(0) ? 0 : 1,
        _ => throw new InvalidOperationException("Unknown primary destination surface.")
    };

    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record NavigationFeature(string Value);

    private sealed class EmptyServices : IServiceProvider
    {
        internal static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }

    private sealed class NavigationFixture(string parameter) : IManagedView, INavigationParticipant
    {
        private LifetimeScope? lifetime;

        internal string Parameter { get; } = parameter;
        internal string? State { get; set; }
        internal bool GuardAllowsLeave { get; set; } = true;
        internal object? Feature { get; private set; }
        internal int DisposeCount { get; private set; }
        internal CancellationToken ContextLifetimeToken { get; private set; }
        internal Gtk.Box Root { get; } = Gtk.Box.New(Gtk.Orientation.Vertical, 0);

        public Gtk.Widget CreateRoot() => Root;
        public void Activate() { }
        public ValueTask DeactivateAsync() => ValueTask.CompletedTask;

        public void AttachContext(ViewContext context)
        {
            lifetime = context.Lifetime;
            ContextLifetimeToken = context.Lifetime.CancellationToken;
            Feature = context.Get<NavigationFeature>();
        }

        public ValueTask<bool> CanLeaveAsync(CancellationToken cancellationToken) => ValueTask.FromResult(GuardAllowsLeave);
        public object? SaveState() => State;
        public void RestoreState(object? state) => State = state as string;

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return lifetime is null ? ValueTask.CompletedTask : lifetime.DisposeAsync();
        }
    }
}
