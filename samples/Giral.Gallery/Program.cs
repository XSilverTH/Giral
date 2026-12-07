using Giral;
using Giral.Adwaita;
using Microsoft.Extensions.DependencyInjection;

[assembly: Giral.ProjectModel(typeof(GalleryForm), "GalleryModels", "Form")]

var builder = AdwaitaApplication.CreateBuilder("org.giral.Gallery", args);
builder.Services.AddScoped<GalleryScope>();
builder.Services.AddScoped<GalleryForm>();
builder.Services.AddScoped<CompositionProbe>();
builder.Services.AddSingleton(static _ => new NativeLocalization("giral-gallery"));
builder.UseMainWindow<MainWindow>()
    .UseMetadata(new ApplicationMetadata("Giral Gallery"))
    .UseErrorHandling(static errors => errors
        .OnError(static report => Console.Error.WriteLine($"gallery: {report}"))
        .WithPolicy(static report => report.Phase == ErrorPhase.Startup
            ? ErrorDisposition.StopApplication
            : ErrorDisposition.Continue))
    .UseStartup(static async (context, cancellationToken) =>
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        context.Dispatcher.VerifyAccess();
        var resources = new ApplicationResources(typeof(MainWindow).Assembly, "/giral/Giral.Gallery", context.Lifetime);
        resources.AddCss("Assets/gallery.css", Gdk.Display.GetDefault()!);
        Console.WriteLine("gallery: startup ready");
    })
    .UseShutdown(static async context =>
    {
        await Task.Yield();
        context.Dispatcher.VerifyAccess();
        Console.WriteLine("gallery: shutdown complete");
    })
    .UseCommandLine(RouteCommand);
return builder.Build().Run();

static int RouteCommand(RunningApplication app, string[] arguments)
{
    switch (arguments)
    {
        case ["--new-window"]:
            app.OpenWindow();
            return 0;
        case ["--quit"]:
            app.RequestStop();
            return 0;
        case ["--ping"]:
            return 23;
        case ["--smoke"]:
            SmokeChecks.Start(app, app.OpenWindow(), app.Dispatcher);
            return 0;
        case ["--quit-while-retiring"]:
            SmokeChecks.StartQuitWhileRetiring(app);
            return 0;
        default:
            return 2;
    }
}

[View]
internal sealed partial class MainWindow(GalleryScope scope, GalleryForm form, IUiDispatcher dispatcher) : Window<Adw.ApplicationWindow, GalleryForm>(form)
{
    private int incrementCount;
    private GalleryCollection? collection;
    private GalleryNavigation.Session? navigation;
    private GalleryDesktop? desktop;

    protected override void OnInitialized()
    {
        _ = scope;
        GalleryStatus.SetLabel("Giral Gallery · Blueprint view ready");
        collection = GalleryCollection.Attach(GalleryList, CollectionFilterButton, Lifetime, dispatcher);
        var child = new ChildViewHost(ComposedPanelSlot, Context.With(new CompositionMarker("Context-owned child")));
        Lifetime.Run(async token => { await child.ShowAsync<ChildPanel>(token); });
        navigation = GalleryNavigation.Attach(NavigationStack, Context);
        desktop = new GalleryDesktop(Root, GalleryToasts, Context);
        var actions = ActionScope.ForWidget(Root, "gallery", Lifetime, dispatcher);
        actions.AddAsync("preview", async cancellationToken =>
        {
            var query = ViewModel.Query;
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
                GalleryStatus.SetLabel($"Action preview: {query}");
        });
        var shortcuts = new Shortcuts(Root, Lifetime);
        shortcuts.Set("preview", "<Alt>p", "gallery.preview");
        Console.WriteLine("window: opened");
        if (SmokeChecks.ConsumeQuitWhileRetiringApp() is { } quitApp)
            StartQuitWhileRetiring(quitApp);
    }

