namespace Giral;

/// <summary>Declarative specification for a native <see cref="Gtk.FileFilter"/>.</summary>
public sealed record FileFilterSpec(
    string Name,
    IReadOnlyList<string>? Patterns = null,
    IReadOnlyList<string>? MimeTypes = null,
    IReadOnlyList<string>? Suffixes = null)
{
    public static FileFilterSpec ForPatterns(string name, params string[] patterns) =>
        new(name, Patterns: patterns);

    public static FileFilterSpec ForMimeTypes(string name, params string[] mimeTypes) =>
        new(name, MimeTypes: mimeTypes);

    public static FileFilterSpec ForSuffixes(string name, params string[] suffixes) =>
        new(name, Suffixes: suffixes);

    /// <summary>Builds a new native <see cref="Gtk.FileFilter"/> configured with this specification.</summary>
    public Gtk.FileFilter ToNative()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Name);
        var filter = Gtk.FileFilter.New();
        filter.SetName(Name);
        if (Patterns is not null)
        {
            foreach (var pattern in Patterns)
            {
                if (!string.IsNullOrWhiteSpace(pattern))
                    filter.AddPattern(pattern);
            }
        }
        if (MimeTypes is not null)
        {
            foreach (var mimeType in MimeTypes)
            {
                if (!string.IsNullOrWhiteSpace(mimeType))
                    filter.AddMimeType(mimeType);
            }
        }
        if (Suffixes is not null)
        {
            foreach (var suffix in Suffixes)
            {
                if (!string.IsNullOrWhiteSpace(suffix))
                    filter.AddSuffix(suffix.TrimStart('.'));
            }
        }
        return filter;
    }
}

/// <summary>Configuration options for opening one or more files with <see cref="FilePicker"/>.</summary>
/// <remarks>
/// Any caller-supplied native <see cref="Gio.File"/> or <see cref="Gtk.FileFilter"/> instances are borrowed
/// and referenced by GTK for the duration of the dialog; Giral does not dispose caller-supplied objects.
/// </remarks>
public sealed record FileOpenOptions
{
    public string? Title { get; init; }
    public string? AcceptLabel { get; init; }
    public string? InitialFolderPath { get; init; }
    public Gio.File? InitialFolder { get; init; }
    public string? InitialFilePath { get; init; }
    public Gio.File? InitialFile { get; init; }
    public string? InitialName { get; init; }
    public IReadOnlyList<FileFilterSpec>? Filters { get; init; }
    public IReadOnlyList<Gtk.FileFilter>? NativeFilters { get; init; }
    public FileFilterSpec? DefaultFilter { get; init; }
    public Gtk.FileFilter? DefaultNativeFilter { get; init; }
    public bool Modal { get; init; } = true;
    /// <summary>Optional native escape hatch invoked on the configured <see cref="Gtk.FileDialog"/> before presentation.</summary>
    public Action<Gtk.FileDialog>? Configure { get; init; }
}

/// <summary>Configuration options for saving a file with <see cref="FilePicker"/>.</summary>
/// <remarks>
/// Any caller-supplied native <see cref="Gio.File"/> or <see cref="Gtk.FileFilter"/> instances are borrowed
/// and referenced by GTK for the duration of the dialog; Giral does not dispose caller-supplied objects.
/// </remarks>
public sealed record FileSaveOptions
{
    public string? Title { get; init; }
    public string? AcceptLabel { get; init; }
    public string? InitialFolderPath { get; init; }
    public Gio.File? InitialFolder { get; init; }
    public string? InitialFilePath { get; init; }
    public Gio.File? InitialFile { get; init; }
    public string? InitialName { get; init; }
    public IReadOnlyList<FileFilterSpec>? Filters { get; init; }
    public IReadOnlyList<Gtk.FileFilter>? NativeFilters { get; init; }
    public FileFilterSpec? DefaultFilter { get; init; }
    public Gtk.FileFilter? DefaultNativeFilter { get; init; }
    public bool Modal { get; init; } = true;
    /// <summary>Optional native escape hatch invoked on the configured <see cref="Gtk.FileDialog"/> before presentation.</summary>
    public Action<Gtk.FileDialog>? Configure { get; init; }
}

/// <summary>Configuration options for selecting a folder with <see cref="FilePicker"/>.</summary>
/// <remarks>
/// GTK folder selection dialogs do not support file filters or initial filenames, so only folder-applicable
/// options are exposed here. Any caller-supplied <see cref="Gio.File"/> is borrowed and never disposed by Giral.
/// </remarks>
public sealed record FolderPickerOptions
{
    public string? Title { get; init; }
    public string? AcceptLabel { get; init; }
    public string? InitialFolderPath { get; init; }
    public Gio.File? InitialFolder { get; init; }
    public bool Modal { get; init; } = true;
    /// <summary>Optional native escape hatch invoked on the configured <see cref="Gtk.FileDialog"/> before presentation.</summary>
    public Action<Gtk.FileDialog>? Configure { get; init; }
}

