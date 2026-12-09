using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral.Adwaita;

/// <summary>A handle injected into a managed <see cref="Adw.Dialog"/> view to request or force closing and observe dismissal.</summary>
public class DialogTicket
{
    private readonly object gate = new();
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<bool>? requestClose;
    private Action? forceClose;
    private bool isClosed;

    internal DialogTicket()
    {
    }

    public bool IsClosed
    {
        get
        {
            lock (gate) return isClosed;
        }
    }

    /// <summary>Completes once the native <see cref="Adw.Dialog"/> has actually closed (<c>closed</c> signal).</summary>
    public Task Closed => closed.Task;

    internal void BindNative(Func<bool> requestClose, Action forceClose)
    {
        lock (gate)
        {
            this.requestClose = requestClose;
            this.forceClose = forceClose;
        }
    }

    /// <summary>
    /// Requests closing the dialog through native <see cref="Adw.Dialog.Close"/>.
    /// Returns <see langword="false"/> if the dialog is already closed or native <see cref="Adw.Dialog.CanClose"/> vetoes the close.
    /// </summary>
    public bool Close()
    {
        Func<bool>? callback;
        lock (gate)
        {
            if (isClosed)
                return false;
            callback = requestClose;
        }
        return callback?.Invoke() ?? false;
    }

    /// <summary>Unconditionally closes the dialog through native <see cref="Adw.Dialog.ForceClose"/>, bypassing <see cref="Adw.Dialog.CanClose"/>.</summary>
    public void ForceClose()
    {
        Action? callback;
        lock (gate)
        {
            if (isClosed)
                return;
            callback = forceClose;
        }
        callback?.Invoke();
    }

    internal virtual void MarkClosed()
    {
        lock (gate)
        {
            if (isClosed)
                return;
            isClosed = true;
            requestClose = null;
            forceClose = null;
        }
        closed.TrySetResult();
    }
}

/// <summary>A typed handle injected into a managed <see cref="Adw.Dialog"/> view to complete and return a typed dialog result.</summary>
public sealed class DialogTicket<TResult> : DialogTicket
{
    private readonly object resultGate = new();
    private readonly TaskCompletionSource<DialogResult<TResult>> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool hasPendingResult;
    private TResult? pendingValue;

    internal DialogTicket()
    {
    }

    /// <summary>Completes with the committed <see cref="DialogResult{TResult}"/> once the native dialog has closed.</summary>
    public Task<DialogResult<TResult>> Result => result.Task;

    /// <summary>
    /// Stages <paramref name="value"/> and requests closing the dialog via native <see cref="Adw.Dialog.Close"/>.
    /// If native close is vetoed (for example <see cref="Adw.Dialog.CanClose"/> is <see langword="false"/>),
    /// the staged result is cleared and <see langword="false"/> is returned.
    /// </summary>
    public bool Complete(TResult value)
    {
        if (IsClosed)
            return false;

        lock (resultGate)
        {
            hasPendingResult = true;
            pendingValue = value;
        }

        if (Close())
            return true;

        if (!IsClosed)
        {
            lock (resultGate)
            {
                hasPendingResult = false;
                pendingValue = default;
            }
        }
        return false;
    }

    /// <summary>Stages <paramref name="value"/> and unconditionally closes the dialog via native <see cref="Adw.Dialog.ForceClose"/>.</summary>
    public void ForceComplete(TResult value)
    {
        if (IsClosed)
            return;

        lock (resultGate)
        {
            hasPendingResult = true;
            pendingValue = value;
        }
        ForceClose();
    }

    internal override void MarkClosed()
    {
        DialogResult<TResult> committed;
        lock (resultGate)
        {
            committed = hasPendingResult
                ? new DialogResult<TResult>(true, pendingValue)
                : default;
            hasPendingResult = false;
            pendingValue = default;
        }

        base.MarkClosed();
        result.TrySetResult(committed);
    }
}

