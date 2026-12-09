namespace Giral;

/// <summary>Describes where a dragged collection item would be inserted relative to a hovered target row.</summary>
public enum ReorderDropPlacement
{
    None = 0,
    Before = 1,
    After = 2
}

/// <summary>Describes live drop-target feedback for a hovered collection row.</summary>
public sealed record ReorderDropTargetInfo(
    Gtk.Widget RowWidget,
    int DisplayIndex,
    ReorderDropPlacement Placement);

/// <summary>Controls how drag-and-drop reordering behaves when filter or sort transforms are active.</summary>
public enum FilteredReorderBehavior
{
    /// <summary>
    /// Disables drag-and-drop reordering while a sort transform is active (because sorting controls visual order),
    /// and translates before/after target rows into exact source indices when only a filter is active.
    /// </summary>
    DisabledWhenSorted = 0,

    /// <summary>Disables drag-and-drop reordering whenever any filter or sort transform is active.</summary>
    DisabledWhenTransformed = 1,

    /// <summary>Allows drag-and-drop reordering even when filtered or sorted, resolving target rows to source indices.</summary>
    AlwaysAllow = 2
}

/// <summary>Configures native GTK drag-and-drop reordering for bound collections.</summary>
public sealed record ReorderOptions
{
    /// <summary>
    /// Optional selector that returns the explicit drag-handle widget inside an item's root widget.
    /// When omitted, <see cref="ItemContext.DragHandle"/> (set via <see cref="ItemContext.SetDragHandle"/>)
    /// is used if provided; otherwise dragging starts from non-interactive regions of the item root widget.
    /// </summary>
    public Func<Gtk.Widget, Gtk.Widget?>? DragHandleSelector { get; init; }

    /// <summary>Orientation used to split a target row into Before/After drop halves. Defaults to Vertical.</summary>
    public Gtk.Orientation Orientation { get; init; } = Gtk.Orientation.Vertical;

    /// <summary>CSS class added to the dragged row while a drag is in progress. Set to null to disable.</summary>
    public string? DraggingCssClass { get; init; } = "giral-dragging";

    /// <summary>CSS class added to a target row when hovering in its Before half. Set to null to disable.</summary>
    public string? DropBeforeCssClass { get; init; } = "giral-drop-before";

    /// <summary>CSS class added to a target row when hovering in its After half. Set to null to disable.</summary>
    public string? DropAfterCssClass { get; init; } = "giral-drop-after";

    /// <summary>Whether to render a native <see cref="Gtk.WidgetPaintable"/> drag preview of the row. Defaults to true.</summary>
    public bool ShowDragPreview { get; init; } = true;

    /// <summary>Optional native hook to customize the drag icon when dragging begins.</summary>
    public Action<Gtk.Widget, Gtk.DragSource, Gdk.Drag>? ConfigureDragIcon { get; init; }

    /// <summary>Optional callback invoked when drop-target feedback changes (Before, After, or None).</summary>
    public Action<ReorderDropTargetInfo>? OnDropFeedbackChanged { get; init; }

    /// <summary>Controls reordering availability when filter or sort transforms are active.</summary>
    public FilteredReorderBehavior TransformBehavior { get; init; } = FilteredReorderBehavior.DisabledWhenSorted;
}

internal static class ReorderMath
{
    internal static ReorderDropPlacement ComputePlacement(
        double x,
        double y,
        double width,
        double height,
        Gtk.Orientation orientation)
    {
        if (orientation == Gtk.Orientation.Horizontal)
        {
            if (width <= 0)
                return ReorderDropPlacement.Before;
            return x < width * 0.5 ? ReorderDropPlacement.Before : ReorderDropPlacement.After;
        }

        if (height <= 0)
            return ReorderDropPlacement.Before;
        return y < height * 0.5 ? ReorderDropPlacement.Before : ReorderDropPlacement.After;
    }

    internal static int ComputeMoveDestinationIndex(
        int fromSourceIndex,
        int targetSourceIndex,
        ReorderDropPlacement placement,
        int sourceCount)
    {
        if (fromSourceIndex < 0 || targetSourceIndex < 0 ||
            fromSourceIndex >= sourceCount || targetSourceIndex >= sourceCount ||
            fromSourceIndex == targetSourceIndex ||
            placement == ReorderDropPlacement.None)
        {
            return fromSourceIndex;
        }

        var destination = placement == ReorderDropPlacement.Before
            ? (fromSourceIndex < targetSourceIndex ? targetSourceIndex - 1 : targetSourceIndex)
            : (fromSourceIndex < targetSourceIndex ? targetSourceIndex : targetSourceIndex + 1);

        return Math.Clamp(destination, 0, sourceCount - 1);
    }
}
