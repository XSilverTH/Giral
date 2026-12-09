using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Giral;

internal interface IItemsSurfaceFactory
{
    ICollectionSurfaceAdapter<T> CreateAdapter<T>(ItemsBindingConfiguration<T> config) where T : class;
}

internal sealed class ListViewSurfaceFactory(Gtk.ListView target) : IItemsSurfaceFactory
{
    public ICollectionSurfaceAdapter<T> CreateAdapter<T>(ItemsBindingConfiguration<T> config) where T : class =>
        new ListViewSurfaceAdapter<T>(target);
}

internal sealed class GridViewSurfaceFactory(Gtk.GridView target) : IItemsSurfaceFactory
{
    public ICollectionSurfaceAdapter<T> CreateAdapter<T>(ItemsBindingConfiguration<T> config) where T : class =>
        new GridViewSurfaceAdapter<T>(target);
}

internal sealed class ColumnViewSurfaceFactory(Gtk.ColumnView target) : IItemsSurfaceFactory
{
    public ICollectionSurfaceAdapter<T> CreateAdapter<T>(ItemsBindingConfiguration<T> config) where T : class =>
        new ColumnViewSurfaceAdapter<T>(target, config.Columns);
}

internal sealed class BoxSurfaceFactory(Gtk.Box target) : IItemsSurfaceFactory
{
    public ICollectionSurfaceAdapter<T> CreateAdapter<T>(ItemsBindingConfiguration<T> config) where T : class =>
        new EagerSurfaceAdapter<T>(new ContainerItemsSurface(target, target.Append, target.Remove, target.ReorderChildAfter));
}

internal sealed class ListBoxSurfaceFactory(Gtk.ListBox target) : IItemsSurfaceFactory
{
    public ICollectionSurfaceAdapter<T> CreateAdapter<T>(ItemsBindingConfiguration<T> config) where T : class =>
        new EagerSurfaceAdapter<T>(target);
}

internal sealed class FlowBoxSurfaceFactory(Gtk.FlowBox target) : IItemsSurfaceFactory
{
    public ICollectionSurfaceAdapter<T> CreateAdapter<T>(ItemsBindingConfiguration<T> config) where T : class =>
        new EagerSurfaceAdapter<T>(target);
}

internal sealed class CustomSurfaceFactory(IItemsSurface target) : IItemsSurfaceFactory
{
    public ICollectionSurfaceAdapter<T> CreateAdapter<T>(ItemsBindingConfiguration<T> config) where T : class =>
        target switch
        {
            ContainerItemsSurface container => new EagerSurfaceAdapter<T>(container),
            _ => throw new NotSupportedException($"Unsupported items surface type '{target.GetType().FullName}'.")
        };
}

/// <summary>Represents a bound collection target awaiting its <c>ItemsSource</c> declaration.</summary>
public class ItemsBindingTarget
{
    internal ItemsBindingTarget(BindingScope scope, ViewContext context, IItemsSurfaceFactory surfaceFactory)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Context = context ?? throw new ArgumentNullException(nameof(context));
        SurfaceFactory = surfaceFactory ?? throw new ArgumentNullException(nameof(surfaceFactory));
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public BindingScope Scope { get; }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public ViewContext Context { get; }

    internal IItemsSurfaceFactory SurfaceFactory { get; }

    public ItemsBindingBuilder<T> ItemsSource<T>(ObservableCollection<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public ItemsBindingBuilder<T> ItemsSource<T>(IReadOnlyList<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public ItemsBindingBuilder<T> ItemsSource<T>(IEnumerable<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public ItemsBindingBuilder<T> ItemsSource<T>(BindingEndpoint<IEnumerable<T>> source) where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        return CreateEndpointItemsSource<IEnumerable<T>, T>(source);
    }

    public ItemsBindingBuilder<T> ItemsSource<T>(BindingEndpoint<IReadOnlyList<T>> source) where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        return CreateEndpointItemsSource<IReadOnlyList<T>, T>(source);
    }

    public ItemsBindingBuilder<T> ItemsSource<T>(BindingEndpoint<ObservableCollection<T>> source) where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        return CreateEndpointItemsSource<ObservableCollection<T>, T>(source);
    }

    public ItemsBindingBuilder<T> ItemsSource<TSourceObj, T>(
        TSourceObj source,
        Func<TSourceObj, IEnumerable<T>> selector) where T : class
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"ItemsSource selector for '{typeof(TSourceObj).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example model => model.Items) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T> or collection instance.");
    }

    public ItemsBindingBuilder<T> ItemsSource<T, TKey>(CollectionModel<T, TKey> model)
        where T : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(model);
        var builder = new ItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.ExternalModel = model;
        return builder;
    }

    public ItemsBindingBuilder<T> ItemsSource<T, TKey>(PagedItems<T, TKey> pager)
        where T : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pager);
        var builder = new ItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.ExternalModel = pager.Model;
        builder.Configuration.ExternalIncremental = new IncrementalCollectionState(
            pager,
            pager.LoadMoreAsync,
            pager.TriggerLoadMore,
            pager.Reset,
            () => pager.Offset,
            () => pager.HasMore,
            () => pager.IsLoading,
            () => pager.CanLoadMore,
            () => pager.Error,
            () => pager.ErrorMessage,
            () => pager.HasError,
            () => pager.State);
        return builder;
    }

    public ItemsBindingBuilder<T> ItemsSource<T, TKey, TCursor>(CursorPagedItems<T, TKey, TCursor> pager)
        where T : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pager);
        var builder = new ItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.ExternalModel = pager.Model;
        builder.Configuration.ExternalIncremental = pager.CreateState();
        return builder;
    }

    public ItemsBindingBuilder<T> IncrementalLoading<T>(
        Func<int, int, CancellationToken, Task<PagedItemsPage<T>>> fetch,
        int pageSize = 40,
        int prefetchThreshold = 8,
        bool loadInitialPage = true) where T : class
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var builder = new ItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.IncrementalLoading(fetch, pageSize, prefetchThreshold, loadInitialPage);
        return builder;
    }

    public ItemsBindingBuilder<T> IncrementalLoading<T, TCursor>(
        Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch,
        int prefetchThreshold = 8,
        bool loadInitialPage = true,
        CursorPaginationOptions<TCursor>? options = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var builder = new ItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.IncrementalLoading(fetch, prefetchThreshold, loadInitialPage, options);
        return builder;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public ItemsBindingBuilder<T> CreateEndpointItemsSource<TCollection, T>(BindingEndpoint<TCollection> source)
        where TCollection : IEnumerable<T>
        where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        var builder = new ItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.SourceConnector = (lifetime, dispatcher, apply) =>
            Binding.Connect(lifetime, dispatcher, source, BindingEndpoint<TCollection>.WriteOnly(value => apply(value)), new());
        return builder;
    }
}

