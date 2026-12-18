using System.Runtime.InteropServices;

namespace Giral.Controls;

internal static unsafe partial class AnimatedImageNative
{
    private const string Glycin = "libglycin-2.so.0";
    private const string Gio = "libgio-2.0.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string Gtk = "libgtk-4.so.1";
    private const uint MaxDimension = 2048;
    private const int MaxFileBytes = 16 * 1024 * 1024;
    private const int RegularFile = 1;
    private const int Rgba8Selection = 1 << 5;

    internal enum Step { FileInfo, OpenImage, Frame }

    internal static void QueryFile(nint file, nint cancellation, delegate* unmanaged<nint, nint, nint, void> callback, nint data) =>
        QueryInfo(file, "standard::type,standard::size", 0, 0, cancellation, callback, data);

    internal static void CheckFile(nint info)
    {
        if (GetFileType(info) != RegularFile)
            throw new IOException("The animation path must refer to a regular file.");
        if (GetFileSize(info) > MaxFileBytes)
            throw new IOException("Animated images must be at most 16 MiB on disk.");
    }

    internal static nint CreateLoader(nint file)
    {
        var loader = NewLoader(file);
        SetAcceptedFormats(loader, Rgba8Selection);
        return loader;
    }

    internal static void CheckImage(nint image)
    {
        if (Marshal.PtrToStringUTF8(GetMimeType(image)) is not ("image/gif" or "image/webp"))
            throw new NotSupportedException("AnimatedImage supports GIF and WebP files.");
        CheckDimensions(GetImageWidth(image), GetImageHeight(image));
    }

    internal static uint GetDelay(nint frame)
    {
        var microseconds = GetFrameDelay(frame);
        return microseconds == 0 ? 0 : (uint)Math.Clamp(Math.Ceiling(microseconds / 1000d), 16, uint.MaxValue);
    }

    internal static nint CreateTexture(nint frame)
    {
        var width = GetFrameWidth(frame);
        var height = GetFrameHeight(frame);
        CheckDimensions(width, height);
        // The texture takes its own reference to the decoder's GBytes; no managed pixel buffer is needed.
        return NewTexture((int)width, (int)height, Gdk.MemoryFormat.R8g8b8a8, GetFrameBytes(frame), GetFrameStride(frame));
    }

    internal static nint Finish(Step step, nint source, nint result)
    {
        nint error = 0;
        var value = step switch
        {
            Step.FileInfo => QueryInfoFinish(source, result, out error),
            Step.OpenImage => OpenImageFinish(source, result, out error),
            Step.Frame => NextFrameFinish(source, result, out error),
            _ => throw new ArgumentOutOfRangeException(nameof(step))
        };
        if (error == 0)
            return value;
        try { throw new IOException(Marshal.PtrToStringUTF8(((GError*)error)->Message)); }
        finally { FreeError(error); }
    }

    internal static void Unref(nint handle)
    {
        if (handle != 0)
            ObjectUnref(handle);
    }

    private static void CheckDimensions(uint width, uint height)
    {
        if (width == 0 || height == 0 || width > MaxDimension || height > MaxDimension)
            throw new IOException($"Animated image dimensions must be between 1 and {MaxDimension} pixels per side.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GError
    {
        internal uint Domain;
        internal int Code;
        internal nint Message;
    }

    [LibraryImport(Gio, EntryPoint = "g_file_new_for_path", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint FileForPath(string path);
    [LibraryImport(Gio, EntryPoint = "g_file_query_info_async", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void QueryInfo(nint file, string attributes, int flags, int priority, nint cancellation,
        delegate* unmanaged<nint, nint, nint, void> callback, nint data);
    [LibraryImport(Gio, EntryPoint = "g_file_query_info_finish")]
    private static partial nint QueryInfoFinish(nint file, nint result, out nint error);
    [LibraryImport(Gio, EntryPoint = "g_file_info_get_file_type")]
    private static partial int GetFileType(nint info);
    [LibraryImport(Gio, EntryPoint = "g_file_info_get_size")]
    private static partial long GetFileSize(nint info);
    [LibraryImport(GLib, EntryPoint = "g_error_free")]
    private static partial void FreeError(nint error);
    [LibraryImport(GObject, EntryPoint = "g_object_unref")]
    private static partial void ObjectUnref(nint handle);

    [LibraryImport(Gtk, EntryPoint = "gtk_picture_get_paintable")]
    internal static partial nint GetPaintable(nint picture);
    [LibraryImport(Gtk, EntryPoint = "gtk_picture_set_paintable")]
    internal static partial void SetPaintable(nint picture, nint paintable);
    [LibraryImport(Gtk, EntryPoint = "gdk_memory_texture_new")]
    private static partial nint NewTexture(int width, int height, Gdk.MemoryFormat format, nint bytes, nuint stride);

    [LibraryImport(Glycin, EntryPoint = "gly_loader_new")]
    private static partial nint NewLoader(nint file);
    [LibraryImport(Glycin, EntryPoint = "gly_loader_set_accepted_memory_formats")]
    private static partial void SetAcceptedFormats(nint loader, int flags);
    [LibraryImport(Glycin, EntryPoint = "gly_loader_load_async")]
    internal static partial void OpenImage(nint loader, nint cancellation, delegate* unmanaged<nint, nint, nint, void> callback, nint data);
    [LibraryImport(Glycin, EntryPoint = "gly_loader_load_finish")]
    private static partial nint OpenImageFinish(nint loader, nint result, out nint error);
    [LibraryImport(Glycin, EntryPoint = "gly_image_get_mime_type")]
    private static partial nint GetMimeType(nint image);
    [LibraryImport(Glycin, EntryPoint = "gly_image_get_width")]
    private static partial uint GetImageWidth(nint image);
    [LibraryImport(Glycin, EntryPoint = "gly_image_get_height")]
    private static partial uint GetImageHeight(nint image);
    [LibraryImport(Glycin, EntryPoint = "gly_image_next_frame_async")]
    internal static partial void NextFrame(nint image, nint cancellation, delegate* unmanaged<nint, nint, nint, void> callback, nint data);
    [LibraryImport(Glycin, EntryPoint = "gly_image_next_frame_finish")]
    private static partial nint NextFrameFinish(nint image, nint result, out nint error);
    [LibraryImport(Glycin, EntryPoint = "gly_frame_get_delay")]
    private static partial long GetFrameDelay(nint frame);
    [LibraryImport(Glycin, EntryPoint = "gly_frame_get_width")]
    private static partial uint GetFrameWidth(nint frame);
    [LibraryImport(Glycin, EntryPoint = "gly_frame_get_height")]
    private static partial uint GetFrameHeight(nint frame);
    [LibraryImport(Glycin, EntryPoint = "gly_frame_get_buf_bytes")]
    private static partial nint GetFrameBytes(nint frame);
    [LibraryImport(Glycin, EntryPoint = "gly_frame_get_stride")]
    private static partial uint GetFrameStride(nint frame);
}
