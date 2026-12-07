using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Giral;

internal static class LifetimeChecks
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal static async Task RunAsync(IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        await CheckIndependentChildCancellationAsync();
        await CheckParentGatesDescendantsAsync();
        await CheckManualReleaseAsync();
        await CheckCooperativeTaskDrainAsync();
        await CheckSelfInitiatedRetirementAsync();
        await CheckAsyncCancellationUsesOwnedResourceAsync();
        await CheckRetiredParentAwaitsRetiringChildAsync();
        await CheckRetiredViewReceivesQueuedCallbacksAsync(dispatcher);
        await CheckIndependentBindingAndActivationLifetimesAsync(dispatcher);
        await CheckNestedScopeOrderingAsync();
        await CheckCleanupExceptionsDoNotAbortRemainingCleanupAsync();
        await CheckRepeatedRetirementAndDisposalAsync(dispatcher);
        await CheckViewAndViewModelCollectibilityAsync(dispatcher);
    }

    private static async Task CheckIndependentChildCancellationAsync()
    {
        var parent = new LifetimeScope();
        var child = parent.CreateChild();
        var sibling = parent.CreateChild();
        var childToken = child.CancellationToken;
        var siblingToken = sibling.CancellationToken;

        await child.DisposeAsync().AsTask().WaitAsync(Timeout);

        Require(childToken.IsCancellationRequested, "Disposing a child did not cancel its token.");
        Require(child.IsRetired && child.IsDisposed, "Disposing a child did not mark it retired and disposed.");
        Require(!siblingToken.IsCancellationRequested && sibling.IsActive,
            "Disposing a child affected its active sibling.");
        Require(parent.IsActive, "Disposing a child affected its parent.");
        await parent.DisposeAsync().AsTask().WaitAsync(Timeout);
    }

    private static async Task CheckParentGatesDescendantsAsync()
    {
        var parent = new LifetimeScope();
        var child = parent.CreateChild();
        var grandchild = child.CreateChild();
        var childToken = child.CancellationToken;
        var grandchildToken = grandchild.CancellationToken;
        var retireObservedGatedTree = false;
        var releaseObservedGatedTree = false;

        parent.OnRetire(() =>
        {
            retireObservedGatedTree = !parent.IsActive && !child.IsActive && !grandchild.IsActive &&
                parent.IsRetired && child.IsRetired && grandchild.IsRetired &&
                childToken.IsCancellationRequested && grandchildToken.IsCancellationRequested;
        });
        parent.OnRelease(() =>
        {
            releaseObservedGatedTree = !parent.IsActive && !child.IsActive && !grandchild.IsActive &&
                childToken.IsCancellationRequested && grandchildToken.IsCancellationRequested;
        });

        await parent.DisposeAsync().AsTask().WaitAsync(Timeout);

        Require(retireObservedGatedTree,
            "A parent retirement callback ran before all descendants were gated and canceled.");
        Require(releaseObservedGatedTree,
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

        await scope.DisposeAsync().AsTask().WaitAsync(Timeout);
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
        await started.Task.WaitAsync(Timeout);

        var disposal = parent.DisposeAsync().AsTask();
        await cancellationObserved.Task.WaitAsync(Timeout);
        Require(!disposal.IsCompleted, "Parent teardown returned before its cooperative task completed.");

        finish.TrySetResult(true);
        await disposal.WaitAsync(Timeout);
        Require(taskCompleted, "Parent teardown completed without draining its cooperative task.");
    }

    private static async Task CheckSelfInitiatedRetirementAsync()
    {
        var parent = new LifetimeScope();
        var child = parent.CreateChild();
        var retired = false;
        var released = false;
        var resource = new OwnedResource();
        var started = NewSignal();
        var cleanupGate = NewSignal();
        var selfDisposeThrew = false;
        var rejectedNewWork = false;
        var rejectedNewChild = false;

        child.OnRetire(() => retired = true);
        child.OnRelease(() =>
        {
            released = true;
            resource.Dispose();
        });

        child.Run(async token =>
        {
            started.TrySetResult(true);
            child.Retire();

            Require(!child.IsActive && child.IsRetired && !child.IsDisposed,
                "Self-retirement did not immediately transition the scope into the retiring state.");
            Require(token.IsCancellationRequested,
                "Self-retirement did not cancel the operation's token.");
            Require(retired, "Self-retirement did not synchronously execute OnRetire callbacks.");
            Require(!released && !resource.Disposed,
                "Self-retirement prematurely released owned resources while the initiating operation was still running.");

            var extraWorkRan = false;
            child.Run(_ =>
            {
                extraWorkRan = true;
                return Task.CompletedTask;
            });
            rejectedNewWork = !extraWorkRan;

            try { _ = child.CreateChild(); }
            catch (ObjectDisposedException) { rejectedNewChild = true; }

            try { await child.DisposeAsync(); }
            catch (InvalidOperationException) { selfDisposeThrew = true; }

            await cleanupGate.Task;
            resource.Use();
        });

        await started.Task.WaitAsync(Timeout);
        Require(parent.IsActive && !parent.IsRetired, "Child self-retirement retired its parent.");
        Require(rejectedNewWork && rejectedNewChild && selfDisposeThrew,
            "Retired scope did not gate new work/children or reject self-deadlocking DisposeAsync.");

        cleanupGate.TrySetResult(true);
        await child.DisposeAsync().AsTask().WaitAsync(Timeout);
        Require(released && resource.Disposed && resource.UseCount == 1 && child.IsDisposed,
            "Child scope did not release its owned resource after its self-retiring operation finished.");

        await parent.DisposeAsync().AsTask().WaitAsync(Timeout);
    }

    private static async Task CheckAsyncCancellationUsesOwnedResourceAsync()
    {
        var scope = new LifetimeScope();
        var resource = new OwnedResource();
        var started = NewSignal();
        var hold = NewSignal();
        var usedInCleanup = false;
        var retiredCallbackRan = false;

        scope.OnRetire(() => retiredCallbackRan = true);
        scope.OnReleaseAsync(async () =>
        {
            await Task.Yield();
            resource.Dispose();
        });

        scope.Run(async token =>
        {
            started.TrySetResult(true);
            try
            {
                await hold.Task.WaitAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await Task.Delay(20, CancellationToken.None);
                resource.Use();
                usedInCleanup = true;
            }
        });

        await started.Task.WaitAsync(Timeout);
        var disposal = scope.DisposeAsync().AsTask();

        Require(retiredCallbackRan, "Retirement callbacks did not run immediately on disposal.");
        Require(!resource.Disposed && !disposal.IsCompleted,
            "Owned resource was released before the asynchronous cancellation handler finished.");

        await disposal.WaitAsync(Timeout);
        Require(usedInCleanup && resource.UseCount == 1 && resource.Disposed,
            "Asynchronous cancellation handler could not use the owned resource before final release.");
    }

    private static async Task CheckRetiredParentAwaitsRetiringChildAsync()
    {
        var appLifetime = new LifetimeScope();
        var windowLifetime = appLifetime.CreateChild();
        var viewLifetime = windowLifetime.CreateChild();
        var events = new List<string>();
        var cleanupGate = NewSignal();
        var cancellationSeen = NewSignal();

        viewLifetime.OnRelease(() => events.Add("view:release"));
        windowLifetime.OnRelease(() => events.Add("window:release"));
        appLifetime.OnRelease(() => events.Add("app:release"));

        viewLifetime.Run(async token =>
        {
            using var reg = token.Register(() => cancellationSeen.TrySetResult(true));
            await cleanupGate.Task;
            events.Add("view:work-done");
        });

        viewLifetime.Retire();
        await cancellationSeen.Task.WaitAsync(Timeout);
        Require(viewLifetime.IsRetired && !viewLifetime.IsDisposed,
            "Retiring view did not stay in retiring state while draining.");

        var appStop = appLifetime.DisposeAsync().AsTask();
        await Task.Delay(20);
        Require(!appStop.IsCompleted,
            "Parent application lifetime completed before its previously retired child finished cleanup.");

        cleanupGate.TrySetResult(true);
        await appStop.WaitAsync(Timeout);
        Require(events.SequenceEqual(["view:work-done", "view:release", "window:release", "app:release"]),
            $"Unexpected supervision teardown order: {string.Join(", ", events)}");
    }

    private static async Task CheckRetiredViewReceivesQueuedCallbacksAsync(IUiDispatcher dispatcher)
    {
        var owner = new LifetimeScope();
        var model = new TestModel { Value = "initial" };
        var view = new TestView(model);
        var viewContext = new ViewContext(EmptyServices.Instance, owner, dispatcher);
        view.AttachContext(viewContext);
        view.CreateRoot();
        view.Activate();

        var idleFired = false;
        var bindingWrites = 0;
        var projectionNotified = 0;
        var coalescedDelivered = false;
        var signalFired = false;
        var asyncSignalFired = false;
        var actionCanExecutePolled = 0;
        var drainingGate = NewSignal();

        var target = new BindingEndpoint<string>(() => "", _ => bindingWrites++);
        Binding.Connect(view.ViewBindingLifetime, dispatcher,
            BindingEndpoint<string>.ForProperty(model, m => m.Value, propertyName: nameof(TestModel.Value)),
            target,
            new BindingOptions<string, string> { Mode = BindingMode.OneWay });
        bindingWrites = 0;

        var projection = new ProjectionAttachment<TestModel>();
        var projectedTarget = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        var notifyHandler = new GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs>((_, _) => projectionNotified++);
        GObject.Object.NotifySignal.Connect(projectedTarget, notifyHandler);
        try
        {
            projection.Attach(projectedTarget, model, view.ViewBindingLifetime, [(nameof(TestModel.Value), "name")]);
            projectionNotified = 0;

            var coalescer = ScopedScheduler.Debounce<string>(view.ViewLifetime, dispatcher, TimeSpan.Zero, _ => coalescedDelivered = true);
            var actions = ActionScope.ForWidget(view.Root, "test", view.ViewLifetime, dispatcher);
            var command = new TestCommand(() => actionCanExecutePolled++);
            actions.Add("cmd", command);
            actionCanExecutePolled = 0;

            var button = Gtk.Button.New();
            view.Root.Append(button);
            view.HookSignals(button, () => signalFired = true, _ =>
            {
                asyncSignalFired = true;
                return Task.CompletedTask;
            });

            view.ViewLifetime.Run(_ => drainingGate.Task);

            // Queue callbacks from a worker thread and UI scheduler synchronously while keeping them pending
            // in the dispatcher/GLib queues until Retire() runs.
            var producer = new Thread(() =>
            {
                model.Value = "from-worker";
                coalescer.Publish("queued");
                command.RaiseCanExecuteChanged();
            });
            producer.Start();
            producer.Join();

            ScopedScheduler.Idle(view.ViewLifetime, () => idleFired = true);

            // Retire the view while its draining op keeps it in Retiring state (not yet Disposed).
            view.Retire();
            Require(view.IsRetired && !view.ViewLifetime.IsDisposed,
                "View did not remain in retiring state while draining.");

            // Emit a native signal on the retired view before final release.
            ComponentChecks.Click(button);

            // Drain all queued UI callbacks.
            await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);
            await Task.Delay(25);
            await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);

            Require(!idleFired, "A retired view executed a previously queued idle callback.");
            Require(bindingWrites == 0, "A retired view executed a previously queued binding update.");
            Require(projectionNotified == 0, "A retired view executed a previously queued projection notification.");
            Require(!coalescedDelivered, "A retired view delivered a previously queued coalesced update.");
            Require(actionCanExecutePolled == 0, "A retired view polled command state after retirement.");
            Require(!signalFired && !asyncSignalFired, "A retired view invoked a GTK signal handler.");

            drainingGate.TrySetResult(true);
            await view.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
        finally
        {
            drainingGate.TrySetResult(true);
            GObject.Object.NotifySignal.Disconnect(projectedTarget, notifyHandler);
            projectedTarget.Dispose();
            await owner.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
    }

    private static async Task CheckIndependentBindingAndActivationLifetimesAsync(IUiDispatcher dispatcher)
    {
        var owner = new LifetimeScope();
        var model1 = new TestModel { Value = "first" };
        var model2 = new TestModel { Value = "second" };
        var view = new TestView(model1);
        view.AttachContext(new ViewContext(EmptyServices.Instance, owner, dispatcher));
        view.CreateRoot();
        view.Activate();

        var viewRetired = 0;
        var viewReleased = 0;
        var binding1Retired = 0;
        var binding1Released = 0;
        var activation1Retired = 0;
        var activation1Released = 0;

        view.ViewLifetime.OnRetire(() => viewRetired++);
        view.ViewLifetime.OnRelease(() => viewReleased++);
        view.ViewBindingLifetime.OnRetire(() => binding1Retired++);
        view.ViewBindingLifetime.OnRelease(() => binding1Released++);
        view.ViewActivationLifetime!.OnRetire(() => activation1Retired++);
        view.ViewActivationLifetime!.OnRelease(() => activation1Released++);

        var initialActivation = view.ViewActivationLifetime;
        var initialBinding = view.ViewBindingLifetime;

        await view.ReplaceModelAsync(model2).AsTask().WaitAsync(Timeout);
        Require(binding1Retired == 1 && binding1Released == 1,
            "Replacing the view model did not retire and release the previous binding lifetime.");
        Require(!ReferenceEquals(initialBinding, view.ViewBindingLifetime) && view.ViewBindingLifetime.IsActive,
            "Replacing the view model did not install an active replacement binding lifetime.");
        Require(initialActivation!.IsActive && activation1Retired == 0 && view.ViewLifetime.IsActive && viewRetired == 0,
            "Replacing the binding lifetime affected the activation or view lifetime.");

        var binding2Retired = 0;
        var binding2Released = 0;
        view.ViewBindingLifetime.OnRetire(() => binding2Retired++);
        view.ViewBindingLifetime.OnRelease(() => binding2Released++);

        await view.DeactivateAsync().AsTask().WaitAsync(Timeout);
        Require(activation1Retired == 1 && activation1Released == 1 && view.ViewActivationLifetime is null,
            "Deactivating the view did not retire and release the activation lifetime.");
        Require(view.ViewBindingLifetime.IsActive && binding2Retired == 0 && view.ViewLifetime.IsActive && viewRetired == 0,
            "Deactivating the view affected the binding or view lifetime.");

        view.Activate();
        Require(view.ViewActivationLifetime is not null && !ReferenceEquals(initialActivation, view.ViewActivationLifetime) &&
                view.ViewActivationLifetime.IsActive,
            "Reactivating the view did not create a fresh activation lifetime.");
        var activation2Released = 0;
        view.ViewActivationLifetime!.OnRelease(() => activation2Released++);

        await view.DisposeAsync().AsTask().WaitAsync(Timeout);
        Require(viewRetired == 1 && viewReleased == 1 && binding2Retired == 1 && binding2Released == 1 && activation2Released == 1,
            "Disposing the view did not release all active child lifetimes.");
        await owner.DisposeAsync().AsTask().WaitAsync(Timeout);
    }

    private static async Task CheckNestedScopeOrderingAsync()
    {
        var root = new LifetimeScope();
        var childA = root.CreateChild();
        var childB = root.CreateChild();
        var grandchild1 = childA.CreateChild();
        var grandchild2 = childA.CreateChild();
        var trace = new List<string>();
        var childBGate = NewSignal();

        void Instrument(LifetimeScope scope, string name)
        {
            scope.OnRetire(() => trace.Add($"retire:{name}:1"));
            scope.OnRetire(() => trace.Add($"retire:{name}:2"));
            scope.OnRelease(() => trace.Add($"release:{name}:1"));
            scope.OnReleaseAsync(async () =>
            {
                await Task.Yield();
                trace.Add($"release:{name}:2");
            });
        }

        Instrument(root, "root");
        Instrument(childA, "childA");
        Instrument(childB, "childB");
        Instrument(grandchild1, "grandchild1");
        Instrument(grandchild2, "grandchild2");

        childB.Run(async _ =>
        {
            await childBGate.Task;
            trace.Add("work:childB");
        });

        childB.Retire();
        // childB retired before root: retire:childB:2, retire:childB:1 already ran.
        Require(trace.SequenceEqual(["retire:childB:2", "retire:childB:1"]),
            "Retiring childB did not execute its OnRetire callbacks in LIFO order.");
        trace.Clear();

        var rootDisposal = root.DisposeAsync().AsTask();
        // All remaining retires must run bottom-up and LIFO synchronously before childB finishes.
        Require(trace.SequenceEqual([
            "retire:grandchild1:2", "retire:grandchild1:1",
            "retire:grandchild2:2", "retire:grandchild2:1",
            "retire:childA:2", "retire:childA:1",
            "retire:root:2", "retire:root:1"
        ]), $"Unexpected nested retirement order: {string.Join(", ", trace)}");

        trace.Clear();
        childBGate.TrySetResult(true);
        await rootDisposal.WaitAsync(Timeout);

        var idxGrand1First = trace.IndexOf("release:grandchild1:2");
        var idxGrand1Second = trace.IndexOf("release:grandchild1:1");
        var idxGrand2First = trace.IndexOf("release:grandchild2:2");
        var idxChildAFirst = trace.IndexOf("release:childA:2");
        var idxChildASecond = trace.IndexOf("release:childA:1");
        var idxChildBWork = trace.IndexOf("work:childB");
        var idxChildBFirst = trace.IndexOf("release:childB:2");
        var idxChildBSecond = trace.IndexOf("release:childB:1");
        var idxRootFirst = trace.IndexOf("release:root:2");
        var idxRootSecond = trace.IndexOf("release:root:1");

        Require(idxGrand1First >= 0 && idxGrand1First < idxGrand1Second && idxGrand1Second < idxChildAFirst &&
                idxGrand2First >= 0 && idxGrand2First < idxChildAFirst &&
                idxChildAFirst < idxChildASecond && idxChildASecond < idxRootFirst &&
                idxChildBWork >= 0 && idxChildBWork < idxChildBFirst && idxChildBFirst < idxChildBSecond &&
                idxChildBSecond < idxRootFirst && idxRootFirst < idxRootSecond,
            $"Unexpected nested release order: {string.Join(", ", trace)}");
    }

    private static async Task CheckCleanupExceptionsDoNotAbortRemainingCleanupAsync()
    {
        var reportedErrors = new List<ErrorReport>();
        var parent = new LifetimeScope(reportedErrors.Add);
        var child1 = parent.CreateChild();
        var child2 = parent.CreateChild();

        var child1OtherRetire = false;
        var child1OtherRelease = false;
        var child2Release = false;
        var parentOtherRetire = false;
        var parentOtherRelease = false;

        child1.OnRetire(() => child1OtherRetire = true);
        child1.OnRetire(() => throw new InvalidOperationException("child1-retire-boom"));
        child1.OnRelease(() => child1OtherRelease = true);
        child1.OnReleaseAsync(() => ValueTask.FromException(new InvalidOperationException("child1-async-release-boom")));
        child1.OnRelease(() => throw new InvalidOperationException("child1-sync-release-boom"));

        child2.OnRelease(() => child2Release = true);

        parent.OnRetire(() => parentOtherRetire = true);
        parent.OnRetire(() => throw new InvalidOperationException("parent-retire-boom"));
        parent.OnRelease(() => parentOtherRelease = true);
        parent.OnRelease(() => throw new InvalidOperationException("parent-release-boom"));

        Exception? thrown = null;
        try
        {
            await parent.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        Require(thrown is not null, "Cleanup exceptions were silently swallowed on DisposeAsync.");
        Require(reportedErrors.Count == 0,
            "Awaited DisposeAsync unexpectedly duplicated errors to the scope error handler.");
        Require(child1OtherRetire && child1OtherRelease && child2Release && parentOtherRetire && parentOtherRelease,
            "An exception during cleanup prevented remaining cleanup callbacks from running.");
        Require(child1.IsDisposed && child2.IsDisposed && parent.IsDisposed,
            "Scopes did not transition to IsDisposed after cleanup failures.");

        // Verify Retire()-only failure reports once to the error handler and still completes remaining cleanup.
        var standaloneErrors = new List<ErrorReport>();
        var standalone = new LifetimeScope(standaloneErrors.Add);
        var standaloneOtherRan = false;
        standalone.OnRelease(() => standaloneOtherRan = true);
        standalone.OnRelease(() => throw new InvalidOperationException("retire-only-boom"));
        standalone.Retire();
        Require(standaloneOtherRan && standalone.IsDisposed && standaloneErrors.Count == 1 &&
                standaloneErrors[0].Subsystem == ErrorSubsystem.Lifetime &&
                standaloneErrors[0].Phase == ErrorPhase.Teardown,
            "Retire-only cleanup exception was not reported once with teardown context while completing remaining cleanup.");
    }

    private static async Task CheckRepeatedRetirementAndDisposalAsync(IUiDispatcher dispatcher)
    {
        var scope = new LifetimeScope();
        var retireCount = 0;
        var releaseCount = 0;
        scope.OnRetire(() => retireCount++);
        scope.OnRelease(() => releaseCount++);

        scope.Retire();
        scope.Retire();
        var d1 = scope.DisposeAsync().AsTask();
        var d2 = scope.DisposeAsync().AsTask();
        await Task.WhenAll(d1, d2).WaitAsync(Timeout);
        scope.Retire();
        await scope.DisposeAsync().AsTask().WaitAsync(Timeout);
        Require(retireCount == 1 && releaseCount == 1, "Repeated retirement/disposal ran callbacks more than once.");

        var parent = new LifetimeScope();
        var view = new TestView(new TestModel());
        view.AttachContext(new ViewContext(EmptyServices.Instance, parent, dispatcher));
        view.CreateRoot();
        view.Activate();
        view.Retire();
        view.Retire();
        await Task.WhenAll(view.DisposeAsync().AsTask(), view.DisposeAsync().AsTask()).WaitAsync(Timeout);
        view.Retire();

        var feature = new ViewFeature<OwnedResource>(new ViewContext(EmptyServices.Instance, parent, dispatcher), _ => new OwnedResource());
        _ = feature.Context;
        feature.Retire();
        feature.Retire();
        await Task.WhenAll(feature.DisposeAsync().AsTask(), feature.DisposeAsync().AsTask()).WaitAsync(Timeout);
        await parent.DisposeAsync().AsTask().WaitAsync(Timeout);
    }

    private static async Task CheckViewAndViewModelCollectibilityAsync(IUiDispatcher dispatcher)
    {
        var owner = new LifetimeScope();
        var slot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        var host = new ChildViewHost(slot, new ViewContext(EmptyServices.Instance, owner, dispatcher));
        var opFinished = NewSignal();

        var refs = await MountAndRetireAsync(host, dispatcher, opFinished);
        opFinished.TrySetResult(true);
        await dispatcher.InvokeAsync(static () => { }).WaitAsync(Timeout);
        await host.DisposeAsync().AsTask().WaitAsync(Timeout);
        await owner.DisposeAsync().AsTask().WaitAsync(Timeout);
        slot.Dispose();

        await AssertCollectedAsync(refs, "Managed view, ViewModel, or lifetime scope remained rooted after retirement.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference[]> MountAndRetireAsync(
        ChildViewHost host,
        IUiDispatcher dispatcher,
        TaskCompletionSource<bool> opFinished)
    {
        var view = await host.ShowAsync<CollectibleView>();
        var model = view.CurrentModel;
        var refs = new WeakReference[]
        {
            new(view),
            new(model),
            new(view.ViewLifetime),
            new(view.ViewBindingLifetime),
            new(view.ViewActivationLifetime!)
        };

        var started = NewSignal();
        view.ViewLifetime.Run(async _ =>
        {
            started.TrySetResult(true);
            await opFinished.Task;
        });
        await started.Task.WaitAsync(Timeout);

        var button = Gtk.Button.New();
        view.Root.Append(button);
        view.HookSignals(button, static () => { }, static _ => Task.CompletedTask);
        Binding.Connect(view.ViewBindingLifetime, dispatcher,
            BindingEndpoint<string>.ForProperty(model, m => m.Value, propertyName: nameof(TestModel.Value)),
            new BindingEndpoint<string>(() => "", static _ => { }),
            new BindingOptions<string, string> { Mode = BindingMode.OneWay });

        await host.ClearAsync().AsTask().WaitAsync(Timeout);
        return refs;
    }

    private static async Task AssertCollectedAsync(WeakReference[] refs, string message)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            CollectGarbage();
            if (refs.All(static r => !r.IsAlive))
                return;
            await Task.Delay(10);
        }
        Require(refs.All(static r => !r.IsAlive), message);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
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

    private sealed class OwnedResource : IDisposable
    {
        public bool Disposed { get; private set; }
        public int UseCount { get; private set; }

        public void Use()
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            UseCount++;
        }

        public void Dispose() => Disposed = true;
    }

    internal sealed class TestModel : INotifyPropertyChanged
    {
        private string value = "";
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Value
        {
            get => value;
            set
            {
                if (this.value == value) return;
                this.value = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        }
    }

    internal class TestView : View<Gtk.Box, TestModel>
    {
        public TestView(TestModel viewModel) : base(viewModel) { }
        protected override ViewBlueprint Blueprint =>
            new(typeof(ChildPanel).Assembly, "/giral/Giral.Gallery/ChildPanel.ui", "child_panel");

        public LifetimeScope ViewLifetime => Lifetime;
        public LifetimeScope ViewBindingLifetime => BindingLifetime;
        public LifetimeScope? ViewActivationLifetime => ActivationLifetime;
        public TestModel CurrentModel => ViewModel;

        public ValueTask ReplaceModelAsync(TestModel next) => ReplaceViewModelAsync(next);

        public void HookSignals(Gtk.Button button, Action syncHandler, Func<CancellationToken, Task> asyncHandler)
        {
            ConnectSignal(button, Gtk.Button.ClickedSignal, (_, _) => syncHandler());
            ConnectSignalAsync(button, Gtk.Button.ClickedSignal, (_, _, token) => asyncHandler(token));
        }

        protected override void BindBlueprint(Gtk.Builder builder) { }
        protected override void ClearBlueprint() { }
    }

    internal sealed class CollectibleView : TestView
    {
        public CollectibleView() : base(new TestModel { Value = "collectible" }) { }
    }

    private sealed class TestCommand(Action onCanExecute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter)
        {
            onCanExecute();
            return true;
        }
        public void Execute(object? parameter) { }
        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class EmptyServices : IServiceProvider
    {
        internal static EmptyServices Instance { get; } = new();
        public object? GetService(Type serviceType) => null;
    }
}
