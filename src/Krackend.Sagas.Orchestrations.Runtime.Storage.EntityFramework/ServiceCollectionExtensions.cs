#nullable enable

using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Reactive;
using Krackend.Sagas.Orchestrations.Runtime.Distribution;
using Krackend.Sagas.Orchestrations.Runtime.Extensions;
using Krackend.Sagas.Orchestrations.Runtime.Ingress;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Recovery;
using Krackend.Sagas.Orchestrations.Runtime.Operations;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Operations;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Actions;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Ingress;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Infrastructure;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Repositories;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.HotState;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Health;
using Krackend.Sagas.Orchestrations.Runtime.Health;
using Krackend.Sagas.Orchestrations.Runtime.Statistics;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.DataProtection.KeyManagement;

namespace Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds the runtime Entity Framework storage adapter.
    /// </summary>
    /// <param name="services">Service collection to configure.</param>
    /// <param name="configureDbContext">Callback used to configure the Entity Framework provider.</param>
    /// <param name="configureStorage">Optional callback used to customize the portable Entity Framework model.</param>
    /// <returns>Configured service collection.</returns>
    public static IServiceCollection AddOrchestratorRuntimeStorageEntityFramework(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configureDbContext,
        Action<RuntimeEntityFrameworkStorageOptions>? configureStorage = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureDbContext);
        services.TryAddSingleton<RuntimeMutationLeaseScope>();
        services.TryAddSingleton<RuntimeProviderDurabilityInterceptor>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<RuntimeHistoryRetentionOptions>().BindConfiguration("Runtime:HistoryRetention");
        services.TryAddScoped<IRuntimeHistoryRetentionProcessor, RuntimeHistoryRetentionProcessor>();
        services.TryAddScoped<IRuntimeTransportMigrationProcessor, RuntimeTransportMigrationProcessor>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RuntimeHistoryRetentionBackgroundService>());
        services.TryAddScoped<IRuntimeHotStateProjectionSink, EntityFrameworkRuntimeHotStateProjectionSink>();
        services.TryAddSingleton<RuntimeHotStateProjectionActivity>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RuntimeHotStateProjectionBackgroundService>());

        var storageOptions = new RuntimeEntityFrameworkStorageOptions();
        configureStorage?.Invoke(storageOptions);

        services.Configure<RuntimeEntityFrameworkStorageOptions>(options =>
        {
            options.CompressSnapshotPayload = storageOptions.CompressSnapshotPayload;
            options.PersistStatisticsObservations = storageOptions.PersistStatisticsObservations;
            options.HotStateProjectionInterval = storageOptions.HotStateProjectionInterval;
            options.HotStateProjectionMaxDelay = storageOptions.HotStateProjectionMaxDelay;
            options.AllowHotStateProjectionDuringForeground = storageOptions.AllowHotStateProjectionDuringForeground;
            options.HotStateProjectionBatchSize = storageOptions.HotStateProjectionBatchSize;
            options.ProviderOptimizations = storageOptions.ProviderOptimizations;
            options.PersistDataProtectionKeysToStorage = storageOptions.PersistDataProtectionKeysToStorage;
            options.DataProtectionApplicationName = storageOptions.DataProtectionApplicationName;
            options.ConfigureDataProtection = storageOptions.ConfigureDataProtection;
            options.ConfigureModel = storageOptions.ConfigureModel;
        });
        // EF pooling reuses metadata, internal services and change-tracking buffers.
        // It does not cap concurrency: once the pool is empty EF creates another
        // context and returns it normally when the activation completes.
        services.AddDbContextPool<RuntimeDbContext>((provider, options) =>
        {
            configureDbContext(options);
            options.UseKrackendRuntimeStorage(
                storageOptions,
                provider.GetRequiredService<RuntimeMutationLeaseScope>());
            options.AddInterceptors(
                provider.GetRequiredService<RuntimeProviderDurabilityInterceptor>());
            options.ReplaceService<IModelCacheKeyFactory, RuntimeEntityFrameworkModelCacheKeyFactory>();
        });
        var dataProtection = services.AddDataProtection();
        if (!string.IsNullOrWhiteSpace(storageOptions.DataProtectionApplicationName))
        {
            dataProtection.SetApplicationName(storageOptions.DataProtectionApplicationName.Trim());
        }

        if (storageOptions.PersistDataProtectionKeysToStorage)
        {
            services.TryAddSingleton<RuntimeDataProtectionKeyXmlRepository>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<KeyManagementOptions>, RuntimeDataProtectionKeyManagementOptionsSetup>());
        }

        storageOptions.ConfigureDataProtection?.Invoke(dataProtection);

        services.Replace(ServiceDescriptor.Scoped<IRuntimeStorageUnitOfWork, RuntimeStorageUnitOfWork>());
        services.Replace(ServiceDescriptor.Scoped<IOrchestrationDurableActionStateReader, OrchestrationDurableActionStateReader>());
        services.Replace(ServiceDescriptor.Scoped<IRuntimeDesignNodeRepository, RuntimeDesignNodeRepository>());
        services.Replace(ServiceDescriptor.Scoped<IRuntimeArtifactRepository, RuntimeArtifactRepository>());
        services.Replace(ServiceDescriptor.Scoped<IRuntimeArtifactDeploymentHistoryRepository, RuntimeArtifactDeploymentHistoryRepository>());
        services.Replace(ServiceDescriptor.Scoped<IRuntimeTriggerClaimRepository, RuntimeTriggerClaimRepository>());
        services.Replace(ServiceDescriptor.Scoped<IOrchestrationInstanceRepository, OrchestrationInstanceRepository>());
        services.TryAddSingleton<ISagaStatisticsProjector, SagaStatisticsProjector>();
        services.Replace(ServiceDescriptor.Scoped<ISagaStatisticsBatchProcessor, SagaStatisticsBatchProcessor>());
        services.Replace(ServiceDescriptor.Scoped<ISagaStatisticsBackfill, SagaStatisticsBackfill>());
        services.Replace(ServiceDescriptor.Scoped<SagaStatisticsReader>(provider =>
            new SagaStatisticsReader(provider.GetRequiredService<RuntimeDbContext>())));
        if (storageOptions.PersistStatisticsObservations)
        {
            services.Replace(ServiceDescriptor.Scoped<ISagaStatisticsReader>(provider => provider.GetRequiredService<SagaStatisticsReader>()));
            services.Replace(ServiceDescriptor.Scoped<ISagaStatisticsDashboardReader>(provider => provider.GetRequiredService<SagaStatisticsReader>()));
        }
        else
        {
            services.Replace(ServiceDescriptor.Scoped<OperationalSagaStatisticsReader>(provider =>
                new OperationalSagaStatisticsReader(
                    provider.GetRequiredService<RuntimeDbContext>(),
                    provider.GetRequiredService<IRuntimeHotStateStore>())));
            services.Replace(ServiceDescriptor.Scoped<ISagaStatisticsReader>(provider => provider.GetRequiredService<OperationalSagaStatisticsReader>()));
            services.Replace(ServiceDescriptor.Scoped<ISagaStatisticsDashboardReader>(provider => provider.GetRequiredService<OperationalSagaStatisticsReader>()));
        }
        services.Replace(ServiceDescriptor.Scoped<ISagaFailureStatisticsReader>(provider => provider.GetRequiredService<SagaStatisticsReader>()));
        services.Replace(ServiceDescriptor.Scoped<ISagaFailureStatisticsBackfill, SagaFailureStatisticsBackfill>());
        services.Replace(ServiceDescriptor.Scoped<ISagaFailureScopeBackfill, SagaFailureScopeBackfill>());
        services.Replace(ServiceDescriptor.Scoped<IStageExecutionRepository, StageExecutionRepository>());
        services.Replace(ServiceDescriptor.Scoped<ITaskExecutionRepository, TaskExecutionRepository>());
        services.Replace(ServiceDescriptor.Scoped<ITaskExecutionAttemptRepository, TaskExecutionAttemptRepository>());
        services.Replace(ServiceDescriptor.Scoped<ITaskDispatchRepository, TaskDispatchRepository>());
        services.Replace(ServiceDescriptor.Scoped<IExecutionTransitionRepository, ExecutionTransitionRepository>());
        services.Replace(ServiceDescriptor.Scoped<IInstanceVariableRepository, InstanceVariableRepository>());
        services.Replace(ServiceDescriptor.Scoped<IEnvironmentVariableRepository, EnvironmentVariableRepository>());
        services.Replace(ServiceDescriptor.Scoped<ICompensationExecutionRepository, CompensationExecutionRepository>());
        services.Replace(ServiceDescriptor.Scoped<ICompensationPlanExecutionRepository, CompensationPlanExecutionRepository>());
        services.Replace(ServiceDescriptor.Scoped<IRuntimeIngressConfigurationRepository, RuntimeIngressConfigurationRepository>());
        services.Replace(ServiceDescriptor.Scoped<IRuntimeExtensionPackageRepository, RuntimeExtensionPackageRepository>());
        services.TryAddSingleton<RuntimeSchemaProbeCache>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRuntimeDependencyProbe, EntityFrameworkRuntimePrimaryPersistenceProbe>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRuntimeHealthContributor, EntityFrameworkRuntimeHealthContributor>());
        services.TryAddScoped<EntityFrameworkRuntimeHealthHistoryStore>();
        services.Replace(ServiceDescriptor.Scoped<IRuntimeHealthHistoryStore>(provider =>
            provider.GetRequiredService<EntityFrameworkRuntimeHealthHistoryStore>()));
        services.Replace(ServiceDescriptor.Scoped<IRuntimeReplicaResourceStore>(provider =>
            provider.GetRequiredService<EntityFrameworkRuntimeHealthHistoryStore>()));
        services.Replace(ServiceDescriptor.Scoped<IRuntimeLogIncidentStore, EntityFrameworkRuntimeLogIncidentStore>());
        services.Replace(ServiceDescriptor.Scoped<IRuntimeArtifactProjectionScheduler, EntityFrameworkRuntimeArtifactProjectionScheduler>());
        services.Replace(ServiceDescriptor.Scoped<IRuntimeIngressStandupScheduler, EntityFrameworkRuntimeIngressStandupScheduler>());
        services.Replace(ServiceDescriptor.Scoped<IGetAllIngressConfigurationsAccessor, RuntimeIngressConfigurationAccessor>());
        services.Replace(ServiceDescriptor.Scoped<IGetIngressConfigurationByArtifactAccessor, RuntimeIngressConfigurationAccessor>());
        services.Replace(ServiceDescriptor.Scoped<IGetStagedIngressConfigurationAccessor, RuntimeIngressConfigurationAccessor>());
        services.Replace(ServiceDescriptor.Scoped<IGetRollbackIngressConfigurationAccessor, RuntimeIngressConfigurationAccessor>());
        services.Replace(ServiceDescriptor.Scoped<IGetArchivedBackchannelConfigurationAccessor, RuntimeIngressConfigurationAccessor>());
        services.Replace(ServiceDescriptor.Scoped<IControlPlaneDistributionSourceProvider, RuntimeDesignNodeDistributionSourceProvider>());
        services.TryAddSingleton<IRuntimeReactiveEventPublisher, NoopRuntimeReactiveEventPublisher>();
        return services;
    }
}
