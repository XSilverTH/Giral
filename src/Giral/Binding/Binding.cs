namespace Giral;

/// <summary>
/// Creates and manages typed endpoint bindings with deterministic conflict resolution
/// and canonical source reconciliation.
/// </summary>
/// <remarks>
/// <para>
/// Consistency model:
/// </para>
/// <list type="bullet">
/// <item>
/// <description>
/// Every source notification, target edit, and explicit synchronization call receives a
/// monotonic sequence number, and target edits capture their target value synchronously on
/// the UI thread when the notification is raised.
/// </description>
/// </item>
/// <item>
/// <description>
/// Conflicting source and target updates are resolved by latest-intent ordering: a queued
/// source-to-target update is skipped if any newer event has been recorded, while a queued
/// target-to-source edit is skipped if a newer source update or explicit synchronization
/// occurred after the edit. Adjacent target edits are preserved in order so individual
/// valid/invalid transitions are not lost.
/// </description>
/// </item>
/// <item>
/// <description>
/// In two-way bindings, after a target edit is converted, validated, and written to the
/// source without error, the binding reads back the canonical source value and reconciles
/// the target if normalization, clamping, or silent rejection produced a different target
/// representation. Synchronous source notifications raised during the source write are
/// folded into this canonical reconciliation rather than dropped or looped.
/// </description>
/// </item>
/// <item>
/// <description>
/// Conversion failures, validation failures, and exceptions thrown by a source setter leave
/// the source unchanged and preserve the target input while reporting the error via
/// <see cref="BindingOptions{TSource, TTarget}.ValidationChanged"/> (or the owning
/// <see cref="LifetimeScope"/> when unhandled).
/// </description>
/// </item>
/// <item>
/// <description>
/// Notifications from background threads are marshaled onto <see cref="IUiDispatcher"/>
/// before reading or writing UI-affine endpoints. The binding engine sequences its own
/// notifications and callbacks, but cannot make arbitrary user-owned mutable objects
/// thread-safe.
/// </description>
/// </item>
/// </list>
/// </remarks>
public static class Binding
{
    public static BindingHandle Connect<TSource, TTarget>(LifetimeScope lifetime, IUiDispatcher dispatcher,
        BindingEndpoint<TSource> source, BindingEndpoint<TTarget> target,
        BindingOptions<TSource, TTarget> options)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);
        dispatcher.VerifyAccess();
        if (!lifetime.IsActive) throw new ObjectDisposedException(nameof(LifetimeScope));
        if (options.Convert is null)
            throw new ArgumentException("A converter is required.", nameof(options));
        if (options.Mode is BindingMode.TwoWay or BindingMode.OneWayToSource &&
            (source.Write is null || (options.ConvertBack is null && typeof(TSource) != typeof(TTarget))))
            throw new ArgumentException("Two-way and one-way-to-source bindings require a writable source and a reverse converter unless the endpoint types are identical.", nameof(options));
        if (options.Mode is BindingMode.OneWay or BindingMode.TwoWay or BindingMode.OneTime && target.Write is null)
            throw new ArgumentException("The selected binding mode requires a writable target.", nameof(target));
        if (options.SourceDebounce < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "SourceDebounce cannot be negative.");
        if (options.SourceThrottle < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "SourceThrottle cannot be negative.");
        if (options.SourceDebounce > TimeSpan.Zero && options.SourceThrottle > TimeSpan.Zero)
            throw new ArgumentException("SourceDebounce and SourceThrottle cannot both be enabled.", nameof(options));
        if (options.ValidationDebounce < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "ValidationDebounce cannot be negative.");

        var handle = new BindingHandle<TSource, TTarget>(lifetime, dispatcher, source, target, options);
        handle.Start();
        return handle;
    }
}

/// <summary>A disposable binding with explicit source and target update operations.</summary>
public abstract class BindingHandle : IDisposable
{
    public abstract void UpdateSource();
    public abstract void UpdateTarget();
    public abstract void Dispose();
}

internal sealed class BindingHandle<TSource, TTarget> : BindingHandle
{
    private const int MaxReentrantDepth = 8;

    private enum OperationKind
    {
        ToTarget,
        ToSource
    }

    private readonly record struct PendingOperation(
        OperationKind Kind,
        long Sequence,
        bool HasCapturedTarget,
        TTarget? CapturedTarget,
        Exception? ReadError);

