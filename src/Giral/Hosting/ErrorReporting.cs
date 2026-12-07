using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

[assembly: InternalsVisibleTo("Giral.Adwaita")]

namespace Giral;

/// <summary>Identifies the Giral subsystem in which an unhandled error occurred.</summary>
public enum ErrorSubsystem
{
    Host,
    Lifetime,
    Dispatcher,
    View,
    Signal,
    Action,
    Binding,
    Navigation,
    Collection,
    Desktop,
    Interop
}

/// <summary>Identifies the lifecycle phase in which an unhandled error occurred.</summary>
public enum ErrorPhase
{
    Startup,
    Execution,
    Teardown,
    Shutdown
}

/// <summary>Specifies how the host responds after an unhandled error is reported.</summary>
public enum ErrorDisposition
{
    /// <summary>Reports the error and keeps the application running when possible.</summary>
    Continue,

    /// <summary>Reports the error and requests managed application shutdown with a failure exit status.</summary>
    StopApplication
}

/// <summary>Structured context describing an unhandled framework or callback failure.</summary>
public readonly record struct ErrorReport(
    Exception Exception,
    ErrorSubsystem Subsystem,
    string Operation,
    ErrorPhase Phase = ErrorPhase.Execution,
    string? Context = null)
{
    public override string ToString()
    {
        var operation = string.IsNullOrEmpty(Operation) ? "Unknown" : Operation;
        var header = string.IsNullOrEmpty(Context)
            ? $"[{Subsystem}/{Phase}:{operation}]"
            : $"[{Subsystem}/{Phase}:{operation} ({Context})]";
        return $"{header} {Exception}";
    }
}

/// <summary>Configures application-wide error handlers, logging integration, and failure policies.</summary>
public sealed class ErrorHandlingBuilder
{
    private readonly List<Action<ErrorReport>> handlers = [];

    internal IReadOnlyList<Action<ErrorReport>> Handlers => handlers;
    internal Func<ErrorReport, ErrorDisposition>? Policy { get; private set; }
    internal ErrorDisposition DefaultDisposition { get; private set; } = ErrorDisposition.Continue;
    internal ILoggerFactory? LoggerFactory { get; private set; }
    internal ILogger? Logger { get; private set; }
    internal bool UseServiceProviderLogger { get; private set; } = true;
    internal bool WriteToStandardErrorWhenHandled { get; private set; }
    internal bool FailExitCodeOnUnhandledError { get; private set; }

    /// <summary>Registers a handler invoked when an unhandled error is reported.</summary>
    public ErrorHandlingBuilder OnError(Action<ErrorReport> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        handlers.Add(handler);
        return this;
    }

    /// <summary>Configures a policy function that decides whether the host continues or stops after an error.</summary>
    public ErrorHandlingBuilder WithPolicy(Func<ErrorReport, ErrorDisposition> policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        Policy = policy;
        return this;
    }

    /// <summary>Sets the default disposition used when no custom policy delegate is configured.</summary>
    public ErrorHandlingBuilder WithDefaultDisposition(ErrorDisposition disposition)
    {
        if (!Enum.IsDefined(disposition))
            throw new ArgumentOutOfRangeException(nameof(disposition), disposition, "Unknown error disposition.");
        DefaultDisposition = disposition;
        return this;
    }

    /// <summary>Configures whether unhandled runtime errors request managed application shutdown.</summary>
    public ErrorHandlingBuilder StopOnUnhandledErrors(bool stop = true)
    {
        DefaultDisposition = stop ? ErrorDisposition.StopApplication : ErrorDisposition.Continue;
        return this;
    }

    /// <summary>Configures whether unhandled errors cause <see cref="RunningApplication.Run"/> to return a non-zero exit code.</summary>
    public ErrorHandlingBuilder FailExitCodeOnError(bool fail = true)
    {
        FailExitCodeOnUnhandledError = fail;
        return this;
    }

    /// <summary>Writes reported errors to category loggers created by <paramref name="loggerFactory"/>.</summary>
    public ErrorHandlingBuilder UseLogger(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        LoggerFactory = loggerFactory;
        Logger = null;
        return this;
    }

    /// <summary>Writes reported errors to <paramref name="logger"/>.</summary>
    public ErrorHandlingBuilder UseLogger(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        Logger = logger;
        LoggerFactory = null;
        return this;
    }

