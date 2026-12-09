using Giral;
using Giral.Adwaita;
using Microsoft.Extensions.DependencyInjection;

internal sealed class DialogFeatureDependency : IDisposable
{
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
}

internal sealed record ExportRequest(string DefaultFormat, string Prompt);
internal sealed record ExportSelection(string Format);

[View]
internal sealed partial class GalleryPreferencesDialog(
    DialogFeatureDependency featureDep,
    DialogTicket ticket) : View<Adw.PreferencesDialog>, IFeatureScope
{
    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<DialogFeatureDependency>();
    }

    public DialogFeatureDependency FeatureDependency => featureDep;
    public DialogTicket DialogTicket => ticket;
    public bool AutoRefresh => AutoRefreshRow.GetActive();
    public int ActivatedCount { get; private set; }
    public int DeactivatedCount { get; private set; }

    protected override void OnActivated() => ActivatedCount++;
    protected override void OnDeactivated() => DeactivatedCount++;
}

[View]
internal sealed partial class ExportOptionsDialog(
    ExportRequest request,
    DialogFeatureDependency featureDep,
    DialogTicket<ExportSelection> ticket) : View<Adw.Dialog>, IFeatureScope
{
    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<DialogFeatureDependency>();
    }

    public DialogFeatureDependency FeatureDependency => featureDep;
    public Gtk.Button ConfirmButtonControl => ConfirmButton;
    public Gtk.Button CancelButtonControl => CancelButton;
    public Gtk.Entry FormatEntryControl => FormatEntry;
    public int CloseAttemptCount { get; private set; }
    public bool ResourceStillAliveDuringDrain { get; private set; }
    public bool ResourceReleased { get; private set; }
    public TaskCompletionSource<bool> AllowDrainToFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> DrainCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override void OnInitialized()
    {
        PromptLabel.SetLabel(request.Prompt);
        FormatEntry.SetText(request.DefaultFormat);
        Lifetime.OnRelease(() => ResourceReleased = true);
        ConnectSignal(Root, Adw.Dialog.CloseAttemptSignal, (_, _) => CloseAttemptCount++);
    }

    public void StartTrackedWorkAndSelfClose(string resultFormat)
    {
        Lifetime.Run(async ct =>
        {
            ticket.Complete(new ExportSelection(resultFormat));
            await AllowDrainToFinish.Task;
            ResourceStillAliveDuringDrain = !ResourceReleased && !featureDep.Disposed && ct.IsCancellationRequested;
            DrainCompleted.TrySetResult(true);
        });
    }

    [Action("view.confirm")]
    private void Confirm() => ticket.Complete(new ExportSelection(FormatEntry.GetText()));

    [Action("view.cancel")]
    private void Cancel() => ticket.Close();
}