    private LifetimeScope? lifetime;
    private readonly IUiDispatcher dispatcher;
    private BindingEndpoint<TSource>? source;
    private BindingEndpoint<TTarget>? target;
    private BindingOptions<TSource, TTarget>? options;
    private readonly object gate = new();
    private readonly List<PendingOperation> pending = new();
    private int pendingHead;
    private IDisposable? sourceSubscription;
    private IDisposable? targetSubscription;
    private IDisposable? lifetimeRegistration;
    private ScopedCoalescer<long>? sourceCoalescer;
    private ScopedOperation<AsyncValidationRequest, AsyncValidationOutcome>? asyncValidation;
    private long generation = 1;
    private long nextSequence;
    private long latestEventSeq;
    private long latestSourceEventSeq;
    private long latestForcedSyncSeq;
    private bool pumpScheduled;
    private bool disposed;

    // UI-thread-only reentrancy & echo tracking.
    private int activeSourceWriteThreadId;
    private bool inToTargetWrite;
    private bool hasLastWrittenTarget;
    private TTarget? lastWrittenTarget;
    private bool suppressTargetNotify;
    private int executionDepth;
    private bool isValidating;

    private readonly record struct AsyncValidationRequest(
        TSource Value,
        long Sequence,
        long Token,
        bool CommitToSource);

    private readonly record struct AsyncValidationOutcome(
        AsyncValidationRequest Request,
        string? Error);

    internal BindingHandle(LifetimeScope lifetime, IUiDispatcher dispatcher, BindingEndpoint<TSource> source,
        BindingEndpoint<TTarget> target, BindingOptions<TSource, TTarget> options)
    {
        this.lifetime = lifetime;
        this.dispatcher = dispatcher;
        this.source = source;
        this.target = target;
        this.options = options;
    }

