using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

/// <summary>Owns a lazily-created managed view mounted in a native Gtk.Box.</summary>
public sealed class ChildViewHost : IAsyncDisposable
{
    private readonly Gtk.Box slot;
    private readonly ViewContext ownerContext;
    private readonly ManagedViewSlot controller;

    public ChildViewHost(Gtk.Box slot, ViewContext context)
    {
        this.slot = slot ?? throw new ArgumentNullException(nameof(slot));
        ownerContext = context ?? throw new ArgumentNullException(nameof(context));
        controller = new ManagedViewSlot(
            ownerContext,
            this,
            this.slot.Append,
            this.slot.Remove,
            root => ReferenceEquals(root.Parent, this.slot),
            activateOnMountWhenUnbound: true);
    }

    /// <summary>
    /// Replaces the current child and returns the newly activated view. Operations are serialized;
    /// callers must not rely on a particular order between overlapping requests.
    /// </summary>
    public ValueTask<T> ShowAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(
        CancellationToken cancellationToken = default)
        where T : class, IManagedView =>
        controller.ShowAsync(
            static services => ActivatorUtilities.CreateInstance<T>(services),
            cancellationToken: cancellationToken);

    public ValueTask ClearAsync() => controller.ClearAsync();

    /// <summary>Synchronously retires this host and any mounted child view without blocking on outstanding work.</summary>
    public void Retire() => controller.Retire();

    public ValueTask DisposeAsync() => controller.DisposeAsync();
}
