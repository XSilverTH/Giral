namespace Giral;

/// <summary>Specifies who owns disposable results produced by an asynchronous operation or binding.</summary>
public enum ResultOwnership
{
    /// <summary>
    /// Results may be shared or managed externally (for example, by a cache or static resource).
    /// Giral never disposes them.
    /// </summary>
    Shared = 0,

    /// <summary>
    /// Each result is exclusively owned by the operation or binding and is disposed
    /// when superseded, cancelled, rejected, replaced, or retired.
    /// </summary>
    Owned = 1
}

/// <summary>Represents the presentation lifecycle state of an asynchronous operation or binding.</summary>
public enum AsyncOperationStatus
{
    Idle = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Cancelled = 4
}

/// <summary>Immutable snapshot of an asynchronous operation's presentation state.</summary>
public readonly record struct AsyncOperationSnapshot(
    AsyncOperationStatus Status,
    Exception? Error = null,
    OperationDisposition? LastDisposition = null,
    int ActiveCount = 0)
{
    public bool IsIdle => Status == AsyncOperationStatus.Idle;
    public bool IsRunning => Status == AsyncOperationStatus.Running;
    public bool IsLoading => Status == AsyncOperationStatus.Running;
    public bool IsSucceeded => Status == AsyncOperationStatus.Succeeded;
    public bool HasError => Status == AsyncOperationStatus.Failed;
    public bool IsCancelled => Status == AsyncOperationStatus.Cancelled;
    public string? ErrorMessage => Error?.Message;
}

internal static class ResultOwnershipHelper
{
    internal static void Release<T>(
        T value,
        ResultOwnership ownership,
        Action<T>? customRelease,
        LifetimeScope? scope,
        ErrorSubsystem subsystem,
        string operation)
    {
        if (customRelease is not null)
        {
            customRelease(value);
            return;
        }

        if (ownership != ResultOwnership.Owned || value is null)
            return;

        if (value is IDisposable disposable)
        {
            disposable.Dispose();
            return;
        }

        if (value is IAsyncDisposable asyncDisposable)
        {
            var task = asyncDisposable.DisposeAsync();
            if (!task.IsCompletedSuccessfully)
                _ = ObserveAsyncDisposalAsync(task, scope, subsystem, operation);
        }
    }

    internal static void ReleaseSafely<T>(
        T value,
        ResultOwnership ownership,
        Action<T>? customRelease,
        LifetimeScope? scope,
        ErrorSubsystem subsystem,
        string operation,
        ErrorPhase phase = ErrorPhase.Teardown)
    {
        try
        {
            Release(value, ownership, customRelease, scope, subsystem, operation);
        }
        catch (Exception ex)
        {
            if (scope is not null)
                scope.Report(ex, subsystem, operation, phase);
            else
                ErrorReporter.ReportUnhandled(ex, subsystem, operation, phase);
        }
    }

    private static async Task ObserveAsyncDisposalAsync(
        ValueTask task,
        LifetimeScope? scope,
        ErrorSubsystem subsystem,
        string operation)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (scope is not null)
                scope.Report(ex, subsystem, operation, ErrorPhase.Teardown);
            else
                ErrorReporter.ReportUnhandled(ex, subsystem, operation, ErrorPhase.Teardown);
        }
    }
}
