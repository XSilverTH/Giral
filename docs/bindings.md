# Bind widgets to managed state

Use `Bind` when a widget property should follow a value. Use `Observe` when a change needs to run code, such as updating several controls together. Both follow the lifetime you attach them to. Neither requires CommunityToolkit.Mvvm.

## Display a model property

Create `DownloadView.blp`. The label needs an ID so the generator can resolve the binding target:

```blp
using Gtk 4.0;

Gtk.Box download_view {
  Gtk.Label status_label {}
}
```

Register `DownloadState` before building the app with `builder.Services.AddScoped<DownloadState>()` and `using Microsoft.Extensions.DependencyInjection;`. Put the model and controller in `DownloadView.cs`:

```csharp
using System.ComponentModel;
using Giral;

internal sealed class DownloadState : INotifyPropertyChanged
{
    private string status = "Waiting";
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Status
    {
        get => status;
        set
        {
            if (status == value) return;
            status = value;
            PropertyChanged?.Invoke(this, new(nameof(Status)));
        }
    }
}

[View]
internal sealed partial class DownloadView(DownloadState state)
    : View<Gtk.Box, DownloadState>(state)
{
    protected override void OnViewModelBound()
    {
        Bind(StatusLabel, label => label.Label_).From(vm => vm.Status);
    }
}
```

The first selector identifies the **target** on the widget. `Label_` is Gir.Core's C# property name. The second reads the **source** on the current model. The label initially says `Waiting`. Assigning `state.Status = "Complete"` raises `PropertyChanged` and updates the label. Changing the backing field alone doesn't send a notification.

