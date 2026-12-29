#nullable enable

using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Security.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Design.Repositories;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Distribution.Repositories;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Infrastructure;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Security.Repositories;
using Sieve.Services;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework;

/// <summary>
/// Registers Entity Framework storage services for the orchestration control plane.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds the control-plane Entity Framework storage adapter.
    /// </summary>
    /// <param name="services">Service collection to configure.</param>
    /// <param name="configureDbContext">Callback used to configure the Entity Framework provider.</param>
    /// <param name="configureStorage">Optional callback used to customize the portable Entity Framework model.</param>
    /// <returns>Configured service collection.</returns>
    public static IServiceCollection AddOrchestratorControlPlaneStorageEntityFramework(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configureDbContext,
        Action<ControlPlaneEntityFrameworkStorageOptions>? configureStorage = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureDbContext);

        var storageOptions = new ControlPlaneEntityFrameworkStorageOptions();
        configureStorage?.Invoke(storageOptions);

        services.Configure<ControlPlaneEntityFrameworkStorageOptions>(options =>
        {
            options.PersistDataProtectionKeysToStorage = storageOptions.PersistDataProtectionKeysToStorage;
            options.DataProtectionApplicationName = storageOptions.DataProtectionApplicationName;
            options.ConfigureDataProtection = storageOptions.ConfigureDataProtection;
            options.ConfigureModel = storageOptions.ConfigureModel;
        });

        services.AddDbContext<ControlPlaneDbContext>(options =>
        {
            configureDbContext(options);
            options.ReplaceService<IModelCacheKeyFactory, ControlPlaneEntityFrameworkModelCacheKeyFactory>();
        });
        var dataProtection = services.AddDataProtection();
        if (!string.IsNullOrWhiteSpace(storageOptions.DataProtectionApplicationName))
        {
            dataProtection.SetApplicationName(storageOptions.DataProtectionApplicationName.Trim());
        }

        if (storageOptions.PersistDataProtectionKeysToStorage)
        {
            services.TryAddSingleton<ControlPlaneDataProtectionKeyXmlRepository>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<KeyManagementOptions>, ControlPlaneDataProtectionKeyManagementOptionsSetup>());
        }

        storageOptions.ConfigureDataProtection?.Invoke(dataProtection);

        services.TryAddScoped<IControlPlaneUnitOfWork, EntityFrameworkControlPlaneUnitOfWork>();
        services.TryAddScoped<IOperationAuditStore, EntityFrameworkOperationAuditStore>();
        services.TryAddScoped<IOperationAuditResourceReferenceProvider, EntityFrameworkOperationAuditResourceReferenceProvider>();
        services.TryAddSingleton<ISieveProcessor, SieveProcessor>();

        services.AddScoped<IDomainRepository, DomainRepository>();
        services.AddScoped<IMetadataDescriptorRepository, MetadataDescriptorRepository>();
        services.AddScoped<IOrchestrationDefinitionRepository, OrchestrationDefinitionRepository>();
        services.AddScoped<IOrchestrationVersionRepository, OrchestrationVersionRepository>();
        services.AddScoped<IOrchestrationVersionReviewRepository, OrchestrationVersionReviewRepository>();
        services.AddScoped<IStageRepository, StageRepository>();
        services.AddScoped<ICompensationPlanRepository, CompensationPlanRepository>();
        services.AddScoped<ITaskRepository, TaskRepository>();
        services.AddScoped<ITriggerBindingRepository, TriggerBindingRepository>();
        services.AddScoped<IVariableDefinitionRepository, VariableDefinitionRepository>();
        services.AddScoped<IParallelGroupRepository, ParallelGroupRepository>();
        services.AddScoped<IBranchRuleRepository, BranchRuleRepository>();

        services.AddScoped<IDistributionEnvironmentRepository, DistributionEnvironmentRepository>();
        services.AddScoped<IRuntimeNodeRepository, RuntimeNodeRepository>();
        services.AddScoped<IArtifactRepository, ArtifactRepository>();
        services.AddScoped<IReleaseRepository, ReleaseRepository>();
        services.AddScoped<IReleaseTargetRepository, ReleaseTargetRepository>();
        services.AddScoped<IOrchestrationNodePolicyRepository, OrchestrationNodePolicyRepository>();

        services.AddScoped<ITeamRepository, TeamRepository>();
        services.AddScoped<ITeamMemberRepository, TeamMemberRepository>();

        return services;
    }
}
