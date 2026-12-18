using System.Runtime.InteropServices;
using Step = Giral.Controls.AnimatedImageNative.Step;

namespace Giral.Controls;

/// <summary>Displays and loops a local GIF or WebP in a GTK picture.</summary>
/// <remarks>Create, load, and dispose the controller on the GTK thread. Use one controller per picture.</remarks>
public sealed class AnimatedImage : IDisposable
{
    private readonly Gtk.Picture picture;
    private readonly Thread uiThread = Thread.CurrentThread;
    private Gtk.Settings? settings;
    private Playback? current;
    private nint displayedTexture;
    private bool disposed;

    public AnimatedImage(Gtk.Picture picture)
    {
        this.picture = picture ?? throw new ArgumentNullException(nameof(picture));
        picture.OnMap += OnMap;
        picture.OnUnmap += OnUnmap;
        if (picture.GetMapped())
            OnMap(picture, EventArgs.Empty);
    }

    /// <summary>Reports a decode error after the first frame has been displayed. Playback stops on the last good frame.</summary>
    public event EventHandler<Exception>? PlaybackFailed;

    /// <summary>Replaces the current animation and completes when its first frame is displayed.</summary>
    /// <remarks>The token cancels the load, not subsequent playback. Pass a filesystem path, not a URI.</remarks>
    public Task LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        var previous = current;
        var playback = new Playback(this, cancellationToken);
        current = playback;
        previous?.Cancel();
        ClearTexture();
        if (ReferenceEquals(current, playback))
            playback.Start(fullPath);
        return playback.Loaded;
    }

    /// <summary>Cancels loading, stops playback, and removes the controller's frame from the picture.</summary>
    public void Dispose()
    {
        VerifyAccess();
        if (disposed)
            return;
        disposed = true;
        var previous = current;
        current = null;
        previous?.Cancel();
        picture.OnMap -= OnMap;
        picture.OnUnmap -= OnUnmap;
        DisconnectSettings();
        ClearTexture();
        PlaybackFailed = null;
    }

    private void VerifyAccess()
    {
        if (Thread.CurrentThread != uiThread)
            throw new InvalidOperationException("AnimatedImage must be used on the GTK thread.");
    }

    private bool CanAnimate => settings?.GtkEnableAnimations == true;
    private nint PictureHandle => picture.Handle.DangerousGetHandle();

    private void OnMap(Gtk.Widget sender, EventArgs args)
    {
        settings = picture.GetSettings();
        GObject.Object.NotifySignal.Connect(settings, OnAnimationSettingChanged, detail: "gtk-enable-animations");
        current?.UpdatePlayback();
    }

    private void OnUnmap(Gtk.Widget sender, EventArgs args)
    {
        DisconnectSettings();
        current?.UpdatePlayback();
    }

    private void DisconnectSettings()
    {
        if (settings is null)
            return;
        GObject.Object.NotifySignal.Disconnect(settings, OnAnimationSettingChanged);
        settings = null;
    }

    private void OnAnimationSettingChanged(GObject.Object sender, GObject.Object.NotifySignalArgs args) =>
        current?.UpdatePlayback();

    private void Present(nint texture)
    {
        var previous = displayedTexture;
        displayedTexture = texture;
        AnimatedImageNative.SetPaintable(PictureHandle, texture);
        AnimatedImageNative.Unref(previous);
    }

    private void ClearTexture()
    {
        var previous = displayedTexture;
        displayedTexture = 0;
        if (previous == 0)
            return;
        if (AnimatedImageNative.GetPaintable(PictureHandle) == previous)
            AnimatedImageNative.SetPaintable(PictureHandle, 0);
        AnimatedImageNative.Unref(previous);
    }

    private void ReportPlaybackFailure(Exception error)
    {
        try { PlaybackFailed?.Invoke(this, error); }
        catch (Exception handlerError)
        {
            ErrorReporter.ReportUnhandled(handlerError, ErrorSubsystem.Interop, nameof(PlaybackFailed));
        }
    }

    private sealed class Playback(AnimatedImage owner, CancellationToken loadToken)
    {
        private readonly TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Gio.Cancellable cancellation = Gio.Cancellable.New();
        private CancellationTokenRegistration loadCancellation;
        private nint image;
        private nint pendingTexture;
        private uint delayMs;
        private uint timer;
        private Step step;
        private bool decoding;

        internal Task Loaded => loaded.Task;
        private bool IsCurrent => ReferenceEquals(owner.current, this);

        internal void Start(string path)
        {
            var file = AnimatedImageNative.FileForPath(path);
            try
            {
                loadCancellation = loadToken.UnsafeRegister(static state => ((Gio.Cancellable)state!).Cancel(), cancellation);
                loadToken.ThrowIfCancellationRequested();
                Begin(Step.FileInfo, file);
            }
            catch (Exception error) { Fail(error); }
            finally { AnimatedImageNative.Unref(file); }
        }

        internal void UpdatePlayback()
        {
            if (!owner.CanAnimate)
            {
                StopTimer();
                return;
            }

            if (pendingTexture != 0)
            {
                var texture = pendingTexture;
                pendingTexture = 0;
                owner.Present(texture);
            }

            if (IsCurrent && owner.CanAnimate && loaded.Task.IsCompletedSuccessfully && image != 0 && !decoding && timer == 0)
                timer = GLib.Functions.TimeoutAdd(GLib.Constants.PRIORITY_DEFAULT, delayMs, Advance);
        }

        private bool Advance()
        {
            timer = 0;
            try { Begin(Step.Frame, image); }
            catch (Exception error) { Fail(error); }
            return false;
        }

        private unsafe void Begin(Step next, nint source)
        {
            var handle = GCHandle.Alloc(this);
            var data = GCHandle.ToIntPtr(handle);
            var token = cancellation.Handle.DangerousGetHandle();
            step = next;
            decoding = true;
            try
            {
                switch (next)
                {
                    case Step.FileInfo: AnimatedImageNative.QueryFile(source, token, &Ready, data); break;
                    case Step.OpenImage: AnimatedImageNative.OpenImage(source, token, &Ready, data); break;
                    case Step.Frame: AnimatedImageNative.NextFrame(source, token, &Ready, data); break;
                }
            }
            catch
            {
                decoding = false;
                handle.Free();
                throw;
            }
        }

        [UnmanagedCallersOnly]
        private static void Ready(nint source, nint result, nint data)
        {
            var handle = GCHandle.FromIntPtr(data);
            var playback = (Playback)handle.Target!;
            handle.Free();
            playback.Finish(source, result);
        }

        private void Finish(nint source, nint result)
        {
            decoding = false;
            nint value = 0;
            try
            {
                // GLib finish functions must be called even when the request has been cancelled.
                value = AnimatedImageNative.Finish(step, source, result);
                if (!IsCurrent)
                    return;
                if (!loaded.Task.IsCompleted)
                    loadToken.ThrowIfCancellationRequested();

                switch (step)
                {
                    case Step.FileInfo:
                        AnimatedImageNative.CheckFile(value);
                        var loader = AnimatedImageNative.CreateLoader(source);
                        try { Begin(Step.OpenImage, loader); }
                        finally { AnimatedImageNative.Unref(loader); }
                        break;
                    case Step.OpenImage:
                        AnimatedImageNative.CheckImage(value);
                        image = value;
                        value = 0;
                        Begin(Step.Frame, image);
                        break;
                    case Step.Frame:
                        ShowFrame(value);
                        break;
                }
            }
            catch (Exception error) { Fail(error); }
            finally { AnimatedImageNative.Unref(value); }
        }

        private void ShowFrame(nint frame)
        {
            var first = !loaded.Task.IsCompleted;
            delayMs = AnimatedImageNative.GetDelay(frame);
            if (delayMs == 0)
                ReleaseImage();
            var texture = AnimatedImageNative.CreateTexture(frame);
            if (!first && !owner.CanAnimate)
            {
                pendingTexture = texture;
                return;
            }

            owner.Present(texture);
            if (!IsCurrent)
                return;
            if (first)
            {
                loadCancellation.Dispose();
                loaded.TrySetResult();
            }
            UpdatePlayback();
        }

        private void Fail(Exception error)
        {
            if (!IsCurrent)
                return;
            owner.current = null;
            Release();
            if (!loaded.Task.IsCompleted)
            {
                if (loadToken.IsCancellationRequested)
                    loaded.TrySetCanceled(loadToken);
                else
                    loaded.TrySetException(error);
            }
            else
            {
                owner.ReportPlaybackFailure(error);
            }
        }

        internal void Cancel()
        {
            Release();
            loaded.TrySetCanceled(loadToken.IsCancellationRequested ? loadToken : new CancellationToken(canceled: true));
        }

        private void Release()
        {
            StopTimer();
            loadCancellation.Dispose();
            if (decoding)
                cancellation.Cancel();
            cancellation.Dispose();
            ReleaseImage();
            AnimatedImageNative.Unref(pendingTexture);
            pendingTexture = 0;
        }

        private void ReleaseImage()
        {
            AnimatedImageNative.Unref(image);
            image = 0;
        }

        private void StopTimer()
        {
            if (timer == 0)
                return;
            GLib.Functions.SourceRemove(timer);
            timer = 0;
        }
    }
}
