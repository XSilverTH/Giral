using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Giral;

public sealed class ApplicationBuilder
{
    private Func<ViewContext, (IWindowSource Controller, ViewContext EffectiveContext)>? windowFactory;
    private readonly ErrorHandlingBuilder errorHandling = new();

    public ApplicationBuilder(string applicationId, string[] args, Func<string, Gio.ApplicationFlags, Gtk.Application> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(factory);
        ApplicationId = applicationId;
        Args = args;
        ApplicationFactory = factory;
        Metadata = new ApplicationMetadata(applicationId);
        Services.AddSingleton(Metadata);
    }

    public IServiceCollection Services { get; } = new ServiceCollection();

    internal string ApplicationId { get; }
    internal string[] Args { get; }
    internal Func<string, Gio.ApplicationFlags, Gtk.Application> ApplicationFactory { get; }
    internal Func<ViewContext, (IWindowSource Controller, ViewContext EffectiveContext)>? WindowFactory => windowFactory;
    internal Func<RunningApplication, string[], int>? CommandLineHandler { get; private set; }
    internal ApplicationMetadata Metadata { get; private set; }
    internal Func<ViewContext, CancellationToken, Task>? Startup { get; private set; }
    internal Func<ViewContext, Task>? Shutdown { get; private set; }
    internal Action<ActionScope, ViewContext>? ActionConfigurator { get; private set; }
    internal Action<RunningApplication>? AcceleratorConfigurator { get; private set; }
    internal ErrorHandlingBuilder ErrorHandling => errorHandling;
    internal Gio.ApplicationFlags Flags { get; private set; }

    public ApplicationBuilder UseMainWindow<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
        where T : class, IWindowSource
    {
        windowFactory = static context =>
        {
            var effectiveContext = FeatureScopeRegistry.PrepareViewContext(context, typeof(T));
            var window = ActivatorUtilities.CreateInstance<T>(effectiveContext.Services);
            return (window, effectiveContext);
        };
        return this;
    }

    public ApplicationBuilder UseCommandLine(Func<RunningApplication, string[], int> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        CommandLineHandler = handler;
        return this;
    }

    public ApplicationBuilder UseMetadata(ApplicationMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        Metadata = metadata;
        Services.AddSingleton(metadata);
        return this;
    }

    public ApplicationBuilder UseStartup(Func<ViewContext, CancellationToken, Task> startup)
    {
        ArgumentNullException.ThrowIfNull(startup);
        Startup = startup;
        return this;
    }

    public ApplicationBuilder UseShutdown(Func<ViewContext, Task> shutdown)
    {
        ArgumentNullException.ThrowIfNull(shutdown);
        Shutdown = shutdown;
        return this;
    }

    public ApplicationBuilder UseErrorHandler(Action<ErrorReport> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        errorHandling.OnError(handler);
        return this;
    }

    public ApplicationBuilder UseErrorHandling(Action<ErrorHandlingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(errorHandling);
        return this;
    }

    public ApplicationBuilder UseFlags(Gio.ApplicationFlags flags)
    {
        Flags = flags;
        return this;
    }

    /// <summary>Configures application-level <c>app.*</c> actions once startup context is initialized.</summary>
    public ApplicationBuilder ConfigureActions(Action<ActionScope, ViewContext> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ActionConfigurator += configure;
        return this;
    }

    /// <summary>Configures application-level <c>app.*</c> actions once the primary application starts.</summary>
    public ApplicationBuilder ConfigureActions(Action<ActionScope> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ActionConfigurator += (actions, _) => configure(actions);
        return this;
    }

    /// <summary>Configures application-wide keyboard accelerators once the primary application starts.</summary>
    public ApplicationBuilder ConfigureAccelerators(Action<RunningApplication> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        AcceleratorConfigurator += configure;
        return this;
    }

    public RunningApplication Build() => new(this);
}

public interface IWindowSource
{
    Gtk.Window CreateWindow();
}

public static class GtkApplication
{
    public static ApplicationBuilder CreateBuilder(string applicationId, string[] args) =>
        new(applicationId, args, static (id, flags) => Gtk.Application.New(id, flags));
}
