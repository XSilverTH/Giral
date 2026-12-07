namespace Giral;

internal static class DesktopAsync
{
    internal static Task<T> Run<T>(
        ViewContext context,
        CancellationToken cancellationToken,
        Action<Gio.Cancellable, Gio.Internal.AsyncReadyCallback> start,
        Func<Gio.AsyncResult, T> finish)
    {
        context.Dispatcher.VerifyAccess();
        var lifetime = context.Lifetime;
        if (!lifetime.IsActive)
            throw new ObjectDisposedException(nameof(LifetimeScope));
        cancellationToken.ThrowIfCancellationRequested();
        lifetime.CancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nativeCancellation = Gio.Cancellable.New();
        var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, lifetime.CancellationToken);
        var cancellationRegistration = linkedCancellation.Token.Register(nativeCancellation.Cancel);

        Gio.AsyncReadyCallback callback = (source, result, _) =>
        {
            T? value = default;
            Exception? error = null;
            try
            {
                // Finish must run even when cancellation has already been requested.
                value = finish(result);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                try { cancellationRegistration.Dispose(); } catch (Exception ex) { error ??= ex; }
                try { linkedCancellation.Dispose(); } catch (Exception ex) { error ??= ex; }
                try { nativeCancellation.Dispose(); } catch (Exception ex) { error ??= ex; }
            }

            try
            {
                if (cancellationToken.IsCancellationRequested)
                    completion.TrySetCanceled(cancellationToken);
                else if (lifetime.CancellationToken.IsCancellationRequested)
                    completion.TrySetCanceled(lifetime.CancellationToken);
                else if (error is not null)
                    completion.TrySetException(error);
                else
                    completion.TrySetResult(value!);
            }
            catch (Exception callbackError)
            {
                lifetime.Report(callbackError, ErrorSubsystem.Desktop, "AsyncReadyCallback");
            }
        };

        try
        {
            var handler = new Gio.Internal.AsyncReadyCallbackAsyncHandler(callback);
            start(nativeCancellation, handler.NativeCallback);
        }
        catch
        {
            cancellationRegistration.Dispose();
            linkedCancellation.Dispose();
            nativeCancellation.Dispose();
            throw;
        }

        lifetime.Run(_ => completion.Task.ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
        return completion.Task;
    }

    internal static bool IsIoCancellation(GLib.Internal.ErrorHandle error) =>
        error.GetDomain() == Gio.Internal.Functions.IoErrorQuark() &&
        error.GetCode() == (int)Gio.IOErrorEnum.Cancelled;
}
