using System.ComponentModel;

namespace Giral;

/// <summary>Extension methods for binding typed selections and enums on GTK controls.</summary>
public static class BindingSelectionExtensions
{
    /// <summary>
    /// Creates a two-way <see cref="BindingEndpoint{TEnum}"/> over a <see cref="Gtk.DropDown"/>.
    /// When <paramref name="populate"/> is <c>true</c>, the drop-down model is populated with <typeparamref name="TEnum"/> values.
    /// </summary>
    public static BindingEndpoint<TEnum> AsEnum<TEnum>(
        this Gtk.DropDown dropDown,
        Func<TEnum, string>? format = null,
        bool populate = true)
        where TEnum : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(dropDown);
        return BindingSelectionEndpoint.ForEnum(
            dropDown,
            Gtk.DropDown.SelectedPropertyDefinition,
            Gtk.DropDown.ModelPropertyDefinition,
            format,
            populate);
    }

    /// <summary>
    /// Creates a two-way <see cref="BindingEndpoint{TItem}"/> over a <see cref="Gtk.DropDown"/> backed by <paramref name="items"/>.
    /// </summary>
    public static BindingEndpoint<TItem?> AsSelection<TItem>(
        this Gtk.DropDown dropDown,
        IReadOnlyList<TItem> items,
        Func<TItem, string>? format = null,
        IEqualityComparer<TItem>? comparer = null,
        bool populate = true)
    {
        ArgumentNullException.ThrowIfNull(dropDown);
        ArgumentNullException.ThrowIfNull(items);
        return BindingSelectionEndpoint.ForItems(
            dropDown,
            Gtk.DropDown.SelectedPropertyDefinition,
            Gtk.DropDown.ModelPropertyDefinition,
            items,
            format,
            comparer,
            populate);
    }

    /// <summary>
    /// Creates a two-way <see cref="BindingEndpoint{TItem}"/> over a <see cref="Gtk.DropDown"/> whose model contains <see cref="CollectionRow"/> entries.
    /// </summary>
    public static BindingEndpoint<TItem?> AsSelection<TItem>(
        this Gtk.DropDown dropDown,
        IEqualityComparer<TItem>? comparer = null)
        where TItem : class
    {
        ArgumentNullException.ThrowIfNull(dropDown);
        return BindingSelectionEndpoint.ForCollectionModel(
            dropDown,
            Gtk.DropDown.SelectedPropertyDefinition,
            Gtk.DropDown.SelectedItemPropertyDefinition,
            Gtk.DropDown.ModelPropertyDefinition,
            comparer);
    }
}