    /// <summary>Controls whether an <see cref="ILoggerFactory"/> registered in <see cref="ApplicationBuilder.Services"/> is used automatically.</summary>
    public ErrorHandlingBuilder UseServiceLogger(bool enabled = true)
    {
        UseServiceProviderLogger = enabled;
        return this;
    }

    /// <summary>Also writes reported errors to standard error even when an error handler or logger is configured.</summary>
    public ErrorHandlingBuilder WriteUnhandledToStandardError(bool enabled = true)
    {
        WriteToStandardErrorWhenHandled = enabled;
        return this;
    }
}

internal sealed class ErrorReporter
{
    [ThreadStatic]
    private static Stack<ErrorReporter>? ambientStack;

    [ThreadStatic]
    private static int reportingDepth;

    private readonly object gate = new();
    private readonly Action<ErrorReport>[] handlers;
    private readonly Func<ErrorReport, ErrorDisposition>? policy;
    private readonly ErrorDisposition defaultDisposition;
    private readonly ILoggerFactory? explicitLoggerFactory;
    private readonly ILogger? explicitLogger;
    private readonly bool useServiceProviderLogger;
    private readonly bool writeToStandardErrorWhenHandled;
    private readonly bool failExitCodeOnUnhandledError;
    private readonly Action<ErrorDisposition, ErrorReport>? onDisposition;

    private ILoggerFactory? serviceLoggerFactory;
    private Dictionary<ErrorSubsystem, ILogger>? categoryLoggers;

    internal static ErrorReporter Fallback { get; } = new();

    internal static ErrorReporter? Current => ambientStack is { Count: > 0 } stack ? stack.Peek() : null;

    internal static ErrorReporter CurrentOrFallback => Current ?? Fallback;

    private ErrorReporter()
    {
        handlers = [];
        defaultDisposition = ErrorDisposition.Continue;
    }

    private ErrorReporter(Action<ErrorReport> handler)
    {
        handlers = [handler];
        defaultDisposition = ErrorDisposition.Continue;
    }

    internal ErrorReporter(
        ErrorHandlingBuilder builder,
        Action<ErrorDisposition, ErrorReport>? onDisposition)
    {
        handlers = [.. builder.Handlers];
        policy = builder.Policy;
        defaultDisposition = builder.DefaultDisposition;
        explicitLoggerFactory = builder.LoggerFactory;
        explicitLogger = builder.Logger;
        useServiceProviderLogger = builder.UseServiceProviderLogger;
        writeToStandardErrorWhenHandled = builder.WriteToStandardErrorWhenHandled;
        failExitCodeOnUnhandledError = builder.FailExitCodeOnUnhandledError;
        this.onDisposition = onDisposition;
    }

    internal bool FailExitCodeOnUnhandledError => failExitCodeOnUnhandledError;

    internal static ErrorReporter FromHandler(Action<ErrorReport> handler) => new(handler);

    internal static AmbientScope PushAmbient(ErrorReporter reporter)
    {
        var stack = ambientStack ??= new Stack<ErrorReporter>();
        stack.Push(reporter);
        return new AmbientScope(stack, reporter);
    }

    internal static void ReportUnhandled(
        Exception exception,
        ErrorSubsystem subsystem,
        string operation,
        ErrorPhase phase = ErrorPhase.Execution,
        string? context = null)
    {
        CurrentOrFallback.Report(new ErrorReport(exception, subsystem, operation, phase, context));
    }

    internal void AttachServices(IServiceProvider services)
    {
        if (!useServiceProviderLogger || explicitLogger is not null || explicitLoggerFactory is not null)
            return;
        var resolved = services.GetService<ILoggerFactory>();
        if (resolved is null)
            return;
        lock (gate)
        {
            serviceLoggerFactory = resolved;
            categoryLoggers = null;
        }
    }

    internal void DetachServices()
    {
        lock (gate)
        {
            serviceLoggerFactory = null;
            if (explicitLoggerFactory is null)
                categoryLoggers = null;
        }
    }

    internal void Report(
        Exception exception,
        ErrorSubsystem subsystem,
        string operation,
        ErrorPhase phase = ErrorPhase.Execution,
        string? context = null) =>
        Report(new ErrorReport(exception, subsystem, operation, phase, context));