/// <summary>Represents a bound collection target with an implicit ViewModel source.</summary>
public class ItemsBindingTarget<TSource> : ItemsBindingTarget
{
    internal ItemsBindingTarget(BindingScope<TSource> scope, ViewContext context, IItemsSurfaceFactory surfaceFactory)
        : base(scope.Scope, context, surfaceFactory)
    {
        Source = scope.Source;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public TSource Source { get; }

    public ItemsBindingBuilder<TSource, T> ItemsSource<T>(Func<TSource, IEnumerable<T>> selector) where T : class
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"ItemsSource selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.Items) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T> or collection instance.");
    }

    public new ItemsBindingBuilder<TSource, T> ItemsSource<T>(ObservableCollection<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public new ItemsBindingBuilder<TSource, T> ItemsSource<T>(IReadOnlyList<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public new ItemsBindingBuilder<TSource, T> ItemsSource<T>(IEnumerable<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public new ItemsBindingBuilder<TSource, T> ItemsSource<T>(BindingEndpoint<IEnumerable<T>> source) where T : class =>
        CreateEndpointItemsSource<IEnumerable<T>, T>(source);

    public new ItemsBindingBuilder<TSource, T> ItemsSource<T>(BindingEndpoint<IReadOnlyList<T>> source) where T : class =>
        CreateEndpointItemsSource<IReadOnlyList<T>, T>(source);

    public new ItemsBindingBuilder<TSource, T> ItemsSource<T>(BindingEndpoint<ObservableCollection<T>> source) where T : class =>
        CreateEndpointItemsSource<ObservableCollection<T>, T>(source);

    public new ItemsBindingBuilder<TSource, T> ItemsSource<T, TKey, TCursor>(CursorPagedItems<T, TKey, TCursor> pager)
        where T : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pager);
        var builder = new ItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.ExternalModel = pager.Model;
        builder.Configuration.ExternalIncremental = pager.CreateState();
        return builder;
    }

    public new ItemsBindingBuilder<TSource, T> IncrementalLoading<T>(
        Func<int, int, CancellationToken, Task<PagedItemsPage<T>>> fetch,
        int pageSize = 40,
        int prefetchThreshold = 8,
        bool loadInitialPage = true) where T : class
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var builder = new ItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.IncrementalLoading(fetch, pageSize, prefetchThreshold, loadInitialPage);
        return builder;
    }

    public new ItemsBindingBuilder<TSource, T> IncrementalLoading<T, TCursor>(
        Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch,
        int prefetchThreshold = 8,
        bool loadInitialPage = true,
        CursorPaginationOptions<TCursor>? options = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var builder = new ItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.IncrementalLoading(fetch, prefetchThreshold, loadInitialPage, options);
        return builder;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public new ItemsBindingBuilder<TSource, T> CreateEndpointItemsSource<TCollection, T>(BindingEndpoint<TCollection> source)
        where TCollection : IEnumerable<T>
        where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        var builder = new ItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.SourceConnector = (lifetime, dispatcher, apply) =>
            Binding.Connect(lifetime, dispatcher, source, BindingEndpoint<TCollection>.WriteOnly(value => apply(value)), new());
        return builder;
    }
}

/// <summary>Represents a bound <see cref="Gtk.ColumnView"/> target awaiting its <c>ItemsSource</c> declaration.</summary>
public sealed class ColumnItemsBindingTarget : ItemsBindingTarget
{
    internal ColumnItemsBindingTarget(BindingScope scope, ViewContext context, Gtk.ColumnView columnView)
        : base(scope, context, new ColumnViewSurfaceFactory(columnView))
    {
    }

    public new ColumnItemsBindingBuilder<T> ItemsSource<T>(ObservableCollection<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ColumnItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public new ColumnItemsBindingBuilder<T> ItemsSource<T>(IReadOnlyList<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ColumnItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public new ColumnItemsBindingBuilder<T> ItemsSource<T>(IEnumerable<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ColumnItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public new ColumnItemsBindingBuilder<T> ItemsSource<T>(BindingEndpoint<IEnumerable<T>> source) where T : class =>
        CreateEndpointItemsSource<IEnumerable<T>, T>(source);

    public new ColumnItemsBindingBuilder<T> ItemsSource<TSourceObj, T>(
        TSourceObj source,
        Func<TSourceObj, IEnumerable<T>> selector) where T : class
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"ItemsSource selector for '{typeof(TSourceObj).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example model => model.Items) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T> or collection instance.");
    }

    public new ColumnItemsBindingBuilder<T> ItemsSource<T, TKey, TCursor>(CursorPagedItems<T, TKey, TCursor> pager)
        where T : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pager);
        var builder = new ColumnItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.ExternalModel = pager.Model;
        builder.Configuration.ExternalIncremental = pager.CreateState();
        return builder;
    }

    public new ColumnItemsBindingBuilder<T> IncrementalLoading<T>(
        Func<int, int, CancellationToken, Task<PagedItemsPage<T>>> fetch,
        int pageSize = 40,
        int prefetchThreshold = 8,
        bool loadInitialPage = true) where T : class
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var builder = new ColumnItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.IncrementalLoading(fetch, pageSize, prefetchThreshold, loadInitialPage);
        return builder;
    }

    public new ColumnItemsBindingBuilder<T> IncrementalLoading<T, TCursor>(
        Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch,
        int prefetchThreshold = 8,
        bool loadInitialPage = true,
        CursorPaginationOptions<TCursor>? options = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var builder = new ColumnItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.IncrementalLoading(fetch, prefetchThreshold, loadInitialPage, options);
        return builder;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public new ColumnItemsBindingBuilder<T> CreateEndpointItemsSource<TCollection, T>(BindingEndpoint<TCollection> source)
        where TCollection : IEnumerable<T>
        where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        var builder = new ColumnItemsBindingBuilder<T>(Scope, Context, SurfaceFactory);
        builder.Configuration.SourceConnector = (lifetime, dispatcher, apply) =>
            Binding.Connect(lifetime, dispatcher, source, BindingEndpoint<TCollection>.WriteOnly(value => apply(value)), new());
        return builder;
    }
}

