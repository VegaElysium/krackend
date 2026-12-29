using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
using Pelican.Mediator;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;

/// <summary>
/// Registers security interaction services and handlers.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds security interaction services.
    /// </summary>
    /// <param name="services">Service collection.</param>
    /// <returns>Configured service collection.</returns>
    public static IServiceCollection AddOrchestratorSecurityApplication(this IServiceCollection services)
    {
        services.AddPelican(typeof(ServiceCollectionExtensions).Assembly);
        services.AddHttpContextAccessor();
        services.TryAddEnumerable(ServiceDescriptor.Transient(typeof(IPipelineBehavior<,>), typeof(OperationAuditPipelineBehavior<,>)));
        services.AddValidatorsFromAssemblyContaining<UpsertTeamCommandValidator>();
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationPipelineBehavior<,>));
        services.AddScoped<ITeamApplicationService, TeamApplicationService>();
        return services;
    }
}
