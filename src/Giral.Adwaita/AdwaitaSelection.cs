namespace Giral.Adwaita;

/// <summary>Extension methods for binding typed selections and enums on Libadwaita controls.</summary>
public static class AdwaitaSelectionExtensions
{
    /// <summary>
    /// Creates a two-way <see cref="BindingEndpoint{TEnum}"/> over an <see cref="Adw.ComboRow"/>.
    /// When <paramref name="populate"/> is <c>true</c>, the combo row model is populated with <typeparamref name="TEnum"/> values.
    /// </summary>
    public static BindingEndpoint<TEnum> AsEnum<TEnum>(
        this Adw.ComboRow row,
        Func<TEnum, string>? format = null,
        bool populate = true)
        where TEnum : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(row);
        return BindingSelectionEndpoint.ForEnum(
            row,
            Adw.ComboRow.SelectedPropertyDefinition,
            Adw.ComboRow.ModelPropertyDefinition,
            format,
            populate);
    }

    /// <summary>
    /// Creates a two-way <see cref="BindingEndpoint{TItem}"/> over an <see cref="Adw.ComboRow"/> backed by <paramref name="items"/>.
    /// </summary>
    public static BindingEndpoint<TItem?> AsSelection<TItem>(
        this Adw.ComboRow row,
        IReadOnlyList<TItem> items,
        Func<TItem, string>? format = null,
        IEqualityComparer<TItem>? comparer = null,
        bool populate = true)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(items);
        return BindingSelectionEndpoint.ForItems(
            row,
            Adw.ComboRow.SelectedPropertyDefinition,
            Adw.ComboRow.ModelPropertyDefinition,
            items,
            format,
            comparer,
            populate);
    }

    /// <summary>
    /// Creates a two-way <see cref="BindingEndpoint{TItem}"/> over an <see cref="Adw.ComboRow"/> whose model contains <see cref="CollectionRow"/> entries.
    /// </summary>
    public static BindingEndpoint<TItem?> AsSelection<TItem>(
        this Adw.ComboRow row,
        IEqualityComparer<TItem>? comparer = null)
        where TItem : class
    {
        ArgumentNullException.ThrowIfNull(row);
        return BindingSelectionEndpoint.ForCollectionModel(
            row,
            Adw.ComboRow.SelectedPropertyDefinition,
            Adw.ComboRow.SelectedItemPropertyDefinition,
            Adw.ComboRow.ModelPropertyDefinition,
            comparer);
    }
}