/// <summary>Represents a bound <see cref="Gtk.ColumnView"/> target with an implicit ViewModel source.</summary>
public sealed class ColumnItemsBindingTarget<TSource> : ItemsBindingTarget<TSource>
{
    internal ColumnItemsBindingTarget(BindingScope<TSource> scope, ViewContext context, Gtk.ColumnView columnView)
        : base(scope, context, new ColumnViewSurfaceFactory(columnView))
    {
    }

    public new ColumnItemsBindingBuilder<TSource, T> ItemsSource<T>(Func<TSource, IEnumerable<T>> selector) where T : class
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"ItemsSource selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.Items) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T> or collection instance.");
    }

    public new ColumnItemsBindingBuilder<TSource, T> ItemsSource<T>(ObservableCollection<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ColumnItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public new ColumnItemsBindingBuilder<TSource, T> ItemsSource<T>(IReadOnlyList<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ColumnItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public new ColumnItemsBindingBuilder<TSource, T> ItemsSource<T>(IEnumerable<T> items) where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new ColumnItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.StaticItems = items;
        return builder;
    }

    public new ColumnItemsBindingBuilder<TSource, T> ItemsSource<T>(BindingEndpoint<IEnumerable<T>> source) where T : class =>
        CreateEndpointItemsSource<IEnumerable<T>, T>(source);

    public new ColumnItemsBindingBuilder<TSource, T> ItemsSource<T, TKey, TCursor>(CursorPagedItems<T, TKey, TCursor> pager)
        where T : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(pager);
        var builder = new ColumnItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.ExternalModel = pager.Model;
        builder.Configuration.ExternalIncremental = pager.CreateState();
        return builder;
    }

    public new ColumnItemsBindingBuilder<TSource, T> IncrementalLoading<T>(
        Func<int, int, CancellationToken, Task<PagedItemsPage<T>>> fetch,
        int pageSize = 40,
        int prefetchThreshold = 8,
        bool loadInitialPage = true) where T : class
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var builder = new ColumnItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.IncrementalLoading(fetch, pageSize, prefetchThreshold, loadInitialPage);
        return builder;
    }

    public new ColumnItemsBindingBuilder<TSource, T> IncrementalLoading<T, TCursor>(
        Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch,
        int prefetchThreshold = 8,
        bool loadInitialPage = true,
        CursorPaginationOptions<TCursor>? options = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var builder = new ColumnItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.IncrementalLoading(fetch, prefetchThreshold, loadInitialPage, options);
        return builder;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public new ColumnItemsBindingBuilder<TSource, T> CreateEndpointItemsSource<TCollection, T>(BindingEndpoint<TCollection> source)
        where TCollection : IEnumerable<T>
        where T : class
    {
        ArgumentNullException.ThrowIfNull(source);
        var builder = new ColumnItemsBindingBuilder<TSource, T>(Scope, Source, Context, SurfaceFactory);
        builder.Configuration.SourceConnector = (lifetime, dispatcher, apply) =>
            Binding.Connect(lifetime, dispatcher, source, BindingEndpoint<TCollection>.WriteOnly(value => apply(value)), new());
        return builder;
    }
}

