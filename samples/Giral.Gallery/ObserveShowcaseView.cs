using System.ComponentModel;
using System.Runtime.CompilerServices;
using Giral;

internal sealed class ObserveItem(string title) : INotifyPropertyChanged
{
    private string title = title;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title
    {
        get => title;
        set
        {
            if (title == value) return;
            title = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        }
    }
}

internal sealed class ObserveShowcaseVm(string initialState, ObserveItem? selected = null) : INotifyPropertyChanged
{
    private string state = initialState;
    private string detail = "Init";
    private int count;
    private int unrelatedTick;
    private ObserveItem? selected = selected;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string State
    {
        get => state;
        set
        {
            if (state == value) return;
            state = value;
            OnPropertyChanged();
        }
    }

    public string Detail
    {
        get => detail;
        set
        {
            if (detail == value) return;
            detail = value;
            OnPropertyChanged();
        }
    }

    public int Count
    {
        get => count;
        set
        {
            if (count == value) return;
            count = value;
            OnPropertyChanged();
        }
    }

    public int UnrelatedTick
    {
        get => unrelatedTick;
        set
        {
            if (unrelatedTick == value) return;
            unrelatedTick = value;
            OnPropertyChanged();
        }
    }

    public ObserveItem? Selected
    {
        get => selected;
        set
        {
            if (ReferenceEquals(selected, value)) return;
            selected = value;
            OnPropertyChanged();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal sealed class ObserveStatusService : INotifyPropertyChanged
{
    private string status = "Idle";
    private int liveCounter;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Status
    {
        get => status;
        set
        {
            if (status == value) return;
            status = value;
            OnPropertyChanged();
        }
    }

    public int LiveCounter
    {
        get => liveCounter;
        set
        {
            if (liveCounter == value) return;
            liveCounter = value;
            OnPropertyChanged();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

[View]
internal sealed partial class ObserveShowcaseView(ObserveShowcaseVm viewModel, ObserveStatusService statusService)
    : View<Gtk.Box, ObserveShowcaseVm>(viewModel)
{
    internal readonly List<string> StateEvents = [];
    internal readonly List<string?> NestedEvents = [];
    internal readonly List<string> ServiceEvents = [];
    internal readonly List<int> ActivationCounterEvents = [];
    internal readonly List<string> ChangesOnlyEvents = [];
    internal readonly List<string> SecondaryBindingsObserveEvents = [];
    internal readonly List<bool> ToggleActionEvents = [];
    internal bool CallbackVerifiedUiThread = true;
    internal int MultiBlockCombineCalls;
    internal int MultiThreeCombineCalls;

    internal Gtk.Label StateControl => StateLabel;
    internal Gtk.Label NestedControl => NestedLabel;
    internal Gtk.Label ServiceControl => ServiceLabel;
    internal Gtk.Label MultiBlockControl => MultiBlockLabel;
    internal Gtk.Label MultiThreeControl => MultiThreeLabel;
    internal Gtk.Label MultiExplicitControl => MultiExplicitLabel;

    internal void PostToViewAsync(Action action) => ViewAsync.Post(action);
    internal void PostToBindingAsync(Action action) => Async.Post(action);

    protected override void BindActions()
    {
        // GIRAL-012 regression: non-intercepted AddToggle(string, bool, Action<bool>, ...) with Blueprint-generated
        // widget references inside both expression and block lambdas (and named arguments initialState:/metadata:).
        Actions.AddToggle("toggle-inline", false, active => ServiceLabel.SetSensitive(active));
        Actions.AddToggle("toggle-expr", false, active =>
        {
            ToggleActionEvents.Add(active);
            StateLabel.SetVisible(active);
        });
        Actions.AddToggle(
            "toggle-named",
            initialState: false,
            active =>
            {
                ToggleActionEvents.Add(active);
                NestedLabel.SetVisible(active);
            },
            metadata: new CommandMetadata { Title = "Toggle Named", Category = "Observe" });
    }

    protected override void OnInitialized()
    {
        // DI-provided observable service observed for the entire view lifetime
        ViewBindings.Observe(statusService, s => s.Status, status =>
        {
            Context.Dispatcher.VerifyAccess();
            ServiceEvents.Add(status);
            ServiceLabel.SetLabel(status);
        });

        // Changes-only observation (invokeImmediately: false)
        ViewBindings.For(statusService).Observe(s => s.Status, status =>
        {
            ChangesOnlyEvents.Add(status);
        }, invokeImmediately: false);
    }

    protected override void OnViewModelBound()
    {
        // Concise ViewModel observation (binding lifetime; cleanly replaced on ReplaceViewModelAsync)
        Observe(vm => vm.State, state =>
        {
            Context.Dispatcher.VerifyAccess();
            StateEvents.Add(state);
            StateLabel.SetLabel(state);
        });

        // Nested property path via Bindings.Observe(...)
        Bindings.Observe(vm => vm.Selected!.Title, title =>
        {
            Context.Dispatcher.VerifyAccess();
            NestedEvents.Add(title);
            NestedLabel.SetLabel(title ?? "<none>");
        });

        // GIRAL-012 regression: explicit secondary source on View<TRoot, TViewModel>.Bindings with a
        // Blueprint-generated widget reference inside the callback lambda (3 args -> 4-param explicit-source overload).
        Bindings.Observe(statusService, static s => s.Status, status =>
        {
            SecondaryBindingsObserveEvents.Add(status);
            ServiceLabel.SetTooltipText(status);
        });

        // GIRAL-013 regressions: multi-source .From(...) chained onto Blueprint-generated widgets
        // (block-bodied 2-source combine, 3-source implicit combine, explicit-source multi-value combine,
        // and targeted property subscriptions rather than observeWholeRoot: true).
        Bind(MultiBlockLabel, l => l.Label_)
            .From(vm => vm.State, vm => vm.Detail, (s, d) =>
            {
                MultiBlockCombineCalls++;
                var combined = $"{s}|{d}";
                return combined;
            });

        Bind(MultiThreeLabel, l => l.Label_)
            .From(vm => vm.State, vm => vm.Detail, vm => vm.Count, (s, d, c) =>
            {
                MultiThreeCombineCalls++;
                return $"{s}:{d}#{c}";
            });

        ViewBindings.Bind(MultiExplicitLabel, l => l.Label_)
            .From(statusService, s => s.Status, s => s.LiveCounter, static (status, counter) => $"{status}/{counter}");
    }

    protected override void OnActivated()
    {
        // Activation-scoped observation: disconnected on OnDeactivated(), reconnected without duplicates on re-activation
        ActivationBindings.Observe(statusService, s => s.LiveCounter, count =>
        {
            Context.Dispatcher.VerifyAccess();
            ActivationCounterEvents.Add(count);
        });
    }
}