    internal void Start()
    {
        try
        {
            lifetimeRegistration = lifetime!.OnRetire(Dispose);
            if (options!.SourceDebounce > TimeSpan.Zero)
                sourceCoalescer = ScopedScheduler.Debounce<long>(lifetime, dispatcher, options.SourceDebounce, OnCoalescedSource);
            else if (options.SourceThrottle > TimeSpan.Zero)
                sourceCoalescer = ScopedScheduler.Throttle<long>(lifetime, dispatcher, options.SourceThrottle, OnCoalescedSource);

            if (options.ValidateAsync is not null)
            {
                asyncValidation = new ScopedOperation<AsyncValidationRequest, AsyncValidationOutcome>(
                    lifetime,
                    dispatcher,
                    ExecuteAsyncValidationAsync,
                    PublishAsyncValidation,
                    OperationPolicy.LatestWins,
                    ResultOwnership.Shared,
                    null,
                    options.ValidationDebounce,
                    TimeSpan.Zero,
                    null,
                    ErrorSubsystem.Binding);
            }

            switch (options.Mode)
            {
                case BindingMode.OneWay:
                    sourceSubscription = source!.Subscribe?.Invoke(NotifySourceChanged);
                    UpdateTargetCore(throwOnError: true);
                    break;
                case BindingMode.TwoWay:
                    sourceSubscription = source!.Subscribe?.Invoke(NotifySourceChanged);
                    if (options.UpdateSourceTrigger == BindingUpdateSourceTrigger.Changed)
                        targetSubscription = target!.Subscribe?.Invoke(NotifyTargetChanged);
                    UpdateTargetCore(throwOnError: true);
                    break;
                case BindingMode.OneTime:
                    UpdateTargetCore(throwOnError: true);
                    break;
                case BindingMode.OneWayToSource:
                    if (options.UpdateSourceTrigger == BindingUpdateSourceTrigger.Changed)
                        targetSubscription = target!.Subscribe?.Invoke(NotifyTargetChanged);
                    UpdateSourceCore(throwOnErrorWhenUnhandled: true);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(options.Mode));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public override void UpdateSource()
    {
        dispatcher.VerifyAccess();
        UpdateSourceCore(throwOnErrorWhenUnhandled: false);
    }

    public override void UpdateTarget()
    {
        dispatcher.VerifyAccess();
        UpdateTargetCore(throwOnError: false);
    }

    private void UpdateSourceCore(bool throwOnErrorWhenUnhandled)
    {
        long seq;
        long token;
        lock (gate)
        {
            if (disposed || lifetime?.IsActive != true || options is null) return;
            if (options.Mode is not (BindingMode.TwoWay or BindingMode.OneWayToSource)) return;
            seq = ++nextSequence;
            latestEventSeq = seq;
            latestForcedSyncSeq = seq;
            token = generation;
        }

        ExecuteToSource(
            new PendingOperation(OperationKind.ToSource, seq, HasCapturedTarget: false, default, null),
            token,
            fromQueue: false,
            throwOnErrorWhenUnhandled);
    }

    private void UpdateTargetCore(bool throwOnError)
    {
        long seq;
        long token;
        lock (gate)
        {
            if (disposed || lifetime?.IsActive != true || options is null) return;
            if (options.Mode == BindingMode.OneWayToSource) return;
            seq = ++nextSequence;
            latestEventSeq = seq;
            latestSourceEventSeq = seq;
            latestForcedSyncSeq = seq;
            token = generation;
        }

        ExecuteToTarget(seq, token, fromQueue: false, throwOnError);
    }

    private void NotifySourceChanged()
    {
        if (dispatcher.CheckAccess() && activeSourceWriteThreadId == Environment.CurrentManagedThreadId)
        {
            // Synchronous source notifications raised inside source.Write (such as normalizing
            // setters) are handled by canonical post-write reconciliation in ExecuteToSource.
            return;
        }

        long token;
        long seq = 0;
        var schedulePump = false;
        ScopedCoalescer<long>? coalescer = null;
        LifetimeScope? currentLifetime;
        lock (gate)
        {
            if (disposed || lifetime?.IsActive != true || options is null) return;
            if (options.Mode is not (BindingMode.OneWay or BindingMode.TwoWay)) return;

            seq = ++nextSequence;
            latestEventSeq = seq;
            latestSourceEventSeq = seq;
            coalescer = sourceCoalescer;
            token = generation;
            currentLifetime = lifetime;

            if (coalescer is null)
            {
                // Replace an immediately preceding un-interleaved ToTarget entry so bursty
                // background updates stay O(1) while preserving order relative to target edits.
                if (!TryReplaceTrailingToTarget(seq))
                    pending.Add(new PendingOperation(OperationKind.ToTarget, seq, false, default, null));

                if (!pumpScheduled)
                {
                    pumpScheduled = true;
                    schedulePump = true;
                }
            }
        }

        if (coalescer is not null)
        {
            coalescer.Publish(seq);
            return;
        }

        if (schedulePump)
            PostPump(token, currentLifetime);
    }

    private void OnCoalescedSource(long seq)
    {
        long token;
        lock (gate)
        {
            if (disposed || lifetime?.IsActive != true || options is null) return;
            if (latestEventSeq > seq) return;
            token = generation;
        }
        ExecuteToTarget(seq, token, fromQueue: true, throwOnError: false);
    }

    private bool TryReplaceTrailingToTarget(long seq)
    {
        if (pending.Count > pendingHead && pending[^1].Kind == OperationKind.ToTarget)
        {
            pending[^1] = new PendingOperation(OperationKind.ToTarget, seq, false, default, null);
            return true;
        }
        return false;
    }

    private void NotifyTargetChanged()
    {
        var hasCaptured = false;
        TTarget? captured = default;
        Exception? readError = null;

        if (dispatcher.CheckAccess())
        {
            if (suppressTargetNotify)
                return;

            var currentTarget = target;
            if (currentTarget is null)
                return;

            try
            {
                captured = currentTarget.Read();
                hasCaptured = true;
            }
            catch (Exception ex)
            {
                readError = ex;
            }

            if (inToTargetWrite && hasLastWrittenTarget && hasCaptured &&
                EqualityComparer<TTarget>.Default.Equals(captured, lastWrittenTarget))
            {
                // Ignore pure echoes emitted synchronously while writing the target value.
                return;
            }
        }

        long token;
        var schedulePump = false;
        LifetimeScope? currentLifetime;
        lock (gate)
        {
            if (disposed || lifetime?.IsActive != true || options is null) return;
            if (options.Mode is not (BindingMode.TwoWay or BindingMode.OneWayToSource) ||
                options.UpdateSourceTrigger != BindingUpdateSourceTrigger.Changed)
                return;

            var seq = ++nextSequence;
            latestEventSeq = seq;
            pending.Add(new PendingOperation(OperationKind.ToSource, seq, hasCaptured, captured, readError));

            if (!pumpScheduled)
            {
                pumpScheduled = true;
                schedulePump = true;
            }
            token = generation;
            currentLifetime = lifetime;
        }

        if (schedulePump)
            PostPump(token, currentLifetime);
    }

    private void PostPump(long token, LifetimeScope? currentLifetime)
    {
        try
        {
            dispatcher.Post(() => Pump(token));
        }
        catch (Exception ex)
        {
            var report = false;
            lock (gate)
            {
                if (generation == token)
                {
                    pumpScheduled = false;
                    report = !disposed && lifetime?.IsActive == true;
                }
            }
            if (report)
                currentLifetime?.Report(ex, ErrorSubsystem.Binding, "PostPump");
        }
    }

    private void Pump(long token)
    {
        dispatcher.VerifyAccess();
        while (true)
        {
            PendingOperation op;
            lock (gate)
            {
                if (disposed || token != generation || lifetime?.IsActive != true)
                {
                    pending.Clear();
                    pendingHead = 0;
                    pumpScheduled = false;
                    return;
                }
                if (pendingHead >= pending.Count)
                {
                    pending.Clear();
                    pendingHead = 0;
                    pumpScheduled = false;
                    return;
                }
                op = pending[pendingHead++];
                if (pendingHead >= pending.Count)
                {
                    pending.Clear();
                    pendingHead = 0;
                }
                else if (pendingHead > 16)
                {
                    pending.RemoveRange(0, pendingHead);
                    pendingHead = 0;
                }
            }

            if (op.Kind == OperationKind.ToTarget)
                ExecuteToTarget(op.Sequence, token, fromQueue: true, throwOnError: false);
            else
                ExecuteToSource(op, token, fromQueue: true, throwOnErrorWhenUnhandled: false);
        }
    }

    private void ExecuteToTarget(long seq, long token, bool fromQueue, bool throwOnError)
    {
        BindingEndpoint<TSource>? currentSource;
        BindingEndpoint<TTarget>? currentTarget;
        BindingOptions<TSource, TTarget>? currentOptions;
        LifetimeScope? currentLifetime;
        lock (gate)
        {
            if (disposed || token != generation || lifetime?.IsActive != true || options is null) return;
            if (options.Mode == BindingMode.OneWayToSource) return;
            if (fromQueue && latestEventSeq > seq) return;
            currentSource = source;
            currentTarget = target;
            currentOptions = options;
            currentLifetime = lifetime;
        }
        if (currentSource is null || currentTarget is null) return;

        if (executionDepth >= MaxReentrantDepth)
        {
            ReportOrThrow(currentLifetime, new InvalidOperationException("Binding update exceeded maximum reentrancy depth."), "UpdateTarget", throwOnError);
            return;
        }

        executionDepth++;
        try
        {
            TSource input;
            bool hasInput;
            try
            {
                if (currentSource.TryRead is { } tryRead)
                    hasInput = tryRead(out input);
                else
                {
                    input = currentSource.Read();
                    hasInput = true;
                }
            }
            catch (Exception ex)
            {
                HandleTargetFailure(currentOptions, currentLifetime, ex, throwOnError);
                return;
            }

            if (!IsCurrent(token)) return;

            if (!TryConvertToTarget(currentOptions, input, hasInput, out var value, out var conversionError))
            {
                if (throwOnError)
                    throw conversionError!;
                HandleTargetFailure(currentOptions, currentLifetime, conversionError!, throwOnError: false);
                return;
            }

            if (!IsCurrent(token)) return;

            var previousInWrite = inToTargetWrite;
            var previousHasWritten = hasLastWrittenTarget;
            var previousWritten = lastWrittenTarget;
            inToTargetWrite = true;
            hasLastWrittenTarget = true;
            lastWrittenTarget = value;
            try
            {
                currentTarget.Write!(value);
            }
            catch (Exception ex)
            {
                if (throwOnError) throw;
                ReportUnhandled(currentLifetime, ex, "UpdateTarget");
                return;
            }
            finally
            {
                inToTargetWrite = previousInWrite;
                hasLastWrittenTarget = previousHasWritten;
                lastWrittenTarget = previousWritten;
            }

            if (!IsCurrent(token) || IsSuperseded(seq)) return;

            if (conversionError is not null)
            {
                CancelAsyncValidation(currentOptions, currentLifetime);
                InvokeValidationChanged(currentOptions, currentLifetime, GetErrorMessage(conversionError));
            }
            else
            {
                string? validationError = null;
                if (currentOptions.Validate is not null)
                {
                    try
                    {
                        validationError = currentOptions.Validate(input);
                    }
                    catch (Exception ex)
                    {
                        CancelAsyncValidation(currentOptions, currentLifetime);
                        if (throwOnError) throw;
                        HandleTargetFailure(currentOptions, currentLifetime, ex, throwOnError: false);
                        return;
                    }
                }

                if (validationError is not null)
                {
                    CancelAsyncValidation(currentOptions, currentLifetime);
                    InvokeValidationChanged(currentOptions, currentLifetime, validationError);
                }
                else if (currentOptions.ValidateAsync is not null)
                {
                    StartAsyncValidation(new AsyncValidationRequest(input, seq, token, CommitToSource: false), currentOptions, currentLifetime, throwOnError);
                }
                else
                {
                    InvokeValidationChanged(currentOptions, currentLifetime, null);
                }
            }
        }
        finally
        {
            executionDepth--;
        }
    }

    private void ExecuteToSource(PendingOperation op, long token, bool fromQueue, bool throwOnErrorWhenUnhandled)
    {
        BindingEndpoint<TSource>? currentSource;
        BindingEndpoint<TTarget>? currentTarget;
        BindingOptions<TSource, TTarget>? currentOptions;
        LifetimeScope? currentLifetime;
        lock (gate)
        {
            if (disposed || token != generation || lifetime?.IsActive != true || options is null) return;
            if (options.Mode is not (BindingMode.TwoWay or BindingMode.OneWayToSource)) return;
            if (fromQueue && (latestSourceEventSeq > op.Sequence || latestForcedSyncSeq > op.Sequence)) return;
            currentSource = source;
            currentTarget = target;
            currentOptions = options;
            currentLifetime = lifetime;
        }
        if (currentSource is null || currentTarget is null) return;

        if (executionDepth >= MaxReentrantDepth)
        {
            ReportOrThrow(currentLifetime, new InvalidOperationException("Binding update exceeded maximum reentrancy depth."), "UpdateSource", throwOnErrorWhenUnhandled);
            return;
        }

        executionDepth++;
        try
        {
            TTarget read;
            if (op.ReadError is not null)
            {
                ReportOrThrow(currentLifetime, op.ReadError, "UpdateSource", throwOnErrorWhenUnhandled);
                return;
            }
            if (op.HasCapturedTarget)
            {
                read = op.CapturedTarget!;
            }
            else
            {
                try
                {
                    read = currentTarget.Read();
                }
                catch (Exception ex)
                {
                    ReportOrThrow(currentLifetime, ex, "UpdateSource", throwOnErrorWhenUnhandled);
                    return;
                }
            }

            if (!IsCurrent(token)) return;

            TSource converted;
            try
            {
                var convertBack = currentOptions.ConvertBack ?? BindingConversion<TSource, TTarget>.ConvertBack;
                converted = convertBack(read);
            }
            catch (Exception ex)
            {
                CancelAsyncValidation(currentOptions, currentLifetime);
                HandleSourceRejection(currentOptions, currentLifetime, ex, throwOnErrorWhenUnhandled);
                return;
            }

            if (!IsCurrent(token)) return;

            if (currentOptions.Validate is not null)
            {
                string? validationError;
                try
                {
                    validationError = currentOptions.Validate(converted);
                }
                catch (Exception ex)
                {
                    CancelAsyncValidation(currentOptions, currentLifetime);
                    HandleSourceRejection(currentOptions, currentLifetime, ex, throwOnErrorWhenUnhandled);
                    return;
                }

                if (validationError is not null)
                {
                    CancelAsyncValidation(currentOptions, currentLifetime);
                    InvokeValidationChanged(currentOptions, currentLifetime, validationError);
                    return;
                }

                if (currentOptions.ValidateAsync is null)
                    InvokeValidationChanged(currentOptions, currentLifetime, null);
            }

            if (!IsCurrent(token) || IsSourceSuperseded(op.Sequence))
                return;

            if (currentOptions.ValidateAsync is not null)
            {
                StartAsyncValidation(
                    new AsyncValidationRequest(converted, op.Sequence, token, CommitToSource: true),
                    currentOptions,
                    currentLifetime,
                    throwOnErrorWhenUnhandled);
                return;
            }

            CommitAndReconcileSource(converted, op.Sequence, token, currentSource, currentTarget, currentOptions, currentLifetime, throwOnErrorWhenUnhandled);
        }
        finally
        {
            executionDepth--;
        }
    }

    private void CommitAndReconcileSource(
        TSource converted,
        long sequence,
        long token,
        BindingEndpoint<TSource> currentSource,
        BindingEndpoint<TTarget> currentTarget,
        BindingOptions<TSource, TTarget> currentOptions,
        LifetimeScope currentLifetime,
        bool throwOnErrorWhenUnhandled)
    {
        var previousWriteThread = activeSourceWriteThreadId;
        activeSourceWriteThreadId = Environment.CurrentManagedThreadId;
        try
        {
            currentSource.Write!(converted);
        }
        catch (Exception ex)
        {
            HandleSourceRejection(currentOptions, currentLifetime, ex, throwOnErrorWhenUnhandled);
            return;
        }
        finally
        {
            activeSourceWriteThreadId = previousWriteThread;
        }

        if (!IsCurrent(token)) return;

        if (currentOptions.Validate is null && currentOptions.ValidateAsync is null)
            InvokeValidationChanged(currentOptions, currentLifetime, null);

        if (currentOptions.Mode != BindingMode.TwoWay || IsSuperseded(sequence))
            return;

        TSource canonical;
        bool hasCanonical;
        try
        {
            if (currentSource.TryRead is { } tryRead)
                hasCanonical = tryRead(out canonical);
            else
            {
                canonical = currentSource.Read();
                hasCanonical = true;
            }
        }
        catch (Exception ex)
        {
            ReportUnhandled(currentLifetime, ex, "UpdateSource");
            return;
        }

        if (!IsCurrent(token) || IsSuperseded(sequence)) return;

        if (!EqualityComparer<TSource>.Default.Equals(canonical, converted) && currentOptions.Validate is not null)
        {
            try
            {
                InvokeValidationChanged(currentOptions, currentLifetime, currentOptions.Validate(canonical));
            }
            catch (Exception ex)
            {
                if (currentOptions.ValidationChanged is not null)
                    InvokeValidationChanged(currentOptions, currentLifetime, GetErrorMessage(ex));
                else
                    ReportUnhandled(currentLifetime, ex, "Validate");
            }
            if (!IsCurrent(token) || IsSuperseded(sequence)) return;
        }

        if (!TryConvertToTarget(currentOptions, canonical, hasCanonical, out var canonicalTarget, out var reconcileError))
        {
            HandleTargetFailure(currentOptions, currentLifetime, reconcileError!, throwOnError: false);
            return;
        }

        if (reconcileError is not null)
            InvokeValidationChanged(currentOptions, currentLifetime, GetErrorMessage(reconcileError));

        TTarget currentTargetValue;
        try
        {
            currentTargetValue = currentTarget.Read();
        }
        catch (Exception ex)
        {
            ReportUnhandled(currentLifetime, ex, "UpdateSource");
            return;
        }

        if (!IsCurrent(token) || IsSuperseded(sequence)) return;

        if (!EqualityComparer<TTarget>.Default.Equals(canonicalTarget, currentTargetValue))
        {
            var previousSuppress = suppressTargetNotify;
            suppressTargetNotify = true;
            try
            {
                currentTarget.Write!(canonicalTarget);
            }
            catch (Exception ex)
            {
                ReportUnhandled(currentLifetime, ex, "UpdateSource");
            }
            finally
            {
                suppressTargetNotify = previousSuppress;
            }
        }
    }

    private void StartAsyncValidation(
        AsyncValidationRequest request,
        BindingOptions<TSource, TTarget> currentOptions,
        LifetimeScope currentLifetime,
        bool throwOnError)
    {
        if (asyncValidation is null)
            return;

        if (currentOptions.ValidationDebounce > TimeSpan.Zero)
            asyncValidation.Cancel();

        var runTask = asyncValidation.RunAsync(request);
        if (runTask.IsCompletedSuccessfully)
            return;

        if (runTask.IsFaulted)
        {
            SetValidating(currentOptions, currentLifetime, false);
            var error = runTask.Exception?.InnerException ?? runTask.Exception!;
            if (throwOnError && currentOptions.ValidationChanged is null)
                throw error;
            HandleAsyncValidationError(currentOptions, currentLifetime, error);
            return;
        }

        SetValidating(currentOptions, currentLifetime, true);
        _ = ObserveAsyncValidationAsync(runTask, request, currentOptions, currentLifetime);
    }

    private async ValueTask<AsyncValidationOutcome> ExecuteAsyncValidationAsync(AsyncValidationRequest request, CancellationToken ct)
    {
        BindingOptions<TSource, TTarget>? currentOptions;
        lock (gate)
        {
            if (disposed || request.Token != generation || lifetime?.IsActive != true)
                return new AsyncValidationOutcome(request, null);
            currentOptions = options;
        }

        if (currentOptions?.ValidateAsync is not { } validateAsync)
            return new AsyncValidationOutcome(request, null);

        var error = await validateAsync(request.Value, ct);
        return new AsyncValidationOutcome(request, error);
    }

    private void PublishAsyncValidation(AsyncValidationOutcome outcome) =>
        CompleteAsyncValidation(outcome.Request, outcome.Error);

    private void CompleteAsyncValidation(AsyncValidationRequest request, string? error)
    {
        BindingEndpoint<TSource>? currentSource;
        BindingEndpoint<TTarget>? currentTarget;
        BindingOptions<TSource, TTarget>? currentOptions;
        LifetimeScope? currentLifetime;
        lock (gate)
        {
            if (disposed || request.Token != generation || lifetime?.IsActive != true || options is null)
                return;
            if (latestEventSeq > request.Sequence)
                return;
            currentSource = source;
            currentTarget = target;
            currentOptions = options;
            currentLifetime = lifetime;
        }

        if (currentSource is null || currentTarget is null)
            return;

        SetValidating(currentOptions, currentLifetime, false);
        InvokeValidationChanged(currentOptions, currentLifetime, error);
        if (error is not null || !request.CommitToSource)
            return;

        if (!IsCurrent(request.Token) || IsSuperseded(request.Sequence))
            return;

        CommitAndReconcileSource(
            request.Value,
            request.Sequence,
            request.Token,
            currentSource,
            currentTarget,
            currentOptions,
            currentLifetime,
            throwOnErrorWhenUnhandled: false);
    }

    private async Task ObserveAsyncValidationAsync(
        Task<OperationDisposition> runTask,
        AsyncValidationRequest request,
        BindingOptions<TSource, TTarget> currentOptions,
        LifetimeScope currentLifetime)
    {
        try
        {
            var disposition = await runTask.ConfigureAwait(true);
            if (disposition == OperationDisposition.Cancelled &&
                IsCurrent(request.Token) &&
                asyncValidation?.ActiveCount == 0)
            {
                SetValidating(currentOptions, currentLifetime, false);
            }
        }
        catch (Exception error)
        {
            if (IsCurrent(request.Token))
            {
                SetValidating(currentOptions, currentLifetime, false);
                HandleAsyncValidationError(currentOptions, currentLifetime, error);
            }
        }
    }

    private void HandleAsyncValidationError(
        BindingOptions<TSource, TTarget> currentOptions,
        LifetimeScope currentLifetime,
        Exception error)
    {
        if (currentOptions.ValidationChanged is not null)
            InvokeValidationChanged(currentOptions, currentLifetime, GetErrorMessage(error));
        else
            ReportUnhandled(currentLifetime, error, "ValidateAsync");
    }

    private void CancelAsyncValidation(BindingOptions<TSource, TTarget> currentOptions, LifetimeScope currentLifetime)
    {
        asyncValidation?.Cancel();
        SetValidating(currentOptions, currentLifetime, false);
    }

    private void SetValidating(BindingOptions<TSource, TTarget> currentOptions, LifetimeScope currentLifetime, bool value)
    {
        if (isValidating == value)
            return;
        isValidating = value;
        if (currentOptions.ValidatingChanged is not { } handler)
            return;
        try { handler(value); }
        catch (Exception ex) { ReportUnhandled(currentLifetime, ex, "ValidatingChanged"); }
    }

    private static bool TryConvertToTarget(
        BindingOptions<TSource, TTarget> options,
        TSource input,
        bool hasInput,
        out TTarget value,
        out Exception? error)
    {
        error = null;
        if (options.HasFallbackValue && (!hasInput || input is null))
        {
            value = options.FallbackValue!;
            return true;
        }

        try
        {
            value = options.Convert(input);
            return true;
        }
        catch (Exception ex)
        {
            error = ex;
            if (options.HasFallbackValue)
            {
                value = options.FallbackValue!;
                return true;
            }
            value = default!;
            return false;
        }
    }

    private static void HandleTargetFailure(
        BindingOptions<TSource, TTarget> options,
        LifetimeScope? lifetime,
        Exception error,
        bool throwOnError)
    {
        if (throwOnError)
            throw error;

        if (options.ValidationChanged is not null)
            InvokeValidationChanged(options, lifetime, GetErrorMessage(error));
        else
            ReportUnhandled(lifetime, error, "UpdateTarget");
    }

    private static void HandleSourceRejection(
        BindingOptions<TSource, TTarget> options,
        LifetimeScope? lifetime,
        Exception error,
        bool throwOnErrorWhenUnhandled)
    {
        if (options.ValidationChanged is not null)
        {
            InvokeValidationChanged(options, lifetime, GetErrorMessage(error));
            return;
        }

        if (throwOnErrorWhenUnhandled)
            throw error;

        ReportUnhandled(lifetime, error, "UpdateSource");
    }

    private static void InvokeValidationChanged(
        BindingOptions<TSource, TTarget> options,
        LifetimeScope? lifetime,
        string? message)
    {
        if (options.ValidationChanged is null) return;
        try
        {
            options.ValidationChanged(message);
        }
        catch (Exception ex)
        {
            ReportUnhandled(lifetime, ex, "ValidationChanged");
        }
    }

    private static void ReportOrThrow(LifetimeScope? lifetime, Exception ex, string operation, bool throwOnError)
    {
        if (throwOnError) throw ex;
        ReportUnhandled(lifetime, ex, operation);
    }

    private static void ReportUnhandled(LifetimeScope? lifetime, Exception ex, string operation)
    {
        if (lifetime is not null)
        {
            lifetime.Report(ex, ErrorSubsystem.Binding, operation);
            return;
        }
        ErrorReporter.ReportUnhandled(ex, ErrorSubsystem.Binding, operation);
    }

    private static string GetErrorMessage(Exception ex) =>
        string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;

    private bool IsCurrent(long token)
    {
        lock (gate) return !disposed && token == generation && lifetime?.IsActive == true;
    }

    private bool IsSuperseded(long seq)
    {
        lock (gate) return latestEventSeq > seq;
    }

    private bool IsSourceSuperseded(long seq)
    {
        lock (gate) return latestSourceEventSeq > seq || latestForcedSyncSeq > seq;
    }

    public override void Dispose()
    {
        dispatcher.VerifyAccess();
        IDisposable? sourceToken;
        IDisposable? targetToken;
        IDisposable? ownerToken;
        ScopedCoalescer<long>? coalescer;
        ScopedOperation<AsyncValidationRequest, AsyncValidationOutcome>? validationOp;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            generation++;
            pending.Clear();
            pendingHead = 0;
            pumpScheduled = false;
            lifetime = null;
            source = null;
            target = null;
            options = null;
            sourceToken = sourceSubscription;
            targetToken = targetSubscription;
            ownerToken = lifetimeRegistration;
            coalescer = sourceCoalescer;
            validationOp = asyncValidation;
            sourceSubscription = targetSubscription = lifetimeRegistration = null;
            sourceCoalescer = null;
            asyncValidation = null;
        }
        isValidating = false;
        hasLastWrittenTarget = false;
        lastWrittenTarget = default;
        List<Exception>? errors = null;
        if (validationOp is not null)
        {
            try { validationOp.Cancel(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        DisposeOne(coalescer, ref errors);
        DisposeOne(sourceToken, ref errors);
        DisposeOne(targetToken, ref errors);
        DisposeOne(ownerToken, ref errors);
        if (errors is { Count: 1 }) throw errors[0];
        if (errors is not null) throw new AggregateException(errors);
    }

    private static void DisposeOne(IDisposable? item, ref List<Exception>? errors)
    {
        if (item is null) return;
        try { item.Dispose(); }
        catch (Exception error) { (errors ??= []).Add(error); }
    }
}