/// <summary>Fluent configuration base for binding a typed collection to a surface.</summary>
public abstract class ItemsBindingBuilderBase<T, TSelf> : IPendingBinding
    where T : class
    where TSelf : ItemsBindingBuilderBase<T, TSelf>
{
    private readonly BindingScope scope;
    private readonly ViewContext context;
    private readonly IItemsSurfaceFactory surfaceFactory;
    private ItemsBinding<T>? handle;
    private bool cancelled;

    internal ItemsBindingBuilderBase(BindingScope scope, ViewContext context, IItemsSurfaceFactory surfaceFactory)
    {
        this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
        this.context = context ?? throw new ArgumentNullException(nameof(context));
        this.surfaceFactory = surfaceFactory ?? throw new ArgumentNullException(nameof(surfaceFactory));
        scope.EnqueuePending(this);
    }

    internal ItemsBindingConfiguration<T> Configuration { get; } = new();

    [EditorBrowsable(EditorBrowsableState.Never)]
    public BindingScope Scope => scope;

    bool IPendingBinding.IsCommitted => handle is not null || cancelled;

    private TSelf Self => (TSelf)this;

    public TSelf Key<TKey>(Func<T, TKey> keySelector, IEqualityComparer<TKey>? comparer = null)
        where TKey : notnull
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(keySelector);
        Configuration.ModelFactory = lifetime => new CollectionModel<T, TKey>(lifetime, keySelector, comparer);
        return Self;
    }

    public TSelf Template<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>()
        where TView : class, IManagedItemView<T>
    {
        EnsureConfigurable();
        Configuration.ItemTemplate = ItemTemplateSpec<T>.FromView<TView>();
        return Self;
    }

    public TSelf Template<TView>(Func<IServiceProvider, TView> factory)
        where TView : class, IManagedItemView<T>
    {
        EnsureConfigurable();
        Configuration.ItemTemplate = ItemTemplateSpec<T>.FromViewFactory(factory);
        return Self;
    }

    public TSelf Template<TWidget>(Func<TWidget> create, Action<TWidget, ItemContext<T>> bind)
        where TWidget : Gtk.Widget
    {
        EnsureConfigurable();
        Configuration.ItemTemplate = ItemTemplateSpec<T>.FromWidget(create, bind);
        return Self;
    }

    public TSelf Template<TWidget>(ItemTemplate<T, TWidget> template)
        where TWidget : Gtk.Widget
    {
        EnsureConfigurable();
        Configuration.ItemTemplate = ItemTemplateSpec<T>.FromWidgetTemplate(template);
        return Self;
    }

    public TSelf HeaderTemplate<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TView>()
        where TView : class, IManagedItemView<T>
    {
        EnsureConfigurable();
        Configuration.HeaderTemplate = ItemTemplateSpec<T>.FromView<TView>();
        return Self;
    }

    public TSelf HeaderTemplate<TWidget>(Func<TWidget> create, Action<TWidget, ItemContext<T>> bind)
        where TWidget : Gtk.Widget
    {
        EnsureConfigurable();
        Configuration.HeaderTemplate = ItemTemplateSpec<T>.FromWidget(create, bind);
        return Self;
    }

    public TSelf Selection(ItemSelectionMode mode)
    {
        EnsureConfigurable();
        Configuration.SelectionMode = mode;
        return Self;
    }

    public TSelf CanUnselect(bool canUnselect = true)
    {
        EnsureConfigurable();
        Configuration.CanUnselect = canUnselect;
        return Self;
    }

    public TSelf Autoselect(bool autoselect = false)
    {
        EnsureConfigurable();
        Configuration.Autoselect = autoselect;
        return Self;
    }

    public TSelf SelectedItem(BindingEndpoint<T?> target, BindingMode mode = BindingMode.TwoWay)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(target);
        Configuration.SelectionMode ??= ItemSelectionMode.Single;
        Configuration.SelectedItemBinding = (lifetime, dispatcher, endpoint) =>
            Binding.Connect(lifetime, dispatcher, target, endpoint, new BindingOptions<T?, T?> { Mode = mode });
        return Self;
    }

    public TSelf SelectedItem<TSourceObj>(
        TSourceObj source,
        Func<TSourceObj, T?> selector,
        BindingMode mode = BindingMode.TwoWay)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"SelectedItem selector for '{typeof(TSourceObj).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<T?>.");
    }

    public TSelf OnSelectionChanged(Action<T?> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        Configuration.SelectionMode ??= ItemSelectionMode.Single;
        Configuration.OnSingleSelectionChanged += handler;
        return Self;
    }

    public TSelf SelectedItems(BindingEndpoint<IReadOnlyList<T>> target, BindingMode mode = BindingMode.TwoWay)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(target);
        Configuration.SelectionMode = ItemSelectionMode.Multiple;
        Configuration.SelectedItemsBinding = (lifetime, dispatcher, multi) =>
            Binding.Connect(lifetime, dispatcher, target, multi.Endpoint,
                new BindingOptions<IReadOnlyList<T>, IReadOnlyList<T>> { Mode = mode });
        return Self;
    }

    public TSelf SelectedItems(ObservableCollection<T> target)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(target);
        Configuration.SelectionMode = ItemSelectionMode.Multiple;
        Configuration.ObservableSelectedTarget = target;
        return Self;
    }

    public TSelf SelectedItems<TSourceObj>(
        TSourceObj source,
        Func<TSourceObj, IReadOnlyList<T>> selector,
        BindingMode mode = BindingMode.TwoWay)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"SelectedItems selector for '{typeof(TSourceObj).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint or ObservableCollection.");
    }

    [OverloadResolutionPriority(1)]
    public TSelf SelectedItems<TSourceObj>(
        TSourceObj source,
        Func<TSourceObj, ObservableCollection<T>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"SelectedItems selector for '{typeof(TSourceObj).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass an ObservableCollection directly.");
    }

    public TSelf OnSelectedItemsChanged(Action<IReadOnlyList<T>> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        Configuration.SelectionMode = ItemSelectionMode.Multiple;
        Configuration.OnMultiSelectionChanged += handler;
        return Self;
    }

    public TSelf Filter(Func<T, bool> predicate)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(predicate);
        Configuration.FilterPredicate = predicate;
        return Self;
    }

    public TSelf Filter(Gtk.Filter nativeFilter)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(nativeFilter);
        Configuration.NativeFilter = nativeFilter;
        return Self;
    }

    public TSelf Filter<TArg>(BindingEndpoint<TArg> argEndpoint, Func<T, TArg, bool> predicate)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(argEndpoint);
        ArgumentNullException.ThrowIfNull(predicate);
        Configuration.ReactiveFilterFactory = (lifetime, invalidate) =>
        {
            var currentArg = argEndpoint.Read();
            var filter = CollectionTransforms.CreateFilter<T>(item => predicate(item, currentArg), lifetime, out var detachFilter);
            var binding = Binding.Connect(lifetime, context.Dispatcher, argEndpoint, BindingEndpoint<TArg>.WriteOnly(val =>
            {
                currentArg = val;
                invalidate();
            }), new());
            return (filter, argEndpoint, () => { binding.Dispose(); detachFilter(); });
        };
        return Self;
    }

    public TSelf Filter<TArgSource, TArg>(
        TArgSource source,
        Func<TArgSource, TArg> argSelector,
        Func<T, TArg, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(argSelector);
        ArgumentNullException.ThrowIfNull(predicate);
        throw new NotSupportedException(
            $"Filter selector for '{typeof(TArgSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<TArg>.");
    }

    public TSelf Sort(Comparison<T> comparison)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(comparison);
        Configuration.SortComparison = comparison;
        return Self;
    }

    public TSelf Sort(IComparer<T> comparer)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        return Sort(comparer.Compare);
    }

    public TSelf Sort(Gtk.Sorter nativeSorter)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(nativeSorter);
        Configuration.NativeSorter = nativeSorter;
        return Self;
    }

    public TSelf Sort<TArg>(BindingEndpoint<TArg> argEndpoint, Func<T, T, TArg, int> comparison)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(argEndpoint);
        ArgumentNullException.ThrowIfNull(comparison);
        Configuration.ReactiveSortFactory = (lifetime, invalidate) =>
        {
            var currentArg = argEndpoint.Read();
            var sorter = CollectionTransforms.CreateSorter<T>((left, right) => comparison(left, right, currentArg), lifetime, out var detachSorter);
            var binding = Binding.Connect(lifetime, context.Dispatcher, argEndpoint, BindingEndpoint<TArg>.WriteOnly(val =>
            {
                currentArg = val;
                invalidate();
            }), new());
            return (sorter, () => { binding.Dispose(); detachSorter(); });
        };
        return Self;
    }

    public TSelf Sort<TArgSource, TArg>(
        TArgSource source,
        Func<TArgSource, TArg> argSelector,
        Func<T, T, TArg, int> comparison)
    {
        ArgumentNullException.ThrowIfNull(argSelector);
        ArgumentNullException.ThrowIfNull(comparison);
        throw new NotSupportedException(
            $"Sort selector for '{typeof(TArgSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression with Giral.Generator enabled, or pass a BindingEndpoint<TArg>.");
    }

    public TSelf IncrementalLoading(
        Func<int, int, CancellationToken, Task<PagedItemsPage<T>>> fetch,
        int pageSize = 40,
        int prefetchThreshold = 8,
        bool loadInitialPage = true)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        ArgumentOutOfRangeException.ThrowIfNegative(prefetchThreshold);
        Configuration.IncrementalFetch = fetch;
        Configuration.CursorIncrementalFactory = null;
        Configuration.PageSize = pageSize;
        Configuration.PrefetchThreshold = prefetchThreshold;
        Configuration.LoadInitialPage = loadInitialPage;
        return Self;
    }

    public TSelf IncrementalLoading<TCursor>(
        Func<TCursor?, CancellationToken, Task<CursorPage<T, TCursor>>> fetch,
        int prefetchThreshold = 8,
        bool loadInitialPage = true,
        CursorPaginationOptions<TCursor>? options = null)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentOutOfRangeException.ThrowIfNegative(prefetchThreshold);
        Configuration.IncrementalFetch = null;
        Configuration.PrefetchThreshold = prefetchThreshold;
        Configuration.LoadInitialPage = loadInitialPage;
        Configuration.CursorIncrementalFactory = (lifetime, dispatcher, model, getObservable) =>
        {
            var core = new CursorPaginatorCore<T, TCursor>(
                lifetime,
                dispatcher,
                model,
                fetch,
                options,
                replaceItems: items =>
                {
                    if (getObservable() is { } obs)
                    {
                        obs.Clear();
                        foreach (var item in items)
                            obs.Add(item);
                    }
                    else
                    {
                        model.SetItems(items);
                    }
                },
                appendItems: (items, deduplicate) =>
                {
                    if (getObservable() is { } obs)
                    {
                        foreach (var item in items)
                            obs.Add(item);
                    }
                    else if (deduplicate)
                    {
                        model.AppendOrUpdateByKey(items);
                    }
                    else
                    {
                        model.AppendItems(items);
                    }
                },
                clearItems: () =>
                {
                    if (getObservable() is { } obs)
                        obs.Clear();
                    else
                        model.SetItems(Array.Empty<T>());
                });
            return core.CreateState();
        };
        return Self;
    }

    public TSelf PrefetchThreshold(int itemsRemaining)
    {
        EnsureConfigurable();
        ArgumentOutOfRangeException.ThrowIfNegative(itemsRemaining);
        Configuration.PrefetchThreshold = itemsRemaining;
        return Self;
    }

    public TSelf ActionPrefix(string prefix)
    {
        EnsureConfigurable();
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        Configuration.ActionPrefix = prefix;
        return Self;
    }

    public TSelf Action(string name, Action<T> execute, Func<T, bool>? canExecute = null)
    {
        EnsureConfigurable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(execute);
        Configuration.ActionRegistrations.Add((actions, item, _) =>
            actions.Add(name, new DelegateItemCommand(
                () => execute(item),
                canExecute is null ? null : () => canExecute(item))));
        return Self;
    }

    public TSelf Action(string name, System.Windows.Input.ICommand command)
    {
        EnsureConfigurable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(command);
        Configuration.ActionRegistrations.Add((actions, item, bindLifetime) =>
            actions.Add(name, new BoundItemCommand<T>(command, item, static x => x, bindLifetime), bindLifetime));
        return Self;
    }

    public TSelf Action<TArg>(string name, System.Windows.Input.ICommand command, Func<T, TArg> argumentSelector)
    {
        EnsureConfigurable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(argumentSelector);
        Configuration.ActionRegistrations.Add((actions, item, bindLifetime) =>
            actions.Add(name, new BoundItemCommand<TArg>(command, argumentSelector(item), static x => x, bindLifetime), bindLifetime));
        return Self;
    }

    public TSelf ActionToggle(
        string name,
        Func<T, bool> getInitialState,
        Action<T, bool> onToggle,
        Func<T, bool>? canExecute = null)
    {
        EnsureConfigurable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(getInitialState);
        ArgumentNullException.ThrowIfNull(onToggle);
        Configuration.ActionRegistrations.Add((actions, item, bindLifetime) =>
            actions.AddToggle(
                name,
                getInitialState(item),
                next => onToggle(item, next),
                canExecute is null ? null : () => canExecute(item),
                bindLifetime));
        return Self;
    }

    [OverloadResolutionPriority(1)]
    public TSelf ActionAsync(
        string name,
        Func<T, CancellationToken, ValueTask> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<T, bool>? canExecute = null)
    {
        EnsureConfigurable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(execute);
        Configuration.ActionRegistrations.Add((actions, item, bindLifetime) =>
            actions.AddAsync(
                name,
                ct => execute(item, ct),
                policy,
                canExecute is null ? null : () => canExecute(item),
                routeLifetime: bindLifetime));
        return Self;
    }

    public TSelf ActionAsync(
        string name,
        Func<T, CancellationToken, Task> execute,
        OperationPolicy policy = OperationPolicy.Exclusive,
        Func<T, bool>? canExecute = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return ActionAsync(name, (item, ct) => new ValueTask(execute(item, ct)), policy, canExecute);
    }

    public TSelf OnActivate(Action<T> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        Configuration.OnActivate += handler;
        return Self;
    }

    public TSelf AllowReorder(Action<int, int>? onReorder = null)
    {
        EnsureConfigurable();
        Configuration.AllowReorder = true;
        if (onReorder is not null)
            Configuration.OnReorder = onReorder;
        return Self;
    }

    public TSelf AllowReorder(ReorderOptions options, Action<int, int>? onReorder = null)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(options);
        Configuration.AllowReorder = true;
        Configuration.ReorderOptions = options;
        if (onReorder is not null)
            Configuration.OnReorder = onReorder;
        return Self;
    }

    public TSelf OnReorder(Action<int, int> handler)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(handler);
        Configuration.AllowReorder = true;
        Configuration.OnReorder = handler;
        return Self;
    }

    public TSelf PreserveScroll(ScrollPreservation mode = ScrollPreservation.AnchorItem)
    {
        EnsureConfigurable();
        Configuration.ScrollPreservation = mode;
        return Self;
    }

    public TSelf ConfigureNative(Action<ItemsNativeContext> configure)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(configure);
        Configuration.ConfigureNative += configure;
        return Self;
    }

    /// <summary>Immediately connects the collection binding and returns its controller handle.</summary>
    public ItemsBinding<T> Connect()
    {
        scope.Dispatcher.VerifyAccess();
        if (handle is not null)
            return handle;
        if (cancelled)
            throw new ObjectDisposedException(nameof(LifetimeScope));
        scope.RemovePending(this);
        var adapter = surfaceFactory.CreateAdapter(Configuration);
        handle = new ItemsBinding<T>(context, adapter, Configuration);
        return handle;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public TSelf AttachObservableSelectedItemsEndpoint(BindingEndpoint<ObservableCollection<T>> source)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(source);
        Configuration.SelectionMode = ItemSelectionMode.Multiple;
        Configuration.SelectedItemsObservableConnector = (lifetime, dispatcher, apply) =>
            Binding.Connect(lifetime, dispatcher, source, BindingEndpoint<ObservableCollection<T>>.WriteOnly(apply), new());
        return Self;
    }

    void IPendingBinding.Commit() => Connect();

    void IPendingBinding.Cancel() => cancelled = true;

    private protected void EnsureConfigurable()
    {
        if (handle is not null)
            throw new InvalidOperationException("Collection binding options cannot be modified after the binding has connected.");
        if (cancelled)
            throw new ObjectDisposedException(nameof(LifetimeScope));
    }

    private protected void AddTextColumn(
        Gtk.ColumnViewColumn? existingColumn,
        string? title,
        bool? expand,
        bool? resizable,
        int? fixedWidth,
        string? id,
        Func<T, string?> text,
        Comparison<T>? sortBy,
        float xalign,
        bool ellipsize)
    {
        ArgumentNullException.ThrowIfNull(text);
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            ExistingColumn = existingColumn,
            Title = title,
            Expand = expand,
            Resizable = resizable,
            FixedWidth = fixedWidth,
            Id = id,
            SortBy = sortBy,
            Template = ItemTemplateSpec<T>.FromWidget(
                () => CreateColumnLabel(xalign, ellipsize),
                (label, ctx) =>
                {
                    var value = text(ctx.Item) ?? string.Empty;
                    if (!string.Equals(label.GetLabel(), value, StringComparison.Ordinal))
                        label.SetLabel(value);
                })
        });
    }

    private protected void AddTextColumnEndpoint(
        Gtk.ColumnViewColumn? existingColumn,
        string? title,
        bool? expand,
        bool? resizable,
        int? fixedWidth,
        string? id,
        Func<BindingScope, T, BindingEndpoint<string?>> endpointFactory,
        Comparison<T>? sortBy,
        float xalign,
        bool ellipsize)
    {
        ArgumentNullException.ThrowIfNull(endpointFactory);
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            ExistingColumn = existingColumn,
            Title = title,
            Expand = expand,
            Resizable = resizable,
            FixedWidth = fixedWidth,
            Id = id,
            SortBy = sortBy,
            Template = ItemTemplateSpec<T>.FromWidget(
                () => CreateColumnLabel(xalign, ellipsize),
                (label, ctx) => ctx.Bind(label, Gtk.Label.Label_PropertyDefinition)
                    .From(endpointFactory(((IBindingHost)ctx).BindingScope, ctx.Item))
                    .Fallback(string.Empty))
        });
    }

    private static Gtk.Label CreateColumnLabel(float xalign, bool ellipsize)
    {
        var label = Gtk.Label.New(null);
        label.SetXalign(xalign);
        if (ellipsize)
            label.SetEllipsize(Pango.EllipsizeMode.End);
        return label;
    }

    private sealed class DelegateItemCommand(Action execute, Func<bool>? canExecute) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
        public void Execute(object? parameter)
        {
            if (CanExecute(parameter))
                execute();
        }
    }

    private sealed class BoundItemCommand<TArg> : System.Windows.Input.ICommand
    {
        private readonly System.Windows.Input.ICommand inner;
        private readonly TArg arg;
        private readonly Func<TArg, object?> boxArg;
        private readonly EventHandler relay;
        private bool active = true;

        public BoundItemCommand(System.Windows.Input.ICommand inner, TArg arg, Func<TArg, object?> boxArg, LifetimeScope bindLifetime)
        {
            this.inner = inner;
            this.arg = arg;
            this.boxArg = boxArg;
            var weak = new WeakReference<BoundItemCommand<TArg>>(this);
            relay = (s, e) =>
            {
                if (weak.TryGetTarget(out var self) && self.active)
                    self.CanExecuteChanged?.Invoke(self, e);
            };
            inner.CanExecuteChanged += relay;
            bindLifetime.OnRetire(() =>
            {
                active = false;
                inner.CanExecuteChanged -= relay;
            });
        }

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => active && inner.CanExecute(boxArg(arg));

        public void Execute(object? parameter)
        {
            if (!active)
                return;
            var value = boxArg(arg);
            if (inner.CanExecute(value))
                inner.Execute(value);
        }
    }
}

