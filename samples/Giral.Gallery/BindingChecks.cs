using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Giral;

internal static class BindingChecks
{
    internal static async Task RunAsync(IUiDispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        await CheckOneWayAsync(dispatcher);
        await CheckTwoWayAndValidationAsync(dispatcher);
        await CheckExplicitReverseAsync(dispatcher);
        await CheckOneTimeAsync(dispatcher);
        await CheckOneWayToSourceAsync(dispatcher);
        await CheckConversionsAndNullAsync(dispatcher);
        await CheckNestedAndCombinedAsync(dispatcher);
        await CheckWorkerAndStaleCallbacksAsync(dispatcher);
        await CheckAsyncLatestAsync(dispatcher);

        await CheckConflictingUpdatesDeterministicAsync();
        await CheckConflictingBackgroundAndUiUpdatesAsync(dispatcher);
        await CheckTargetEditSequencePreservedDeterministicAsync();
        await CheckNormalizingSettersAndReentrancyDeterministicAsync();
        await CheckRejectedValuesAndConversionFailuresDeterministicAsync();
        await CheckMultipleBindingsSameSourceDeterministicAsync();
        await CheckDisposalAndObsoleteWorkDeterministicAsync();
        await CheckCollectibilityAfterDisposalDeterministicAsync();
        await CheckGtkWidgetBindingsAsync(dispatcher);
    }

    private static async Task CheckOneWayAsync(IUiDispatcher dispatcher)
    {
        var source = new MutableEndpoint<string>("initial");
        var target = new MutableEndpoint<string>("");
        await using var lifetime = new LifetimeScope();
        using var binding = Binding.Connect(lifetime, dispatcher, source.Endpoint, target.Endpoint,
            new BindingOptions<string, string>() { Mode = BindingMode.OneWay });
        Require(target.Value == "initial", "One-way binding did not initialize its target.");
        source.Set("updated");
        await DrainAsync(dispatcher);
        Require(target.Value == "updated", "One-way binding did not propagate source changes.");
    }

    private static async Task CheckTwoWayAndValidationAsync(IUiDispatcher dispatcher)
    {
        var source = new MutableEndpoint<string>("model");
        var target = new MutableEndpoint<string>("");
        string? validation = null;
        var options = new BindingOptions<string, string>
        {
            Mode = BindingMode.TwoWay,
            ConvertBack = static value => value,
            Validate = static value => value == "rejected" ? "Rejected value" : null,
            ValidationChanged = value => validation = value
        };
        await using var lifetime = new LifetimeScope();
        using var binding = Binding.Connect(lifetime, dispatcher, source.Endpoint, target.Endpoint, options);
        Require(target.Value == "model", "Two-way binding did not initialize its target.");

        target.Set("rejected");
        await DrainAsync(dispatcher);
        Require(source.Value == "model" && validation == "Rejected value",
            "Two-way validation did not reject the source update or report its error.");

        target.Set("accepted");
        await DrainAsync(dispatcher);
        Require(source.Value == "accepted" && validation is null,
            "Two-way binding did not recover after a rejected value.");

        source.Set("from model");
        await DrainAsync(dispatcher);
        Require(target.Value == "from model", "Two-way binding did not propagate source changes.");
    }

    private static async Task CheckExplicitReverseAsync(IUiDispatcher dispatcher)
    {
        var source = new MutableEndpoint<string>("initial");
        var target = new MutableEndpoint<string>("");
        await using var lifetime = new LifetimeScope();
        using var binding = Binding.Connect(lifetime, dispatcher, source.Endpoint, target.Endpoint,
            new BindingOptions<string, string>
            {
                Mode = BindingMode.TwoWay,
                ConvertBack = static value => value,
                UpdateSourceTrigger = BindingUpdateSourceTrigger.Explicit
            });
        target.Set("pending");
        await DrainAsync(dispatcher);
        Require(source.Value == "initial", "Explicit reverse binding updated its source before UpdateSource.");
        binding.UpdateSource();
        Require(source.Value == "pending", "Explicit reverse binding did not update its source on request.");
    }

    private static async Task CheckOneTimeAsync(IUiDispatcher dispatcher)
    {
        var source = new MutableEndpoint<string>("once");
        var target = new MutableEndpoint<string>("");
        await using var lifetime = new LifetimeScope();
        using var binding = Binding.Connect(lifetime, dispatcher, source.Endpoint, target.Endpoint,
            new BindingOptions<string, string>() { Mode = BindingMode.OneTime });
        source.Set("later");
        await DrainAsync(dispatcher);
        Require(target.Value == "once", "One-time binding responded to a later source change.");
    }

    private static async Task CheckOneWayToSourceAsync(IUiDispatcher dispatcher)
    {
        var source = new MutableEndpoint<string>("source");
        var target = new MutableEndpoint<string>("target");
        await using var lifetime = new LifetimeScope();
        using var binding = Binding.Connect(lifetime, dispatcher, source.Endpoint, target.Endpoint,
            new BindingOptions<string, string>
            {
                Mode = BindingMode.OneWayToSource,
                ConvertBack = static value => value
            });
        Require(source.Value == "target", "One-way-to-source binding did not initialize its source.");
        target.Set("new target");
        await DrainAsync(dispatcher);
        Require(source.Value == "new target", "One-way-to-source binding did not propagate target changes.");
    }

