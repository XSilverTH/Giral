using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

internal static class ViewRootContexts
{
    private static readonly ConditionalWeakTable<Gtk.Widget, ViewContext> Roots = new();

    public static void Register(Gtk.Widget root, ViewContext context) =>
        Roots.AddOrUpdate(root, context);

    public static void Unregister(Gtk.Widget root) =>
        Roots.Remove(root);

    public static bool TryGet(Gtk.Widget widget, [NotNullWhen(true)] out ViewContext? context) =>
        Roots.TryGetValue(widget, out context);
}

/// <summary>
/// A lightweight native GTK4 container widget that hosts a managed <see cref="IManagedView"/>.
/// Uses <see cref="Gtk.BinLayout"/> and <see cref="Gtk.AccessibleRole.Generic"/> for transparent layout and accessibility.
/// </summary>
[GObject.Subclass<Gtk.Widget>("GiralViewHost")]
public partial class ViewHost : Gtk.Widget, IAsyncDisposable
{
    private static readonly int GrabFocusOffset = Marshal.OffsetOf<Gtk.Internal.WidgetClassData>(nameof(Gtk.Internal.WidgetClassData.GrabFocus)).ToInt32();
    private static readonly int ComputeExpandOffset = Marshal.OffsetOf<Gtk.Internal.WidgetClassData>(nameof(Gtk.Internal.WidgetClassData.ComputeExpand)).ToInt32();
    private static readonly int RootOffset = Marshal.OffsetOf<Gtk.Internal.WidgetClassData>(nameof(Gtk.Internal.WidgetClassData.Root)).ToInt32();

    private ViewContext? attachedContext;
    private ManagedViewSlot? slot;
    private Func<IManagedView, ValueTask>? applyPendingViewModel;
    private object? pendingViewModel;
    private bool hasPendingViewModel;
    private bool disposedNative;

    public bool Lazy
    {
        get
        {
            using var value = new GObject.Value(GObject.Type.Boolean);
            GetProperty("lazy", value);
            return value.GetBoolean();
        }
        set
        {
            using var native = new GObject.Value(GObject.Type.Boolean);
            native.SetBoolean(value);
            SetProperty("lazy", native);
        }
    }

    public bool IsLoaded => slot?.MountedView is not null;

    public IManagedView? MountedView => slot?.MountedView;

    protected virtual Type? DefaultViewType => null;

    protected virtual Action<IServiceCollection>? DefaultFeatureConfigurator => null;

    protected virtual IManagedView? CreateDefaultView(IServiceProvider services) => null;

    public static ViewHost Create(params GObject.ConstructArgument[] arguments) =>
        NativeComponentMembers.NormalizeFloating(NewWithProperties(arguments));

    /// <summary>
    /// Attaches the enclosing <see cref="ViewContext"/> and mounts the default managed view unless <see cref="Lazy"/> is <see langword="true"/>.
    /// </summary>
    public void AttachContext(ViewContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposedNative, this);
        ObjectDisposedException.ThrowIf(!context.Lifetime.IsActive, context.Lifetime);

        if (attachedContext is not null)
        {
            if (ReferenceEquals(attachedContext, context))
                return;
            throw new InvalidOperationException("A ViewHost context can only be attached once.");
        }

        attachedContext = context;
        slot = new ManagedViewSlot(
            context,
            this,
            AttachChildWidget,
            DetachChildWidget,
            IsOwnedChildWidget,
            activateOnMountWhenUnbound: true);