/// <summary>Fluent configuration base with an implicit ViewModel source.</summary>
public abstract class ItemsBindingBuilderBase<TSource, T, TSelf> : ItemsBindingBuilderBase<T, TSelf>
    where T : class
    where TSelf : ItemsBindingBuilderBase<TSource, T, TSelf>
{
    internal ItemsBindingBuilderBase(BindingScope scope, TSource source, ViewContext context, IItemsSurfaceFactory surfaceFactory)
        : base(scope, context, surfaceFactory)
    {
        Source = source;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public TSource Source { get; }

    public TSelf SelectedItem(Func<TSource, T?> selector, BindingMode mode = BindingMode.TwoWay)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"SelectedItem selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.SelectedItem) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<T?>.");
    }

    public TSelf SelectedItems(Func<TSource, IReadOnlyList<T>> selector, BindingMode mode = BindingMode.TwoWay)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"SelectedItems selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.SelectedItems) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint or ObservableCollection.");
    }

    [OverloadResolutionPriority(1)]
    public TSelf SelectedItems(Func<TSource, ObservableCollection<T>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        throw new NotSupportedException(
            $"SelectedItems selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.SelectedItems) with Giral.Generator enabled, " +
            "or pass an ObservableCollection directly.");
    }

    public TSelf Filter<TArg>(Func<TSource, TArg> argSelector, Func<T, TArg, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(argSelector);
        ArgumentNullException.ThrowIfNull(predicate);
        throw new NotSupportedException(
            $"Filter selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.Query) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<TArg>.");
    }

    public TSelf Sort<TArg>(Func<TSource, TArg> argSelector, Func<T, T, TArg, int> comparison)
    {
        ArgumentNullException.ThrowIfNull(argSelector);
        ArgumentNullException.ThrowIfNull(comparison);
        throw new NotSupportedException(
            $"Sort selector for '{typeof(TSource).Name}' was not intercepted at compile time. " +
            "Pass an inline lambda expression (for example vm => vm.SortBy) with Giral.Generator enabled, " +
            "or pass a BindingEndpoint<TArg>.");
    }
}