Keep selectors inline. The generator inspects the expression at the call site to find the property and its dependencies. Passing a saved delegate instead can bypass interception and cause `NotSupportedException`. For a source you only know at runtime, use an [explicit endpoint](#connect-an-external-source).

## Edit and validate a value

The following fragments use the [gallery preferences view](../samples/Giral.Gallery/BindingShowcase.cs). Put model-dependent bindings in `OnViewModelBound()` so they disconnect when the model changes.

```csharp
Bind(DisplayNameRow, r => r.Text_)
    .From(vm => vm.Account.DisplayName)
    .TwoWay()
    .Validate(name => !string.IsNullOrWhiteSpace(name), "Display name is required")
    .ValidationStyle()
    .ValidationTo(ValidationLabel, l => l.Label_, error => error ?? "Preferences valid");
```

`TwoWay()` lets an edit write back to a writable property. `Account` must notify when the account object changes. The account itself must notify when its `DisplayName` changes. If edits to the original account work but switching accounts doesn't, check the outer notification first.

When the types differ, supply both conversions. Here the widget works in doubles but the model stores an integer percentage:

```csharp
Bind(OpacityRow, r => r.Value)
    .From(vm => vm.Appearance.OpacityPercent)
    .TwoWay()
    .Convert(static pct => (double)pct, static val => (int)Math.Round(val));
```

For an Apply button, keep a `BindingHandle? apiKeyBinding` field and assign it in `OnViewModelBound()`:

```csharp
apiKeyBinding = Bind(ApiKeyRow, r => r.Text_)
    .From(vm => vm.Account.ApiKey)
    .TwoWay()
    .OnExplicitUpdate()
    .Connect();
```

In the button handler, call `apiKeyBinding?.UpdateSource()`. The field should refer to the current model's binding, not one saved before a rebind. Use `.OneTime()` for a value that should only be read at setup, or `.FromConstant(value)` when there is no observable source.

### Validate asynchronously

Use the synchronous check for cheap input errors and a cancellable validator for slower work. Return an error message or `null` for success. Here the delay stands in for an asynchronous check:

```csharp
Bind(WorkspacePathRow, r => r.Text_)
    .From(vm => vm.Account.WorkspacePath)
    .TwoWay()
    .Validate(path => !string.IsNullOrWhiteSpace(path), "Path is required")
    .ValidateAsync(ValidatePathAsync, TimeSpan.FromMilliseconds(120))
    .ValidatingTo(PathCheckSpinner, s => s.Spinning)
    .ValidationStyle()
    .ValidationTo(PathValidationLabel, l => l.Label_, error => error ?? "Path verified");

static async ValueTask<string?> ValidatePathAsync(string path, CancellationToken token)
{
    await Task.Delay(40, token);
    return path.StartsWith('/') ? null : "Enter an absolute path";
}
```

## Load a value asynchronously

A search result depends on the latest text, not on which request finishes last. This [gallery search](../samples/Giral.Gallery/AsyncShowcaseView.cs) uses a widget as the source and shows pending and failure states separately:

```csharp
Bind(SuggestionsLabel, l => l.Label_)
    .FromAsync(SearchEntry, e => e.Text_, SuggestVideosAsync)
    .Debounce(TimeSpan.FromMilliseconds(180))
    .LoadingTo(SearchSpinner, s => s.Spinning)
    .ErrorTo(SearchErrorLabel, l => l.Label_)
    .ErrorVisible(SearchErrorLabel)
    .ErrorStyle(SearchEntry)
    .Fallback("Search unavailable");
```

Pass the supplied cancellation token through to your I/O calls. Debouncing postpones a request while typing continues. `Fallback` supplies a display value on failure; `.PendingValue(value)` chooses what to display while waiting.

For native disposable results, decide who owns each result. Use `.Owned()` for a fresh result that the binding should dispose when superseded or retired. Use `.Shared()` for an image owned by a cache. Disposing a shared texture when one row scrolls away can break another row using it.

In the gallery, enter `error` in the search field to see the failure state.

## Run work for the lifetime of a view

Use `Async.Run` for work whose result you don't need to await at the call site. For example, a controller with a `StatusLabel` and an application-defined `SaveAsync` method can report completion like this:

```csharp
private void OnSave()
{
    Async.Run(async token =>
    {
        await SaveAsync(token);
        await Async.InvokeAsync(() => StatusLabel.SetLabel("Saved"), token);
    });
}
```

`Run` tracks the task and reports failures through the owning lifetime. `InvokeAsync` runs the update on the GTK dispatcher. For an operation with a result or observable state, use `Async.Operation` or `Async.LatestWins`. You can bind to `IsRunning` and `ErrorMessage` or supply an `onError` callback. Cancellation is a separate outcome, not an ordinary failure.

Choose the overlap policy according to what the user expects:

| Policy | When another request arrives | Example |
| --- | --- | --- |
| `LatestWins` | Supersede earlier work | Search suggestions |
| `Exclusive` | Reject the overlap | Submit once |
| `Sequential` | Queue in arrival order | Apply ordered edits |
| `Concurrent` | Let all run and publish as they finish | Independent downloads |

Use `ActivationAsync` for work that should stop when a page deactivates. Use the [item lifetime](collections.md) for work tied to a recycled item. Dispatching notifications doesn't make your model's mutable data thread-safe.

### Limit frequent updates

Debounce waits for a quiet interval. Throttle publishes the latest value at most once per interval, so a progress bar keeps moving even if notifications never stop:

```csharp
Bind(TelemetryBar, p => p.Fraction)
    .From(telemetry, t => t.Progress)
    .Throttle(TimeSpan.FromMilliseconds(50));
```

For scoped operations, debounce and throttle require `LatestWins`. For a resettable timer, create a delay once with `Async.CreateDelay(TimeSpan.FromMilliseconds(900), () => OsdRevealer.SetRevealChild(false))`. Call `Restart()` on the returned delay each time the user interacts. This postpones hiding the overlay without accumulating callbacks.

## React to changes

`Observe` delivers the current value immediately by default, then calls you on the GTK thread when it changes. The returned subscription can be disposed early. Otherwise the owning scope disconnects it.

```csharp
// Inside OnViewModelBound, for the current model:
Observe(vm => vm.State, state => StateLabel.SetLabel(state));

// Inside OnInitialized, for the whole view:
ViewBindings.Observe(statusService, s => s.Status,
    status => ServiceLabel.SetLabel(status), invokeImmediately: false);
```

The second subscription ignores the current value and only handles future changes. Use `ActivationBindings` for subscriptions that should exist only while active. Avoid registering a permanent `ViewBindings` subscription on every model replacement. See the [observation examples](../samples/Giral.Gallery/ObserveShowcaseView.cs) for nested paths and service notifications.

## Connect an external source

`BindingEndpoint<T>` describes how to read, optionally write and subscribe to a value. For a known notifying object you can construct one without an intercepted selector:

```csharp
var source = BindingEndpoint<string>.ForProperty(
    state, s => s.Status, propertyName: nameof(DownloadState.Status));
Bind(StatusLabel, l => l.Label_).From(source);
```

`ForProperty` requires `INotifyPropertyChanged`. `ForObjectProperty` can read a non-notifying class but can't observe changes without notifications. `ForNativeProperty` adapts a Gir.Core property. For another event system, supply a `Func<T>` reader, optional `Action<T>` writer and `Func<Action, IDisposable>` subscription to the endpoint constructor. The subscription registers the callback and returns the object that removes it. `Combine` builds a read-only value from multiple endpoints.

Outside a view, `Binding.Connect(lifetime, dispatcher, source, target, options)` makes ownership and dispatch explicit. Dispose its `BindingHandle` to disconnect before the lifetime ends. For direct native Blueprint `bind` expressions, use [model projection](views.md#expose-a-model-to-blueprint) instead.

[Back to Giral](../README.md)
