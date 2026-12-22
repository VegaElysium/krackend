using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Reactive;
using Krackend.Sagas.Orchestrations.Runtime.Diagnostics;
using Krackend.Sagas.Orchestrations.Runtime.WebUI.Navigation;
using Krackend.Sagas.Orchestrations.Runtime.WebUI.Reactive;
using Krackend.Sagas.Orchestrations.Runtime.WebUI.Routing;
using Krackend.Sagas.Orchestrations.Runtime.WebUI.Areas.OrchestratorRuntime.Pages.Artifacts;
using Krackend.Sagas.Orchestrations.WebUI.Shell;
using Krackend.Sagas.Orchestrations.WebUI.Shell.Navigation;
using Krackend.Sagas.Orchestrations.WebUI.Roadmaps;

namespace Krackend.Sagas.Orchestrations.Runtime.WebUI;

/// <summary>
/// Registers the runtime diagnostics Razor Pages UI module.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds the runtime diagnostics UI with default options.
    /// </summary>
    public static IServiceCollection AddOrchestratorRuntimeWebUI(this IServiceCollection services)
        => services.AddOrchestratorRuntimeWebUI(_ => { });

    /// <summary>
    /// Adds the runtime diagnostics UI with configured options.
    /// </summary>
    public static IServiceCollection AddOrchestratorRuntimeWebUI(
        this IServiceCollection services,
        Action<OrchestratorRuntimeWebUIOptions> configureOptions)
    {
        if (configureOptions is null)
        {
            throw new ArgumentNullException(nameof(configureOptions));
        }

        var options = new OrchestratorRuntimeWebUIOptions();
        configureOptions(options);

        services.AddRazorPages()
            .AddApplicationPart(typeof(ServiceCollectionExtensions).Assembly);
        services.AddOrchestratorWebUIShell(theme => theme.ApplyFrom(options.Theme));
        services.AddOrchestrationRoadmaps();
        services.AddSignalR();
        services.Configure<OrchestratorRuntimeWebUIOptions>(registered => registered.ApplyFrom(options));
        services.TryAddSingleton<SignalRRuntimeReactiveEventQueue>();
        services.AddHostedService<SignalRRuntimeReactiveEventDispatcher>();
        services.TryAddScoped<IRuntimeDiagnosticsReader, RuntimeDiagnosticsReader>();
        services.TryAddScoped<ArtifactLifecyclePageService>();
        services.TryAddScoped<Krackend.Sagas.Orchestrations.Runtime.Distribution.RuntimeArtifactApplicationContext>();
        services.Replace(ServiceDescriptor.Singleton<IRuntimeReactiveEventPublisher, SignalRRuntimeReactiveEventPublisher>());
        services.TryAddSingleton<IRuntimeStatisticsUpdatePublisher, SignalRStatisticsUpdatePublisher>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRuntimeIngressPresentationDescriptor, DefaultRuntimeIngressPresentationDescriptor>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<RazorPagesOptions>, ConfigureRuntimeAreaRoutes>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOrchestratorNavigationContributor, RuntimeNavigationContributor>());
        return services;
    }
}