/// <summary>Fluent builder for binding a typed collection to a surface.</summary>
public sealed class ItemsBindingBuilder<T> : ItemsBindingBuilderBase<T, ItemsBindingBuilder<T>> where T : class
{
    internal ItemsBindingBuilder(BindingScope scope, ViewContext context, IItemsSurfaceFactory surfaceFactory)
        : base(scope, context, surfaceFactory)
    {
    }
}

/// <summary>Fluent builder for binding a ViewModel's typed collection to a surface.</summary>
public sealed class ItemsBindingBuilder<TSource, T> : ItemsBindingBuilderBase<TSource, T, ItemsBindingBuilder<TSource, T>> where T : class
{
    internal ItemsBindingBuilder(BindingScope scope, TSource source, ViewContext context, IItemsSurfaceFactory surfaceFactory)
        : base(scope, source, context, surfaceFactory)
    {
    }
}

/// <summary>Fluent builder for binding a typed collection to a <see cref="Gtk.ColumnView"/>.</summary>
public sealed class ColumnItemsBindingBuilder<T> : ItemsBindingBuilderBase<T, ColumnItemsBindingBuilder<T>> where T : class
{
    internal ColumnItemsBindingBuilder(BindingScope scope, ViewContext context, IItemsSurfaceFactory surfaceFactory)
        : base(scope, context, surfaceFactory)
    {
    }

