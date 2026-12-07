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

/// <summary>Extension methods for binding collections to Libadwaita container surfaces.</summary>
public static class AdwaitaItemsExtensions
{
    public static ContainerItemsSurface AsItemsSurface(this Adw.PreferencesGroup target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new ContainerItemsSurface(target, target.Add, target.Remove);
    }

    public static ContainerItemsSurface AsItemsSurface(this Adw.WrapBox target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new ContainerItemsSurface(target, target.Append, target.Remove, target.ReorderChildAfter);
    }

    public static ItemsBindingTarget BindItems(this BindingScope scope, Adw.PreferencesGroup target)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.BindItems(target.AsItemsSurface());
    }

    public static ItemsBindingTarget<TSource> BindItems<TSource>(this BindingScope<TSource> scope, Adw.PreferencesGroup target)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.BindItems(target.AsItemsSurface());
    }

    public static ItemsBindingTarget BindItems(this IBindingHost host, Adw.PreferencesGroup target)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.BindingScope.BindItems(target.AsItemsSurface());
    }

    public static ItemsBindingTarget<TViewModel> BindItems<TViewModel>(this IBindingHost<TViewModel> host, Adw.PreferencesGroup target)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.ViewModelBindingScope.BindItems(target.AsItemsSurface());
    }

    public static ItemsBindingTarget BindItems(this BindingScope scope, Adw.WrapBox target)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.BindItems(target.AsItemsSurface());
    }

    public static ItemsBindingTarget<TSource> BindItems<TSource>(this BindingScope<TSource> scope, Adw.WrapBox target)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.BindItems(target.AsItemsSurface());
    }

    public static ItemsBindingTarget BindItems(this IBindingHost host, Adw.WrapBox target)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.BindingScope.BindItems(target.AsItemsSurface());
    }

    public static ItemsBindingTarget<TViewModel> BindItems<TViewModel>(this IBindingHost<TViewModel> host, Adw.WrapBox target)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.ViewModelBindingScope.BindItems(target.AsItemsSurface());
    }
}
