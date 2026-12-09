using System.Diagnostics.CodeAnalysis;

namespace Giral.Adwaita;

/// <summary>A typed response that can be selected from an Adwaita alert dialog.</summary>
public sealed record DialogResponse<TResult>(
    string Id,
    string Label,
    TResult Value,
    Adw.ResponseAppearance Appearance = Adw.ResponseAppearance.Default);

/// <summary>The result of presenting an Adwaita alert dialog.</summary>
public readonly record struct DialogResult<TResult>(bool HasResponse, TResult? Value);

/// <summary>Presents typed alert dialogs parented to a widget and owned by a view lifetime.</summary>
public sealed class AdwaitaDialogs
{
    private const string CloseResponse = "__giral_dialog_closed__";

    private readonly Gtk.Widget parent;
    private readonly ViewContext context;

    public AdwaitaDialogs(Gtk.Widget parent, ViewContext context)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        this.context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public ManagedDialogHandle<TDialog> Present<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog>(
        Action<TDialog>? configure = null)
        where TDialog : class, IManagedView =>
        parent.PresentDialog(context, configure);

    public ManagedDialogHandle<TDialog> Present<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog, TParameter>(
        TParameter parameter,
        Action<TDialog>? configure = null)
        where TDialog : class, IManagedView =>
        parent.PresentDialog(context, parameter, configure);

    public Task ShowAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog>(
        Action<TDialog>? configure = null,
        CancellationToken token = default)
        where TDialog : class, IManagedView =>
        parent.ShowDialogAsync(context, configure, token);

    public Task<DialogResult<TResult>> ShowAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog, TResult>(
        Action<TDialog>? configure = null,
        CancellationToken token = default)
        where TDialog : class, IManagedView =>
        parent.ShowDialogAsync<TDialog, TResult>(context, configure, token);

    public Task<DialogResult<TResult>> ShowAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog, TParameter, TResult>(
        TParameter parameter,
        Action<TDialog>? configure = null,
        CancellationToken token = default)
        where TDialog : class, IManagedView =>
        parent.ShowDialogAsync<TDialog, TParameter, TResult>(context, parameter, configure, token);

    public Task<DialogResult<TResult>> ShowAsync<TResult>(
        string heading,
        string? body,
        IReadOnlyList<DialogResponse<TResult>> responses,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(responses);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);
        if (token.IsCancellationRequested)
            return Task.FromCanceled<DialogResult<TResult>>(token);

        var responseById = new Dictionary<string, DialogResponse<TResult>>(responses.Count, StringComparer.Ordinal);
        foreach (var response in responses)
        {
            ArgumentNullException.ThrowIfNull(response);
            if (string.IsNullOrEmpty(response.Id))
                throw new ArgumentException("A dialog response must have a non-empty ID.", nameof(responses));
            if (string.IsNullOrEmpty(response.Label))
                throw new ArgumentException("A dialog response must have a non-empty label.", nameof(responses));
            if (response.Id == CloseResponse || !responseById.TryAdd(response.Id, response))
                throw new ArgumentException($"The response ID '{response.Id}' is reserved or duplicated.", nameof(responses));
        }

        var ui = SynchronizationContext.Current
            ?? throw new InvalidOperationException("Presenting a dialog requires the GTK synchronization context.");
        var operation = PresentAsync();
        // The caller owns the outcome; the parent lifetime waits for native cleanup.
        context.Lifetime.Run(_ => operation.ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
        return operation;

        async Task<DialogResult<TResult>> PresentAsync()
        {
            using var dialog = Adw.AlertDialog.New(heading, body);
            foreach (var response in responseById.Values)
            {
                dialog.AddResponse(response.Id, response.Label);
                dialog.SetResponseAppearance(response.Id, response.Appearance);
            }
            dialog.SetCloseResponse(CloseResponse);

            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var relay = new ResponseRelay { Completion = completion };
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, context.Lifetime.CancellationToken);
            using var registration = cancellation.Token.Register(() => ui.Post(_ =>
            {
                if (relay.Completion is not null && !completion.Task.IsCompleted)
                    dialog.ForceClose();
            }, null));

            dialog.OnResponse += relay.Response;
            try
            {
                cancellation.Token.ThrowIfCancellationRequested();
                dialog.Present(parent);
                var id = await completion.Task;
                cancellation.Token.ThrowIfCancellationRequested();
                return responseById.TryGetValue(id, out var response) ? new(true, response.Value) : default;
            }
            finally
            {
                relay.Completion = null;
                dialog.OnResponse -= relay.Response;
            }
        }
    }

    private sealed class ResponseRelay
    {
        internal TaskCompletionSource<string>? Completion;
        internal void Response(Adw.AlertDialog sender, Adw.AlertDialog.ResponseSignalArgs args)
        {
            try { Completion?.TrySetResult(args.Response); }
            catch (Exception ex) { ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Desktop, "DialogResponse"); }
        }
    }
}

public static partial class AdwaitaDialogExtensions
{
    public static AdwaitaDialogs CreateDialogs(this Gtk.Widget parent, ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(context);
        return new AdwaitaDialogs(parent, context);
    }
}
