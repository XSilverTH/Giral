namespace Giral;

/// <summary>Provides a lazily-created typed feature with a child view lifetime.</summary>
public sealed class ViewFeature<T> : IAsyncDisposable where T : class
{
    private readonly ViewContext parent;
    private readonly Func<ViewContext, T> create;
    private readonly IDisposable ownerRelease;
    private readonly TaskCompletionSource ownerDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LifetimeScope? lifetime;
    private ViewContext? context;
    private T? state;
    private bool initializing;
    private bool disposing;

    public ViewFeature(ViewContext parent, Func<ViewContext, T> create)
    {
        this.parent = parent ?? throw new ArgumentNullException(nameof(parent));
        this.create = create ?? throw new ArgumentNullException(nameof(create));
        parent.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(!parent.Lifetime.IsActive, parent.Lifetime);

        parent.Lifetime.Run(_ => ownerDrain.Task);
        ownerRelease = parent.Lifetime.OnRelease(() => _ = DisposeAsync());
    }

    /// <summary>Gets the lazily initialized context that exposes the feature as <typeparamref name="T"/>.</summary>
    public ViewContext Context
    {
        get
        {
            parent.Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(disposing || !parent.Lifetime.IsActive, this);
            if (context is not null)
                return context;
            if (initializing)
                throw new InvalidOperationException("The view feature factory cannot access its own context.");

            var childLifetime = parent.Lifetime.CreateChild();
            lifetime = childLifetime;
            initializing = true;
            try
            {
                state = create(new ViewContext(parent, childLifetime))
                    ?? throw new InvalidOperationException("The view feature factory returned null.");
                ObjectDisposedException.ThrowIf(disposing || !childLifetime.IsActive, this);
                context = new ViewContext(parent.With(state), childLifetime);
                return context;
            }
            catch
            {
                _ = childLifetime.DisposeAsync();
                lifetime = null;
                throw;
            }
            finally
            {
                initializing = false;
                if (disposing)
                    _ = CompleteDisposeAsync();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        parent.Dispatcher.VerifyAccess();
        if (!disposing)
        {
            // The factory can indirectly stop its parent; finish releasing after it returns.
            disposing = true;
            if (!initializing)
                _ = CompleteDisposeAsync();
        }
        return new ValueTask(ownerDrain.Task);
    }

    private async Task CompleteDisposeAsync()
    {
        Exception? failure = null;
        try
        {
            if (lifetime is not null)
                await lifetime.DisposeAsync();
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        var feature = state;
        context = null;
        lifetime = null;
        state = null;
        try
        {
            if (feature is IAsyncDisposable asynchronous)
                await asynchronous.DisposeAsync();
            else if (feature is IDisposable synchronous)
                synchronous.Dispose();
        }
        catch (Exception ex)
        {
            failure = failure is null ? ex : new AggregateException(failure, ex);
        }

        try
        {
            ownerRelease.Dispose();
        }
        catch (Exception ex)
        {
            failure = failure is null ? ex : new AggregateException(failure, ex);
        }

        if (failure is null)
            ownerDrain.TrySetResult();
        else
            ownerDrain.TrySetException(failure);
    }
}