    public ColumnItemsBindingBuilder<T> Column<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCellView>(
        Gtk.ColumnViewColumn column,
        Comparison<T>? sortBy = null)
        where TCellView : class, IManagedItemView<T>
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(column);
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            ExistingColumn = column,
            Template = ItemTemplateSpec<T>.FromView<TCellView>(),
            SortBy = sortBy
        });
        return this;
    }

    public ColumnItemsBindingBuilder<T> Column<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCellView>(
        string title,
        bool? expand = null,
        bool? resizable = null,
        int? fixedWidth = null,
        Comparison<T>? sortBy = null,
        string? id = null)
        where TCellView : class, IManagedItemView<T>
    {
        EnsureConfigurable();
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            Title = title,
            Expand = expand,
            Resizable = resizable,
            FixedWidth = fixedWidth,
            Id = id,
            Template = ItemTemplateSpec<T>.FromView<TCellView>(),
            SortBy = sortBy
        });
        return this;
    }

    public ColumnItemsBindingBuilder<T> Column<TWidget>(
        Gtk.ColumnViewColumn column,
        Func<TWidget> create,
        Action<TWidget, ItemContext<T>> bind,
        Comparison<T>? sortBy = null)
        where TWidget : Gtk.Widget
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(column);
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            ExistingColumn = column,
            Template = ItemTemplateSpec<T>.FromWidget(create, bind),
            SortBy = sortBy
        });
        return this;
    }

    public ColumnItemsBindingBuilder<T> Column<TWidget>(
        string title,
        Func<TWidget> create,
        Action<TWidget, ItemContext<T>> bind,
        bool? expand = null,
        bool? resizable = null,
        int? fixedWidth = null,
        Comparison<T>? sortBy = null,
        string? id = null)
        where TWidget : Gtk.Widget
    {
        EnsureConfigurable();
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            Title = title,
            Expand = expand,
            Resizable = resizable,
            FixedWidth = fixedWidth,
            Id = id,
            Template = ItemTemplateSpec<T>.FromWidget(create, bind),
            SortBy = sortBy
        });
        return this;
    }

    public ColumnItemsBindingBuilder<T> TextColumn(
        Gtk.ColumnViewColumn column,
        Func<T, string?> text,
        Comparison<T>? sortBy = null,
        float xalign = 0f,
        bool ellipsize = false)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(column);
        AddTextColumn(column, null, null, null, null, null, text, sortBy, xalign, ellipsize);
        return this;
    }

    public ColumnItemsBindingBuilder<T> TextColumn(
        string title,
        Func<T, string?> text,
        bool? expand = null,
        bool? resizable = null,
        int? fixedWidth = null,
        Comparison<T>? sortBy = null,
        string? id = null,
        float xalign = 0f,
        bool ellipsize = false)
    {
        EnsureConfigurable();
        AddTextColumn(null, title, expand, resizable, fixedWidth, id, text, sortBy, xalign, ellipsize);
        return this;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public ColumnItemsBindingBuilder<T> TextColumnEndpoint(
        Gtk.ColumnViewColumn column,
        Func<BindingScope, T, BindingEndpoint<string?>> endpointFactory,
        Comparison<T>? sortBy = null,
        float xalign = 0f,
        bool ellipsize = false)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(column);
        AddTextColumnEndpoint(column, null, null, null, null, null, endpointFactory, sortBy, xalign, ellipsize);
        return this;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public ColumnItemsBindingBuilder<T> TextColumnEndpoint(
        string title,
        Func<BindingScope, T, BindingEndpoint<string?>> endpointFactory,
        bool? expand = null,
        bool? resizable = null,
        int? fixedWidth = null,
        Comparison<T>? sortBy = null,
        string? id = null,
        float xalign = 0f,
        bool ellipsize = false)
    {
        EnsureConfigurable();
        AddTextColumnEndpoint(null, title, expand, resizable, fixedWidth, id, endpointFactory, sortBy, xalign, ellipsize);
        return this;
    }
}

