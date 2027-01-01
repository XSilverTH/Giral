using System.Globalization;
using Giral;
using Giral.Adwaita;
using Microsoft.Extensions.DependencyInjection;

var builder = AdwaitaApplication.CreateBuilder("org.giral.Gallery", args);
builder.Services.AddScoped<GalleryScope>();
builder.Services.AddScoped<GalleryForm>();
builder.Services.AddScoped<CompositionProbe>();
builder.Services.AddScoped<WorkspaceWindowCounter>();
builder.Services.AddSingleton<WorkspaceAppRegistry>();
builder.Services.AddSingleton<RecordDetailLoader>();
builder.Services.AddSingleton<MediaPreviewService>();
builder.UseMainWindow<MainWindow>()
    .UseMetadata("Giral Gallery")
    .UseLocalization("Locales", domain: "giral-gallery")
    .UseCss("Assets/gallery.css")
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
        Console.WriteLine("gallery: startup ready");
    })
    .UseShutdown(static async context =>
    {
        await Task.Yield();
        context.Dispatcher.VerifyAccess();
        Console.WriteLine("gallery: shutdown complete");
    })
    .ConfigureActions(static actions =>
    {
        actions.Add(
            "app-ping",
            static () => Console.WriteLine("app: ping"),
            shortcut: "<Control><Shift>p",
            metadata: new CommandMetadata
            {
                Title = "Application Ping",
                Description = "Trigger an application-wide diagnostic ping",
                Category = "General",
                CategoryOrder = 0,
                Order = 10
            });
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
        case ["--animated-image-checks"]:
            app.OpenWindow();
            AnimatedImageChecks.Start(app);
            return 0;
        case ["--feature-checks"]:
            app.OpenWindow();
            FeatureChecks.Start(app);
            return 0;
        case ["--quit-while-retiring"]:
            SmokeChecks.StartQuitWhileRetiring(app);
            return 0;
        default:
            return 2;
    }
}

[View]
internal sealed partial class MainWindow(GalleryScope scope, GalleryForm form) : Window<Adw.ApplicationWindow, GalleryForm>(form)
{
    private int incrementCount;
    private GalleryCollectionModel? collection;
    private GalleryNavigation.Session? navigation;
    private GalleryDesktop? desktop;
    private readonly System.Collections.ObjectModel.ObservableCollection<string> quickPresets = ["Alpha", "Beta"];

    internal GalleryCollectionModel? CollectionModel => collection;
    internal Gio.Menu GalleryMenuModel => GalleryMenu;
    internal Gio.Menu DynamicPresetsMenu => DynamicPresetsSection;
    internal System.Collections.ObjectModel.ObservableCollection<string> QuickPresets => quickPresets;

    protected override void OnInitialized()
    {
        _ = scope;
        GalleryStatus.SetLabel(Strings.Gallery.Status.Ready);
        collection = new GalleryCollectionModel();
        ViewBindings.BindItems(GalleryList)
            .ItemsSource(collection, c => c.Records)
            .Key(static r => r.Id)
            .Filter(collection, c => c.EngineeringOnly, static (record, engOnly) => !engOnly || record.Category == "Engineering")
            .SelectedItem(collection, c => c.SelectedRecord)
            .Action("toggle-pin", collection.TogglePinCommand)
            .PreserveScroll()
            .Template<RecordCard>();
        ViewBindings.Bind(CollectionFilterButton, b => b.Label)
            .From(collection, c => c.EngineeringOnly ? "Show all records" : "Filter engineering");
        ViewBindings.Bind(GalleryList, l => l.TooltipText)
            .From(collection, c => c.EngineeringOnly ? "Showing Engineering records" : "Showing all records");
        Actions.AddToggle("engineering-only", collection, c => c.EngineeringOnly);
        ViewBindings.BindMenuItems(
            DynamicPresetsSection,
            quickPresets,
            static (menu, preset) => menu.TargetItem($"Quick: {preset}", "view.apply-preset", preset));
        var child = new ChildViewHost(ComposedPanelSlot, Context.With(new CompositionMarker("Context-owned child")));
        Lifetime.Run(async token => { await child.ShowAsync<ChildPanel>(token); });
        navigation = GalleryNavigation.Attach(NavigationStack, Context);
        desktop = new GalleryDesktop(Root, GalleryToasts, Context);
        Console.WriteLine("window: opened");
        if (SmokeChecks.ConsumeQuitWhileRetiringApp() is { } quitApp)
            StartQuitWhileRetiring(quitApp);
    }

    [Action(
        "view.preview",
        Title = "Refresh Preview",
        Description = "Recompute the asynchronous preview label",
        Category = "General",
        Order = 20,
        Shortcut = "<Alt>p")]
    private async Task PreviewAsync(CancellationToken cancellationToken)
    {
        var query = ViewModel.Query;
        await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
        if (!cancellationToken.IsCancellationRequested)
            GalleryStatus.SetLabel(Strings.Gallery.Status.ActionPreview(query));
    }

    [Action(
        "win.shortcuts",
        Title = "Keyboard Shortcuts",
        Description = "Open the native Libadwaita shortcuts overview",
        Category = "General",
        Order = 30,
        Shortcut = "<Control>question")]
    private void ShowShortcuts() => Root.PresentShortcutsDialog(Context);

    [Action(
        "win.preferences",
        Title = "Preferences",
        Description = "Open application preferences",
        Category = "General",
        Order = 40,
        Shortcut = "<Control>comma")]
    private void ShowPreferences() => Root.PresentDialog<GalleryPreferencesDialog>(Context);

    [Action("view.apply-preset", CanExecute = nameof(CanApplyPreset))]
    private void ApplyPreset(string preset)
    {
        ViewModel.Query = preset;
        GalleryStatus.SetLabel(Strings.Gallery.Status.PresetApplied(preset));
    }

    private static bool CanApplyPreset(string preset) =>
        !string.IsNullOrWhiteSpace(preset) && !string.Equals(preset, "Blocked", StringComparison.Ordinal);

    protected override void OnViewModelBound()
    {
        Bind(PresentationLabel, l => l.Label_)
            .From(vm => vm.Query)
            .Format("Formatted: {0}");

        Bind(LimitEntry, e => e.Text_)
            .From(vm => vm.Limit)
            .TwoWay()
            .Convert(
                static limit => limit.ToString(CultureInfo.InvariantCulture),
                static text => int.Parse(text ?? string.Empty, CultureInfo.InvariantCulture))
            .Validate(static limit => limit > 0, "Limit must be positive")
            .ValidationStyle()
            .ValidationTo(LimitValidation, l => l.Label_, error => error ?? $"Limit: {ViewModel.Limit}");

        Bind(AsyncPreview, l => l.Label_)
            .FromAsync(vm => vm.Query, async (query, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
                return $"Preview: {query}";
            })
            .LoadingStyle(AsyncPreview);
    }

    private void OnOpenShowcase() => OpenWindow<ShowcaseWindow>();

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
        GalleryStatus.SetLabel(Strings.Gallery.Status.Incremented(incrementCount));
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
}