    private static async Task CheckConversionsAndNullAsync(IUiDispatcher dispatcher)
    {
        var source = new MutableEndpoint<int>(12);
        var target = new MutableEndpoint<string>("");
        await using var lifetime = new LifetimeScope();
        using (var binding = Binding.Connect(lifetime, dispatcher, source.Endpoint, target.Endpoint,
            new BindingOptions<int, string>
            {
                Mode = BindingMode.TwoWay,
                Convert = static value => value.ToString(CultureInfo.InvariantCulture),
                ConvertBack = static value => int.Parse(value, CultureInfo.InvariantCulture)
            }))
        {
            Require(target.Value == "12", "Binding conversion did not format the source value.");
            target.Set("27");
            await DrainAsync(dispatcher);
            Require(source.Value == 27, "Reverse binding conversion did not update the source.");
        }

        var nullableSource = new MutableEndpoint<string?>(null);
        var nullableTarget = new MutableEndpoint<string?>("not null");
        await using var nullableLifetime = new LifetimeScope();
        using var nullBinding = Binding.Connect(nullableLifetime, dispatcher, nullableSource.Endpoint,
            nullableTarget.Endpoint, new BindingOptions<string?, string?> { Mode = BindingMode.OneWay });
        Require(nullableTarget.Value is null, "A null source value did not reach its target.");

        var fallbackSource = new MutableEndpoint<int?>(null);
        var fallbackTarget = new MutableEndpoint<string>("");
        await using var fallbackLifetime = new LifetimeScope();
        using var fallbackBinding = Binding.Connect(fallbackLifetime, dispatcher, fallbackSource.Endpoint, fallbackTarget.Endpoint,
            new BindingOptions<int?, string>
            {
                Convert = static value => value.GetValueOrDefault().ToString(CultureInfo.InvariantCulture),
                HasFallbackValue = true,
                FallbackValue = "fallback"
            });
        Require(fallbackTarget.Value == "fallback", "A null input did not use the configured binding fallback.");
        fallbackSource.Set(7);
        await DrainAsync(dispatcher);
        Require(fallbackTarget.Value == "7", "The fallback remained after a valid input arrived.");
    }

    private static async Task CheckNestedAndCombinedAsync(IUiDispatcher dispatcher)
    {
        var first = new MutableEndpoint<int>(2);
        var second = new MutableEndpoint<int>(5);
        var parent = new MutableEndpoint<MutableEndpoint<int>?>(first);
        var constant = new BindingEndpoint<int>(() => 10);
        var path = BindingEndpoint<int>.ForPath(parent.Endpoint, static child => child.Endpoint, -1);
        var combined = BindingEndpoint<int>.Combine([path, constant], static values => values[0] + values[1]);
        var target = new MutableEndpoint<int>(0);
        await using var lifetime = new LifetimeScope();
        using var binding = Binding.Connect(lifetime, dispatcher, combined, target.Endpoint, new BindingOptions<int, int>());
        Require(target.Value == 12, "The nested endpoint did not initialize with the combined input.");
        parent.Set(second);
        await DrainAsync(dispatcher);
        Require(target.Value == 15, "Replacing a nested value did not rebind.");
        var writes = target.Writes;
        first.Set(90);
        await DrainAsync(dispatcher);
        Require(target.Writes == writes, "The superseded child published a binding update.");
        second.Set(6);
        await DrainAsync(dispatcher);
        Require(target.Value == 16, "The replacement child was not observed.");
        parent.Set(null);
        await DrainAsync(dispatcher);
        Require(target.Value == 9, "A null nested value did not use its fallback.");
    }

    private static async Task CheckWorkerAndStaleCallbacksAsync(IUiDispatcher dispatcher)
    {
        var source = new MutableEndpoint<int>(0);
        var target = new MutableEndpoint<int>(-1);
        var lifetime = new LifetimeScope();
        var binding = Binding.Connect(lifetime, dispatcher, source.Endpoint, target.Endpoint,
            new BindingOptions<int, int> { Mode = BindingMode.OneWay });
        var workerUpdate = Task.Run(() =>
        {
            source.Set(1);
            source.Set(2);
            source.Set(3);
        });
        await workerUpdate;
        await DrainAsync(dispatcher);
        Require(target.Value == 3, "Worker-thread source notifications did not reach the UI target.");

        var producer = new Thread(() => source.Set(4));
        producer.Start();
        producer.Join();
        await lifetime.DisposeAsync();
        await DrainAsync(dispatcher);
        Require(target.Value == 3, "A queued binding update ran after its lifetime was released.");
        binding.Dispose();
    }

    private static async Task CheckAsyncLatestAsync(IUiDispatcher dispatcher)
    {
        await using var lifetime = new LifetimeScope();
        var source = new MutableEndpoint<int>(1);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var displayed = 0;
        using var binding = AsyncBinding.Connect(lifetime, dispatcher, source.Endpoint,
            new BindingEndpoint<int>(() => displayed, value =>
            {
                displayed = value;
                delivered.TrySetResult(value);
            }),
            (request, _) => new ValueTask<int>(request == 1 ? first.Task : second.Task),
            value => released.TrySetResult(value));

        try
        {
            source.Set(2);
            await DrainAsync(dispatcher);
            second.SetResult(22);
            Require(await delivered.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 22,
                "The current async binding result was not applied.");
            first.SetResult(11);
            Require(await released.Task.WaitAsync(TimeSpan.FromSeconds(2)) == 11 && displayed == 22,
                "A superseded async binding result was published instead of released.");
        }
        finally
        {
            first.TrySetCanceled();
            second.TrySetCanceled();
        }
    }

