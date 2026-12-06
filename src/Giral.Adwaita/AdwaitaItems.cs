namespace Giral.Adwaita;

/// <summary>Attaches collection items to a libadwaita preferences group.</summary>
public static class AdwaitaItems
{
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
