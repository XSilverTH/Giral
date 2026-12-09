using System.Collections.Specialized;

namespace Giral;

/// <summary>Fluent builder for native <see cref="Gio.Menu"/> models, sections, submenus, and parameterized items.</summary>
public sealed class MenuBuilder
{
    private readonly CommandRegistry? registry;

    internal MenuBuilder(Gio.Menu menu, CommandRegistry? registry = null)
    {
        Menu = menu ?? throw new ArgumentNullException(nameof(menu));
        this.registry = registry;
    }

    public Gio.Menu Menu { get; }

    public MenuBuilder Item(string label, string detailedAction, string? accel = null, string? iconName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(detailedAction);
        using var item = Gio.MenuItem.New(label, detailedAction);
        ApplyMetadata(item, ResolveAccel(detailedAction, accel), iconName);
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
        var detailed = $"{actionName}({encoded.Print(typeAnnotate: false)})";
        ApplyMetadata(item, ResolveAccel(detailed, accel) ?? ResolveAccel(actionName, accel), iconName);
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
        configure(new MenuBuilder(section, registry));
        Menu.AppendSection(label, section);
        return this;
    }

    public MenuBuilder Submenu(string label, Action<MenuBuilder> configure, string? iconName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(configure);
        using var submenu = Gio.Menu.New();
        configure(new MenuBuilder(submenu, registry));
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

    private string? ResolveAccel(string detailedAction, string? explicitAccel)
    {
        if (!string.IsNullOrWhiteSpace(explicitAccel))
            return explicitAccel;
        if (registry is not null &&
            registry.FindByAction(detailedAction) is { SyncMenuAccelerator: true } def)
        {
            return def.PrimaryDisplayAccelerator;
        }
        return null;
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
    public static MenuBuilder Create(CommandRegistry? registry = null) => new(Gio.Menu.New(), registry);

    public static MenuBuilder Edit(Gio.Menu menu, CommandRegistry? registry = null) => new(menu, registry);

    public static Gio.Menu ResolveMenu(Gtk.MenuButton button)
    {
        ArgumentNullException.ThrowIfNull(button);
        if (button.GetMenuModel() is Gio.Menu existing)
            return existing;
        var menu = Gio.Menu.New();
        button.SetMenuModel(menu);
        return menu;
    }

    public static void Rebuild(Gtk.MenuButton button, Action<MenuBuilder> configure, CommandRegistry? registry = null) =>
        Rebuild(ResolveMenu(button), configure, registry);

    public static void Rebuild(Gio.Menu menu, Action<MenuBuilder> configure, CommandRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(configure);
        menu.RemoveAll();
        configure(new MenuBuilder(menu, registry));
    }

    /// <summary>
    /// Synchronizes <c>accel</c> display attributes on <paramref name="menu"/> (including nested sections and submenus)
    /// with effective shortcuts in <paramref name="registry"/> without registering view-local shortcuts globally on <see cref="Gtk.Application"/>.
    /// </summary>
    public static IDisposable SyncAccelerators(
        Gio.Menu menu,
        CommandRegistry registry,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);

        return new MenuAcceleratorSync(menu, registry, lifetime, dispatcher);
    }

    /// <summary>Synchronizes menu item accelerator labels for <paramref name="button"/>'s <see cref="Gio.Menu"/> model.</summary>
    public static IDisposable SyncAccelerators(
        Gtk.MenuButton button,
        CommandRegistry registry,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher) =>
        SyncAccelerators(ResolveMenu(button), registry, lifetime, dispatcher);

    /// <summary>
    /// Synchronizes a <see cref="Gio.Menu"/> (or Blueprint <c>section</c>) with an <see cref="IEnumerable{T}"/>,
    /// automatically rebuilding when an <see cref="INotifyCollectionChanged"/> source mutates.
    /// </summary>
    public static IDisposable BindItems<T>(
        Gio.Menu menu,
        IEnumerable<T> items,
        Action<MenuBuilder, T> buildItem,
        LifetimeScope lifetime,
        IUiDispatcher dispatcher,
        CommandRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(buildItem);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!lifetime.IsActive, lifetime);

        return new DynamicMenuCollectionBinding<T>(menu, items, buildItem, lifetime, dispatcher, registry);
    }

    private sealed class MenuAcceleratorSync : IDisposable
    {
        private static readonly GLib.VariantType StringVariantType = GLib.VariantType.New("s");

        private Gio.Menu? menu;
        private CommandRegistry? registry;
        private readonly LifetimeScope lifetime;
        private readonly IUiDispatcher dispatcher;
        private readonly IDisposable retireReg;
        private EventHandler<CommandShortcutChangedEventArgs>? shortcutChanged;
        private EventHandler? registryChanged;
        private bool disposed;

