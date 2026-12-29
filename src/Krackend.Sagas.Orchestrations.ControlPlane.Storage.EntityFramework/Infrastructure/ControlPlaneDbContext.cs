using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Design.Configurations;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Design.Entities;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Design.JsonModels;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Distribution.Configurations;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Distribution.Entities;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Security.Configurations;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Security.Entities;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Infrastructure;

/// <summary>
/// Represents the transactional Entity Framework context used by the orchestration control plane.
/// </summary>
public sealed class ControlPlaneDbContext : DbContext
{
    private readonly ControlPlaneEntityFrameworkStorageOptions storageOptions;

    internal int ModelCustomizationCacheKey => storageOptions.ConfigureModel?.GetHashCode() ?? 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="ControlPlaneDbContext"/> class.
    /// </summary>
    /// <param name="options">Entity Framework options for the context.</param>
    public ControlPlaneDbContext(DbContextOptions<ControlPlaneDbContext> options)
        : this(options, Options.Create(new ControlPlaneEntityFrameworkStorageOptions()))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ControlPlaneDbContext"/> class.
    /// </summary>
    /// <param name="options">Entity Framework options for the context.</param>
    /// <param name="storageOptions">Host-level storage customization options.</param>
    public ControlPlaneDbContext(
        DbContextOptions<ControlPlaneDbContext> options,
        IOptions<ControlPlaneEntityFrameworkStorageOptions> storageOptions)
        : base(ConfigureWarnings(options))
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        this.storageOptions = storageOptions.Value;
    }

    private static DbContextOptions<ControlPlaneDbContext> ConfigureWarnings(
        DbContextOptions<ControlPlaneDbContext> options)
        => new DbContextOptionsBuilder<ControlPlaneDbContext>(options)
            .ConfigureWarnings(warnings =>
                warnings.Log(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

    /// <summary>
    /// Gets orchestration definitions.
    /// </summary>
    public DbSet<OrchestrationDefinitionEntity> OrchestrationDefinitions => Set<OrchestrationDefinitionEntity>();

    /// <summary>
    /// Gets design domains.
    /// </summary>
    public DbSet<DomainEntity> Domains => Set<DomainEntity>();

    /// <summary>
    /// Gets orchestration metadata descriptors.
    /// </summary>
    public DbSet<MetadataDescriptorEntity> MetadataDescriptors => Set<MetadataDescriptorEntity>();

    /// <summary>
    /// Gets orchestration versions.
    /// </summary>
    public DbSet<OrchestrationVersionEntity> OrchestrationVersions => Set<OrchestrationVersionEntity>();

    /// <summary>
    /// Gets independent orchestration version review requests.
    /// </summary>
    public DbSet<OrchestrationVersionReviewEntity> OrchestrationVersionReviews => Set<OrchestrationVersionReviewEntity>();

    /// <summary>
    /// Gets stage definitions.
    /// </summary>
    public DbSet<StageDefinitionEntity> StageDefinitions => Set<StageDefinitionEntity>();

    /// <summary>
    /// Gets task definitions.
    /// </summary>
    public DbSet<TaskDefinitionEntity> TaskDefinitions => Set<TaskDefinitionEntity>();

    /// <summary>
    /// Gets trigger bindings.
    /// </summary>
    public DbSet<TriggerBindingEntity> TriggerBindings => Set<TriggerBindingEntity>();

    /// <summary>
    /// Gets variable definitions.
    /// </summary>
    public DbSet<VariableDefinitionEntity> VariableDefinitions => Set<VariableDefinitionEntity>();

    /// <summary>
    /// Gets parallel group definitions.
    /// </summary>
    public DbSet<ParallelGroupDefinitionEntity> ParallelGroupDefinitions => Set<ParallelGroupDefinitionEntity>();

    /// <summary>
    /// Gets branch rule definitions.
    /// </summary>
    public DbSet<BranchRuleDefinitionEntity> BranchRuleDefinitions => Set<BranchRuleDefinitionEntity>();

    /// <summary>Gets independent compensation plans.</summary>
    public DbSet<CompensationPlanEntity> CompensationPlans => Set<CompensationPlanEntity>();

    /// <summary>Gets compensation stage definitions.</summary>
    public DbSet<CompensationStageDefinitionEntity> CompensationStageDefinitions => Set<CompensationStageDefinitionEntity>();

    /// <summary>Gets compensation task definitions.</summary>
    public DbSet<CompensationTaskDefinitionEntity> CompensationTaskDefinitions => Set<CompensationTaskDefinitionEntity>();

    /// <summary>Gets compensation parallel groups.</summary>
    public DbSet<CompensationParallelGroupDefinitionEntity> CompensationParallelGroups => Set<CompensationParallelGroupDefinitionEntity>();

    /// <summary>Gets compensation branch rules.</summary>
    public DbSet<CompensationBranchRuleDefinitionEntity> CompensationBranchRules => Set<CompensationBranchRuleDefinitionEntity>();

    /// <summary>Gets forward-to-compensation relations.</summary>
    public DbSet<CompensationRelationEntity> CompensationRelations => Set<CompensationRelationEntity>();

    /// <summary>
    /// Gets logical distribution environments.
    /// </summary>
    public DbSet<DistributionEnvironmentEntity> DistributionEnvironments => Set<DistributionEnvironmentEntity>();

    /// <summary>
    /// Gets runtime nodes.
    /// </summary>
    public DbSet<RuntimeNodeEntity> RuntimeNodes => Set<RuntimeNodeEntity>();

    /// <summary>
    /// Gets runtime capabilities.
    /// </summary>
    public DbSet<RuntimeCapabilityEntity> RuntimeCapabilities => Set<RuntimeCapabilityEntity>();

    /// <summary>
    /// Gets runtime node allow-list rows by orchestration.
    /// </summary>
    public DbSet<OrchestrationAllowedRuntimeNodeEntity> OrchestrationAllowedRuntimeNodes => Set<OrchestrationAllowedRuntimeNodeEntity>();

    /// <summary>
    /// Gets artifact records generated from orchestration versions.
    /// </summary>
    public DbSet<ArtifactEntity> Artifacts => Set<ArtifactEntity>();

    /// <summary>
    /// Gets release records.
    /// </summary>
    public DbSet<ReleaseEntity> Releases => Set<ReleaseEntity>();

    /// <summary>
    /// Gets planned release targets.
    /// </summary>
    public DbSet<ReleasePlanTargetEntity> ReleasePlanTargets => Set<ReleasePlanTargetEntity>();

    /// <summary>
    /// Gets release targets.
    /// </summary>
    public DbSet<ReleaseTargetEntity> ReleaseTargets => Set<ReleaseTargetEntity>();

    /// <summary>
    /// Gets release attempts.
    /// </summary>
    public DbSet<ReleaseAttemptEntity> ReleaseAttempts => Set<ReleaseAttemptEntity>();

    /// <summary>
    /// Gets teams.
    /// </summary>
    public DbSet<TeamEntity> Teams => Set<TeamEntity>();

    /// <summary>
    /// Gets team members.
    /// </summary>
    public DbSet<TeamMemberEntity> TeamMembers => Set<TeamMemberEntity>();

    /// <summary>
    /// Gets Data Protection keys used to decrypt durable distribution secrets across control-plane replicas.
    /// </summary>
    public DbSet<ControlPlaneDataProtectionKeyEntity> DataProtectionKeys => Set<ControlPlaneDataProtectionKeyEntity>();

    internal DbSet<OperationAuditEntity> OperationAuditEvents => Set<OperationAuditEntity>();

    internal DbSet<OperationAuditChainHeadEntity> OperationAuditChainHead => Set<OperationAuditChainHeadEntity>();

    /// <summary>
    /// Saves all pending changes after normalizing polymorphic JSON discriminators.
    /// </summary>
    /// <returns>The number of state entries written to the database.</returns>
    public override int SaveChanges()
        => SaveChanges(acceptAllChangesOnSuccess: true);

    /// <inheritdoc />
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        PrepareChanges();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <summary>
    /// Saves all pending changes after normalizing polymorphic JSON discriminators.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The number of state entries written to the database.</returns>
    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        => SaveChangesAsync(acceptAllChangesOnSuccess: true, cancellationToken);

    /// <inheritdoc />
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        PrepareChanges();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Configures control-plane mappings.
    /// </summary>
    /// <param name="modelBuilder">Model builder used by Entity Framework.</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new BranchRuleDefinitionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new CompensationPlanEntityConfiguration());
        modelBuilder.ApplyConfiguration(new CompensationStageDefinitionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new CompensationTaskDefinitionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new CompensationParallelGroupDefinitionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new CompensationBranchRuleDefinitionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new CompensationRelationEntityConfiguration());
        modelBuilder.ApplyConfiguration(new DomainEntityConfiguration());
        modelBuilder.ApplyConfiguration(new MetadataDescriptorEntityConfiguration());
        modelBuilder.ApplyConfiguration(new OrchestrationDefinitionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new OrchestrationVersionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new OrchestrationVersionReviewEntityConfiguration());
        modelBuilder.ApplyConfiguration(new ParallelGroupDefinitionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new StageDefinitionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new TaskDefinitionEntityConfiguration());
        modelBuilder.ApplyConfiguration(new TriggerBindingEntityConfiguration());
        modelBuilder.ApplyConfiguration(new VariableDefinitionEntityConfiguration());

        modelBuilder.ApplyConfiguration(new ArtifactEntityConfiguration());
        modelBuilder.ApplyConfiguration(new DistributionEnvironmentEntityConfiguration());
        modelBuilder.ApplyConfiguration(new ReleaseTargetEntityConfiguration());
        modelBuilder.ApplyConfiguration(new ReleaseAttemptEntityConfiguration());
        modelBuilder.ApplyConfiguration(new OrchestrationAllowedRuntimeNodeEntityConfiguration());
        modelBuilder.ApplyConfiguration(new ReleaseEntityConfiguration());
        modelBuilder.ApplyConfiguration(new ReleasePlanTargetEntityConfiguration());
        modelBuilder.ApplyConfiguration(new RuntimeCapabilityEntityConfiguration());
        modelBuilder.ApplyConfiguration(new RuntimeNodeEntityConfiguration());

        modelBuilder.ApplyConfiguration(new TeamEntityConfiguration());
        modelBuilder.ApplyConfiguration(new TeamMemberEntityConfiguration());
        ConfigureDataProtectionKeys(modelBuilder);
        ConfigureOperationAudit(modelBuilder);

        ApplySchema(modelBuilder, ".Design.", "Design");
        ApplySchema(modelBuilder, ".Distribution.", "Distribution");
        ApplySchema(modelBuilder, ".Security.", "Security");

        base.OnModelCreating(modelBuilder);
        storageOptions.ConfigureModel?.Invoke(modelBuilder);
    }

    private static void ConfigureDataProtectionKeys(ModelBuilder modelBuilder)
    {
        var builder = modelBuilder.Entity<ControlPlaneDataProtectionKeyEntity>();
        builder.ToTable("DataProtectionKeys", "Distribution");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.FriendlyName).HasMaxLength(256);
        builder.Property(x => x.Xml).IsRequired();
    }

    private void ConfigureOperationAudit(ModelBuilder modelBuilder)
    {
        var events = modelBuilder.Entity<OperationAuditEntity>();
        events.ToTable("OperationAuditEvents", "Security");
        if (Database.ProviderName?.Contains("MongoDB", StringComparison.OrdinalIgnoreCase) == true)
            events.HasKey(x => x.Id);
        else
        {
            events.Ignore(x => x.Id);
            events.HasKey(x => x.Sequence);
        }
        events.Property(x => x.Sequence).ValueGeneratedNever();
        events.Property(x => x.Payload).IsRequired();
        events.Property(x => x.PreviousHash).HasMaxLength(64).IsRequired();
        events.Property(x => x.Hash).HasMaxLength(64).IsRequired();

        var head = modelBuilder.Entity<OperationAuditChainHeadEntity>();
        head.ToTable("OperationAuditChainHead", "Security");
        head.HasKey(x => x.Id);
        head.Property(x => x.Id).ValueGeneratedNever();
        head.Property(x => x.Sequence).IsConcurrencyToken();
        head.Property(x => x.Hash).HasMaxLength(64).IsRequired();
        head.HasData(new OperationAuditChainHeadEntity { Id = 1, Sequence = 0, Hash = new string('0', 64) });
    }

    private static void ApplySchema(ModelBuilder modelBuilder, string namespaceSegment, string schema)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            if (entityType.ClrType.Namespace?.Contains(namespaceSegment, StringComparison.Ordinal) == true)
            {
                entityType.SetSchema(schema);
            }
        }
    }

    private void PrepareChanges()
    {
        if (ChangeTracker.Entries<OperationAuditEntity>()
            .Any(entry => entry.State is EntityState.Modified or EntityState.Deleted))
        {
            throw new InvalidOperationException("Operation audit events are append-only.");
        }

        var trackedStages = ChangeTracker.Entries<StageDefinitionEntity>()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified)
            .Select(entry => entry.Entity);

        foreach (var stage in trackedStages)
        {
            stage.ConcurrencyToken = Guid.NewGuid().ToString("N");
            EnsureConditionConfigurationType(stage.ExecutionCondition?.Configuration);
        }

        var trackedBranchRules = ChangeTracker.Entries<BranchRuleDefinitionEntity>()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified)
            .Select(entry => entry.Entity);

        foreach (var branchRule in trackedBranchRules)
        {
            EnsureConditionConfigurationType(branchRule.Condition?.Configuration);
        }

        var trackedTasks = ChangeTracker.Entries<TaskDefinitionEntity>()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified)
            .Select(entry => entry.Entity);

        foreach (var task in trackedTasks)
        {
            task.ConcurrencyToken = Guid.NewGuid().ToString("N");
            EnsureTaskConfigurationType(task.Configuration, task.Kind);
            EnsureConditionConfigurationType(task.ExecutionCondition?.Configuration);
            EnsureTransformationConfigurationType(task.Transformation?.Configuration);
            EnsureRetryStrategyType(task.RetryPolicy?.Strategy);
            EnsureTimeoutBehaviorPolicyType(task.TimeoutPolicy?.TimeoutBehaviorPolicy);

            if (task.CompensationDefinition is not null)
            {
                EnsureTaskConfigurationType(task.CompensationDefinition.Configuration, task.CompensationDefinition.CompensationTaskKind);
                EnsureConditionConfigurationType(task.CompensationDefinition.ExecutionCondition?.Configuration);
                EnsureTransformationConfigurationType(task.CompensationDefinition.Transformation?.Configuration);
                EnsureRetryStrategyType(task.CompensationDefinition.RetryPolicy?.Strategy);
                EnsureTimeoutBehaviorPolicyType(task.CompensationDefinition.TimeoutPolicy?.TimeoutBehaviorPolicy);
            }
        }

        var trackedTriggers = ChangeTracker.Entries<TriggerBindingEntity>()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified)
            .Select(entry => entry.Entity);

        foreach (var trigger in trackedTriggers)
        {
            trigger.ConcurrencyToken = Guid.NewGuid().ToString("N");
            EnsureTriggerChannelType(trigger.TriggerChannel);
        }
    }

    private static void EnsureTaskConfigurationType(TaskConfigurationEnvelopeJsonModel configuration, TaskKind kind)
    {
        if (configuration is null || !string.IsNullOrWhiteSpace(configuration.Type))
        {
            EnsureTaskValidationConfigurationTypes(configuration);
            return;
        }

        configuration.Type = kind switch
        {
            TaskKind.Http => "http",
            TaskKind.Messaging => "messaging",
            TaskKind.Plugin => "plugin",
            _ => "humanApproval",
        };

        EnsureTaskValidationConfigurationTypes(configuration);
    }

    private static void EnsureConditionConfigurationType(ConditionConfigurationEnvelopeJsonModel configuration)
    {
        if (configuration is null || !string.IsNullOrWhiteSpace(configuration.Type))
        {
            return;
        }

        configuration.Type = "dsl";
    }

    private static void EnsureTransformationConfigurationType(TransformationConfigurationEnvelopeJsonModel configuration)
    {
        if (configuration is null || !string.IsNullOrWhiteSpace(configuration.Type))
        {
            return;
        }

        configuration.Type = "dsl";
    }

    private static void EnsureValidationConfigurationType(ValidationConfigurationEnvelopeJsonModel configuration)
    {
        if (configuration is null || !string.IsNullOrWhiteSpace(configuration.Type))
        {
            return;
        }

        configuration.Type = "dsl";
    }

    private static void EnsureRetryStrategyType(RetryStrategyEnvelopeJsonModel strategy)
    {
        if (strategy is null || !string.IsNullOrWhiteSpace(strategy.Type))
        {
            return;
        }

        strategy.Type = "fixed";
    }

    private static void EnsureTimeoutBehaviorPolicyType(TimeoutBehaviorPolicyEnvelopeJsonModel policy)
    {
        if (policy is null || !string.IsNullOrWhiteSpace(policy.Type))
        {
            return;
        }

        policy.Type = policy.Fail is not null
            ? "fail"
            : policy.Wait is not null
                ? "wait"
                : policy.Reconcile is not null
                    ? "reconcile"
                    : "fail";
    }

    private static void EnsureTriggerChannelType(TriggerChannelEnvelopeJsonModel triggerChannel)
    {
        if (triggerChannel is null || !string.IsNullOrWhiteSpace(triggerChannel.Type))
        {
            EnsureTriggerValidationConfigurationTypes(triggerChannel);
            return;
        }

        triggerChannel.Type = "event";
        EnsureTriggerValidationConfigurationTypes(triggerChannel);
    }

    private static void EnsureTaskValidationConfigurationTypes(TaskConfigurationEnvelopeJsonModel configuration)
    {
        EnsureValidationConfigurationType(configuration?.Messaging?.RequestValidation?.Configuration);
        EnsureValidationConfigurationType(configuration?.Messaging?.ResponseValidation?.Configuration);
    }

    private static void EnsureTriggerValidationConfigurationTypes(TriggerChannelEnvelopeJsonModel triggerChannel)
    {
        EnsureValidationConfigurationType(triggerChannel?.Event?.Validation?.Configuration);
    }
}
