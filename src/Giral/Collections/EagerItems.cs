namespace Giral;

/// <summary>Attaches every item in a native collection model to an eager GTK container.</summary>
public static class EagerItems
{
    public static IDisposable Attach<T, TKey, TWidget>(
        Gtk.Box target,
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
        Gtk.Box target,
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
        return AttachCore(model, template, owner, dispatcher, target.Append, target.Remove);
    }

    public static IDisposable Attach<T, TKey, TWidget>(
        Gtk.Box target,
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        LifetimeScope owner)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(target);
        return AttachCore(model, template, owner, UiDispatcher.TryFromCurrentSynchronizationContext(), target.Append, target.Remove);
    }

    public static IDisposable Attach<T, TKey, TWidget>(
        Gtk.ListBox target,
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
        Gtk.ListBox target,
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        LifetimeScope owner,
        IUiDispatcher dispatcher)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        return AttachListBoxCore(target, model, template, owner, dispatcher);
    }

    public static IDisposable Attach<T, TKey, TWidget>(
        Gtk.ListBox target,
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        LifetimeScope owner)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget =>
        AttachListBoxCore(target, model, template, owner, UiDispatcher.TryFromCurrentSynchronizationContext());

    private static IDisposable AttachListBoxCore<T, TKey, TWidget>(
        Gtk.ListBox target,
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        LifetimeScope owner,
        IUiDispatcher? dispatcher)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(target);
        var rows = new System.Runtime.CompilerServices.ConditionalWeakTable<TWidget, Gtk.ListBoxRow>();
        void Append(TWidget widget)
        {
            var row = rows.GetValue(widget, child =>
            {
                var listRow = Gtk.ListBoxRow.New();
                listRow.SetChild(child);
                return listRow;
            });
            target.Append(row);
        }
        void Remove(TWidget widget)
        {
            if (rows.TryGetValue(widget, out var row))
                target.Remove(row);
        }

        var attachment = AttachCore(model, template, owner, dispatcher, Append, Remove);
        var release = owner.OnRetire(attachment.Dispose);
        return new Subscription(() =>
        {
            release.Dispose();
            attachment.Dispose();
        });
    }

    /// <summary>Attaches item roots through the supplied container-specific mount operations.</summary>
    public static IDisposable Attach<T, TKey, TWidget>(
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        LifetimeScope owner,
        Action<TWidget> append,
        Action<TWidget> remove)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget =>
        AttachCore(model, template, owner, UiDispatcher.TryFromCurrentSynchronizationContext(), append, remove);

    /// <summary>Attaches item roots through the supplied container-specific mount operations.</summary>
    public static IDisposable Attach<T, TKey, TWidget>(
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        LifetimeScope owner,
        IUiDispatcher dispatcher,
        Action<TWidget> append,
        Action<TWidget> remove)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        return AttachCore(model, template, owner, dispatcher, append, remove);
    }

    private static IDisposable AttachCore<T, TKey, TWidget>(
        CollectionModel<T, TKey> model,
        ItemTemplate<T, TWidget> template,
        LifetimeScope owner,
        IUiDispatcher? dispatcher,
        Action<TWidget> append,
        Action<TWidget> remove)
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(template.Create);
        ArgumentNullException.ThrowIfNull(template.Bind);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(append);
        ArgumentNullException.ThrowIfNull(remove);
        if (!owner.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));

        var attachment = new Attachment<T, TKey, TWidget>(model, template, owner, dispatcher, append, remove);
        attachment.Initialize();
        return attachment;
    }

    private sealed class Attachment<T, TKey, TWidget> : IDisposable
        where T : class
        where TKey : notnull
        where TWidget : Gtk.Widget
    {
        private readonly CollectionModel<T, TKey> model;
        private readonly ItemTemplate<T, TWidget> template;
        private readonly LifetimeScope owner;
        private readonly IUiDispatcher? dispatcher;
        private readonly Action<TWidget> append;
        private readonly Action<TWidget> remove;
        private readonly List<Entry> entries = new();
        private IDisposable? release;
        private bool disposed;

        internal Attachment(CollectionModel<T, TKey> model, ItemTemplate<T, TWidget> template,
            LifetimeScope owner, IUiDispatcher? dispatcher, Action<TWidget> append, Action<TWidget> remove)
        {
            this.model = model;
            this.template = template;
            this.owner = owner;
            this.dispatcher = dispatcher;
            this.append = append;
            this.remove = remove;
        }

        internal void Initialize()
        {
            model.Store.OnItemsChanged += OnItemsChanged;
            release = owner.OnRetire(Dispose);
            try { Reconcile(); }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void OnItemsChanged(Gio.ListModel sender, Gio.ListModel.ItemsChangedSignalArgs args)
        {
            if (disposed) return;
            try { Reconcile(); }
            catch (Exception error) { owner.Report(error, ErrorSubsystem.Collection, "ItemsChanged"); }
        }

        private void Reconcile()
        {
            owner.VerifyAccess();
            var store = model.Store;
            var count = checked((int)store.GetNItems());
            var desired = new CollectionRow[count];
            for (var i = 0; i < count; i++)
                desired[i] = store.GetObject((uint)i) as CollectionRow
                    ?? throw new InvalidOperationException("The collection model contains an unexpected native item.");

            var desiredSet = new HashSet<CollectionRow>(desired, ReferenceEqualityComparer.Instance);
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                var entry = entries[i];
                if (desiredSet.Contains(entry.Row)) continue;
                remove(entry.Widget);
                entries.RemoveAt(i);
                entry.Row.Changed -= entry.Changed;
                entry.DisposeBinding(owner);
            }

            for (var i = 0; i < desired.Length; i++)
            {
                var row = desired[i];
                if (entries.FindIndex(entry => ReferenceEquals(entry.Row, row)) >= 0)
                    continue;
                entries.Insert(i, CreateEntry(row, (uint)i));
            }

            var firstMismatch = 0;
            while (firstMismatch < desired.Length &&
                   ReferenceEquals(entries[firstMismatch].Row, desired[firstMismatch]))
                firstMismatch++;
            if (firstMismatch < desired.Length)
            {
                for (var i = firstMismatch; i < entries.Count; i++)
                    remove(entries[i].Widget);
                var ordered = new Entry[desired.Length - firstMismatch];
                for (var i = firstMismatch; i < desired.Length; i++)
                    ordered[i - firstMismatch] = entries.First(entry => ReferenceEquals(entry.Row, desired[i]));
                entries.RemoveRange(firstMismatch, entries.Count - firstMismatch);
                foreach (var entry in ordered)
                {
                    append(entry.Widget);
                    entries.Add(entry);
                }
            }

            for (var i = 0; i < entries.Count; i++)
                entries[i].Position = (uint)i;
        }

        private Entry CreateEntry(CollectionRow row, uint position)
        {
            var widget = template.Create() ?? throw new InvalidOperationException("The item template returned a null widget.");
            var entry = new Entry(row, widget) { Position = position };
            entry.Changed = () => Rebind(entry);
            row.Changed += entry.Changed;
            try { entry.Bind(template, owner, dispatcher); }
            catch
            {
                row.Changed -= entry.Changed;
                entry.DisposeBinding(owner);
                throw;
            }
            return entry;
        }

        private void Rebind(Entry entry)
        {
            if (disposed || !owner.IsActive) return;
            try { entry.Bind(template, owner, dispatcher); }
            catch (Exception error) { owner.Report(error, ErrorSubsystem.Collection, "ItemChanged"); }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            List<Exception>? errors = null;
            try { model.Store.OnItemsChanged -= OnItemsChanged; }
            catch (Exception ex) { (errors ??= []).Add(ex); }
            try { release?.Dispose(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
            release = null;
            foreach (var entry in entries)
            {
                try { remove(entry.Widget); } catch (Exception ex) { (errors ??= []).Add(ex); }
                try { entry.Row.Changed -= entry.Changed; } catch (Exception ex) { (errors ??= []).Add(ex); }
                try { entry.DisposeBinding(owner); } catch (Exception ex) { (errors ??= []).Add(ex); }
            }
            entries.Clear();
            if (errors is { Count: 1 }) throw errors[0];
            if (errors is { Count: > 1 }) throw new AggregateException(errors);
        }

        private sealed class Entry(CollectionRow row, TWidget widget)
        {
            private LifetimeScope? binding;
            private ItemContext<T>? context;
            internal CollectionRow Row { get; } = row;
            internal TWidget Widget { get; } = widget;
            internal uint Position { get; set; }
            internal Action? Changed { get; set; }

            internal void Bind(ItemTemplate<T, TWidget> template, LifetimeScope owner, IUiDispatcher? dispatcher)
            {
                DisposeBinding(owner);
                var item = Row.Item as T ?? throw new InvalidOperationException("The collection row contains an unexpected item type.");
                binding = owner.CreateChild();
                var activeDispatcher = dispatcher ?? UiDispatcher.TryFromCurrentSynchronizationContext();
                context = new ItemContext<T>(item, () => Position, binding, activeDispatcher);
                context.BeginBindBatch();
                try
                {
                    template.Bind(Widget, context);
                    context.EndBindBatch();
                }
                catch
                {
                    DisposeBinding(owner);
                    throw;
                }
            }

            internal void DisposeBinding(LifetimeScope owner)
            {
                context?.Clear();
                context = null;
                var current = binding;
                binding = null;
                current?.Retire();
            }
        }
    }
    private sealed class Subscription(Action dispose) : IDisposable
    {
        private Action? dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref dispose, null)?.Invoke();
    }
}