        if (!Lazy && DefaultViewType is { } viewType)
        {
            var mounted = slot.MountSync(
                services => CreateDefaultView(services)
                    ?? throw new InvalidOperationException("A managed view factory returned null."),
                viewType,
                DefaultFeatureConfigurator);
            if (hasPendingViewModel && applyPendingViewModel is { } apply)
                _ = apply(mounted);
        }
    }

    /// <summary>Loads the default managed view for this host if it is not already mounted.</summary>
    public async ValueTask<IManagedView> LoadAsync(CancellationToken cancellationToken = default)
    {
        var activeSlot = EnsureAttachedSlot();
        var defaultType = DefaultViewType
            ?? throw new InvalidOperationException("This ViewHost does not declare a default view type; call ShowAsync<T>() instead.");
        if (activeSlot.MountedView is { } existing && defaultType.IsInstanceOfType(existing))
            return existing;

        return await activeSlot.ShowAsync(
            services => CreateDefaultView(services)
                ?? throw new InvalidOperationException("A managed view factory returned null."),
            DefaultFeatureConfigurator,
            cancellationToken);
    }

    /// <summary>Replaces the current child view with a newly constructed <typeparamref name="T"/>.</summary>
    public ValueTask<T> ShowAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(
        CancellationToken cancellationToken = default)
        where T : class, IManagedView
    {
        var activeSlot = EnsureAttachedSlot();
        return activeSlot.ShowAsync(
            static services => ActivatorUtilities.CreateInstance<T>(services),
            cancellationToken: cancellationToken);
    }

    /// <summary>Replaces the current child view using <paramref name="factory"/>.</summary>
    public ValueTask<T> ShowAsync<T>(
        Func<IServiceProvider, T> factory,
        CancellationToken cancellationToken = default)
        where T : class, IManagedView
    {
        ArgumentNullException.ThrowIfNull(factory);
        var activeSlot = EnsureAttachedSlot();
        return activeSlot.ShowAsync(factory, cancellationToken: cancellationToken);
    }

    /// <summary>Detaches and retires the currently mounted child view, if any.</summary>
    public ValueTask ClearAsync()
    {
        var activeSlot = EnsureAttachedSlot();
        return activeSlot.ClearAsync();
    }

    /// <summary>Synchronously retires this host and any mounted child view without blocking on outstanding work.</summary>
    public void Retire()
    {
        attachedContext?.Dispatcher.VerifyAccess();
        slot?.Retire();
    }

    public ValueTask DisposeAsync()
    {
        attachedContext?.Dispatcher.VerifyAccess();
        return slot is null ? ValueTask.CompletedTask : slot.DisposeAsync();
    }

    protected async ValueTask<TView> LoadTypedAsync<TView>(CancellationToken cancellationToken = default)
        where TView : class, IManagedView
    {
        var activeSlot = EnsureAttachedSlot();
        if (activeSlot.MountedView is TView existing)
            return existing;

        var view = await activeSlot.ShowAsync(
            services => (TView)(CreateDefaultView(services)
                ?? throw new InvalidOperationException("A managed view factory returned null.")),
            DefaultFeatureConfigurator,
            cancellationToken);
        if (hasPendingViewModel && applyPendingViewModel is { } apply)
            await apply(view);
        return view;
    }

    protected TViewModel GetHostedViewModel<TViewModel>()
    {
        if (MountedView is View<Gtk.Widget, TViewModel> || MountedView is IManagedItemView<TViewModel>)
        {
            if (hasPendingViewModel && pendingViewModel is TViewModel typed)
                return typed;
        }
        return hasPendingViewModel && pendingViewModel is TViewModel value ? value : default!;
    }

    protected ValueTask SetHostedViewModelAsync<TViewModel>(TViewModel viewModel)
    {
        pendingViewModel = viewModel;
        hasPendingViewModel = true;
        applyPendingViewModel = view =>
        {
            if (view is IManagedItemView<TViewModel> itemView)
                return itemView.ReplaceViewModelAsync(viewModel);
            return ValueTask.CompletedTask;
        };
        if (MountedView is IManagedItemView<TViewModel> current)
            return current.ReplaceViewModelAsync(viewModel);
        return ValueTask.CompletedTask;
    }

    internal static void AttachDescendants(Gtk.Widget root, ViewContext context)
    {
        for (var child = root.GetFirstChild(); child is not null; child = child.GetNextSibling())
        {
            if (child is ViewHost host)
            {
                host.AttachContext(context);
                continue;
            }
            AttachDescendants(child, context);
        }
    }

    private ManagedViewSlot EnsureAttachedSlot()
    {
        ObjectDisposedException.ThrowIf(disposedNative, this);
        if (attachedContext is null || slot is null)
            throw new InvalidOperationException("The ViewHost does not have an attached ViewContext.");
        attachedContext.Dispatcher.VerifyAccess();
        return slot;
    }

    private void AttachChildWidget(Gtk.Widget root) => root.SetParent(this);

    private void DetachChildWidget(Gtk.Widget root)
    {
        if (ReferenceEquals(root.GetParent(), this))
            root.Unparent();
    }

    private bool IsOwnedChildWidget(Gtk.Widget root) => ReferenceEquals(root.GetParent(), this);

    private void TryAttachFromAncestor()
    {
        if (attachedContext is not null || disposedNative)
            return;
        for (var parent = GetParent(); parent is not null; parent = parent.GetParent())
        {
            if (ViewRootContexts.TryGet(parent, out var ancestorContext))
            {
                AttachContext(ancestorContext);
                return;
            }
        }
    }

    private void DisposeNativeHost()
    {
        if (disposedNative)
            return;
        disposedNative = true;
        if (slot is { IsRetired: false } activeSlot)
        {
            try { activeSlot.Retire(); }
            catch (Exception ex) { NativeProjectionInterop.Report(ex, "ViewHostDispose"); }
        }
        while (GetFirstChild() is { } child)
            child.Unparent();
    }

    static partial void CompositeTemplateClassInit(nint cls, nint clsData)
    {
        try
        {
            using var widgetClass = new Gtk.Internal.WidgetClassUnownedHandle(cls);
            Gtk.Internal.WidgetClass.SetLayoutManagerType(widgetClass, Gtk.BinLayout.GetGType());
            Gtk.Internal.WidgetClass.SetAccessibleRole(widgetClass, Gtk.AccessibleRole.Generic);
            NativeComponentMembers.InstallProperties(cls, "GiralViewHost",
            [
                new NativeComponentMembers.NativeComponentProperty("lazy", NativeValueKind.Boolean, Nullable: false, Construct: false)
            ]);
            unsafe
            {
                *(nint*)(cls + GrabFocusOffset) = (nint)(delegate* unmanaged<nint, int>)&OnGrabFocus;
                *(nint*)(cls + ComputeExpandOffset) = (nint)(delegate* unmanaged<nint, int*, int*, void>)&OnComputeExpand;
                *(nint*)(cls + RootOffset) = (nint)(delegate* unmanaged<nint, void>)&OnRoot;
            }
        }
        catch (Exception ex)
        {
            ComponentTemplate.Report(ex, "ViewHostClassInit", nameof(ViewHost));
        }
    }

    static partial void CompositeTemplateDispose(nint instance)
    {
        try
        {
            if (NativeProjectionInterop.Find<ViewHost>(instance) is { } host)
                host.DisposeNativeHost();
        }
        catch (Exception ex)
        {
            ComponentTemplate.Report(ex, "ViewHostDispose", nameof(ViewHost));
        }
    }

    [UnmanagedCallersOnly]
    private static unsafe int OnGrabFocus(nint instance)
    {
        try
        {
            if (NativeProjectionInterop.Find<ViewHost>(instance) is { } host)
            {
                if (host.GetFocusable())
                {
                    var parentGrabFocus = *(delegate* unmanaged<nint, int>*)(GetWidgetParentClass() + GrabFocusOffset);
                    return parentGrabFocus != null ? parentGrabFocus(instance) : 0;
                }
                return host.GetFirstChild() is { } child &&
                    (child.GrabFocus() || child.ChildFocus(Gtk.DirectionType.TabForward))
                    ? 1
                    : 0;
            }
        }
        catch (Exception ex)
        {
            ComponentTemplate.Report(ex, "ViewHostGrabFocus", nameof(ViewHost));
        }
        return 0;
    }

    [UnmanagedCallersOnly]
    private static unsafe void OnComputeExpand(nint instance, int* hexpand, int* vexpand)
    {
        try
        {
            var parentComputeExpand = *(delegate* unmanaged<nint, int*, int*, void>*)(GetWidgetParentClass() + ComputeExpandOffset);
            if (parentComputeExpand != null)
                parentComputeExpand(instance, hexpand, vexpand);

            if (NativeProjectionInterop.Find<ViewHost>(instance) is { } host)
            {
                for (var child = host.GetFirstChild(); child is not null; child = child.GetNextSibling())
                {
                    if (!host.GetHexpandSet() && child.ComputeExpand(Gtk.Orientation.Horizontal))
                        *hexpand = 1;
                    if (!host.GetVexpandSet() && child.ComputeExpand(Gtk.Orientation.Vertical))
                        *vexpand = 1;
                }
            }
        }
        catch (Exception ex)
        {
            ComponentTemplate.Report(ex, "ViewHostComputeExpand", nameof(ViewHost));
        }
    }

    [UnmanagedCallersOnly]
    private static unsafe void OnRoot(nint instance)
    {
        try
        {
            var parentRoot = *(delegate* unmanaged<nint, void>*)(GetWidgetParentClass() + RootOffset);
            if (parentRoot != null)
                parentRoot(instance);

            if (NativeProjectionInterop.Find<ViewHost>(instance) is { } host)
                host.TryAttachFromAncestor();
        }
        catch (Exception ex)
        {
            ComponentTemplate.Report(ex, "ViewHostRoot", nameof(ViewHost));
        }
    }

    private static nint GetWidgetParentClass()
    {
        var parentType = GObject.Internal.Functions.TypeParent(GetGType());
        return GObject.Internal.TypeClass.Peek(parentType).DangerousGetHandle();
    }
}
