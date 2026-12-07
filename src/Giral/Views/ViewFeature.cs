using Microsoft.Extensions.DependencyInjection;

namespace Giral;

/// <summary>Provides a lazily-created typed feature with a child view lifetime.</summary>
public sealed class ViewFeature<T> : IAsyncDisposable where T : class
{
    private readonly ViewContext parent;
    private readonly Func<ViewContext, T> create;
    private readonly LifetimeScope lifetime;
    private ViewContext? context;
    private T? state;
    private bool initializing;
    private bool retired;

    public ViewFeature(ViewContext parent, Func<ViewContext, T> create)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        this.create = create ?? throw new ArgumentNullException(nameof(create));
        parent.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!parent.Lifetime.IsActive, parent.Lifetime);

        lifetime = parent.Lifetime.CreateChild();
        lifetime.OnRetire(() => retired = true);
        lifetime.OnReleaseAsync(ReleaseStateAsync);
    }

    /// <summary>Gets the lazily initialized context that exposes the feature as <typeparamref name="T"/>.</summary>
    public ViewContext Context
    {
        get
        {
            parent.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(retired || !lifetime.IsActive, this);
            if (context is not null)
                return context;
            if (initializing)
                throw new InvalidOperationException("The view feature factory cannot access its own context.");

            initializing = true;
            try
            {
                state = create(new ViewContext(parent, lifetime))
                    ?? throw new InvalidOperationException("The view feature factory returned null.");
                ObjectDisposedException.ThrowIf(retired || !lifetime.IsActive, this);
                var services = new ServiceCollection();
                services.AddSingleton(state);
                var provider = new ContextualServiceProvider(parent.Services, services);
                context = new ViewContext(parent.With(state), provider, lifetime);
                return context;
            }
            catch
            {
                lifetime.Retire();
                throw;
            }
            finally
            {
                initializing = false;
            }
        }
    }

    public void Retire()
    {
        parent.Dispatcher.VerifyAccess();
        lifetime.Retire();
    }

    public ValueTask DisposeAsync()
    {
        parent.Dispatcher.VerifyAccess();
        return lifetime.DisposeAsync();
    }

    private ValueTask ReleaseStateAsync()
    {
        var feature = state;
        context = null;
        state = null;
        if (feature is IAsyncDisposable asynchronous)
            return asynchronous.DisposeAsync();
        if (feature is IDisposable synchronous)
            synchronous.Dispose();
        return ValueTask.CompletedTask;
    }
}