    private static async Task CheckConflictingUpdatesDeterministicAsync()
    {
        var manual = new ManualDispatcher();
        await using var lifetime = new LifetimeScope();

        // 1. Source queues target update, user edits target before pump executes: user edit must win.
        var source1 = new MutableEndpoint<string>("initial");
        var target1 = new MutableEndpoint<string>("");
        using var b1 = Binding.Connect(lifetime, manual, source1.Endpoint, target1.Endpoint,
            new BindingOptions<string, string> { Mode = BindingMode.TwoWay });
        source1.Set("from-model");
        target1.Set("user-edit");
        manual.Drain();
        Require(source1.Value == "user-edit" && target1.Value == "user-edit",
            $"Expected user edit to win over unapplied source update, got source='{source1.Value}', target='{target1.Value}'.");

        // 2. Target queues source update, model updates before pump executes: newer model update must win.
        var source2 = new MutableEndpoint<string>("initial");
        var target2 = new MutableEndpoint<string>("");
        using var b2 = Binding.Connect(lifetime, manual, source2.Endpoint, target2.Endpoint,
            new BindingOptions<string, string> { Mode = BindingMode.TwoWay });
        target2.Set("user-edit");
        source2.Set("from-model");
        manual.Drain();
        Require(source2.Value == "from-model" && target2.Value == "from-model",
            $"Expected newer source update to win over stale target edit, got source='{source2.Value}', target='{target2.Value}'.");

        // 3. Alternating source -> target -> source before drain: last source wins without coalescing out order.
        var source3 = new MutableEndpoint<string>("s0");
        var target3 = new MutableEndpoint<string>("");
        using var b3 = Binding.Connect(lifetime, manual, source3.Endpoint, target3.Endpoint,
            new BindingOptions<string, string> { Mode = BindingMode.TwoWay });
        source3.Set("s1");
        target3.Set("t2");
        source3.Set("s3");
        manual.Drain();
        Require(source3.Value == "s3" && target3.Value == "s3",
            $"Alternating source/target/source lost latest source: source='{source3.Value}', target='{target3.Value}'.");

        // 4. Alternating target -> source -> target before drain: last target wins.
        var source4 = new MutableEndpoint<string>("s0");
        var target4 = new MutableEndpoint<string>("");
        using var b4 = Binding.Connect(lifetime, manual, source4.Endpoint, target4.Endpoint,
            new BindingOptions<string, string> { Mode = BindingMode.TwoWay });
        target4.Set("t1");
        source4.Set("s2");
        target4.Set("t3");
        manual.Drain();
        Require(source4.Value == "t3" && target4.Value == "t3",
            $"Alternating target/source/target lost latest target: source='{source4.Value}', target='{target4.Value}'.");

        // 5. Explicit UpdateSource supersedes an earlier pending ToTarget update.
        var source5 = new MutableEndpoint<string>("s0");
        var target5 = new MutableEndpoint<string>("");
        using var b5 = Binding.Connect(lifetime, manual, source5.Endpoint, target5.Endpoint,
            new BindingOptions<string, string>
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = BindingUpdateSourceTrigger.Explicit
            });
        source5.Set("s1");
        target5.Set("manual-edit");
        b5.UpdateSource();
        manual.Drain();
        Require(source5.Value == "manual-edit" && target5.Value == "manual-edit",
            "Explicit UpdateSource did not supersede an earlier queued source update.");