/// <summary>Represents a presented managed <see cref="Adw.Dialog"/> view instance.</summary>
public sealed class ManagedDialogHandle<TDialog>
    where TDialog : class, IManagedView
{
    internal ManagedDialogHandle(TDialog view, Adw.Dialog dialog, DialogTicket ticket)
    {
        View = view;
        Dialog = dialog;
        Ticket = ticket;
    }

    public TDialog View { get; }
    public Adw.Dialog Dialog { get; }
    public DialogTicket Ticket { get; }
    public bool IsClosed => Ticket.IsClosed;
    public Task Closed => Ticket.Closed;
    public bool Close() => Ticket.Close();
    public void ForceClose() => Ticket.ForceClose();
}

/// <summary>Represents a presented managed <see cref="Adw.Dialog"/> view instance that produces a typed result.</summary>
public sealed class ManagedDialogHandle<TDialog, TResult>
    where TDialog : class, IManagedView
{
    internal ManagedDialogHandle(TDialog view, Adw.Dialog dialog, DialogTicket<TResult> ticket)
    {
        View = view;
        Dialog = dialog;
        Ticket = ticket;
    }

    public TDialog View { get; }
    public Adw.Dialog Dialog { get; }
    public DialogTicket<TResult> Ticket { get; }
    public bool IsClosed => Ticket.IsClosed;
    public Task Closed => Ticket.Closed;
    public Task<DialogResult<TResult>> Result => Ticket.Result;
    public bool Close() => Ticket.Close();
    public void ForceClose() => Ticket.ForceClose();
}

internal static class ManagedDialogHost
{
    internal static ManagedDialogHandle<TDialog> Present<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog>(
        Gtk.Widget parent,
        ViewContext parentContext,
        object? parameter,
        Type? parameterType,
        Action<TDialog>? configure)
        where TDialog : class, IManagedView
    {
        var ticket = new DialogTicket();
        var (view, dialog) = PresentCore(parent, parentContext, ticket, resultTicketType: null, parameter, parameterType, configure);
        return new ManagedDialogHandle<TDialog>(view, dialog, ticket);
    }

    internal static ManagedDialogHandle<TDialog, TResult> PresentWithResult<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog, TResult>(
        Gtk.Widget parent,
        ViewContext parentContext,
        object? parameter,
        Type? parameterType,
        Action<TDialog>? configure)
        where TDialog : class, IManagedView
    {
        var ticket = new DialogTicket<TResult>();
        var (view, dialog) = PresentCore(parent, parentContext, ticket, typeof(DialogTicket<TResult>), parameter, parameterType, configure);
        return new ManagedDialogHandle<TDialog, TResult>(view, dialog, ticket);
    }