    protected override void OnViewModelBound()
    {
        Binding.Connect(
            BindingLifetime,
            dispatcher,
            BindingEndpoint<string>.ForProperty(ViewModel, static model => model.Query, propertyName: nameof(GalleryForm.Query)),
            new BindingEndpoint<string>(() => PresentationLabel.GetLabel() ?? "", value => PresentationLabel.SetLabel(value)),
            new BindingOptions<string, string>
            {
                Mode = BindingMode.OneWay,
                Convert = query => $"Formatted: {query}"
            });

        Binding.Connect(
            BindingLifetime,
            dispatcher,
            BindingEndpoint<int>.ForProperty(
                ViewModel,
                static model => model.Limit,
                static (model, value) => model.Limit = value,
                propertyName: nameof(GalleryForm.Limit)),
            new BindingEndpoint<string>(
                () => LimitEntry.GetText() ?? string.Empty,
                value => LimitEntry.SetText(value),
                changed =>
                {
                    GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> handler = (_, _) => changed();
                    GObject.Object.NotifySignal.Connect(LimitEntry, handler, detail: "text");
                    return new RelaySubscription(() => GObject.Object.NotifySignal.Disconnect(LimitEntry, handler));
                }),
            new BindingOptions<int, string>
            {
                Mode = BindingMode.TwoWay,
                Convert = static limit => limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ConvertBack = static text => int.Parse(text, System.Globalization.CultureInfo.InvariantCulture),
                Validate = static limit => limit <= 0 ? "Limit must be positive" : null,
                ValidationChanged = error => LimitValidation.SetLabel(error ?? $"Limit: {ViewModel.Limit}")
            });

        AsyncBinding.Connect(
            BindingLifetime,
            dispatcher,
            BindingEndpoint<string>.ForProperty(ViewModel, static model => model.Query, propertyName: nameof(GalleryForm.Query)),
            new BindingEndpoint<string>(() => AsyncPreview.GetLabel() ?? "", value => AsyncPreview.SetLabel(value)),
            async (query, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
                return $"Preview: {query}";
            });
    }

    private ValueTask OnReplaceForm() =>
        ReplaceViewModelAsync(new GalleryForm { Query = "Replacement", Limit = 50 });
    private void OnCollectionReset() => collection?.Reset();

    private void OnCollectionReplace() => collection?.ReplaceRecords();

    private void OnCollectionFilter() => collection?.ToggleFilter();

    private void OnTemplateBadgeToggled() =>
        GalleryStatus.SetLabel($"Component: {TemplateBadge.CaptionText}");

    private static string FormatBadge(string caption) => $"Formatted badge: {caption}";

    private async ValueTask OnShowDetails()
    {
        if (navigation is { } session)
            await session.ShowDetailsAsync();
    }

    private async ValueTask OnNavigationBack()
    {
        if (navigation is { } session)
            await session.BackAsync();
    }

    private void OnDesktopToast() => desktop!.ShowToast();
    private ValueTask OnDesktopConfirm() => desktop!.ConfirmAsync();
    private ValueTask OnDesktopPick() => desktop!.PickFileAsync();

    private void OnIncrement()
    {
        incrementCount++;
        GalleryStatus.SetLabel($"Incremented {incrementCount} times");
    }

    private void OnIncrementAfter(Gtk.Label status, Gtk.Button sender)
    {
        if (!ReferenceEquals(sender, IncrementButton) || !ReferenceEquals(status, GalleryStatus))
            throw new InvalidOperationException("GTK supplied the wrong signal sender.");
        status.SetLabel($"Increment {incrementCount} handled");
    }

    private async Task OnIncrementAsync(Gtk.Button sender, Gtk.Label status, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(sender, IncrementButton) || !ReferenceEquals(status, GalleryStatus))
            throw new InvalidOperationException("GTK supplied the wrong signal objects.");
        var count = incrementCount;
        await Task.Yield();
        if (!cancellationToken.IsCancellationRequested)
            status.SetLabel($"Increment {count} complete");
    }

    private void OnStatusChanged(Gtk.Label sender, GObject.Object.NotifySignalArgs args)
    {
        if (args.Pspec.GetName() == "label")
            IncrementButton.SetTooltipText(sender.GetLabel());
    }

    private bool OnCloseRequest()
    {
        Console.WriteLine("signal: close-request");
        return false;
    }

    internal void StartQuitWhileRetiring(RunningApplication app)
    {
        Lifetime.Run(async _ =>
        {
            var slot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
            var host = new ChildViewHost(slot, Context);
            var panel = await host.ShowAsync<RetiringQuitPanel>();
            Console.WriteLine("retiring: started");
            await host.ClearAsync();
            if (!panel.IsRetired || panel.ResourceDisposed)
                throw new InvalidOperationException("Retiring child panel entered an unexpected state before shutdown.");
            Console.WriteLine("retiring: stop requested");
            app.RequestStop();
        });
    }

    private sealed class RelaySubscription(Action dispose) : IDisposable
    {
        private Action? dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref dispose, null)?.Invoke();
    }
}