        public MenuAcceleratorSync(
            Gio.Menu menu,
            CommandRegistry registry,
            LifetimeScope lifetime,
            IUiDispatcher dispatcher)
        {
            this.menu = menu;
            this.registry = registry;
            this.lifetime = lifetime;
            this.dispatcher = dispatcher;

            var weak = new WeakReference<MenuAcceleratorSync>(this);
            void ScheduleSync()
            {
                if (!weak.TryGetTarget(out var self) || self.disposed)
                    return;
                if (self.dispatcher.CheckAccess())
                    self.SyncNow();
                else
                {
                    try { self.dispatcher.Post(self.SyncNow); }
                    catch (InvalidOperationException) when (!self.lifetime.IsActive) { }
                }
            }

            shortcutChanged = (_, _) => ScheduleSync();
            registryChanged = (_, _) => ScheduleSync();
            registry.ShortcutChanged += shortcutChanged;
            registry.Changed += registryChanged;
            retireReg = lifetime.OnRetire(Dispose);
            SyncNow();
        }

        private void SyncNow()
        {
            if (disposed || menu is null || registry is null || !lifetime.IsActive)
                return;
            SyncMenuRecursive(menu, registry);
        }

        private static void SyncMenuRecursive(Gio.Menu targetMenu, CommandRegistry registry)
        {
            var count = targetMenu.GetNItems();
            for (var i = 0; i < count; i++)
            {
                if (targetMenu.GetItemLink(i, "section") is Gio.Menu section)
                    SyncMenuRecursive(section, registry);
                if (targetMenu.GetItemLink(i, "submenu") is Gio.Menu submenu)
                    SyncMenuRecursive(submenu, registry);

                using var actionVariant = targetMenu.GetItemAttributeValue(i, "action", StringVariantType);
                if (actionVariant is null)
                    continue;
                var actionName = actionVariant.GetString(out _);
                if (string.IsNullOrWhiteSpace(actionName))
                    continue;

                CommandDefinition? def = null;
                using var targetVariant = targetMenu.GetItemAttributeValue(i, "target", null);
                if (targetVariant is not null)
                {
                    var detailed = $"{actionName}({targetVariant.Print(typeAnnotate: false)})";
                    def = registry.FindByAction(detailed);
                }
                def ??= registry.FindByAction(actionName);
                if (def is null || !def.SyncMenuAccelerator)
                    continue;

                var desiredAccel = def.PrimaryDisplayAccelerator;
                using var currentAccelVariant = targetMenu.GetItemAttributeValue(i, "accel", StringVariantType);
                var currentAccel = currentAccelVariant?.GetString(out _);
                if (string.Equals(currentAccel, desiredAccel, StringComparison.Ordinal))
                    continue;

                using var copy = Gio.MenuItem.NewFromModel(targetMenu, i);
                if (desiredAccel is not null)
                {
                    using var accelVar = GLib.Variant.NewString(desiredAccel);
                    copy.SetAttributeValue("accel", accelVar);
                }
                else
                {
                    copy.SetAttributeValue("accel", null);
                }
                targetMenu.Remove(i);
                targetMenu.InsertItem(i, copy);
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (registry is not null)
            {
                if (shortcutChanged is not null)
                    registry.ShortcutChanged -= shortcutChanged;
                if (registryChanged is not null)
                    registry.Changed -= registryChanged;
            }
            shortcutChanged = null;
            registryChanged = null;
            registry = null;
            menu = null;
            retireReg.Dispose();
        }
    }

    private sealed class DynamicMenuCollectionBinding<T> : IDisposable
    {
        private Gio.Menu? menu;
        private IEnumerable<T>? items;
        private Action<MenuBuilder, T>? buildItem;
        private CommandRegistry? registry;
        private readonly LifetimeScope lifetime;
        private readonly IUiDispatcher dispatcher;
        private readonly IDisposable retireReg;
        private NotifyCollectionChangedEventHandler? collectionChanged;
        private EventHandler<CommandShortcutChangedEventArgs>? shortcutChanged;
        private bool disposed;

        public DynamicMenuCollectionBinding(
            Gio.Menu menu,
            IEnumerable<T> items,
            Action<MenuBuilder, T> buildItem,
            LifetimeScope lifetime,
            IUiDispatcher dispatcher,
            CommandRegistry? registry = null)
        {
            this.menu = menu;
            this.items = items;
            this.buildItem = buildItem;
            this.registry = registry;
            this.lifetime = lifetime;
            this.dispatcher = dispatcher;

            var weak = new WeakReference<DynamicMenuCollectionBinding<T>>(this);
            void ScheduleRebuild()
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
            }

            if (items is INotifyCollectionChanged observable)
            {
                collectionChanged = (_, _) => ScheduleRebuild();
                observable.CollectionChanged += collectionChanged;
            }

            if (registry is not null)
            {
                shortcutChanged = (_, _) => ScheduleRebuild();
                registry.ShortcutChanged += shortcutChanged;
            }

            retireReg = lifetime.OnRetire(Dispose);
            Rebuild();
        }

        private void Rebuild()
        {
            if (disposed || menu is null || items is null || buildItem is null || !lifetime.IsActive)
                return;

            menu.RemoveAll();
            var builder = new MenuBuilder(menu, registry);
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
            if (registry is not null && shortcutChanged is not null)
            {
                try { registry.ShortcutChanged -= shortcutChanged; }
                catch { }
            }
            collectionChanged = null;
            shortcutChanged = null;
            registry = null;
            menu = null;
            items = null;
            buildItem = null;
            retireReg.Dispose();
        }
    }
}
