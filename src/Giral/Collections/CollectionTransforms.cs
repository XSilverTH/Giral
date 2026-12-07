namespace Giral;

/// <summary>Creates native GTK filter and sorter models over collection rows.</summary>
public static class CollectionTransforms
{
    /// <summary>Filters collection rows. Reused rows whose filter keys change require explicit filter invalidation.</summary>
    /// <remarks>Call <c>GetFilter().Changed(Gtk.FilterChange.Different)</c> after changing a filter key on a reused row.</remarks>
    public static Gtk.FilterListModel Filter<T>(Gio.ListModel source, Func<T, bool> accept, LifetimeScope lifetime)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(accept);
        ArgumentNullException.ThrowIfNull(lifetime);
        if (!lifetime.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
        lifetime.VerifyAccess();

        var relay = new FilterRelay<T>(lifetime, accept);
        var filter = Gtk.CustomFilter.New(relay.Invoke);
        var model = Gtk.FilterListModel.New(source, filter);
        lifetime.OnRetire(() =>
        {
            relay.Detach();
            List<Exception>? errors = null;
            try { model.SetFilter(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { model.SetModel(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
            if (errors is { Count: 1 }) throw errors[0];
            if (errors is { Count: > 1 }) throw new AggregateException(errors);
        });
        return model;
    }

    /// <summary>Filters collection rows using a native GTK filter.</summary>
    public static Gtk.FilterListModel Filter(Gio.ListModel source, Gtk.Filter filter, LifetimeScope lifetime)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(lifetime);
        if (!lifetime.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
        lifetime.VerifyAccess();

        var model = Gtk.FilterListModel.New(source, filter);
        lifetime.OnRetire(() =>
        {
            List<Exception>? errors = null;
            try { model.SetFilter(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { model.SetModel(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
            if (errors is { Count: 1 }) throw errors[0];
            if (errors is { Count: > 1 }) throw new AggregateException(errors);
        });
        return model;
    }

    /// <summary>Sorts collection rows. Reused rows whose sort keys change require explicit sorter invalidation.</summary>
    /// <remarks>Call <c>GetSorter().Changed(Gtk.SorterChange.Different)</c> after changing a sort key on a reused row.</remarks>
    public static Gtk.SortListModel Sort<T>(Gio.ListModel source, Comparison<T> compare, LifetimeScope lifetime)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(compare);
        ArgumentNullException.ThrowIfNull(lifetime);
        if (!lifetime.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
        lifetime.VerifyAccess();

        var relay = new SortRelay<T>(lifetime, compare);
        var sorter = Gtk.CustomSorter.New<CollectionRow>(relay.Invoke);
        var model = Gtk.SortListModel.New(source, sorter);
        lifetime.OnRetire(() =>
        {
            relay.Detach();
            List<Exception>? errors = null;
            try { model.SetSorter(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { model.SetModel(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
            if (errors is { Count: 1 }) throw errors[0];
            if (errors is { Count: > 1 }) throw new AggregateException(errors);
        });
        return model;
    }

    /// <summary>Sorts collection rows using a native GTK sorter.</summary>
    public static Gtk.SortListModel Sort(Gio.ListModel source, Gtk.Sorter sorter, LifetimeScope lifetime)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sorter);
        ArgumentNullException.ThrowIfNull(lifetime);
        if (!lifetime.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
        lifetime.VerifyAccess();

        var model = Gtk.SortListModel.New(source, sorter);
        lifetime.OnRetire(() =>
        {
            List<Exception>? errors = null;
            try { model.SetSorter(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
            try { model.SetModel(null); } catch (Exception ex) { (errors ??= []).Add(ex); }
            if (errors is { Count: 1 }) throw errors[0];
            if (errors is { Count: > 1 }) throw new AggregateException(errors);
        });
        return model;
    }

    internal static Gtk.CustomSorter CreateSorter<T>(Comparison<T> compare, LifetimeScope lifetime, out Action detach)
        where T : class
    {
        var relay = new SortRelay<T>(lifetime, compare);
        detach = relay.Detach;
        return Gtk.CustomSorter.New<CollectionRow>(relay.Invoke);
    }

    internal static Gtk.CustomFilter CreateFilter<T>(Func<T, bool> accept, LifetimeScope lifetime, out Action detach)
        where T : class
    {
        var relay = new FilterRelay<T>(lifetime, accept);
        detach = relay.Detach;
        return Gtk.CustomFilter.New(relay.Invoke);
    }

    private sealed class FilterRelay<T>(LifetimeScope owner, Func<T, bool> predicate)
        where T : class
    {
        private LifetimeScope? owner = owner;
        private Func<T, bool>? predicate = predicate;

        public bool Invoke(GObject.Object item)
        {
            var activeOwner = owner;
            var activePredicate = predicate;
            try
            {
                if (activeOwner is null || activePredicate is null || item is not CollectionRow row || row.Item is not T value)
                    return false;
                return activePredicate(value);
            }
            catch (Exception error)
            {
                if (activeOwner is not null)
                    activeOwner.Report(error, ErrorSubsystem.Collection, "Filter");
                else
                    ErrorReporter.ReportUnhandled(error, ErrorSubsystem.Collection, "Filter");
                return false;
            }
        }

        public void Detach()
        {
            predicate = null;
            owner = null;
        }
    }

    private sealed class SortRelay<T>(LifetimeScope owner, Comparison<T> comparison)
        where T : class
    {
        private LifetimeScope? owner = owner;
        private Comparison<T>? comparison = comparison;

        public int Invoke(CollectionRow left, CollectionRow right)
        {
            var activeOwner = owner;
            var activeComparison = comparison;
            try
            {
                if (activeOwner is null || activeComparison is null || left.Item is not T leftValue || right.Item is not T rightValue)
                    return 0;
                return activeComparison(leftValue, rightValue);
            }
            catch (Exception error)
            {
                if (activeOwner is not null)
                    activeOwner.Report(error, ErrorSubsystem.Collection, "Sort");
                else
                    ErrorReporter.ReportUnhandled(error, ErrorSubsystem.Collection, "Sort");
                return 0;
            }
        }

        public void Detach()
        {
            comparison = null;
            owner = null;
        }
    }
}
