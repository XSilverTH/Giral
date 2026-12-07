using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Giral;

var reports = new List<ErrorReport>();

var builder = GtkApplication.CreateBuilder("org.giral.MvvmTests", args)
    .UseMainWindow<MvvmWindow>()
    .UseErrorHandling(errors => errors
        .OnError(reports.Add)
        .WithDefaultDisposition(ErrorDisposition.Continue))
    .UseCommandLine((app, cmdArgs) =>
    {
        if (cmdArgs is ["--smoke"])
        {
            var window = app.OpenWindow();
            _ = RunSmokeAsync(app, window, reports);
            return 0;
        }
        return 2;
    });

return builder.Build().Run();

static async Task RunSmokeAsync(RunningApplication app, Gtk.Window window, List<ErrorReport> reports)
{
    var dispatcher = app.Dispatcher;
    try
    {
        await dispatcher.InvokeAsync(static () => { });

        var box = (Gtk.Box)window.GetChild()!;
        var refreshBtn = (Gtk.Button)box.GetFirstChild()!;
        var delValidBtn = (Gtk.Button)refreshBtn.GetNextSibling()!;
        var delBlockedBtn = (Gtk.Button)delValidBtn.GetNextSibling()!;
        var fetchBtn = (Gtk.Button)delBlockedBtn.GetNextSibling()!;
        var cancelFetchBtn = (Gtk.Button)fetchBtn.GetNextSibling()!;

        // 1. RefreshAsync via [RelayCommand] + Blueprint action-name: "view.refresh"
        Require(refreshBtn.GetSensitive(), "Refresh button should be sensitive.");
        window.ActivateAction("view.refresh", null);
        await Task.Delay(80);
        await dispatcher.InvokeAsync(static () => { });
        Require(MvvmWindow.Latest!.CurrentVm.RefreshCount == 1,
            $"Expected RefreshCount == 1, got {MvvmWindow.Latest.CurrentVm.RefreshCount}.");

        // 2. Parameterized [RelayCommand] where CanExecute(default(int)) == false:
        //    target 5 sensitive, target 3 insensitive, activation validates parameter!
        Require(delValidBtn.GetSensitive() && !delBlockedBtn.GetSensitive(),
            $"Target sensitivity failed: valid={delValidBtn.GetSensitive()}, blocked={delBlockedBtn.GetSensitive()}.");
        using (var arg3 = ActionParameter.Int32.Encode(3))
            window.ActivateAction("view.delete-item", arg3);
        using (var arg5 = ActionParameter.Int32.Encode(5))
            window.ActivateAction("view.delete-item", arg5);
        Require(MvvmWindow.Latest.CurrentVm.DeletedIds.SequenceEqual([5]),
            $"Expected DeletedIds [5], got [{string.Join(", ", MvvmWindow.Latest.CurrentVm.DeletedIds)}].");

        // 3. [RelayCommand(IncludeCancelCommand = true)]
        window.ActivateAction("view.fetch", null);
        await dispatcher.InvokeAsync(static () => { });
        Require(!fetchBtn.GetSensitive() && cancelFetchBtn.GetSensitive(),
            "Expected Fetch disabled and Cancel Fetch enabled while running.");
        window.ActivateAction("view.fetch-cancel", null);
        await Task.Delay(60);
        await dispatcher.InvokeAsync(static () => { });
        Require(MvvmWindow.Latest.CurrentVm.FetchCancelled && fetchBtn.GetSensitive(),
            "Fetch was not cancelled via generated CancelCommand.");

        // 4. Async error in [RelayCommand] reported to ErrorSubsystem.Action
        reports.Clear();
        window.ActivateAction("win.fail", null);
        await Task.Delay(50);
        await dispatcher.InvokeAsync(static () => { });
        Require(reports.Count == 1 && reports[0].Subsystem == ErrorSubsystem.Action && reports[0].Exception.Message == "mvvm-boom",
            $"Expected 1 Action ErrorReport for async [RelayCommand], got {reports.Count}.");

        // 5. ViewModel replacement + code-behind [RelayCommand] on the View itself
        var vm2 = new MvvmViewModel();
        await MvvmWindow.Latest.ReplaceViewModelAsync(vm2);
        window.ActivateAction("view.refresh", null);
        await Task.Delay(80);
        await dispatcher.InvokeAsync(static () => { });
        Require(vm2.RefreshCount == 1, "Replaced ViewModel [RelayCommand] did not execute.");

        window.ActivateAction("win.local-ping", null);
        Require(MvvmWindow.Latest.LocalPingCount == 1, "Code-behind [RelayCommand] on View did not execute.");

        Console.WriteLine("mvvm: smoke ok");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex);
        Environment.ExitCode = 1;
    }
    finally
    {
        window.Close();
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

internal sealed partial class MvvmViewModel : ObservableObject
{
    public int RefreshCount { get; private set; }
    public List<int> DeletedIds { get; } = [];
    public bool FetchCancelled { get; private set; }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken ct)
    {
        await Task.Delay(25, ct);
        RefreshCount++;
    }

    [RelayCommand(CanExecute = nameof(CanDeleteItem))]
    private void DeleteItem(int id) => DeletedIds.Add(id);

    private static bool CanDeleteItem(int id) => id > 0 && id != 3;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task FetchAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        catch (OperationCanceledException)
        {
            FetchCancelled = true;
            throw;
        }
    }

    [RelayCommand]
    private async Task FailAsync(CancellationToken ct)
    {
        await Task.Yield();
        throw new InvalidOperationException("mvvm-boom");
    }
}

[View]
internal sealed partial class MvvmWindow() : Window<Gtk.Window, MvvmViewModel>(new MvvmViewModel())
{
    internal static MvvmWindow? Latest { get; private set; }
    internal MvvmViewModel CurrentVm => ViewModel;
    public int LocalPingCount { get; private set; }

    protected override void OnInitialized() => Latest = this;

    [RelayCommand]
    private void LocalPing() => LocalPingCount++;
}