/// <summary>Presents native file and folder selection dialogs for a window.</summary>
public sealed class FilePicker
{
    private readonly Gtk.Window parent;
    private readonly ViewContext context;

    public FilePicker(Gtk.Window parent, ViewContext context)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        this.context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public Task<Gio.File?> OpenAsync(string? title = null, CancellationToken token = default) =>
        OpenAsync(new FileOpenOptions { Title = title }, token);

    public Task<Gio.File?> OpenAsync(FileOpenOptions options, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dialog = CreateOpenDialog(options);
        return DesktopAsync.Run(context, token,
            (cancellable, callback) => Gtk.Internal.FileDialog.Open(
                dialog.Handle.DangerousGetHandle(), parent.Handle.DangerousGetHandle(),
                cancellable.Handle.DangerousGetHandle(), callback, 0),
            result => FinishSingle(dialog, result, Gtk.Internal.FileDialog.OpenFinish));
    }

    public Task<IReadOnlyList<Gio.File>> OpenMultipleAsync(FileOpenOptions? options = null, CancellationToken token = default)
    {
        var dialog = CreateOpenDialog(options ?? new FileOpenOptions());
        return DesktopAsync.Run(context, token,
            (cancellable, callback) => Gtk.Internal.FileDialog.OpenMultiple(
                dialog.Handle.DangerousGetHandle(), parent.Handle.DangerousGetHandle(),
                cancellable.Handle.DangerousGetHandle(), callback, 0),
            result => FinishMultiple(dialog, result, Gtk.Internal.FileDialog.OpenMultipleFinish));
    }

    public Task<Gio.File?> SaveAsync(
        string? title = null,
        string? suggestedName = null,
        CancellationToken token = default) =>
        SaveAsync(new FileSaveOptions { Title = title, InitialName = suggestedName }, token);

    public Task<Gio.File?> SaveAsync(FileSaveOptions options, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dialog = CreateSaveDialog(options);
        return DesktopAsync.Run(context, token,
            (cancellable, callback) => Gtk.Internal.FileDialog.Save(
                dialog.Handle.DangerousGetHandle(), parent.Handle.DangerousGetHandle(),
                cancellable.Handle.DangerousGetHandle(), callback, 0),
            result => FinishSingle(dialog, result, Gtk.Internal.FileDialog.SaveFinish));
    }

    public Task<Gio.File?> SelectFolderAsync(string? title = null, CancellationToken token = default) =>
        SelectFolderAsync(new FolderPickerOptions { Title = title }, token);

    public Task<Gio.File?> SelectFolderAsync(FolderPickerOptions options, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var dialog = CreateFolderDialog(options);
        return DesktopAsync.Run(context, token,
            (cancellable, callback) => Gtk.Internal.FileDialog.SelectFolder(
                dialog.Handle.DangerousGetHandle(), parent.Handle.DangerousGetHandle(),
                cancellable.Handle.DangerousGetHandle(), callback, 0),
            result => FinishSingle(dialog, result, Gtk.Internal.FileDialog.SelectFolderFinish));
    }

    private Gtk.FileDialog CreateOpenDialog(FileOpenOptions options)
    {
        var dialog = CreateBaseDialog(
            options.Title,
            options.AcceptLabel,
            options.InitialFolderPath,
            options.InitialFolder,
            options.Modal);
        ApplyInitialFile(dialog, options.InitialFilePath, options.InitialFile);
        if (!string.IsNullOrEmpty(options.InitialName))
            dialog.SetInitialName(options.InitialName);
        ApplyFilters(dialog, options.Filters, options.NativeFilters, options.DefaultFilter, options.DefaultNativeFilter);
        options.Configure?.Invoke(dialog);
        return dialog;
    }

    private Gtk.FileDialog CreateSaveDialog(FileSaveOptions options)
    {
        var dialog = CreateBaseDialog(
            options.Title,
            options.AcceptLabel,
            options.InitialFolderPath,
            options.InitialFolder,
            options.Modal);
        ApplyInitialFile(dialog, options.InitialFilePath, options.InitialFile);
        if (!string.IsNullOrEmpty(options.InitialName))
            dialog.SetInitialName(options.InitialName);
        ApplyFilters(dialog, options.Filters, options.NativeFilters, options.DefaultFilter, options.DefaultNativeFilter);
        options.Configure?.Invoke(dialog);
        return dialog;
    }

    private Gtk.FileDialog CreateFolderDialog(FolderPickerOptions options)
    {
        var dialog = CreateBaseDialog(
            options.Title,
            options.AcceptLabel,
            options.InitialFolderPath,
            options.InitialFolder,
            options.Modal);
        options.Configure?.Invoke(dialog);
        return dialog;
    }

