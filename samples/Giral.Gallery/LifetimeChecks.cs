using Giral;

internal static class LifetimeChecks
{
    internal static async Task RunAsync()
    {
        await CheckIndependentChildCancellationAsync();
        await CheckParentGatesDescendantsAsync();
        await CheckManualReleaseAsync();
        await CheckCooperativeTaskDrainAsync();
    }

    private static async Task CheckIndependentChildCancellationAsync()
    {
        var parent = new LifetimeScope();
        var child = parent.CreateChild();
        var sibling = parent.CreateChild();
        var childToken = child.CancellationToken;
        var siblingToken = sibling.CancellationToken;

        await child.DisposeAsync();

        Require(childToken.IsCancellationRequested, "Disposing a child did not cancel its token.");
        Require(!siblingToken.IsCancellationRequested && sibling.IsActive,
            "Disposing a child affected its active sibling.");
        Require(parent.IsActive, "Disposing a child affected its parent.");
        await parent.DisposeAsync();
    }

    private static async Task CheckParentGatesDescendantsAsync()
    {
        var parent = new LifetimeScope();
        var child = parent.CreateChild();
        var grandchild = child.CreateChild();
        var childToken = child.CancellationToken;
        var grandchildToken = grandchild.CancellationToken;
        var callbackObservedGatedTree = false;

        parent.OnRelease(() =>
        {
            callbackObservedGatedTree = !parent.IsActive && !child.IsActive && !grandchild.IsActive &&
                childToken.IsCancellationRequested && grandchildToken.IsCancellationRequested;
        });

        await parent.DisposeAsync();

        Require(callbackObservedGatedTree,
            "A parent release callback ran before all descendants were gated and canceled.");
    }

    private static async Task CheckManualReleaseAsync()
    {
        var scope = new LifetimeScope();
        var callbackCount = 0;
        var registration = RegisterCapturedRelease(scope, () => callbackCount++, out var capture);

        registration.Dispose();
        registration.Dispose();
        CollectGarbage();
        Require(!capture.IsAlive, "Manually disposing a release retained its captured object.");

        await scope.DisposeAsync();
        registration.Dispose();
        Require(callbackCount == 1, "Manual release did not execute exactly once.");
    }

    private static async Task CheckCooperativeTaskDrainAsync()
    {
        var parent = new LifetimeScope();
        var child = parent.CreateChild();
        var started = NewSignal();
        var cancellationObserved = NewSignal();
        var finish = NewSignal();
        var taskCompleted = false;

        child.Run(async token =>
        {
            started.TrySetResult(true);
            using var registration = token.Register(() => cancellationObserved.TrySetResult(true));
            await finish.Task;
            taskCompleted = true;
        });
        await started.Task;

        var disposal = parent.DisposeAsync().AsTask();
        await cancellationObserved.Task;
        Require(!disposal.IsCompleted, "Parent teardown returned before its cooperative task completed.");

        finish.TrySetResult(true);
        await disposal;
        Require(taskCompleted, "Parent teardown completed without draining its cooperative task.");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static IDisposable RegisterCapturedRelease(
        LifetimeScope scope,
        Action onRelease,
        out WeakReference capture)
    {
        var captured = new object();
        capture = new WeakReference(captured);
        return scope.OnRelease(() =>
        {
            GC.KeepAlive(captured);
            onRelease();
        });
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void CollectGarbage()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
