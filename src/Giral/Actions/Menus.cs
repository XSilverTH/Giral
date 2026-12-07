using System.Collections.Specialized;

namespace Giral;

/// <summary>Fluent builder for native <see cref="Gio.Menu"/> models, sections, submenus, and parameterized items.</summary>
public sealed class MenuBuilder
{
    internal MenuBuilder(Gio.Menu menu)
    {
        Menu = menu ?? throw new ArgumentNullException(nameof(menu));
    }

    public Gio.Menu Menu { get; }

    public MenuBuilder Item(string label, string detailedAction, string? accel = null, string? iconName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        using var item = Gio.MenuItem.New(label, detailedAction);
        ApplyMetadata(item, accel, iconName);
        Menu.AppendItem(item);
        return this;
    }

    public MenuBuilder Item<T>(
        string label,
        string actionName,
        ActionParameter<T> parameter,
        T target,
        string? accel = null,
        string? iconName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionName);
        ArgumentNullException.ThrowIfNull(parameter);
        using var item = Gio.MenuItem.New(label, null);
        using var encoded = parameter.Encode(target);
        item.SetActionAndTargetValue(actionName, encoded);
        ApplyMetadata(item, accel, iconName);
        Menu.AppendItem(item);
        return this;
    }

    public MenuBuilder Item(string label, string actionName, bool target, string? accel = null, string? iconName = null) =>
        Item(label, actionName, ActionParameter.Boolean, target, accel, iconName);

    public MenuBuilder Item(string label, string actionName, int target, string? accel = null, string? iconName = null) =>
        Item(label, actionName, ActionParameter.Int32, target, accel, iconName);

    public MenuBuilder Item(string label, string actionName, long target, string? accel = null, string? iconName = null) =>
        Item(label, actionName, ActionParameter.Int64, target, accel, iconName);

    public MenuBuilder Item(string label, string actionName, uint target, string? accel = null, string? iconName = null) =>
        Item(label, actionName, ActionParameter.UInt32, target, accel, iconName);

    public MenuBuilder Item(string label, string actionName, double target, string? accel = null, string? iconName = null) =>
        Item(label, actionName, ActionParameter.Double, target, accel, iconName);

    public MenuBuilder Item<TEnum>(string label, string actionName, TEnum target, string? accel = null, string? iconName = null)
        where TEnum : struct, Enum =>
        Item(label, actionName, ActionParameter.Enum<TEnum>(), target, accel, iconName);

    public MenuBuilder TargetItem(string label, string actionName, string target, string? accel = null, string? iconName = null) =>
        Item(label, actionName, ActionParameter.String, target, accel, iconName);

    public MenuBuilder Toggle(string label, string actionName, string? accel = null, string? iconName = null) =>
        Item(label, actionName, accel, iconName);

    public MenuBuilder Section(Action<MenuBuilder> configure) =>
        Section(null, configure);

    public MenuBuilder Section(string? label, Action<MenuBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        using var section = Gio.Menu.New();
        configure(new MenuBuilder(section));
        Menu.AppendSection(label, section);
        return this;
    }

    public MenuBuilder Submenu(string label, Action<MenuBuilder> configure, string? iconName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(configure);
        using var submenu = Gio.Menu.New();
        configure(new MenuBuilder(submenu));
        using var item = Gio.MenuItem.NewSubmenu(label, submenu);
        if (!string.IsNullOrWhiteSpace(iconName))
        {
            using var icon = Gio.ThemedIcon.New(iconName);
            item.SetIcon(icon);
        }
        Menu.AppendItem(item);
        return this;
    }

    public MenuBuilder AppendSection(string? label, Gio.MenuModel section)
    {
        ArgumentNullException.ThrowIfNull(section);
        Menu.AppendSection(label, section);
        return this;
    }

    public MenuBuilder AppendSubmenu(string label, Gio.MenuModel submenu)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(submenu);
        Menu.AppendSubmenu(label, submenu);
        return this;
    }

    public MenuBuilder Clear()
    {
        Menu.RemoveAll();
        return this;
    }

    public MenuBuilder Rebuild(Action<MenuBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Menu.RemoveAll();
        configure(this);
        return this;
    }

    private static void ApplyMetadata(Gio.MenuItem item, string? accel, string? iconName)
    {
        if (!string.IsNullOrWhiteSpace(accel))
        {
            using var accelVariant = GLib.Variant.NewString(accel);
            item.SetAttributeValue("accel", accelVariant);
        }
        if (!string.IsNullOrWhiteSpace(iconName))
        {
            using var icon = Gio.ThemedIcon.New(iconName);
            item.SetIcon(icon);
        }
    }
}

