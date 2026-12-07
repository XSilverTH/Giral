using Giral;
using Microsoft.Extensions.DependencyInjection;

internal static class GalleryNavigation
{
    private static readonly NavigationRoute<string, string?> HomeRoute = new(
        "Gallery overview", static (_, text) => new Overview(text));

    private static readonly NavigationRoute<string, string?> DetailsRoute = new(
        "Gallery details",
        static (context, parameter) => new DetailPanel(
            context.Services.GetRequiredService<GalleryScope>(), parameter),
        NavigationCachePolicy.PerDestination);

    internal static Session Attach(Gtk.Stack stack, ViewContext context) => new(stack, context);

    internal sealed class Session : IAsyncDisposable
    {
        private readonly NavigationController controller;
        private readonly Task ready;

        internal Session(Gtk.Stack stack, ViewContext context)
        {
            controller = new NavigationController(context, new GtkStackNavigationHost(stack));
            ready = controller.PushAsync(HomeRoute, "Open a detail page to edit its retained state.").AsTask();
        }

        internal async ValueTask ShowDetailsAsync()
        {
            await ready;
            if (controller.Depth == 1)
                await controller.PushAsync(DetailsRoute, "A typed destination parameter");
        }

        internal async ValueTask BackAsync()
        {
            await ready;
            await controller.BackAsync();
        }

        public ValueTask DisposeAsync() => controller.DisposeAsync();
    }

    private sealed class Overview(string text) : IManagedView
    {
        public Gtk.Widget CreateRoot() => Gtk.Label.New(text);
        public void AttachContext(ViewContext context) { }
        public void Activate() { }
        public ValueTask DeactivateAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

[View]
internal sealed partial class DetailPanel(GalleryScope scope, string parameter) : View<Gtk.Box>, INavigationParticipant
{
    protected override void OnInitialized()
    {
        DetailHeading.SetLabel("Details");
        DetailDescription.SetLabel(parameter);
        DetailEntry.SetText("Edit this value, then navigate back and reopen details.");
        _ = scope;
    }

    public object? SaveState() => DetailEntry.GetText();

    public void RestoreState(object? state)
    {
        if (state is string text)
            DetailEntry.SetText(text);
    }

    private async Task OnDoneAsync(CancellationToken cancellationToken)
    {
        await Context.Get<NavigationController>().BackAsync(cancellationToken);
    }
}