    private Gtk.FileDialog CreateBaseDialog(
        string? title,
        string? acceptLabel,
        string? initialFolderPath,
        Gio.File? initialFolder,
        bool modal)
    {
        context.Dispatcher.VerifyAccess();
        if (!context.Lifetime.IsActive)
            throw new ObjectDisposedException(nameof(LifetimeScope));
        if (initialFolder is not null && !string.IsNullOrWhiteSpace(initialFolderPath))
            throw new ArgumentException("Specify either InitialFolder or InitialFolderPath, not both.");

        var dialog = Gtk.FileDialog.New();
        dialog.SetModal(modal);
        if (title is not null)
            dialog.SetTitle(title);
        if (!string.IsNullOrWhiteSpace(acceptLabel))
            dialog.SetAcceptLabel(acceptLabel);

        if (initialFolder is not null)
        {
            dialog.SetInitialFolder(initialFolder);
        }
        else if (!string.IsNullOrWhiteSpace(initialFolderPath))
        {
            var folder = Gio.FileHelper.NewForPath(Path.GetFullPath(initialFolderPath));
            dialog.SetInitialFolder(folder);
        }

        return dialog;
    }

    private static void ApplyInitialFile(Gtk.FileDialog dialog, string? initialFilePath, Gio.File? initialFile)
    {
        if (initialFile is not null && !string.IsNullOrWhiteSpace(initialFilePath))
            throw new ArgumentException("Specify either InitialFile or InitialFilePath, not both.");

        if (initialFile is not null)
        {
            dialog.SetInitialFile(initialFile);
        }
        else if (!string.IsNullOrWhiteSpace(initialFilePath))
        {
            var file = Gio.FileHelper.NewForPath(Path.GetFullPath(initialFilePath));
            dialog.SetInitialFile(file);
        }
    }

    private static void ApplyFilters(
        Gtk.FileDialog dialog,
        IReadOnlyList<FileFilterSpec>? specs,
        IReadOnlyList<Gtk.FileFilter>? nativeFilters,
        FileFilterSpec? defaultSpec,
        Gtk.FileFilter? defaultNativeFilter)
    {
        if (defaultSpec is not null && defaultNativeFilter is not null)
            throw new ArgumentException("Specify either DefaultFilter or DefaultNativeFilter, not both.");

        var hasSpecs = specs is { Count: > 0 };
        var hasNative = nativeFilters is { Count: > 0 };
        if (!hasSpecs && !hasNative && defaultSpec is null && defaultNativeFilter is null)
            return;

        var store = Gio.ListStore.New(Gtk.FileFilter.GetGType());
        Gtk.FileFilter? resolvedDefault = defaultNativeFilter;

        if (specs is not null)
        {
            foreach (var spec in specs)
            {
                ArgumentNullException.ThrowIfNull(spec);
                var native = spec.ToNative();
                store.Append(native);
                if (defaultSpec is not null && resolvedDefault is null && Equals(spec, defaultSpec))
                    resolvedDefault = native;
            }
        }

        if (nativeFilters is not null)
        {
            foreach (var filter in nativeFilters)
            {
                ArgumentNullException.ThrowIfNull(filter);
                store.Append(filter);
            }
        }

        if (defaultSpec is not null && resolvedDefault is null)
        {
            resolvedDefault = defaultSpec.ToNative();
            store.Append(resolvedDefault);
        }

        if (defaultNativeFilter is not null && (nativeFilters is null || !nativeFilters.Contains(defaultNativeFilter)))
            store.Append(defaultNativeFilter);

        dialog.SetFilters(store);
        if (resolvedDefault is not null)
            dialog.SetDefaultFilter(resolvedDefault);
    }

    private static Gio.File? FinishSingle(Gtk.FileDialog dialog, Gio.AsyncResult result, FileFinish finish)
    {
        var pointer = finish(
            dialog.Handle.DangerousGetHandle(),
            result.Handle.DangerousGetHandle(),
            out var error);
        if (!error.IsInvalid)
        {
            if (DesktopAsync.IsIoCancellation(error))
            {
                error.Dispose();
                return null;
            }
            throw new GLib.GException(error);
        }

        return pointer == 0 ? null : Gio.FileHelper.NewFromPointer(pointer, true);
    }

    private static IReadOnlyList<Gio.File> FinishMultiple(Gtk.FileDialog dialog, Gio.AsyncResult result, FileFinish finish)
    {
        var pointer = finish(
            dialog.Handle.DangerousGetHandle(),
            result.Handle.DangerousGetHandle(),
            out var error);
        if (!error.IsInvalid)
        {
            if (DesktopAsync.IsIoCancellation(error))
            {
                error.Dispose();
                return Array.Empty<Gio.File>();
            }
            throw new GLib.GException(error);
        }

        if (pointer == 0)
            return Array.Empty<Gio.File>();

        var listModel = Gio.ListModelHelper.NewFromPointer(pointer, true);
        var count = listModel.GetNItems();
        var results = new List<Gio.File>(checked((int)count));
        for (uint i = 0; i < count; i++)
        {
            if (listModel.GetObject(i) is Gio.File file)
                results.Add(file);
        }
        return results;
    }

    private delegate nint FileFinish(nint dialog, nint result, out GLib.Internal.ErrorOwnedHandle error);
}
