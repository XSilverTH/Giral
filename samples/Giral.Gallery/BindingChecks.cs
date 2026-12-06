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
                Convert = static value => value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ConvertBack = static value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)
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
                Convert = static value => value.GetValueOrDefault().ToString(System.Globalization.CultureInfo.InvariantCulture),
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

        // Keep GTK in this callback until the producer posts a different value.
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

    private static async Task DrainAsync(IUiDispatcher dispatcher) =>
        await dispatcher.InvokeAsync(() => dispatcher.VerifyAccess());

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class MutableEndpoint<T>(T value)
    {
        private T value = value;
        private Action? changed;

        internal T Value => value;
        internal int Writes { get; private set; }
        internal BindingEndpoint<T> Endpoint => new(() => value, Set, subscribe =>
        {
            changed += subscribe;
            return new Subscription(() => changed -= subscribe);
        });

        internal void Set(T next)
        {
            Writes++;
            value = next;
            changed?.Invoke();
        }


        private sealed class Subscription(Action dispose) : IDisposable
        {
            private Action? dispose = dispose;
            public void Dispose() => Interlocked.Exchange(ref dispose, null)?.Invoke();
        }
    }
}
