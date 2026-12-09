using Giral;

namespace Giral.Adwaita;

/// <summary>Options controlling how <see cref="Adw.ShortcutsDialog"/> is generated from a <see cref="CommandRegistry"/>.</summary>
public sealed record AdwaitaShortcutsOptions
{
    /// <summary>Optional predicate restricting which command definitions are included.</summary>
    public Func<CommandDefinition, bool>? Filter { get; init; }

    /// <summary>When <see langword="true"/>, includes only commands that currently have a live action scope or active shortcut binding.</summary>
    public bool OnlyActive { get; init; }

    /// <summary>When <see langword="true"/>, includes overview-visible commands whose effective shortcut has been cleared.</summary>
    public bool IncludeUnassigned { get; init; }

    /// <summary>When <see langword="true"/>, includes commands without an explicit <see cref="CommandDefinition.Title"/> (falling back to their action name).</summary>
    public bool IncludeUntitled { get; init; }

    /// <summary>Section title used for commands that do not specify a <see cref="CommandDefinition.Category"/>.</summary>
    public string DefaultCategory { get; init; } = "General";

    /// <summary>Optional translator for titles, descriptions, and categories. Defaults to <see cref="NativeLocalization"/> when present in <see cref="ViewContext"/>.</summary>
    public Func<string, string>? Localize { get; init; }

    /// <summary>Optional comparer used to order categories with identical <see cref="CommandDefinition.CategoryOrder"/>.</summary>
    public IComparer<string>? CategoryComparer { get; init; }

    /// <summary>Optional final native configuration hook invoked on the constructed <see cref="Adw.ShortcutsDialog"/> before presentation.</summary>
    public Action<Adw.ShortcutsDialog>? Configure { get; init; }
}

/// <summary>Creates and presents native Libadwaita <see cref="Adw.ShortcutsDialog"/> overviews from <see cref="CommandRegistry"/> metadata.</summary>
public static class AdwaitaShortcuts
{
    /// <summary>Builds a native <see cref="Adw.ShortcutsDialog"/> populated with <see cref="Adw.ShortcutsSection"/> and <see cref="Adw.ShortcutsItem"/> entries.</summary>
    public static Adw.ShortcutsDialog CreateDialog(
        CommandRegistry registry,
        AdwaitaShortcutsOptions? options = null,
        NativeLocalization? localization = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        options ??= new AdwaitaShortcutsOptions();
        var localize = options.Localize ?? (localization is not null ? localization.Gettext : static text => text);
        var categoryComparer = options.CategoryComparer ?? StringComparer.CurrentCultureIgnoreCase;

        var dialog = Adw.ShortcutsDialog.New();
        var sections = new Dictionary<string, (int CategoryOrder, List<(int Order, string Title, string? Subtitle, string Accelerator)> Items)>(StringComparer.Ordinal);

        foreach (var def in registry.Commands)
        {
            if (!def.VisibleInOverview)
                continue;
            if (options.OnlyActive && !def.HasLiveScope && !def.IsShortcutActive)
                continue;

            var accelerator = def.DisplayAccelerators;
            if (!options.IncludeUnassigned && string.IsNullOrWhiteSpace(accelerator))
                continue;

            var rawTitle = def.Title;
            if (string.IsNullOrWhiteSpace(rawTitle))
            {
                if (!options.IncludeUntitled)
                    continue;
                rawTitle = def.ActionName;
            }

            if (options.Filter is not null && !options.Filter(def))
                continue;

            var title = localize(rawTitle);
            var subtitle = string.IsNullOrWhiteSpace(def.Description) ? null : localize(def.Description);
            var rawCategory = string.IsNullOrWhiteSpace(def.Category) ? options.DefaultCategory : def.Category;
            var category = localize(rawCategory);

            if (!sections.TryGetValue(category, out var bucket))
            {
                bucket = (def.CategoryOrder, []);
                sections.Add(category, bucket);
            }
            else if (def.CategoryOrder < bucket.CategoryOrder)
            {
                bucket = (def.CategoryOrder, bucket.Items);
                sections[category] = bucket;
            }

            bucket.Items.Add((def.Order, title, subtitle, accelerator));
        }

        foreach (var (category, bucket) in sections
                     .OrderBy(static pair => pair.Value.CategoryOrder)
                     .ThenBy(static pair => pair.Key, categoryComparer))
        {
            if (bucket.Items.Count == 0)
                continue;

            var section = Adw.ShortcutsSection.New(category);
            foreach (var item in bucket.Items
                         .OrderBy(static i => i.Order)
                         .ThenBy(static i => i.Title, StringComparer.CurrentCultureIgnoreCase))
            {
                var nativeItem = Adw.ShortcutsItem.New(item.Title, item.Accelerator);
                if (!string.IsNullOrWhiteSpace(item.Subtitle))
                    nativeItem.SetSubtitle(item.Subtitle);
                section.Add(nativeItem);
            }
            dialog.Add(section);
        }

        options.Configure?.Invoke(dialog);
        return dialog;
    }

    /// <summary>Builds a native <see cref="Adw.ShortcutsDialog"/> using the <see cref="CommandRegistry"/> and <see cref="NativeLocalization"/> from <paramref name="context"/>.</summary>
    public static Adw.ShortcutsDialog CreateDialog(ViewContext context, AdwaitaShortcutsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Dispatcher.VerifyAccess();
        var registry = context.Get<CommandRegistry>();
        context.TryGet<NativeLocalization>(out var localization);
        return CreateDialog(registry, options, localization);
    }

    /// <summary>Creates and presents a native <see cref="Adw.ShortcutsDialog"/> on <paramref name="parent"/>, automatically closing if <paramref name="context"/> retires.</summary>
    public static Adw.ShortcutsDialog Present(
        Gtk.Widget parent,
        ViewContext context,
        AdwaitaShortcutsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(context);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);

        var dialog = CreateDialog(context, options);
        var closed = false;
        IDisposable? retireReg = null;
        GObject.SignalHandler<Adw.Dialog>? closedHandler = null;

        closedHandler = (_, _) =>
        {
            if (closed)
                return;
            closed = true;
            if (closedHandler is not null)
                dialog.OnClosed -= closedHandler;
            retireReg?.Dispose();
            retireReg = null;
        };
        dialog.OnClosed += closedHandler;

        retireReg = context.Lifetime.OnRetire(() =>
        {
            if (closed)
                return;
            closed = true;
            if (closedHandler is not null)
                dialog.OnClosed -= closedHandler;
            dialog.ForceClose();
        });

        dialog.Present(parent);
        return dialog;
    }

    /// <summary>Extension convenience to build a native <see cref="Adw.ShortcutsDialog"/> from <paramref name="context"/>.</summary>
    public static Adw.ShortcutsDialog CreateShortcutsDialog(
        this Gtk.Widget parent,
        ViewContext context,
        AdwaitaShortcutsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        return CreateDialog(context, options);
    }

    /// <summary>Extension convenience to present a native <see cref="Adw.ShortcutsDialog"/> on <paramref name="parent"/>.</summary>
    public static Adw.ShortcutsDialog PresentShortcutsDialog(
        this Gtk.Widget parent,
        ViewContext context,
        AdwaitaShortcutsOptions? options = null) =>
        Present(parent, context, options);
}
