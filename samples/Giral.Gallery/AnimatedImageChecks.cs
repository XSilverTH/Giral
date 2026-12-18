using System.Security.Cryptography;
using Giral;
using Giral.Controls;

internal static class AnimatedImageChecks
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(4);
    private static string Asset(string name) => Path.Combine(AppContext.BaseDirectory, "Animations", name);

    internal static void Start(RunningApplication app) => _ = RunGuardedAsync(app);

    private static async Task RunGuardedAsync(RunningApplication app)
    {
        try
        {
            await RunAsync(app.Dispatcher);
            Console.WriteLine("animated-image: passed");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
        }
        finally
        {
            app.RequestStop();
        }
    }

    private static async Task RunAsync(IUiDispatcher dispatcher)
    {
        using var window = Gtk.Window.New();
        using var picture = Gtk.Picture.New();
        picture.SetVisible(false);
        window.SetChild(picture);
        window.Present();
        var settings = window.GetSettings();
        var originalAnimations = settings.GtkEnableAnimations;
        var scratch = Directory.CreateTempSubdirectory();
        try
        {
            settings.GtkEnableAnimations = true;
            using var animation = new AnimatedImage(picture);
            var gif = Asset("orbit.gif");
            var webp = Asset("orbit.webp");

            // The initial frame is available offscreen. Mapping and remapping resume the animation.
            await animation.LoadAsync(gif).WaitAsync(Deadline);
            var first = FrameHash(picture, expectedWidth: 96);
            await AssertFrozenAsync(picture, first);
            picture.SetVisible(true);
            await WaitForFrameAsync(picture, hash => hash != first);
            await WaitForFrameAsync(picture, hash => hash == first);
            picture.SetVisible(false);
            await AssertFrozenAsync(picture, FrameHash(picture));
            picture.SetVisible(true);
            var resumed = FrameHash(picture);
            await WaitForFrameAsync(picture, hash => hash != resumed);

            settings.GtkEnableAnimations = false;
            await AssertFrozenAsync(picture, FrameHash(picture));
            settings.GtkEnableAnimations = true;
            resumed = FrameHash(picture);
            await WaitForFrameAsync(picture, hash => hash != resumed);

            using var cancellation = new CancellationTokenSource();
            var cancelled = animation.LoadAsync(gif, cancellation.Token);
            cancellation.Cancel();
            await AssertCancelledAsync(cancelled);
            Require(picture.GetPaintable() is null, "A cancelled load displayed a frame.");

            var replaced = animation.LoadAsync(gif);
            await animation.LoadAsync(webp).WaitAsync(Deadline);
            await AssertCancelledAsync(replaced);
            first = FrameHash(picture, expectedWidth: 112);
            await WaitForFrameAsync(picture, hash => hash != first);
            await WaitForFrameAsync(picture, hash => hash == first);

            var broken = Path.Combine(scratch.FullName, "broken.gif");
            await File.WriteAllTextAsync(broken, "not an image");
            await AssertLoadFailedAsync(animation, broken);
            Require(picture.GetPaintable() is null, "A failed load left stale content in the picture.");

            var gifBytes = await File.ReadAllBytesAsync(gif);
            var oversized = Path.Combine(scratch.FullName, "oversized.gif");
            var oversizedCanvas = (byte[])gifBytes.Clone();
            // Bytes 6–7 are the little-endian logical screen width in a GIF.
            oversizedCanvas[6] = 1;
            oversizedCanvas[7] = 8;
            await File.WriteAllBytesAsync(oversized, oversizedCanvas);
            await AssertLoadFailedAsync(animation, oversized);
            using (var file = File.Create(oversized))
                file.SetLength(16 * 1024 * 1024 + 1);
            await AssertLoadFailedAsync(animation, oversized);

            await File.WriteAllBytesAsync(broken, gifBytes[..^20]);
            var playbackError = new TaskCompletionSource<(Exception Error, bool OnGtk)>(TaskCreationOptions.RunContinuationsAsynchronously);
            animation.PlaybackFailed += (_, error) => playbackError.TrySetResult((error, dispatcher.CheckAccess()));
            await animation.LoadAsync(broken).WaitAsync(Deadline);
            first = FrameHash(picture);
            var failure = await playbackError.Task.WaitAsync(Deadline);
            Require(failure is { Error: IOException, OnGtk: true }, "An animation decode failure was not delivered on GTK.");
            Require(FrameHash(picture) == first, "A playback error removed the last good frame.");

            await animation.LoadAsync(webp).WaitAsync(Deadline);
            animation.Dispose();
            Require(picture.GetPaintable() is null, "Disposing an animation did not clear the picture.");
            using var pending = new AnimatedImage(picture);
            var pendingLoad = pending.LoadAsync(gif);
            pending.Dispose();
            await AssertCancelledAsync(pendingLoad);
            await Task.Delay(250);
            Require(picture.GetPaintable() is null, "A frame arrived after disposal.");
        }
        finally
        {
            settings.GtkEnableAnimations = originalAnimations;
            window.Destroy();
            scratch.Delete(recursive: true);
        }
    }

    private static string FrameHash(Gtk.Picture picture, int? expectedWidth = null)
    {
        if (picture.GetPaintable() is not Gdk.Texture texture || (expectedWidth is { } width && texture.GetWidth() != width))
            throw new InvalidOperationException("The picture did not contain the expected frame texture.");
        using var bytes = texture.SaveToPngBytes();
        return Convert.ToHexString(SHA256.HashData(bytes.GetRegionSpan<byte>(0, bytes.GetSize())));
    }

    private static async Task AssertFrozenAsync(Gtk.Picture picture, string frame)
    {
        int changes = 0;
        void Notify(GObject.Object sender, GObject.Object.NotifySignalArgs args) => changes++;
        GObject.Object.NotifySignal.Connect(picture, Notify, detail: "paintable");
        try
        {
            await Task.Delay(250);
            Require(changes == 0 && FrameHash(picture) == frame, "A paused animation changed its displayed frame.");
        }
        finally { GObject.Object.NotifySignal.Disconnect(picture, Notify); }
    }

    private static async Task WaitForFrameAsync(Gtk.Picture picture, Predicate<string> matches)
    {
        if (matches(FrameHash(picture)))
            return;

        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Notify(GObject.Object sender, GObject.Object.NotifySignalArgs args)
        {
            if (matches(FrameHash(picture)))
                found.TrySetResult();
        }

        GObject.Object.NotifySignal.Connect(picture, Notify, detail: "paintable");
        try { await found.Task.WaitAsync(Deadline); }
        finally { GObject.Object.NotifySignal.Disconnect(picture, Notify); }
    }

    private static async Task AssertCancelledAsync(Task task)
    {
        try { await task.WaitAsync(Deadline); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("The animation load was not cancelled.");
    }

    private static async Task AssertLoadFailedAsync(AnimatedImage animation, string path)
    {
        try { await animation.LoadAsync(path).WaitAsync(Deadline); }
        catch (IOException) { return; }
        throw new InvalidOperationException("Loading an invalid image did not report a decode error.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
