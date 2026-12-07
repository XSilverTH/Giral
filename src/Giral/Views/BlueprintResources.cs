using System.Reflection;

namespace Giral;

internal static class BlueprintResources
{
    private sealed class Entry(Gio.Resource resource)
    {
        public Gio.Resource Resource { get; } = resource;
        public int References { get; set; } = 1;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<Assembly, Entry> Entries = new();

    public static Gio.Resource Retain(Assembly assembly)
    {
        lock (Gate)
        {
            if (Entries.TryGetValue(assembly, out var existing))
            {
                checked { existing.References++; }
                return existing.Resource;
            }

            var resource = Load(assembly);
            try
            {
                resource.Register();
                Entries.Add(assembly, new Entry(resource));
                return resource;
            }
            catch
            {
                resource.Dispose();
                throw;
            }
        }
    }

    internal static string LookupUtf8String(Assembly assembly, string resourcePath)
    {
        var resource = Retain(assembly);
        try
        {
            using var bytes = resource.LookupData(resourcePath, Gio.ResourceLookupFlags.None);
            var size = (nuint)bytes.GetSize();
            return size == 0
                ? string.Empty
                : System.Text.Encoding.UTF8.GetString(bytes.GetRegionSpan<byte>(0, size));
        }
        finally
        {
            Release(assembly);
        }
    }

    internal static Gio.Resource Load(Assembly assembly)
    {
        using var stream = assembly.GetManifestResourceStream("Giral.gresource")
            ?? throw new InvalidOperationException($"Assembly '{assembly.GetName().Name}' does not contain Giral.gresource.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        using var bytes = GLib.Bytes.New(memory.ToArray());
        return Gio.Resource.NewFromData(bytes);
    }

    public static void Release(Assembly assembly)
    {
        lock (Gate)
        {
            if (!Entries.TryGetValue(assembly, out var entry))
                return;

            if (--entry.References != 0)
                return;

            Entries.Remove(assembly);
            try
            {
                entry.Resource.Unregister();
            }
            finally
            {
                entry.Resource.Dispose();
            }
        }
    }
}