/// <summary>Shared selection endpoint adapters for native list-selected controls.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class BindingSelectionEndpoint
{
    public static BindingEndpoint<TEnum> ForEnum<TControl, TEnum>(
        TControl control,
        GObject.Property<uint, TControl> selectedProperty,
        GObject.Property<Gio.ListModel, TControl> modelProperty,
        Func<TEnum, string>? format = null,
        bool populate = true)
        where TControl : GObject.Object
        where TEnum : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(selectedProperty);
        ArgumentNullException.ThrowIfNull(modelProperty);

        var values = Enum.GetValues<TEnum>();
        if (populate)
            EnsureStringList(control, modelProperty, values.Select(v => format?.Invoke(v) ?? v.ToString()).ToArray());

        var selectedEndpoint = BindingEndpoint<uint>.ForNativeProperty(control, selectedProperty);
        return new BindingEndpoint<TEnum>(
            () =>
            {
                var index = selectedEndpoint.Read();
                return index < (uint)values.Length ? values[(int)index] : default;
            },
            value =>
            {
                var comparer = EqualityComparer<TEnum>.Default;
                for (var i = 0; i < values.Length; i++)
                {
                    if (comparer.Equals(values[i], value))
                    {
                        selectedEndpoint.Write!((uint)i);
                        return;
                    }
                }
                selectedEndpoint.Write!(Gtk.Constants.INVALID_LIST_POSITION);
            },
            selectedEndpoint.Subscribe);
    }

    public static BindingEndpoint<TItem?> ForItems<TControl, TItem>(
        TControl control,
        GObject.Property<uint, TControl> selectedProperty,
        GObject.Property<Gio.ListModel, TControl> modelProperty,
        IReadOnlyList<TItem> items,
        Func<TItem, string>? format = null,
        IEqualityComparer<TItem>? comparer = null,
        bool populate = true)
        where TControl : GObject.Object
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(selectedProperty);
        ArgumentNullException.ThrowIfNull(modelProperty);
        ArgumentNullException.ThrowIfNull(items);

        var snapshot = items.ToArray();
        var itemComparer = comparer ?? EqualityComparer<TItem>.Default;
        if (populate)
            EnsureStringList(control, modelProperty, snapshot.Select(item => format?.Invoke(item) ?? item?.ToString() ?? string.Empty).ToArray());

        var selectedEndpoint = BindingEndpoint<uint>.ForNativeProperty(control, selectedProperty);
        return new BindingEndpoint<TItem?>(
            () =>
            {
                var index = selectedEndpoint.Read();
                return index < (uint)snapshot.Length ? snapshot[(int)index] : default;
            },
            value =>
            {
                if (value is null)
                {
                    selectedEndpoint.Write!(Gtk.Constants.INVALID_LIST_POSITION);
                    return;
                }
                for (var i = 0; i < snapshot.Length; i++)
                {
                    if (itemComparer.Equals(snapshot[i], value))
                    {
                        selectedEndpoint.Write!((uint)i);
                        return;
                    }
                }
                selectedEndpoint.Write!(Gtk.Constants.INVALID_LIST_POSITION);
            },
            selectedEndpoint.Subscribe);
    }

    public static BindingEndpoint<TItem?> ForCollectionModel<TControl, TItem>(
        TControl control,
        GObject.Property<uint, TControl> selectedProperty,
        GObject.Property<GObject.Object?, TControl> selectedItemProperty,
        GObject.Property<Gio.ListModel, TControl> modelProperty,
        IEqualityComparer<TItem>? comparer = null)
        where TControl : GObject.Object
        where TItem : class
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(selectedProperty);
        ArgumentNullException.ThrowIfNull(selectedItemProperty);
        ArgumentNullException.ThrowIfNull(modelProperty);

        var itemComparer = comparer ?? EqualityComparer<TItem>.Default;
        var selectedEndpoint = BindingEndpoint<uint>.ForNativeProperty(control, selectedProperty);
        return new BindingEndpoint<TItem?>(
            () => selectedItemProperty.Get(control) is CollectionRow row && row.Item is TItem item ? item : null,
            value =>
            {
                if (value is null)
                {
                    selectedEndpoint.Write!(Gtk.Constants.INVALID_LIST_POSITION);
                    return;
                }
                var model = modelProperty.Get(control);
                if (model is null)
                {
                    selectedEndpoint.Write!(Gtk.Constants.INVALID_LIST_POSITION);
                    return;
                }
                var count = model.GetNItems();
                for (uint i = 0; i < count; i++)
                {
                    if (model.GetObject(i) is CollectionRow row && row.Item is TItem candidate && itemComparer.Equals(candidate, value))
                    {
                        selectedEndpoint.Write!(i);
                        return;
                    }
                }
                selectedEndpoint.Write!(Gtk.Constants.INVALID_LIST_POSITION);
            },
            selectedEndpoint.Subscribe);
    }

    private static void EnsureStringList<TControl>(
        TControl control,
        GObject.Property<Gio.ListModel, TControl> modelProperty,
        string[] labels)
        where TControl : GObject.Object
    {
        if (modelProperty.Get(control) is Gtk.StringList existing && MatchesLabels(existing, labels))
            return;
        var next = Gtk.StringList.New(labels);
        modelProperty.Set(control, next);
    }

    private static bool MatchesLabels(Gtk.StringList list, string[] labels)
    {
        var count = list.GetNItems();
        if (count != (uint)labels.Length)
            return false;
        for (uint i = 0; i < count; i++)
        {
            if (!string.Equals(list.GetString(i), labels[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
