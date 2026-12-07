using Giral;

internal static class OperationChecks
{
    internal static async Task RunAsync(IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        await CheckLatestWinsAsync(dispatcher);
        await CheckExclusiveReuseAsync(dispatcher);
        await CheckSequentialFifoAsync(dispatcher);
        await CheckConcurrentCompletionAsync(dispatcher);
        await CheckSchedulerAsync(dispatcher);
        await CheckOwnerCancellationAsync(dispatcher);
    }

    private static async Task CheckLatestWinsAsync(IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var firstGate = NewSignal<int>();
        var firstStarted = NewSignal();
        var outcomes = new List<string>();
        var operation = new ScopedOperation<int, int>(
            lifetime,
            dispatcher,
            (input, _) =>
            {
                if (input == 1)
                {
                    firstStarted.TrySetResult();
                    return new ValueTask<int>(firstGate.Task);
                }
                return ValueTask.FromResult(input);
            },
            value => outcomes.Add($"publish:{value}"),
            releaseUndelivered: value => outcomes.Add($"release:{value}"));

        var first = operation.RunAsync(1);
        await firstStarted.Task;
        var second = operation.RunAsync(2);
        Require(await second == OperationDisposition.Completed, "The latest request did not complete.");
        firstGate.TrySetResult(1);
        Require(await first == OperationDisposition.Superseded, "An older request was not superseded.");
        await lifetime.DisposeAsync();
        Require(outcomes.SequenceEqual(["publish:2", "release:1"]),
            "Latest-wins did not publish the current result before releasing its stale result.");
    }

    private static async Task CheckExclusiveReuseAsync(IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var gate = NewSignal<int>();
        var started = NewSignal();
        var operation = new ScopedOperation<int, int>(
            lifetime,
            dispatcher,
            (input, _) =>
            {
                if (input == 1)
                {
                    started.TrySetResult();
                    return new ValueTask<int>(gate.Task);
                }
                return ValueTask.FromResult(input);
            },
            _ => { },
            OperationPolicy.Exclusive);

        var first = operation.RunAsync(1);
        await started.Task;
        Require(await operation.RunAsync(2) == OperationDisposition.Rejected,
            "Exclusive policy did not reject an overlapping request.");
        gate.TrySetResult(1);
        Require(await first == OperationDisposition.Completed, "The exclusive request did not complete.");
        Require(await operation.RunAsync(3) == OperationDisposition.Completed,
            "Exclusive policy did not accept a request after completion.");
        await lifetime.DisposeAsync();
    }

    private static async Task CheckSequentialFifoAsync(IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var gates = new[] { NewSignal<int>(), NewSignal<int>(), NewSignal<int>() };
        var started = new[] { NewSignal(), NewSignal(), NewSignal() };
        var executed = new List<int>();
        var operation = new ScopedOperation<int, int>(
            lifetime,
            dispatcher,
            (input, _) =>
            {
                executed.Add(input);
                started[input - 1].TrySetResult();
                return new ValueTask<int>(gates[input - 1].Task);
            },
            _ => { },
            OperationPolicy.Sequential);

        var first = operation.RunAsync(1);
        await started[0].Task;
        var second = operation.RunAsync(2);
        var third = operation.RunAsync(3);
        Require(executed.SequenceEqual([1]), "Sequential requests started before their predecessor completed.");
        gates[0].TrySetResult(1);
        await started[1].Task;
        gates[1].TrySetResult(2);
        await started[2].Task;
        gates[2].TrySetResult(3);
        Require(await first == OperationDisposition.Completed &&
                await second == OperationDisposition.Completed &&
                await third == OperationDisposition.Completed,
            "A sequential request did not complete.");
        Require(executed.SequenceEqual([1, 2, 3]), "Sequential execution was not FIFO.");
        await lifetime.DisposeAsync();
    }