        lifetime.Retire();
    }

    private static async Task CheckConflictingBackgroundAndUiUpdatesAsync(IUiDispatcher realDispatcher)
    {
        var manual = new ManualDispatcher();
        await using var lifetime = new LifetimeScope();
        var source = new MutableEndpoint<string>("initial");
        var target = new MutableEndpoint<string>("");
        var targetReadsOnUiOnly = true;
        var targetEndpoint = new BindingEndpoint<string>(
            () =>
            {
                if (!manual.CheckAccess()) targetReadsOnUiOnly = false;
                return target.Value;
            },
            value =>
            {
                if (!manual.CheckAccess()) targetReadsOnUiOnly = false;
                target.Set(value);
            },
            target.Endpoint.Subscribe);

        using var binding = Binding.Connect(lifetime, manual, source.Endpoint, targetEndpoint,
            new BindingOptions<string, string> { Mode = BindingMode.TwoWay });

        // Background thread writes model while UI thread has not pumped yet, then UI edits target.
        var bg = new Thread(() => source.Set("bg-model"));
        bg.Start();
        bg.Join();

        target.Set("ui-edit");
        manual.Drain();

        Require(targetReadsOnUiOnly, "Target endpoint was accessed off the UI thread.");
        Require(source.Value == "ui-edit" && target.Value == "ui-edit",
            $"UI edit was overwritten by pending background model update: source='{source.Value}', target='{target.Value}'.");

        // Verify UI-affine source path is never read on background thread during background parent change.
        var uiAffineReadOnBg = false;
        var child = new MutableEndpoint<int>(10);
        var parent = new MutableEndpoint<MutableEndpoint<int>?>(child);
        var path = BindingEndpoint<int>.ForPath(parent.Endpoint, c => new BindingEndpoint<int>(
            () =>
            {
                if (!realDispatcher.CheckAccess()) uiAffineReadOnBg = true;
                return c.Value;
            },
            Subscribe: c.Endpoint.Subscribe), -1);
        var pathTarget = new MutableEndpoint<int>(0);
        using var pathBinding = Binding.Connect(lifetime, realDispatcher, path, pathTarget.Endpoint,
            new BindingOptions<int, int> { Mode = BindingMode.OneWay });

        await Task.Run(() => child.Set(42));
        await DrainAsync(realDispatcher);
        Require(!uiAffineReadOnBg && pathTarget.Value == 42,
            "Background child notification read UI-affine path off the UI thread or missed update.");
    }

    private static async Task CheckTargetEditSequencePreservedDeterministicAsync()
    {
        var manual = new ManualDispatcher();
        await using var lifetime = new LifetimeScope();

        // 1. Valid edit followed immediately by invalid edit before drain: valid edit still reaches source.
        var source = new MutableEndpoint<int>(0);
        var target = new MutableEndpoint<string>("");
        string? validation = null;
        using var binding = Binding.Connect(lifetime, manual, source.Endpoint, target.Endpoint,
            new BindingOptions<int, string>
            {
                Mode = BindingMode.TwoWay,
                Convert = static v => v.ToString(CultureInfo.InvariantCulture),
                ConvertBack = static s => int.Parse(s, CultureInfo.InvariantCulture),
                Validate = static v => v < 0 ? "Must be non-negative" : null,
                ValidationChanged = msg => validation = msg
            });
        target.Set("15");
        target.Set("-3");
        manual.Drain();
        Require(source.Value == 15 && target.Value == "-3" && validation == "Must be non-negative",
            $"Target edits were coalesced improperly: source={source.Value}, target='{target.Value}', validation='{validation}'.");

        // 2. Individual valid writes reach source in sequence.
        var log = new List<string>();
        var loggedSource = new MutableEndpoint<string>("init", onWrite: v => log.Add(v));
        var target2 = new MutableEndpoint<string>("");
        using var binding2 = Binding.Connect(lifetime, manual, loggedSource.Endpoint, target2.Endpoint,
            new BindingOptions<string, string> { Mode = BindingMode.TwoWay });
        target2.Set("alpha");
        target2.Set("beta");
        manual.Drain();
        Require(log.SequenceEqual(["alpha", "beta"]),
            $"Expected sequential target edits [alpha, beta], got [{string.Join(", ", log)}].");

        lifetime.Retire();
    }

    private static async Task CheckNormalizingSettersAndReentrancyDeterministicAsync()
    {
        var manual = new ManualDispatcher();
        await using var lifetime = new LifetimeScope();

        // 1. Clamping setter that fires PropertyChanged synchronously during Write.
        var clamped = new ClampedModel(50);
        var target = new MutableEndpoint<int>(0);
        using var b1 = Binding.Connect(lifetime, manual,
            BindingEndpoint<int>.ForProperty(clamped, static m => m.Value, static (m, v) => m.Value = v, nameof(ClampedModel.Value)),
            target.Endpoint,
            new BindingOptions<int, int> { Mode = BindingMode.TwoWay });

        target.Set(150);
        manual.Drain();
        Require(clamped.Value == 100 && target.Value == 100,
            $"Clamping setter left widget inconsistent: model={clamped.Value}, target={target.Value}.");

        // 2. Clamping setter when model is ALREADY 100 (so PropertyChanged does NOT fire!).
        target.Set(250);
        manual.Drain();
        Require(clamped.Value == 100 && target.Value == 100,
            $"No-notify clamping setter left widget inconsistent: model={clamped.Value}, target={target.Value}.");

        // 3. Reentrant PropertyChanged handler that modifies the model synchronously inside Write.
        var reentrantModel = new ClampedModel(10);
        var reentrantTarget = new MutableEndpoint<int>(0);
        reentrantModel.PropertyChanged += (_, _) =>
        {
            if (reentrantModel.Value == 25)
                reentrantModel.Value = 30;
        };
        using var b2 = Binding.Connect(lifetime, manual,
            BindingEndpoint<int>.ForProperty(reentrantModel, static m => m.Value, static (m, v) => m.Value = v, nameof(ClampedModel.Value)),
            reentrantTarget.Endpoint,
            new BindingOptions<int, int> { Mode = BindingMode.TwoWay });
        reentrantTarget.Set(25);
        manual.Drain();
        Require(reentrantModel.Value == 30 && reentrantTarget.Value == 30,
            $"Reentrant PropertyChanged update failed to reconcile: model={reentrantModel.Value}, target={reentrantTarget.Value}.");

        // 4. Competing normalizers between source (rounds to even >= 0) and target (clamps <= 5) must terminate cleanly.
        var evenSource = new NormalizingEndpoint<int>(0, v => v <= 0 ? 0 : (v % 2 == 0 ? v : v + 1));
        var oddMaxTarget = new NormalizingEndpoint<int>(0, v => Math.Clamp(v, 0, 5));
        using var b3 = Binding.Connect(lifetime, manual, evenSource.Endpoint, oddMaxTarget.Endpoint,
            new BindingOptions<int, int> { Mode = BindingMode.TwoWay });
        evenSource.Set(6); // writes 6 -> target clamps to 5 -> notifies 5 -> source rounds to 6 -> reconciles (suppressed).
        manual.Drain();
        Require(evenSource.Writes < 10 && oddMaxTarget.Writes < 10,
            $"Competing normalizers looped excessively: sourceWrites={evenSource.Writes}, targetWrites={oddMaxTarget.Writes}.");

        lifetime.Retire();
    }

    private static async Task CheckRejectedValuesAndConversionFailuresDeterministicAsync()
    {
        var manual = new ManualDispatcher();
        var scopeErrors = new List<ErrorReport>();
        await using var lifetime = new LifetimeScope(scopeErrors.Add);

        // 1. ConvertBack failure with ValidationChanged: source unchanged, target kept, clears on recovery.
        var source1 = new MutableEndpoint<int>(10);
        var target1 = new MutableEndpoint<string>("");
        string? validation1 = null;
        using var b1 = Binding.Connect(lifetime, manual, source1.Endpoint, target1.Endpoint,
            new BindingOptions<int, string>
            {
                Mode = BindingMode.TwoWay,
                Convert = static v => v.ToString(CultureInfo.InvariantCulture),
                ConvertBack = static s => int.Parse(s, CultureInfo.InvariantCulture),
                ValidationChanged = msg => validation1 = msg
            });
        target1.Set("not-a-number");
        manual.Drain();
        Require(source1.Value == 10 && target1.Value == "not-a-number" && !string.IsNullOrEmpty(validation1),
            "ConvertBack failure did not preserve target or report validation.");

        source1.Set(42);
        manual.Drain();
        Require(target1.Value == "42" && validation1 is null,
            "Source update after ConvertBack failure did not clear validation and refresh target.");

        // 2. Setter throws exception (rejected by model) with ValidationChanged.
        var throwingSource = new RejectingEndpoint(5);
        var target2 = new MutableEndpoint<int>(0);
        string? validation2 = null;
        using var b2 = Binding.Connect(lifetime, manual, throwingSource.Endpoint, target2.Endpoint,
            new BindingOptions<int, int>
            {
                Mode = BindingMode.TwoWay,
                ValidationChanged = msg => validation2 = msg
            });
        target2.Set(-9);
        manual.Drain();
        Require(throwingSource.Value == 5 && target2.Value == -9 && validation2 == "Negative rejected",
            $"Setter exception rejection did not report to ValidationChanged: '{validation2}'.");

        target2.Set(8);
        manual.Drain();
        Require(throwingSource.Value == 8 && validation2 is null,
            "Binding did not recover after setter exception rejection.");

        // 3. Silent-ignoring setter reconciles target back to canonical source value.
        var silentRejectModel = new SilentRejectEndpoint(7);
        var target3 = new MutableEndpoint<int>(0);
        using var b3 = Binding.Connect(lifetime, manual, silentRejectModel.Endpoint, target3.Endpoint,
            new BindingOptions<int, int> { Mode = BindingMode.TwoWay });
        target3.Set(-1);
        manual.Drain();
        Require(silentRejectModel.Value == 7 && target3.Value == 7,
            $"Silent-ignoring setter did not reconcile target back to canonical 7 (target={target3.Value}).");

        // 4. Forward Convert failure with and without FallbackValue.
        var badForwardSource = new MutableEndpoint<string>("12");
        var badForwardTarget = new MutableEndpoint<int>(0);
        string? validation4 = null;
        using var b4 = Binding.Connect(lifetime, manual, badForwardSource.Endpoint, badForwardTarget.Endpoint,
            new BindingOptions<string, int>
            {
                Mode = BindingMode.OneWay,
                Convert = static s => int.Parse(s, CultureInfo.InvariantCulture),
                ValidationChanged = msg => validation4 = msg
            });
        Require(badForwardTarget.Value == 12, "Initial forward conversion failed.");
        badForwardSource.Set("bad");
        manual.Drain();
        Require(badForwardTarget.Value == 12 && !string.IsNullOrEmpty(validation4),
            "Forward conversion failure without fallback overwrote valid target or failed to report.");
        badForwardSource.Set("99");
        manual.Drain();
        Require(badForwardTarget.Value == 99 && validation4 is null,
            "Forward conversion did not recover after valid source input.");

        var fallbackForwardSource = new MutableEndpoint<string>("12");
        var fallbackForwardTarget = new MutableEndpoint<int>(0);
        using var b5 = Binding.Connect(lifetime, manual, fallbackForwardSource.Endpoint, fallbackForwardTarget.Endpoint,
            new BindingOptions<string, int>
            {
                Mode = BindingMode.OneWay,
                Convert = static s => int.Parse(s, CultureInfo.InvariantCulture),
                HasFallbackValue = true,
                FallbackValue = -1
            });
        fallbackForwardSource.Set("bad");
        manual.Drain();
        Require(fallbackForwardTarget.Value == -1,
            "Forward conversion failure with HasFallbackValue did not apply FallbackValue.");
        fallbackForwardSource.Set("33");
        manual.Drain();
        Require(fallbackForwardTarget.Value == 33,
            "Forward conversion with fallback did not recover on valid input.");

        // 5. Unhandled ConvertBack failure without ValidationChanged reports to LifetimeScope without crashing pump.
        var unhandledSource = new MutableEndpoint<int>(1);
        var unhandledTarget = new MutableEndpoint<string>("");
        using var b6 = Binding.Connect(lifetime, manual, unhandledSource.Endpoint, unhandledTarget.Endpoint,
            new BindingOptions<int, string>
            {
                Mode = BindingMode.TwoWay,
                Convert = static v => v.ToString(CultureInfo.InvariantCulture),
                ConvertBack = static s => int.Parse(s, CultureInfo.InvariantCulture)
            });
        unhandledTarget.Set("bad");
        manual.Drain();
        Require(scopeErrors.Count == 1 && scopeErrors[0].Subsystem == ErrorSubsystem.Binding && unhandledSource.Value == 1,
            "Unhandled ConvertBack failure did not report to LifetimeScope.");

        lifetime.Retire();
    }

    private static async Task CheckMultipleBindingsSameSourceDeterministicAsync()
    {
        var manual = new ManualDispatcher();
        await using var lifetime = new LifetimeScope();
        var model = new ClampedModel(20);
        var sourceEndpoint = BindingEndpoint<int>.ForProperty(
            model, static m => m.Value, static (m, v) => m.Value = v, nameof(ClampedModel.Value));

        var t1 = new MutableEndpoint<int>(0);
        var t2 = new MutableEndpoint<string>("");
        var t3 = new MutableEndpoint<int>(0);

        var b1 = Binding.Connect(lifetime, manual, sourceEndpoint, t1.Endpoint,
            new BindingOptions<int, int> { Mode = BindingMode.TwoWay });
        var b2 = Binding.Connect(lifetime, manual, sourceEndpoint, t2.Endpoint,
            new BindingOptions<int, string>
            {
                Mode = BindingMode.OneWay,
                Convert = static v => $"v={v}"
            });
        var b3 = Binding.Connect(lifetime, manual, sourceEndpoint, t3.Endpoint,
            new BindingOptions<int, int> { Mode = BindingMode.TwoWay });

        t1.Set(150);
        manual.Drain();
        Require(model.Value == 100 && t1.Value == 100 && t2.Value == "v=100" && t3.Value == 100,
            $"Multi-binding normalization mismatch: model={model.Value}, t1={t1.Value}, t2='{t2.Value}', t3={t3.Value}.");

        b2.Dispose();
        t3.Set(40);
        manual.Drain();
        Require(model.Value == 40 && t1.Value == 40 && t2.Value == "v=100" && t3.Value == 40,
            "Disposing one observer affected sibling bindings.");

        b1.Dispose();
        b3.Dispose();
        lifetime.Retire();
    }

    private static async Task CheckDisposalAndObsoleteWorkDeterministicAsync()
    {
        var manual = new ManualDispatcher();

        // 1. Dispose binding while both ToTarget and ToSource are pending in dispatcher.
        await using (var lifetime = new LifetimeScope())
        {
            var source = new MutableEndpoint<string>("old");
            var target = new MutableEndpoint<string>("");
            var binding = Binding.Connect(lifetime, manual, source.Endpoint, target.Endpoint,
                new BindingOptions<string, string> { Mode = BindingMode.TwoWay });
            source.Set("queued-source");
            target.Set("queued-target");
            binding.Dispose();
            manual.Drain();
            Require(source.Value == "queued-source" && target.Value == "queued-target",
                "Unexpected endpoint mutation after binding disposal.");
            Require(source.Writes == 1 && target.Writes == 2,
                $"Pending updates ran after binding disposal: sourceWrites={source.Writes}, targetWrites={target.Writes}.");
            lifetime.Retire();
        }

        // 2. Simulated model replacement: retire old binding lifetime while old updates are queued.
        await using (var viewLifetime = new LifetimeScope())
        {
            var bindingLifetime = viewLifetime.CreateChild();
            var oldModel = new MutableEndpoint<string>("old");
            var newModel = new MutableEndpoint<string>("new");
            var widget = new MutableEndpoint<string>("");
            Binding.Connect(bindingLifetime, manual, oldModel.Endpoint, widget.Endpoint,
                new BindingOptions<string, string> { Mode = BindingMode.TwoWay });

            oldModel.Set("stale-from-old");
            bindingLifetime.Retire();

            var nextBindingLifetime = viewLifetime.CreateChild();
            Binding.Connect(nextBindingLifetime, manual, newModel.Endpoint, widget.Endpoint,
                new BindingOptions<string, string> { Mode = BindingMode.TwoWay });

            manual.Drain();
            Require(widget.Value == "new" && oldModel.Value == "stale-from-old",
                $"Queued work from obsolete binding affected replacement binding: widget='{widget.Value}'.");
            viewLifetime.Retire();
        }

        // 3. Reentrant disposal inside target.Write must not crash or run post-write callbacks.
        await using (var lifetime = new LifetimeScope())
        {
            var source = new MutableEndpoint<string>("init");
            BindingHandle? handle = null;
            var validationCalledAfterDispose = false;
            var target = new BindingEndpoint<string>(
                () => "",
                value =>
                {
                    if (value == "dispose-me")
                        handle?.Dispose();
                });
            handle = Binding.Connect(lifetime, manual, source.Endpoint, target,
                new BindingOptions<string, string>
                {
                    Mode = BindingMode.OneWay,
                    Validate = _ => null,
                    ValidationChanged = _ =>
                    {
                        if (source.Value == "dispose-me")
                            validationCalledAfterDispose = true;
                    }
                });
            source.Set("dispose-me");
            manual.Drain();
            Require(!validationCalledAfterDispose, "ValidationChanged ran after reentrant disposal in target.Write.");
            lifetime.Retire();
        }
    }

    private static async Task CheckCollectibilityAfterDisposalDeterministicAsync()
    {
        var manual = new ManualDispatcher();
        await using var lifetime = new LifetimeScope();
        var (handle, refs) = CreateDisposedBindingForGc(lifetime, manual);
        handle.Dispose();
        manual.Drain();

        for (var i = 0; i < 20; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (refs.All(static r => !r.IsAlive))
                break;
            Thread.Sleep(5);
        }

        Require(refs.All(static r => !r.IsAlive),
            "Disposed BindingHandle retained source, target, or ValidationChanged closure.");
        GC.KeepAlive(handle);
        lifetime.Retire();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (BindingHandle Handle, WeakReference[] Refs) CreateDisposedBindingForGc(
        LifetimeScope lifetime,
        IUiDispatcher dispatcher)
    {
        var source = new MutableEndpoint<string>("a");
        var target = new MutableEndpoint<string>("b");
        var closureState = new object();
        var handle = Binding.Connect(lifetime, dispatcher, source.Endpoint, target.Endpoint,
            new BindingOptions<string, string>
            {
                Mode = BindingMode.TwoWay,
                ValidationChanged = _ => GC.KeepAlive(closureState)
            });
        return (handle, [new WeakReference(source), new WeakReference(target), new WeakReference(closureState)]);
    }

    private static async Task CheckGtkWidgetBindingsAsync(IUiDispatcher dispatcher)
    {
        await using var lifetime = new LifetimeScope();

        // 1. Gtk.Entry TwoWay with normalizing setter + validation + conflicting edit.
        var model = new NormalizedTextModel("start");
        var entry = Gtk.Entry.New();
        string? entryValidation = null;
        var modelEndpoint = BindingEndpoint<string>.ForProperty(
            model, static m => m.Text, static (m, v) => m.Text = v, nameof(NormalizedTextModel.Text));
        var entryEndpoint = EntryTextEndpoint(entry);

        using var entryBinding = Binding.Connect(lifetime, dispatcher, modelEndpoint, entryEndpoint,
            new BindingOptions<string, string>
            {
                Mode = BindingMode.TwoWay,
                Validate = static v => string.IsNullOrWhiteSpace(v) ? "Required" : null,
                ValidationChanged = msg => entryValidation = msg
            });
        Require(entry.GetText() == "START", $"Gtk.Entry did not receive normalized initial text: '{entry.GetText()}'.");

        entry.SetText("  hello  ");
        await DrainAsync(dispatcher);
        Require(model.Text == "HELLO" && entry.GetText() == "HELLO" && entryValidation is null,
            $"Gtk.Entry TwoWay normalization failed: model='{model.Text}', entry='{entry.GetText()}'.");

        entry.SetText("   ");
        await DrainAsync(dispatcher);
        Require(model.Text == "HELLO" && entry.GetText() == "   " && entryValidation == "Required",
            "Gtk.Entry validation rejection did not preserve user input and keep model unchanged.");

        // Conflicting model update queued, then user edits Gtk.Entry before dispatcher drains.
        model.Text = "from-model";
        entry.SetText("user-typed");
        await DrainAsync(dispatcher);
        Require(model.Text == "USER-TYPED" && entry.GetText() == "USER-TYPED",
            $"Gtk.Entry conflicting edit was lost: model='{model.Text}', entry='{entry.GetText()}'.");

        // 2. Gtk.SpinButton (native clamping 0..100) TwoWay with model.
        var spinModel = new MutableEndpoint<double>(25);
        var spin = Gtk.SpinButton.NewWithRange(0, 100, 1);
        var spinEndpoint = SpinValueEndpoint(spin);
        using var spinBinding = Binding.Connect(lifetime, dispatcher, spinModel.Endpoint, spinEndpoint,
            new BindingOptions<double, double> { Mode = BindingMode.TwoWay });
        Require(spin.GetValue() == 25, "Gtk.SpinButton did not initialize.");

        spinModel.Set(150);
        await DrainAsync(dispatcher);
        Require(spin.GetValue() == 100 && spinModel.Value == 100,
            $"Gtk.SpinButton native clamp did not sync back to model: spin={spin.GetValue()}, model={spinModel.Value}.");

        // 3. Gtk.CheckButton TwoWay + Gtk.Label OneWay.
        var checkModel = new MutableEndpoint<bool>(false);
        var check = Gtk.CheckButton.New();
        var checkLabel = Gtk.Label.New("");
        using var checkBinding = Binding.Connect(lifetime, dispatcher, checkModel.Endpoint, CheckActiveEndpoint(check),
            new BindingOptions<bool, bool> { Mode = BindingMode.TwoWay });
        using var labelBinding = Binding.Connect(lifetime, dispatcher, checkModel.Endpoint, LabelEndpoint(checkLabel),
            new BindingOptions<bool, string>
            {
                Mode = BindingMode.OneWay,
                Convert = static b => b ? "On" : "Off"
            });
        check.SetActive(true);
        await DrainAsync(dispatcher);
        Require(checkModel.Value && checkLabel.GetLabel() == "On",
            $"Gtk.CheckButton / Gtk.Label interaction failed: model={checkModel.Value}, label='{checkLabel.GetLabel()}'.");

        // 4. Inspect native GBinding behavior on both GTK widgets and a generated FormProjection:
        // Verify GTK's GBinding drops synchronous notify during g_object_set_property (documenting
        // why managed Binding reconciliation is distinct from native GBinding).
        var entryA = Gtk.Entry.New();
        entryA.SetMaxLength(4);
        var entryB = Gtk.Entry.New();
        var nativeBinding = entryB.BindProperty("text", entryA, "text", GObject.BindingFlags.Bidirectional | GObject.BindingFlags.SyncCreate);
        entryB.SetText("123456");
        // entryA clamps to "1234", and GBinding's internal is_updating flag suppresses entryA's synchronous
        // notify::text from updating entryB back to "1234"!
        Require(entryA.GetText() == "1234" && entryB.GetText() == "123456",
            "Expected GTK GBinding to demonstrate lack of synchronous reverse reconciliation on target clamp.");
        nativeBinding.Unbind();

        var projectedForm = new GalleryForm { Limit = 25 };
        Giral.Generated.GalleryModels.FormProjection.GetGType();
        using var projectionBuilder = Gtk.Builder.New();
        projectionBuilder.AddFromString("""
            <interface>
              <object class="GiralGalleryModelsForm" id="proj" />
            </interface>
            """, -1);
        using var projection = projectionBuilder.GetObject("proj") as Giral.Generated.GalleryModels.FormProjection
            ?? throw new InvalidOperationException("Could not instantiate generated FormProjection.");
        projection.Attach(projectedForm, lifetime);
        var spinProjected = Gtk.SpinButton.NewWithRange(0, 500, 1);
        var projectedBinding = spinProjected.BindProperty("value", projection, "limit",
            GObject.BindingFlags.Bidirectional | GObject.BindingFlags.SyncCreate);
        spinProjected.SetValue(250);
        // GalleryForm.Limit clamps 250 -> 100 and fires PropertyChanged("Limit") synchronously during
        // SetNativeProperty, which triggers ProjectionAttachment -> projection.Notify("limit").
        // Native GBinding suppresses that reverse Notify because its is_updating flag is set, leaving
        // spinProjected at 250 while projectedForm.Limit is 100.
        Require(projectedForm.Limit == 100 && spinProjected.GetValue() == 250,
            $"Unexpected native GBinding projection behavior: model={projectedForm.Limit}, spin={spinProjected.GetValue()}.");
        projectedBinding.Unbind();
    }

    private static BindingEndpoint<string> EntryTextEndpoint(Gtk.Entry entry) => new(
        () => entry.GetText() ?? string.Empty,
        value => entry.SetText(value),
        changed =>
        {
            GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> handler = (_, _) => changed();
            GObject.Object.NotifySignal.Connect(entry, handler, detail: "text");
            return new ActionSubscription(() => GObject.Object.NotifySignal.Disconnect(entry, handler));
        });

    private static BindingEndpoint<double> SpinValueEndpoint(Gtk.SpinButton spin) => new(
        () => spin.GetValue(),
        value => spin.SetValue(value),
        changed =>
        {
            GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> handler = (_, _) => changed();
            GObject.Object.NotifySignal.Connect(spin, handler, detail: "value");
            return new ActionSubscription(() => GObject.Object.NotifySignal.Disconnect(spin, handler));
        });

    private static BindingEndpoint<bool> CheckActiveEndpoint(Gtk.CheckButton check) => new(
        () => check.GetActive(),
        value => check.SetActive(value),
        changed =>
        {
            GObject.SignalHandler<GObject.Object, GObject.Object.NotifySignalArgs> handler = (_, _) => changed();
            GObject.Object.NotifySignal.Connect(check, handler, detail: "active");
            return new ActionSubscription(() => GObject.Object.NotifySignal.Disconnect(check, handler));
        });

    private static BindingEndpoint<string> LabelEndpoint(Gtk.Label label) => new(
        () => label.GetLabel() ?? string.Empty,
        value => label.SetLabel(value));

    private static async Task DrainAsync(IUiDispatcher dispatcher) =>
        await dispatcher.InvokeAsync(() => dispatcher.VerifyAccess());

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class ManualDispatcher : IUiDispatcher
    {
        private readonly int uiThread = Environment.CurrentManagedThreadId;
        private readonly object gate = new();
        private readonly Queue<Action> queue = new();

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThread;

        public void VerifyAccess()
        {
            if (!CheckAccess())
                throw new InvalidOperationException("Not on UI thread.");
        }

        public void Post(Action action)
        {
            lock (gate) queue.Enqueue(action);
        }

        public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
        {
            VerifyAccess();
            Drain();
            action();
            return Task.CompletedTask;
        }

        public void Drain()
        {
            VerifyAccess();
            while (true)
            {
                Action? next;
                lock (gate)
                {
                    if (!queue.TryDequeue(out next))
                        return;
                }
                next();
            }
        }
    }

    private sealed class MutableEndpoint<T>(T value, Action<T>? onWrite = null)
    {
        private T value = value;
        private Action? changed;

        internal T Value => value;
        internal int Writes { get; private set; }
        internal BindingEndpoint<T> Endpoint => new(() => value, Set, subscribe =>
        {
            changed += subscribe;
            return new ActionSubscription(() => changed -= subscribe);
        });

        internal void Set(T next)
        {
            Writes++;
            value = next;
            onWrite?.Invoke(next);
            changed?.Invoke();
        }
    }

    private sealed class NormalizingEndpoint<T>(T value, Func<T, T> normalize)
    {
        private T value = value;
        private Action? changed;

        internal T Value => value;
        internal int Writes { get; private set; }
        internal BindingEndpoint<T> Endpoint => new(() => value, Set, subscribe =>
        {
            changed += subscribe;
            return new ActionSubscription(() => changed -= subscribe);
        });

        internal void Set(T next)
        {
            Writes++;
            value = normalize(next);
            changed?.Invoke();
        }
    }

    private sealed class RejectingEndpoint(int value)
    {
        private int value = value;
        private Action? changed;

        internal int Value => value;
        internal BindingEndpoint<int> Endpoint => new(() => value, Set, subscribe =>
        {
            changed += subscribe;
            return new ActionSubscription(() => changed -= subscribe);
        });

        private void Set(int next)
        {
            if (next < 0)
                throw new InvalidOperationException("Negative rejected");
            value = next;
            changed?.Invoke();
        }
    }

    private sealed class SilentRejectEndpoint(int value)
    {
        private int value = value;
        private Action? changed;

        internal int Value => value;
        internal BindingEndpoint<int> Endpoint => new(() => value, Set, subscribe =>
        {
            changed += subscribe;
            return new ActionSubscription(() => changed -= subscribe);
        });

        private void Set(int next)
        {
            if (next < 0) return;
            value = next;
            changed?.Invoke();
        }
    }

    private sealed class ClampedModel(int initial) : INotifyPropertyChanged
    {
        private int value = Math.Clamp(initial, 0, 100);
        public event PropertyChangedEventHandler? PropertyChanged;

        public int Value
        {
            get => value;
            set
            {
                var next = Math.Clamp(value, 0, 100);
                if (this.value == next) return;
                this.value = next;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        }
    }

    private sealed class NormalizedTextModel(string initial) : INotifyPropertyChanged
    {
        private string text = Normalize(initial);
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Text
        {
            get => text;
            set
            {
                var next = Normalize(value);
                if (text == next) return;
                text = next;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
            }
        }

        private static string Normalize(string value) => value.Trim().ToUpperInvariant();
    }

    private sealed class ActionSubscription(Action dispose) : IDisposable
    {
        private Action? dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref dispose, null)?.Invoke();
    }
}