    internal void Report(ErrorReport report)
    {
        ArgumentNullException.ThrowIfNull(report.Exception);

        if (reportingDepth >= 4)
        {
            WriteStandardErrorSafe(report, new InvalidOperationException("Recursive error reporting was suppressed."));
            return;
        }

        reportingDepth++;
        try
        {
            var handled = false;
            var logger = ResolveLogger(report.Subsystem);
            if (logger is not null)
            {
                try
                {
                    var eventId = new EventId((int)report.Subsystem, report.Operation);
                    if (string.IsNullOrEmpty(report.Context))
                    {
                        logger.LogError(eventId, report.Exception,
                            "Unhandled {Subsystem} error in {Operation} during {Phase}.",
                            report.Subsystem, report.Operation, report.Phase);
                    }
                    else
                    {
                        logger.LogError(eventId, report.Exception,
                            "Unhandled {Subsystem} error in {Operation} ({Context}) during {Phase}.",
                            report.Subsystem, report.Operation, report.Context, report.Phase);
                    }
                    handled = true;
                }
                catch (Exception loggerError)
                {
                    WriteStandardErrorSafe(report, loggerError);
                    handled = true;
                }
            }

            foreach (var handler in handlers)
            {
                try
                {
                    handler(report);
                    handled = true;
                }
                catch (Exception handlerError)
                {
                    WriteStandardErrorSafe(report, handlerError);
                    handled = true;
                }
            }

            if (!handled || writeToStandardErrorWhenHandled)
                WriteStandardErrorSafe(report, null);

            if (onDisposition is not null)
            {
                var disposition = defaultDisposition;
                if (policy is not null)
                {
                    try
                    {
                        disposition = policy(report);
                        if (!Enum.IsDefined(disposition))
                            disposition = defaultDisposition;
                    }
                    catch (Exception policyError)
                    {
                        WriteStandardErrorSafe(report, policyError);
                        disposition = defaultDisposition;
                    }
                }

                try
                {
                    onDisposition(disposition, report);
                }
                catch (Exception dispositionError)
                {
                    WriteStandardErrorSafe(report, dispositionError);
                }
            }
        }
        finally
        {
            reportingDepth--;
        }
    }

    private ILogger? ResolveLogger(ErrorSubsystem subsystem)
    {
        if (explicitLogger is not null)
            return explicitLogger;

        lock (gate)
        {
            var factory = explicitLoggerFactory ?? serviceLoggerFactory;
            if (factory is null)
                return null;

            categoryLoggers ??= new Dictionary<ErrorSubsystem, ILogger>();
            if (!categoryLoggers.TryGetValue(subsystem, out var logger))
            {
                logger = factory.CreateLogger(GetCategoryName(subsystem));
                categoryLoggers.Add(subsystem, logger);
            }
            return logger;
        }
    }

    private static string GetCategoryName(ErrorSubsystem subsystem) => subsystem switch
    {
        ErrorSubsystem.Host => "Giral.Host",
        ErrorSubsystem.Lifetime => "Giral.Lifetime",
        ErrorSubsystem.Dispatcher => "Giral.Dispatcher",
        ErrorSubsystem.View => "Giral.View",
        ErrorSubsystem.Signal => "Giral.Signal",
        ErrorSubsystem.Action => "Giral.Action",
        ErrorSubsystem.Binding => "Giral.Binding",
        ErrorSubsystem.Navigation => "Giral.Navigation",
        ErrorSubsystem.Collection => "Giral.Collection",
        ErrorSubsystem.Desktop => "Giral.Desktop",
        ErrorSubsystem.Interop => "Giral.Interop",
        _ => "Giral"
    };

    private static void WriteStandardErrorSafe(ErrorReport report, Exception? handlerError)
    {
        try
        {
            if (handlerError is null)
                Console.Error.WriteLine($"ERROR {report}");
            else
                Console.Error.WriteLine($"ERROR {report}\nError handler failed: {handlerError}");
        }
        catch
        {
        }
    }

    internal readonly struct AmbientScope : IDisposable
    {
        private readonly Stack<ErrorReporter> stack;
        private readonly ErrorReporter expected;

        internal AmbientScope(Stack<ErrorReporter> stack, ErrorReporter expected)
        {
            this.stack = stack;
            this.expected = expected;
        }

        public void Dispose()
        {
            if (stack.Count > 0 && ReferenceEquals(stack.Peek(), expected))
                stack.Pop();
        }
    }
}