    private static async Task CheckConcurrentCompletionAsync(IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var gates = new[] { NewSignal<int>(), NewSignal<int>(), NewSignal<int>() };
        var started = new[] { NewSignal(), NewSignal(), NewSignal() };
        var published = new List<int>();
        var operation = new ScopedOperation<int, int>(
            lifetime,
            dispatcher,
            (input, _) =>
            {
                started[input - 1].TrySetResult();
                return new ValueTask<int>(gates[input - 1].Task);
            },
            published.Add,
            OperationPolicy.Concurrent);

        var tasks = new[] { operation.RunAsync(1), operation.RunAsync(2), operation.RunAsync(3) };
        await Task.WhenAll(started.Select(signal => signal.Task));
        for (var i = 2; i >= 0; i--)
        {
            gates[i].SetResult(i + 1);
            Require(await tasks[i] == OperationDisposition.Completed, "A concurrent request did not complete.");
        }
        Require(published.SequenceEqual([3, 2, 1]), "Concurrent results were not published as they completed.");
        await lifetime.DisposeAsync();
    }

    private static async Task CheckSchedulerAsync(IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var delayed = NewSignal();
        var idle = NewSignal();
        ScopedScheduler.Delay(lifetime, TimeSpan.Zero, () => delayed.TrySetResult());
        ScopedScheduler.Idle(lifetime, () => idle.TrySetResult());
        await Task.WhenAll(delayed.Task, idle.Task);

        var repeatCount = 0;
        var repeated = NewSignal();
        ScopedScheduler.Repeat(lifetime, TimeSpan.FromMilliseconds(1), () =>
        {
            if (++repeatCount == 2)
            {
                repeated.TrySetResult();
                return false;
            }
            return true;
        });
        await repeated.Task;
        Require(repeatCount == 2, "A repeating scheduler source did not stop when its callback returned false.");

        var disposedCount = 0;
        var disposedRepeat = ScopedScheduler.Repeat(lifetime, TimeSpan.FromMilliseconds(1), () =>
        {
            disposedCount++;
            return true;
        });
        disposedRepeat.Dispose();
        var afterDispose = NewSignal();
        ScopedScheduler.Idle(lifetime, () => afterDispose.TrySetResult());
        await afterDispose.Task;
        Require(disposedCount == 0, "Disposing a repeating source did not prevent its callback.");

        var debounced = NewSignal<int>();
        var coalescer = ScopedScheduler.Debounce<int>(
            lifetime, dispatcher, TimeSpan.Zero, value => debounced.TrySetResult(value));
        coalescer.Publish(1);
        coalescer.Publish(2);
        Require(await debounced.Task == 2, "Debounce did not deliver the most recently published value.");
        var throttled = NewSignal<int>();
        var throttle = ScopedScheduler.Throttle<int>(
            lifetime, dispatcher, TimeSpan.FromMilliseconds(1), value => throttled.TrySetResult(value));
        throttle.Publish(3);
        throttle.Publish(4);
        Require(await throttled.Task == 4, "Throttle did not deliver the latest coalesced value.");
        throttle.Dispose();
        coalescer.Dispose();
        await lifetime.DisposeAsync();
    }

    private static async Task CheckOwnerCancellationAsync(IUiDispatcher dispatcher)
    {
        var lifetime = new LifetimeScope();
        var gate = NewSignal<int>();
        var started = NewSignal<CancellationToken>();
        var published = new List<int>();
        var operation = new ScopedOperation<int, int>(
            lifetime,
            dispatcher,
            (_, token) =>
            {
                started.TrySetResult(token);
                return new ValueTask<int>(gate.Task);
            },
            published.Add);

        var request = operation.RunAsync(7);
        var token = await started.Task;
        var shutdown = lifetime.DisposeAsync().AsTask();
        Require(token.IsCancellationRequested, "Owner shutdown did not cancel active work.");
        Require(!shutdown.IsCompleted, "Owner shutdown did not drain non-cooperative work.");
        gate.TrySetResult(7);
        Require(await request == OperationDisposition.Cancelled, "Owner shutdown did not cancel the request.");
        await shutdown;
        Require(published.Count == 0, "Owner shutdown published an undelivered result.");
    }

    private static TaskCompletionSource<T> NewSignal<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
