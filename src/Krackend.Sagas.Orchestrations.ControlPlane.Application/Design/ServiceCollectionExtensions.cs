using FluentValidation;
using global::ButterMorph.DependencyInjection;
using Krackend.Sagas.Orchestrations.SchemaRegistry.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
using Pelican.Mediator;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;

/// <summary>
/// Defines dependency injection registration extensions for the design application layer.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers design application services, handlers, validators, and pipeline behaviors.
    /// </summary>
    /// <param name="services">Service collection to configure.</param>
    /// <returns>Configured service collection.</returns>
    public static IServiceCollection AddOrchestratorDesignApplication(this IServiceCollection services)
    {
        services.AddPelican(typeof(ServiceCollectionExtensions).Assembly);
        services.AddHttpContextAccessor();
        services.TryAddEnumerable(ServiceDescriptor.Transient(typeof(IPipelineBehavior<,>), typeof(OperationAuditPipelineBehavior<,>)));
        services.AddButterMorph();
        services.AddKrackendSchemaRegistry();
        services.AddValidatorsFromAssemblyContaining<CreateOrchestrationDefinitionCommandValidator>();
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationPipelineBehavior<,>));
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(OrchestrationDraftMutationPipelineBehavior<,>));
        services.AddTransient<IDomainApplicationMapper, DomainApplicationMapper>();
        services.AddTransient<IMetadataDescriptorApplicationMapper, MetadataDescriptorApplicationMapper>();
        services.AddTransient<IOrchestrationDefinitionApplicationMapper, OrchestrationDefinitionApplicationMapper>();
        services.AddTransient<IOrchestrationVersionApplicationMapper, OrchestrationVersionApplicationMapper>();
        services.AddTransient<IStageDefinitionApplicationMapper, StageDefinitionApplicationMapper>();
        services.AddTransient<ITaskDefinitionApplicationMapper, TaskDefinitionApplicationMapper>();
        services.AddTransient<ITriggerBindingApplicationMapper, TriggerBindingApplicationMapper>();
        services.AddTransient<IVariableDefinitionApplicationMapper, VariableDefinitionApplicationMapper>();
        services.AddTransient<IParallelGroupDefinitionApplicationMapper, ParallelGroupDefinitionApplicationMapper>();
        services.AddTransient<IBranchRuleDefinitionApplicationMapper, BranchRuleDefinitionApplicationMapper>();
        services.AddScoped<IDomainApplicationService, DomainApplicationService>();
        services.AddScoped<IMetadataDescriptorApplicationService, MetadataDescriptorApplicationService>();
        services.AddScoped<IOrchestrationApplicationService, OrchestrationApplicationService>();
        services.AddScoped<IOrchestrationVersionApplicationService, OrchestrationVersionApplicationService>();
        services.AddScoped<IOrchestrationVersionReviewApplicationService, OrchestrationVersionReviewApplicationService>();
        services.AddScoped<IStageApplicationService, StageApplicationService>();
        services.AddScoped<ITaskApplicationService, TaskApplicationService>();
        services.AddScoped<ITriggerBindingApplicationService, TriggerBindingApplicationService>();
        services.AddScoped<IVariableApplicationService, VariableApplicationService>();
        services.AddScoped<IParallelGroupApplicationService, ParallelGroupApplicationService>();
        services.AddScoped<IBranchRuleApplicationService, BranchRuleApplicationService>();
        services.AddScoped<IOrchestrationArtifactPayloadFactory, OrchestrationArtifactPayloadFactory>();
        services.AddScoped<IOrchestrationVersionPackageService, OrchestrationVersionPackageService>();
        services.AddScoped<RoadmapElementPackageService>();
        services.AddScoped<IOrchestrationLifecycleArtifactPayloadFactory, OrchestrationLifecycleArtifactPayloadFactory>();
        services.AddScoped<IOrchestrationVersionArtifactSnapshotBuilder, OrchestrationVersionArtifactSnapshotBuilder>();
        services.AddScoped<IOrchestrationSchemaBindingSnapshotResolver, OrchestrationSchemaBindingSnapshotResolver>();
        services.AddScoped<IOrchestrationArtifactDslValidationService, OrchestrationArtifactDslValidationService>();
        services.AddScoped<IOrchestrationSchemaContextBuilder, OrchestrationSchemaContextBuilder>();
        services.AddScoped<IOrchestrationSchemaContextApplicationService, OrchestrationSchemaContextApplicationService>();
        services.AddScoped<IOrchestrationVersionEditGuard, OrchestrationVersionEditGuard>();
        services.AddSingleton<IOrchestrationVersionTransitionPolicy, OrchestrationVersionTransitionPolicy>();
        return services;
    }
}