/// <summary>Creates, updates, and binds dynamic native <see cref="Gio.Menu"/> models.</summary>
public static class NativeMenu
{
    public static MenuBuilder Create() => new(Gio.Menu.New());

    public static MenuBuilder Edit(Gio.Menu menu) => new(menu);

    public static Gio.Menu ResolveMenu(Gtk.MenuButton button)
    {
        ArgumentNullException.ThrowIfNull(button);
        if (button.GetMenuModel() is Gio.Menu existing)
            return existing;
        var menu = Gio.Menu.New();
        button.SetMenuModel(menu);
        return menu;
    }

    public static void Rebuild(Gtk.MenuButton button, Action<MenuBuilder> configure) =>
        Rebuild(ResolveMenu(button), configure);

    public static void Rebuild(Gio.Menu menu, Action<MenuBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(configure);
        menu.RemoveAll();
        configure(new MenuBuilder(menu));
    }

    /// <summary>
    /// Synchronizes a <see cref="Gio.Menu"/> (or Blueprint <c>section</c>) with an <see cref="IEnumerable{T}"/>,
    /// automatically rebuilding when an <see cref="INotifyCollectionChanged"/> source mutates.
    /// </summary>
    public static IDisposable BindItems<T>(
        Gio.Menu menu,
        IEnumerable<T> items,
        Action<MenuBuilder, T> buildItem,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(buildItem);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);

        return new DynamicMenuCollectionBinding<T>(menu, items, buildItem, lifetime, dispatcher);
    }

    private sealed class DynamicMenuCollectionBinding<T> : IDisposable
    {
        private Gio.Menu? menu;
        private IEnumerable<T>? items;
        private Action<MenuBuilder, T>? buildItem;
        private readonly LifetimeScope lifetime;
        private readonly IUiDispatcher dispatcher;
        private readonly IDisposable retireReg;
        private NotifyCollectionChangedEventHandler? collectionChanged;
        private bool disposed;

        public DynamicMenuCollectionBinding(
            Gio.Menu menu,
            IEnumerable<T> items,
            Action<MenuBuilder, T> buildItem,
            LifetimeScope lifetime,
            IUiDispatcher dispatcher)
        {
            this.menu = menu;
            this.items = items;
            this.buildItem = buildItem;
            this.lifetime = lifetime;
            this.dispatcher = dispatcher;

            if (items is INotifyCollectionChanged observable)
            {
                var weak = new WeakReference<DynamicMenuCollectionBinding<T>>(this);
                collectionChanged = (_, _) =>
                {
                    if (!weak.TryGetTarget(out var self) || self.disposed)
                        return;
                    if (self.dispatcher.CheckAccess())
                        self.Rebuild();
                    else
                    {
                        try { self.dispatcher.Post(self.Rebuild); }
                        catch (InvalidOperationException) when (!self.lifetime.IsActive) { }
                    }
                };
                observable.CollectionChanged += collectionChanged;
            }

            retireReg = lifetime.OnRetire(Dispose);
            Rebuild();
        }

        private void Rebuild()
        {
            if (disposed || menu is null || items is null || buildItem is null || !lifetime.IsActive)
                return;

            menu.RemoveAll();
            var builder = new MenuBuilder(menu);
            foreach (var item in items)
                buildItem(builder, item);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (items is INotifyCollectionChanged observable && collectionChanged is not null)
            {
                try { observable.CollectionChanged -= collectionChanged; }
                catch { }
            }
            collectionChanged = null;
            menu = null;
            items = null;
            buildItem = null;
            retireReg.Dispose();
        }
    }
}