/// <summary>Fluent builder for binding a ViewModel's typed collection to a <see cref="Gtk.ColumnView"/>.</summary>
public sealed class ColumnItemsBindingBuilder<TSource, T> : ItemsBindingBuilderBase<TSource, T, ColumnItemsBindingBuilder<TSource, T>> where T : class
{
    internal ColumnItemsBindingBuilder(BindingScope scope, TSource source, ViewContext context, IItemsSurfaceFactory surfaceFactory)
        : base(scope, source, context, surfaceFactory)
    {
    }

    public ColumnItemsBindingBuilder<TSource, T> Column<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCellView>(
        Gtk.ColumnViewColumn column,
        Comparison<T>? sortBy = null)
        where TCellView : class, IManagedItemView<T>
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(column);
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            ExistingColumn = column,
            Template = ItemTemplateSpec<T>.FromView<TCellView>(),
            SortBy = sortBy
        });
        return this;
    }

    public ColumnItemsBindingBuilder<TSource, T> Column<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCellView>(
        string title,
        bool? expand = null,
        bool? resizable = null,
        int? fixedWidth = null,
        Comparison<T>? sortBy = null,
        string? id = null)
        where TCellView : class, IManagedItemView<T>
    {
        EnsureConfigurable();
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            Title = title,
            Expand = expand,
            Resizable = resizable,
            FixedWidth = fixedWidth,
            Id = id,
            Template = ItemTemplateSpec<T>.FromView<TCellView>(),
            SortBy = sortBy
        });
        return this;
    }

    public ColumnItemsBindingBuilder<TSource, T> Column<TWidget>(
        Gtk.ColumnViewColumn column,
        Func<TWidget> create,
        Action<TWidget, ItemContext<T>> bind,
        Comparison<T>? sortBy = null)
        where TWidget : Gtk.Widget
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(column);
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            ExistingColumn = column,
            Template = ItemTemplateSpec<T>.FromWidget(create, bind),
            SortBy = sortBy
        });
        return this;
    }

    public ColumnItemsBindingBuilder<TSource, T> Column<TWidget>(
        string title,
        Func<TWidget> create,
        Action<TWidget, ItemContext<T>> bind,
        bool? expand = null,
        bool? resizable = null,
        int? fixedWidth = null,
        Comparison<T>? sortBy = null,
        string? id = null)
        where TWidget : Gtk.Widget
    {
        EnsureConfigurable();
        Configuration.Columns.Add(new ColumnTemplateRegistration<T>
        {
            Title = title,
            Expand = expand,
            Resizable = resizable,
            FixedWidth = fixedWidth,
            Id = id,
            Template = ItemTemplateSpec<T>.FromWidget(create, bind),
            SortBy = sortBy
        });
        return this;
    }

    public ColumnItemsBindingBuilder<TSource, T> TextColumn(
        Gtk.ColumnViewColumn column,
        Func<T, string?> text,
        Comparison<T>? sortBy = null,
        float xalign = 0f,
        bool ellipsize = false)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(column);
        AddTextColumn(column, null, null, null, null, null, text, sortBy, xalign, ellipsize);
        return this;
    }

    public ColumnItemsBindingBuilder<TSource, T> TextColumn(
        string title,
        Func<T, string?> text,
        bool? expand = null,
        bool? resizable = null,
        int? fixedWidth = null,
        Comparison<T>? sortBy = null,
        string? id = null,
        float xalign = 0f,
        bool ellipsize = false)
    {
        EnsureConfigurable();
        AddTextColumn(null, title, expand, resizable, fixedWidth, id, text, sortBy, xalign, ellipsize);
        return this;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public ColumnItemsBindingBuilder<TSource, T> TextColumnEndpoint(
        Gtk.ColumnViewColumn column,
        Func<BindingScope, T, BindingEndpoint<string?>> endpointFactory,
        Comparison<T>? sortBy = null,
        float xalign = 0f,
        bool ellipsize = false)
    {
        EnsureConfigurable();
        ArgumentNullException.ThrowIfNull(column);
        AddTextColumnEndpoint(column, null, null, null, null, null, endpointFactory, sortBy, xalign, ellipsize);
        return this;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public ColumnItemsBindingBuilder<TSource, T> TextColumnEndpoint(
        string title,
        Func<BindingScope, T, BindingEndpoint<string?>> endpointFactory,
        bool? expand = null,
        bool? resizable = null,
        int? fixedWidth = null,
        Comparison<T>? sortBy = null,
        string? id = null,
        float xalign = 0f,
        bool ellipsize = false)
    {
        EnsureConfigurable();
        AddTextColumnEndpoint(null, title, expand, resizable, fixedWidth, id, endpointFactory, sortBy, xalign, ellipsize);
        return this;
    }
}
