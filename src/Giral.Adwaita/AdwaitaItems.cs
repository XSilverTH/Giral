namespace Giral.Adwaita;

/// <summary>Attaches collection items to a libadwaita preferences group.</summary>
public static class AdwaitaItems
{
    public static IDisposable Attach<T, TKey, TWidget>(
        Adw.PreferencesGroup target,
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        ViewContext context)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(context);
        return Attach(target, model, template, context.Lifetime, context.Dispatcher);
    }

    public static IDisposable Attach<T, TKey, TWidget>(
        Adw.PreferencesGroup target,
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        LifetimeScope owner,
        IUiDispatcher dispatcher)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(dispatcher);
        return EagerItems.Attach(model, template, owner, dispatcher, target.Add, target.Remove);
    }

    public static IDisposable Attach<T, TKey, TWidget>(
        Adw.PreferencesGroup target,
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        LifetimeScope owner)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(target);
        return EagerItems.Attach(model, template, owner, target.Add, target.Remove);
    }
}