    internal static async Task ShowAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog>(
        Gtk.Widget parent,
        ViewContext parentContext,
        object? parameter,
        Type? parameterType,
        Action<TDialog>? configure,
        CancellationToken cancellationToken)
        where TDialog : class, IManagedView
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(parentContext);
        parentContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!parentContext.Lifetime.IsActive, parentContext.Lifetime);
        cancellationToken.ThrowIfCancellationRequested();

        var handle = Present(parent, parentContext, parameter, parameterType, configure);
        using var reg = RegisterCancellation(handle.Ticket, parentContext.Dispatcher, cancellationToken);
        await handle.Closed.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal static async Task<DialogResult<TResult>> ShowWithResultAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog, TResult>(
        Gtk.Widget parent,
        ViewContext parentContext,
        object? parameter,
        Type? parameterType,
        Action<TDialog>? configure,
        CancellationToken cancellationToken)
        where TDialog : class, IManagedView
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(parentContext);
        parentContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!parentContext.Lifetime.IsActive, parentContext.Lifetime);
        cancellationToken.ThrowIfCancellationRequested();

        var handle = PresentWithResult<TDialog, TResult>(parent, parentContext, parameter, parameterType, configure);
        using var reg = RegisterCancellation(handle.Ticket, parentContext.Dispatcher, cancellationToken);
        var result = await handle.Result.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static CancellationTokenRegistration RegisterCancellation(
        DialogTicket ticket,
        IUiDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
            return default;
        return cancellationToken.Register(() =>
        {
            if (ticket.IsClosed)
                return;
            if (dispatcher.CheckAccess())
            {
                ticket.ForceClose();
            }
            else
            {
                try { dispatcher.Post(ticket.ForceClose); }
                catch (InvalidOperationException) { }
            }
        });
    }

    private static (TDialog View, Adw.Dialog Dialog) PresentCore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog>(
        Gtk.Widget parent,
        ViewContext parentContext,
        DialogTicket ticket,
        Type? resultTicketType,
        object? parameter,
        Type? parameterType,
        Action<TDialog>? configure)
        where TDialog : class, IManagedView
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(parentContext);
        parentContext.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!parentContext.Lifetime.IsActive, parentContext.Lifetime);

        var scope = parentContext.Services.CreateAsyncScope();
        var dialogLifetime = parentContext.Lifetime.CreateChild();
        TDialog? view = null;
        Adw.Dialog? dialog = null;
        ClosedRelay? relay = null;
        IDisposable? retireReg = null;
        var presented = false;
        var closed = false;

        try
        {
            // Dispose the DI scope only after the view and all dialog-owned operations have completely drained.
            dialogLifetime.OnReleaseAsync(() => scope.DisposeAsync());

            var baseContext = new ViewContext(parentContext, scope.ServiceProvider, dialogLifetime)
                .With(ticket);
            if (resultTicketType is not null)
                baseContext = baseContext.WithTypedOverlay(resultTicketType, ticket);
            if (parameterType is not null && parameter is not null)
                baseContext = baseContext.WithTypedOverlay(parameterType, parameter);

            var effectiveContext = FeatureScopeRegistry.PrepareViewContext(baseContext, typeof(TDialog));
            view = ActivatorUtilities.CreateInstance<TDialog>(effectiveContext.Services);
            configure?.Invoke(view);
            view.AttachContext(effectiveContext);

            var root = view.CreateRoot()
                ?? throw new InvalidOperationException($"Dialog view '{typeof(TDialog).FullName}' returned a null root widget.");
            dialog = root as Adw.Dialog
                ?? throw new InvalidOperationException($"Dialog view '{typeof(TDialog).FullName}' must have a root of type Adw.Dialog or a subclass, but created '{root.GetType().FullName}'.");

            var trackedDialog = dialog;
            var trackedView = view;
            ticket.BindNative(
                () =>
                {
                    parentContext.Dispatcher.VerifyAccess();
                    return !closed && trackedDialog.Close();
                },
                () =>
                {
                    parentContext.Dispatcher.VerifyAccess();
                    if (!closed)
                        trackedDialog.ForceClose();
                });

            relay = new ClosedRelay(() =>
            {
                if (closed)
                    return;
                closed = true;
                if (relay is not null)
                {
                    trackedDialog.OnClosed -= relay.HandleClosed;
                    relay.Clear();
                }
                ticket.MarkClosed();
                try { trackedView.Deactivate(); }
                catch (Exception ex) { dialogLifetime.Report(ex, ErrorSubsystem.View, "Deactivate", ErrorPhase.Teardown); }
                dialogLifetime.Retire();
            }, dialogLifetime);

            trackedDialog.OnClosed += relay.HandleClosed;
            retireReg = dialogLifetime.OnRetire(() =>
            {
                if (closed)
                    return;
                closed = true;
                if (relay is not null)
                {
                    trackedDialog.OnClosed -= relay.HandleClosed;
                    relay.Clear();
                }
                ticket.MarkClosed();
                try { trackedView.Deactivate(); }
                catch (Exception ex) { dialogLifetime.Report(ex, ErrorSubsystem.View, "Deactivate", ErrorPhase.Teardown); }
                try { trackedDialog.ForceClose(); }
                catch (Exception ex) { dialogLifetime.Report(ex, ErrorSubsystem.Desktop, "ForceCloseDialog", ErrorPhase.Teardown); }
            });

            view.Activate();
            presented = true;
            trackedDialog.Present(parent);
            return (view, trackedDialog);
        }
        catch
        {
            closed = true;
            retireReg?.Dispose();
            if (dialog is not null && relay is not null)
            {
                try { dialog.OnClosed -= relay.HandleClosed; }
                catch { }
                relay.Clear();
            }
            ticket.MarkClosed();
            if (view is not null)
            {
                try { view.Deactivate(); }
                catch (Exception ex) { dialogLifetime.Report(ex, ErrorSubsystem.View, "Deactivate", ErrorPhase.Teardown); }
            }
            if (presented && dialog is not null)
            {
                try { dialog.ForceClose(); }
                catch (Exception ex) { dialogLifetime.Report(ex, ErrorSubsystem.Desktop, "ForceCloseDialog", ErrorPhase.Teardown); }
            }
            dialogLifetime.Retire();
            throw;
        }
    }

    private sealed class ClosedRelay(Action onClosed, LifetimeScope lifetime)
    {
        private Action? onClosed = onClosed;
        private LifetimeScope? lifetime = lifetime;

        public void HandleClosed(Adw.Dialog sender, EventArgs args)
        {
            var callback = onClosed;
            var scope = lifetime;
            if (callback is null)
                return;
            try
            {
                callback();
            }
            catch (Exception ex)
            {
                if (scope is not null)
                    scope.Report(ex, ErrorSubsystem.Desktop, "DialogClosed", ErrorPhase.Teardown);
                else
                    ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Desktop, "DialogClosed", ErrorPhase.Teardown);
            }
        }

        public void Clear()
        {
            onClosed = null;
            lifetime = null;
        }
    }
}

public static partial class AdwaitaDialogExtensions
{
    /// <summary>Presents a DI-created managed <see cref="Adw.Dialog"/> (or subclass such as <see cref="Adw.PreferencesDialog"/>) parented to <paramref name="parent"/>.</summary>
    public static ManagedDialogHandle<TDialog> PresentDialog<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog>(
        this Gtk.Widget parent,
        ViewContext context,
        Action<TDialog>? configure = null)
        where TDialog : class, IManagedView =>
        ManagedDialogHost.Present(parent, context, parameter: null, parameterType: null, configure);

    /// <summary>Presents a parameterized DI-created managed <see cref="Adw.Dialog"/> view parented to <paramref name="parent"/>.</summary>
    public static ManagedDialogHandle<TDialog> PresentDialog<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog, TParameter>(
        this Gtk.Widget parent,
        ViewContext context,
        TParameter parameter,
        Action<TDialog>? configure = null)
        where TDialog : class, IManagedView =>
        ManagedDialogHost.Present(parent, context, parameter, typeof(TParameter), configure);

    /// <summary>Presents a managed <see cref="Adw.Dialog"/> view and awaits its dismissal.</summary>
    public static Task ShowDialogAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog>(
        this Gtk.Widget parent,
        ViewContext context,
        Action<TDialog>? configure = null,
        CancellationToken cancellationToken = default)
        where TDialog : class, IManagedView =>
        ManagedDialogHost.ShowAsync(parent, context, parameter: null, parameterType: null, configure, cancellationToken);

    /// <summary>Presents a managed <see cref="Adw.Dialog"/> view and awaits its typed <see cref="DialogResult{TResult}"/>.</summary>
    public static Task<DialogResult<TResult>> ShowDialogAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog, TResult>(
        this Gtk.Widget parent,
        ViewContext context,
        Action<TDialog>? configure = null,
        CancellationToken cancellationToken = default)
        where TDialog : class, IManagedView =>
        ManagedDialogHost.ShowWithResultAsync<TDialog, TResult>(parent, context, parameter: null, parameterType: null, configure, cancellationToken);

    /// <summary>Presents a parameterized managed <see cref="Adw.Dialog"/> view and awaits its typed <see cref="DialogResult{TResult}"/>.</summary>
    public static Task<DialogResult<TResult>> ShowDialogAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDialog, TParameter, TResult>(
        this Gtk.Widget parent,
        ViewContext context,
        TParameter parameter,
        Action<TDialog>? configure = null,
        CancellationToken cancellationToken = default)
        where TDialog : class, IManagedView =>
        ManagedDialogHost.ShowWithResultAsync<TDialog, TResult>(parent, context, parameter, typeof(TParameter), configure, cancellationToken);
}
