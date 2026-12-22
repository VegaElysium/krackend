namespace Krackend.Sagas.Orchestrations.Tests.Runtime;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using Krackend.Sagas.Orchestrations.Abstractions.Artifacts;
using Krackend.Sagas.Orchestrations.Abstractions.Distribution;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Distribution;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Artifacts;
using Krackend.Sagas.Orchestrations.Runtime.Ingress;
using Krackend.Sagas.Orchestrations.Runtime.Storage.InMemory;
using Krackend.Sagas.Orchestrations.SchemaRegistry;
using Krackend.Sagas.Orchestrations.Tests.Runtime.Fakes;
using Krackend.Sagas.Orchestrations.Tests.Runtime.Support;
using NSubstitute;

public sealed class RuntimeArtifactDeploymentServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedLifecycleAppliesOnlyAfterFencingTheConfirmedGeneration(bool archive)
    {
        var repository = Substitute.For<IRuntimeArtifactRepository, IRuntimeArtifactLifecycleFenceRepository>();
        var artifact = CreateRuntimeArtifact("sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 7);
        artifact.LifecycleStatus = archive ? RuntimeOrchestrationLifecycleStatus.Deprecated : RuntimeOrchestrationLifecycleStatus.Active;
        repository.GetByVersion(artifact.OrchestrationDefinitionKey, Version, Arg.Any<CancellationToken>()).Returns(artifact);
        var fence = (IRuntimeArtifactLifecycleFenceRepository)repository;
        fence.TryFenceLifecycle(artifact.Id, 7, Arg.Any<CancellationToken>()).Returns(true);
        var context = new RuntimeArtifactApplicationContext();
        using var reviewed = context.Begin("operator", artifact.Id, 7);
        var history = new RecordingRuntimeArtifactDeploymentHistoryRepository();
        var package = CreateLifecyclePackage(artifact.OrchestrationDefinitionKey, Version, "checksum-a", artifact.SourceOrchestrationVersionId,
            archive ? "orchestration-version.archived" : "orchestration-version.deprecated", archive ? "archive" : "deprecate");

        var result = await CreateService(repository, new RecordingRuntimeArtifactProjectionScheduler(), history: history, applicationContext: context)
            .DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        await fence.Received(1).TryFenceLifecycle(artifact.Id, 7, Arg.Any<CancellationToken>());
        Assert.Equal("operator", Assert.Single(history.Records).AppliedBy);
        Assert.Equal(archive ? RuntimeOrchestrationLifecycleStatus.Archived : RuntimeOrchestrationLifecycleStatus.Deprecated, artifact.LifecycleStatus);
    }

    [Theory]
    [InlineData(false, 8, true)]
    [InlineData(true, 8, true)]
    [InlineData(false, 7, false)]
    [InlineData(true, 7, false)]
    public async Task ReviewedLifecycleCannotMutateAfterAnInterleavedGenerationChange(bool archive, long loadedGeneration, bool fenceResult)
    {
        var repository = Substitute.For<IRuntimeArtifactRepository, IRuntimeArtifactLifecycleFenceRepository>();
        var artifact = CreateRuntimeArtifact("sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, loadedGeneration);
        artifact.LifecycleStatus = archive ? RuntimeOrchestrationLifecycleStatus.Deprecated : RuntimeOrchestrationLifecycleStatus.Active;
        var originalLifecycle = artifact.LifecycleStatus;
        repository.GetByVersion(artifact.OrchestrationDefinitionKey, Version, Arg.Any<CancellationToken>()).Returns(artifact);
        var fence = (IRuntimeArtifactLifecycleFenceRepository)repository;
        fence.TryFenceLifecycle(artifact.Id, 7, Arg.Any<CancellationToken>()).Returns(fenceResult);
        var context = new RuntimeArtifactApplicationContext();
        using var reviewed = context.Begin("operator", artifact.Id, 7);
        var history = new RecordingRuntimeArtifactDeploymentHistoryRepository();
        var package = CreateLifecyclePackage(artifact.OrchestrationDefinitionKey, Version, "checksum-a", Id.New(),
            archive ? "orchestration-version.archived" : "orchestration-version.deprecated", archive ? "archive" : "deprecate");

        var result = await CreateService(repository, new RecordingRuntimeArtifactProjectionScheduler(), history: history, applicationContext: context)
            .DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal(originalLifecycle, artifact.LifecycleStatus);
        Assert.Empty(history.Records);
        await repository.DidNotReceive().Upsert(Arg.Any<RuntimeOrchestrationArtifact>(), Arg.Any<CancellationToken>());
        if (loadedGeneration == 7) await fence.Received(1).TryFenceLifecycle(artifact.Id, 7, Arg.Any<CancellationToken>());
        else await fence.DidNotReceive().TryFenceLifecycle(Arg.Any<Id>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedLifecycleFailsClosedWhenStorageCannotFenceTheReviewedState(bool archive)
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var artifact = repository.Add(CreateRuntimeArtifact("sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 7));
        artifact.LifecycleStatus = archive ? RuntimeOrchestrationLifecycleStatus.Deprecated : RuntimeOrchestrationLifecycleStatus.Active;
        var context = new RuntimeArtifactApplicationContext();
        using var reviewed = context.Begin("operator", artifact.Id, 7);
        var package = CreateLifecyclePackage(artifact.OrchestrationDefinitionKey, Version, "checksum-a", Id.New(),
            archive ? "orchestration-version.archived" : "orchestration-version.deprecated", archive ? "archive" : "deprecate");

        var result = await CreateService(repository, new RecordingRuntimeArtifactProjectionScheduler(), applicationContext: context).DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal(0, repository.UpsertCount);
    }

    [Fact]
    public async Task RolloutWithoutDurableSchedulerIsRejectedBeforeChangingOwnership()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        repository.Add(CreateRuntimeArtifact("sales.sale.created", Version, "old", RuntimeOrchestrationArtifactStatus.Ready, 1,
            [EventTrigger("events.sales.sale.created")]));
        var scheduler = Substitute.For<IRuntimeArtifactProjectionScheduler>();
        var claims = new RecordingRuntimeTriggerClaimRepository();
        var package = CreatePackage("sales.sale.created", new SemanticVersion(1, 0, 1), "new", Id.New(),
            triggers: [EventTrigger("events.sales.sale.created")]);
        package.ReleaseStrategy = "Rollout";

        var result = await CreateService(repository, scheduler, triggerClaims: claims).DeployAsync(package, "test");

        Assert.False(result.Accepted);
        Assert.Contains("durable", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(claims.ClaimRequests);
        Assert.Equal(0, repository.UpsertCount);
    }

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private static readonly SemanticVersion Version = new(1, 0, 0);

    [Fact]
    public async Task DeployAsync_WhenExistingReadyArtifactHasSameChecksum_ReturnsReadyWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var existing = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created",
            Version,
            "checksum-a",
            RuntimeOrchestrationArtifactStatus.Ready,
            ingressGeneration: 4));
        var package = CreatePackage(
            existing.OrchestrationDefinitionKey,
            existing.Version,
            existing.ArtifactChecksum.Value,
            existing.SourceOrchestrationVersionId);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(RuntimeOrchestrationArtifactStatus.Ready.ToString(), result.Status);
        Assert.Equal(existing.Id.ToString(), result.RuntimeArtifactId);
        Assert.Empty(scheduler.Requests);
        Assert.Equal(0, repository.UpsertCount);
    }

    [Fact]
    public async Task DeployAsync_WhenSameReleaseIsPending_DoesNotScheduleProjectionAgain()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var existing = repository.Add(CreateRuntimeArtifact("sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Pending, ingressGeneration: 4));
        var package = CreatePackage(existing.OrchestrationDefinitionKey, existing.Version, existing.ArtifactChecksum.Value, existing.SourceOrchestrationVersionId);
        package.ReleaseId = "release-1";
        existing.LastReleaseId = package.ReleaseId;
        existing.LastControlPlaneArtifactId = package.ArtifactId;

        var result = await CreateService(repository, scheduler).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal("Pending", result.Status);
        Assert.Empty(scheduler.Requests);
        Assert.Equal(0, repository.UpsertCount);
    }

    [Fact]
    public async Task DeployAsync_WhenSameDeliveryWithoutReleaseIdIsPending_DoesNotInsertDuplicateHistory()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var existing = repository.Add(CreateRuntimeArtifact("sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Pending, ingressGeneration: 4));
        var package = CreatePackage(existing.OrchestrationDefinitionKey, existing.Version, existing.ArtifactChecksum.Value, existing.SourceOrchestrationVersionId);
        package.ReleaseId = null;
        existing.LastReleaseId = string.Empty;
        existing.LastControlPlaneArtifactId = package.ArtifactId;

        var result = await CreateService(repository, scheduler).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal("Pending", result.Status);
        Assert.Empty(scheduler.Requests);
        Assert.Equal(0, repository.UpsertCount);
    }

    [Theory]
    [InlineData("", "same")]
    [InlineData("other-release", "same")]
    [InlineData("release-1", "different")]
    public async Task DeployAsync_WhenPendingArtifactBelongsToDifferentDelivery_SchedulesProjection(
        string releaseId, string artifactIdentity)
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var existing = repository.Add(CreateRuntimeArtifact("sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Pending, ingressGeneration: 4));
        var package = CreatePackage(existing.OrchestrationDefinitionKey, existing.Version, existing.ArtifactChecksum.Value, existing.SourceOrchestrationVersionId);
        package.ReleaseId = releaseId;
        existing.LastReleaseId = "release-1";
        existing.LastControlPlaneArtifactId = artifactIdentity == "same" ? package.ArtifactId : Id.New().ToString();

        var result = await CreateService(repository, scheduler).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Single(scheduler.Requests);
        Assert.Equal(1, repository.UpsertCount);
    }

    [Fact]
    public async Task DeployAsync_DirectRejectsACompetingTriggerAcrossVersions()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-old", RuntimeOrchestrationArtifactStatus.Ready, 1,
            [EventTrigger("events.sales.sale.created")]));
        var package = CreatePackage(
            "sales.sale.created", new SemanticVersion(1, 0, 1), "checksum-new", Id.New(),
            triggers: [EventTrigger("events.sales.sale.created")]);
        package.ArtifactType = "orchestration-version.new";
        package.ReleaseStrategy = "Direct";

        var result = await CreateService(repository, scheduler).DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Contains("competing trigger", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
    }

    [Fact]
    public async Task DeployAsync_RolloutKeepsCurrentTriggerUntilProjectionHandoff()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var replaced = EventTrigger("events.sales.sale.created");
        var unaffected = EventTrigger("events.sales.other");
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-old", RuntimeOrchestrationArtifactStatus.Ready, 1,
            [replaced, unaffected]));
        var ingress = new RecordingRuntimeIngressConfigurationRepository();
        var replacedIngress = Ingress(current.Id, IngressKind.Trigger);
        replacedIngress.ConfigurationKey = $"trigger:{replaced.Id}".ToLowerInvariant();
        var unaffectedIngress = Ingress(current.Id, IngressKind.Trigger);
        unaffectedIngress.ConfigurationKey = $"trigger:{unaffected.Id}".ToLowerInvariant();
        await ingress.UpsertForArtifactAsync(current.Id,
        [
            replacedIngress,
            unaffectedIngress,
            Ingress(current.Id, IngressKind.Backchannel)
        ]);
        var package = CreatePackage(
            "sales.sale.created", new SemanticVersion(1, 0, 1), "checksum-new", Id.New(),
            triggers: [EventTrigger("events.sales.sale.created")]);
        package.ArtifactType = "orchestration-version.new";
        package.ReleaseStrategy = "Rollout";

        var claims = new RecordingRuntimeTriggerClaimRepository();
        var result = await CreateService(repository, scheduler, ingress: ingress, triggerClaims: claims).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        var request = Assert.Single(scheduler.Requests);
        Assert.True(replacedIngress.IsActive);
        Assert.Equal(current.Id.ToString(), Assert.Single(request.RolloutReplacements).ArtifactId);
        await RuntimeArtifactRolloutHandoff.ApplyAsync(request, ingress, claims);
        Assert.False(replacedIngress.IsActive);
        Assert.True(unaffectedIngress.IsActive);
        Assert.True(ingress.Configurations.Single(x => x.IngressKind == IngressKind.Backchannel).IsActive);
    }

    [Fact]
    public async Task DeployAsync_RejectsWhenTheDurableTriggerClaimWasAcquiredByAnotherRuntime()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var claims = new RecordingRuntimeTriggerClaimRepository
        {
            NextResult = RuntimeTriggerClaimResult.Conflict(Id.New())
        };
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            triggers: [EventTrigger("events.sales.sale.created")]);
        package.ArtifactType = "orchestration-version.new";
        package.ReleaseStrategy = "Direct";

        var result = await CreateService(repository, scheduler, triggerClaims: claims).DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Contains("already owns", result.Message, StringComparison.OrdinalIgnoreCase);
        var claim = Assert.Single(claims.ClaimRequests);
        Assert.Contains("MESSAGING|EVENTS.SALES.SALE.CREATED|1.0.0", claim.Identities);
        Assert.Empty(repository.Artifacts);
        Assert.Empty(scheduler.Requests);
    }

    [Fact]
    public async Task DeployAsync_RolloutMakesTheCurrentTriggerOwnerReplaceableInTheDurableClaim()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-old", RuntimeOrchestrationArtifactStatus.Ready, 1,
            [EventTrigger("events.sales.sale.created")]));
        var claims = new RecordingRuntimeTriggerClaimRepository();
        var package = CreatePackage(
            "sales.sale.created", new SemanticVersion(1, 0, 1), "checksum-new", Id.New(),
            triggers: [EventTrigger("events.sales.sale.created")]);
        package.ArtifactType = "orchestration-version.new";
        package.ReleaseStrategy = "Rollout";

        var result = await CreateService(repository, scheduler, triggerClaims: claims).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        var claim = Assert.Single(claims.ClaimRequests);
        Assert.Equal([current.Id], claim.ReplaceableArtifactIds);
    }

    [Fact]
    public async Task DeployAsync_RolloutCannotStealTheTriggerOfAnotherOrchestration()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        repository.Add(CreateRuntimeArtifact("other.orchestration", Version, "old", RuntimeOrchestrationArtifactStatus.Ready, 1,
            [EventTrigger("events.shared")]));
        var package = CreatePackage("sales.sale.created", new SemanticVersion(1, 0, 1), "new", Id.New(),
            triggers: [EventTrigger("events.shared")]);
        package.ReleaseStrategy = "Rollout";

        var result = await CreateService(repository, scheduler).DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Contains("different orchestration", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
    }

    [Fact]
    public async Task DeployAsync_DeprecationKeepsArtifactActiveAndSchedulesBackchannelProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 2));
        var package = CreatePackage(current.OrchestrationDefinitionKey, current.Version, current.ArtifactChecksum.Value, current.SourceOrchestrationVersionId);
        package.ArtifactType = "orchestration-version.deprecated";
        package.ReleaseStrategy = "Direct";

        var result = await CreateService(repository, scheduler).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.True(current.IsActive);
        Assert.Equal(RuntimeOrchestrationLifecycleStatus.Deprecated, current.LifecycleStatus);
        Assert.Equal(RuntimeOrchestrationArtifactStatus.Pending, current.Status);
        Assert.Single(scheduler.Requests);
    }

    [Fact]
    public async Task DeployAsync_DeprecationReleasesTheArtifactTriggerClaim()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 2));
        var claims = new RecordingRuntimeTriggerClaimRepository();
        var package = CreatePackage(current.OrchestrationDefinitionKey, current.Version, current.ArtifactChecksum.Value, current.SourceOrchestrationVersionId);
        package.ArtifactType = "orchestration-version.deprecated";
        package.ReleaseStrategy = "Direct";

        var result = await CreateService(repository, scheduler, triggerClaims: claims).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal([current.Id], Assert.Single(claims.ReleaseRequests));
    }

    [Fact]
    public async Task DeployAsync_ArchiveRejectsWhenAnInstanceIsStillRecoverable()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 2));
        current.LifecycleStatus = RuntimeOrchestrationLifecycleStatus.Deprecated;
        var instances = Substitute.For<IOrchestrationInstanceRepository>();
        instances.GetRecoverable(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new OrchestrationInstance
            {
                Id = Id.New(),
                RuntimeOrchestrationArtifactId = current.Id,
                OrchestrationDefinitionKey = current.OrchestrationDefinitionKey,
                CorrelationId = "correlation",
                SagaId = "saga",
                ExecutionKey = "execution"
            }]);
        var package = CreatePackage(current.OrchestrationDefinitionKey, current.Version, current.ArtifactChecksum.Value, current.SourceOrchestrationVersionId);
        package.ArtifactType = "orchestration-version.archived";
        package.ReleaseStrategy = "Direct";

        var result = await CreateService(repository, scheduler, instances: instances).DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Contains("active SAGA", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(current.IsActive);
        Assert.Equal(RuntimeOrchestrationLifecycleStatus.Deprecated, current.LifecycleStatus);
    }

    [Fact]
    public async Task DeployAsync_ArchiveRemovesAllIngressAfterTheLastSagaCompletes()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 2));
        current.LifecycleStatus = RuntimeOrchestrationLifecycleStatus.Deprecated;
        var ingress = new RecordingRuntimeIngressConfigurationRepository();
        await ingress.UpsertForArtifactAsync(current.Id,
        [
            Ingress(current.Id, IngressKind.Trigger),
            Ingress(current.Id, IngressKind.Backchannel)
        ]);
        var package = CreatePackage(current.OrchestrationDefinitionKey, current.Version, current.ArtifactChecksum.Value, current.SourceOrchestrationVersionId);
        package.ArtifactType = "orchestration-version.archived";
        package.ReleaseStrategy = "Direct";

        var result = await CreateService(repository, scheduler, ingress: ingress).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.False(current.IsActive);
        Assert.Equal(RuntimeOrchestrationLifecycleStatus.Archived, current.LifecycleStatus);
        Assert.Equal(RuntimeOrchestrationArtifactStatus.Retired, current.Status);
        Assert.All(ingress.Configurations, configuration => Assert.False(configuration.IsActive));
    }

    [Fact]
    public async Task DeployAsync_ArchiveReleasesTheArtifactTriggerClaim()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 2));
        current.LifecycleStatus = RuntimeOrchestrationLifecycleStatus.Deprecated;
        var claims = new RecordingRuntimeTriggerClaimRepository();
        var package = CreatePackage(current.OrchestrationDefinitionKey, current.Version, current.ArtifactChecksum.Value, current.SourceOrchestrationVersionId);
        package.ArtifactType = "orchestration-version.archived";
        package.ReleaseStrategy = "Direct";

        var result = await CreateService(repository, scheduler, triggerClaims: claims).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal([current.Id], Assert.Single(claims.ReleaseRequests));
    }

    [Fact]
    public async Task DeployAsync_CompactDeprecationPreservesTheInstalledExecutableSnapshot()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 2));
        var originalPayload = current.ArtifactPayload.ToJsonString();
        var package = CreateLifecyclePackage(
            current.OrchestrationDefinitionKey,
            current.Version,
            current.ArtifactChecksum.Value,
            current.SourceOrchestrationVersionId,
            "orchestration-version.deprecated",
            "deprecate");

        var result = await CreateService(repository, scheduler).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(RuntimeOrchestrationLifecycleStatus.Deprecated, current.LifecycleStatus);
        Assert.Equal(originalPayload, current.ArtifactPayload.ToJsonString());
        Assert.Single(scheduler.Requests);
    }

    [Fact]
    public async Task DeployAsync_CompactArchiveRemovesIngressWithoutReplacingTheExecutableSnapshot()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 2));
        current.LifecycleStatus = RuntimeOrchestrationLifecycleStatus.Deprecated;
        var originalPayload = current.ArtifactPayload.ToJsonString();
        var package = CreateLifecyclePackage(
            current.OrchestrationDefinitionKey,
            current.Version,
            current.ArtifactChecksum.Value,
            current.SourceOrchestrationVersionId,
            "orchestration-version.archived",
            "archive");

        var result = await CreateService(repository, scheduler).DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(RuntimeOrchestrationLifecycleStatus.Archived, current.LifecycleStatus);
        Assert.Equal(originalPayload, current.ArtifactPayload.ToJsonString());
    }

    [Fact]
    public async Task DeployAsync_CompactLifecycleRejectsAConflictingTargetChecksumWithoutChangingState()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 2));
        var package = CreateLifecyclePackage(
            current.OrchestrationDefinitionKey,
            current.Version,
            "checksum-other",
            current.SourceOrchestrationVersionId,
            "orchestration-version.deprecated",
            "deprecate");

        var result = await CreateService(repository, scheduler).DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Contains("does not match", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RuntimeOrchestrationLifecycleStatus.Active, current.LifecycleStatus);
        Assert.Empty(scheduler.Requests);
    }

    [Fact]
    public async Task DeployAsync_CompactLifecycleRejectsPayloadTamperingAndMismatchedActions()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var current = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created", Version, "checksum-a", RuntimeOrchestrationArtifactStatus.Ready, 2));
        var mismatchedAction = CreateLifecyclePackage(
            current.OrchestrationDefinitionKey,
            current.Version,
            current.ArtifactChecksum.Value,
            current.SourceOrchestrationVersionId,
            "orchestration-version.deprecated",
            "archive");

        var mismatchedResult = await CreateService(repository, scheduler).DeployAsync(mismatchedAction, "design-a");

        Assert.False(mismatchedResult.Accepted);
        Assert.Contains("does not match package type", mismatchedResult.Message, StringComparison.OrdinalIgnoreCase);

        var tampered = CreateLifecyclePackage(
            current.OrchestrationDefinitionKey,
            current.Version,
            current.ArtifactChecksum.Value,
            current.SourceOrchestrationVersionId,
            "orchestration-version.deprecated",
            "deprecate");
        tampered.PayloadJson = tampered.PayloadJson.Replace("checksum-a", "checksum-tampered", StringComparison.Ordinal);

        var tamperedResult = await CreateService(repository, scheduler).DeployAsync(tampered, "design-a");

        Assert.False(tamperedResult.Accepted);
        Assert.Contains("checksum", tamperedResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RuntimeOrchestrationLifecycleStatus.Active, current.LifecycleStatus);
        Assert.Empty(scheduler.Requests);
    }

    [Fact]
    public async Task InMemoryTriggerClaims_AllowOnlyOneConcurrentOwnerForEveryIdentity()
    {
        var claims = new InMemoryRuntimeTriggerClaimRepository(new InMemoryRuntimeStore());
        var identities = new[]
        {
            "Messaging|events.sales.sale.created|1.0.0",
            "Messaging|events.sales.sale.created.secondary|1.0.0"
        };
        var attempts = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => claims.ClaimAsync(identities, Id.New(), Array.Empty<Id>())));

        Assert.Single(attempts.Where(result => result.Succeeded));
        Assert.Equal(11, attempts.Count(result => !result.Succeeded));
    }

    [Fact]
    public async Task DeployAsync_RecordsChronologicalLifecycleHistoryWithReleaseReferences()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var history = new RecordingRuntimeArtifactDeploymentHistoryRepository();
        var versionId = Id.New();
        var context = new RuntimeArtifactApplicationContext();
        using var actorScope = context.Begin("runtime-operator");
        var service = CreateService(repository, scheduler, history: history, applicationContext: context);
        var deployed = CreatePackage("sales.sale.created", Version, "checksum-a", versionId);
        deployed.ArtifactType = "orchestration-version.new";
        deployed.ReleaseId = Id.New().ToString();
        deployed.ReleaseStrategy = "Direct";

        Assert.True((await service.DeployAsync(deployed, "design-a")).Accepted);
        var runtimeArtifact = Assert.Single(repository.Artifacts);
        runtimeArtifact.Status = RuntimeOrchestrationArtifactStatus.Ready;

        var deprecated = CreateLifecyclePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            versionId,
            "orchestration-version.deprecated",
            "deprecate");
        deprecated.ReleaseId = Id.New().ToString();
        Assert.True((await service.DeployAsync(deprecated, "design-a")).Accepted);
        runtimeArtifact.Status = RuntimeOrchestrationArtifactStatus.Ready;

        var archived = CreateLifecyclePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            versionId,
            "orchestration-version.archived",
            "archive");
        archived.ReleaseId = Id.New().ToString();
        Assert.True((await service.DeployAsync(archived, "design-a")).Accepted);

        Assert.Equal(
            ["orchestration-version.new", "orchestration-version.deprecated", "orchestration-version.archived"],
            history.Records.Select(x => x.ArtifactType));
        Assert.All(history.Records, record => Assert.NotEqual(string.Empty, record.ReleaseId));
        Assert.All(history.Records, record => Assert.Equal("runtime-operator", record.AppliedBy));
        Assert.All(history.Records, record => Assert.Equal("tests", record.PromotedBy));
        Assert.Equal(RuntimeOrchestrationLifecycleStatus.Archived, history.Records.Last().LifecycleStatus);
        Assert.Equal(runtimeArtifact.Id, history.Records.Last().RuntimeOrchestrationArtifactId);
    }

    [Fact]
    public async Task DeployAsync_WhenExistingFailedArtifactHasSameChecksum_UsesNewGeneration()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var existing = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created",
            Version,
            "checksum-a",
            RuntimeOrchestrationArtifactStatus.Failed,
            ingressGeneration: 6));
        existing.ProjectionError = "Previous projection failed.";
        var package = CreatePackage(
            existing.OrchestrationDefinitionKey,
            existing.Version,
            existing.ArtifactChecksum.Value,
            existing.SourceOrchestrationVersionId);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(RuntimeOrchestrationArtifactStatus.Pending.ToString(), result.Status);
        Assert.Single(scheduler.Requests);
        Assert.Equal(existing.Id.ToString(), scheduler.Requests[0].ArtifactId);
        Assert.Equal(7, scheduler.Requests[0].IngressGeneration);
        Assert.Equal(1, repository.UpsertCount);
    }

    [Fact]
    public async Task DeployAsync_WhenExistingVersionHasDifferentChecksum_RejectsWithoutChangingRuntimeState()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var existing = repository.Add(CreateRuntimeArtifact(
            "sales.sale.created",
            Version,
            "checksum-a",
            RuntimeOrchestrationArtifactStatus.Ready,
            ingressGeneration: 2));
        var package = CreatePackage(
            existing.OrchestrationDefinitionKey,
            existing.Version,
            "checksum-b",
            existing.SourceOrchestrationVersionId);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("different checksum", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Equal(0, repository.UpsertCount);
        Assert.Equal("checksum-a", repository.Artifacts.Single().ArtifactChecksum.Value);
    }

    [Fact]
    public async Task DeployAsync_WhenPackageChecksumDoesNotMatchPayloadChecksum_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var versionId = Id.New();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "package-checksum",
            versionId,
            payloadChecksum: "payload-checksum");
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("checksum", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenPackageUsesPayloadHashAndSnapshotChecksumDiffers_AcceptsAndStoresPayloadHash()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var versionId = Id.New();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "draft:snapshot-checksum",
            versionId,
            payloadChecksum: "draft:snapshot-checksum");
        package.Checksum = CalculateChecksum(package.PayloadJson);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Single(repository.Artifacts);
        Assert.Equal(package.Checksum, repository.Artifacts.Single().ArtifactChecksum.Value);
        Assert.Single(scheduler.Requests);
    }

    [Fact]
    public async Task DeployAsync_WhenPayloadHashPackageIsTampered_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage("sales.sale.created", Version, "draft:snapshot-checksum", Id.New(), payloadChecksum: "draft:snapshot-checksum");
        package.Checksum = CalculateChecksum(package.PayloadJson);
        package.PayloadJson += " ";
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Contains("checksum", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(repository.Artifacts);
        Assert.Empty(scheduler.Requests);
    }

    [Fact]
    public async Task DeployAsync_WhenPackagePayloadHasDifferentOrchestrationKey_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var versionId = Id.New();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            versionId,
            payloadKey: "payments.payment.captured");
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("key", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenPackagePayloadHasDifferentVersion_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var versionId = Id.New();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            versionId);
        package.PayloadJson = package.PayloadJson.Replace("\"version\":\"1.0.0\"", "\"version\":\"1.0.1\"", StringComparison.Ordinal);
        var service = CreateService(repository, scheduler, new AlwaysCompatibleRuntimeArtifactCompatibilityValidator());

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("version", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenPackagePayloadHasDifferentVersionId_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var versionId = Id.New();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            versionId);
        package.PayloadJson = package.PayloadJson.Replace(
            versionId.ToString(),
            Id.New().ToString(),
            StringComparison.Ordinal);
        var service = CreateService(repository, scheduler, new AlwaysCompatibleRuntimeArtifactCompatibilityValidator());

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("version id", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task DeployAsync_WhenRequiredPackageFieldIsMissing_RejectsWithoutSchedulingProjection(string missingValue)
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New());
        package.ArtifactId = missingValue;
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("required", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenPackageVersionIsInvalid_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New());
        package.Version = "1.x.0";
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("semantic version", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Theory]
    [InlineData("[]", "object")]
    [InlineData("null", "empty")]
    public async Task DeployAsync_WhenPayloadIsNotAnObject_RejectsWithoutSchedulingProjection(
        string payloadJson,
        string expectedMessage)
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New());
        package.PayloadJson = payloadJson;
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains(expectedMessage, result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenPayloadRequiredFieldIsMissing_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New());
        var payload = JsonNode.Parse(package.PayloadJson)!.AsObject();
        payload.Remove("checksum");
        payload.Remove("Checksum");
        package.PayloadJson = payload.ToJsonString(SerializerOptions);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("checksum", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenPayloadUsesEnvelopeValues_AcceptsPackage()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var versionId = Id.New();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            versionId,
            stages: [Stage("stage-one", 1, MessagingTask("task.dispatch", 1, TaskDispatchType.FireAndWaitCallback))],
            triggers: [EventTrigger("events.sales.sale.created")]);
        var payload = JsonNode.Parse(package.PayloadJson)!.AsObject();
        payload["key"] = JsonNode.Parse("""{"value":"sales.sale.created"}""");
        payload["version"] = JsonNode.Parse("""{"value":"1.0.0"}""");
        payload["orchestrationVersionId"] = JsonNode.Parse($$"""{"value":"{{versionId}}"}""");
        payload["checksum"] = JsonNode.Parse("""{"value":"checksum-a"}""");
        package.PayloadJson = payload.ToJsonString(SerializerOptions);
        var service = CreateService(repository, scheduler, new AlwaysCompatibleRuntimeArtifactCompatibilityValidator());

        var result = await service.DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(RuntimeOrchestrationArtifactStatus.Pending.ToString(), result.Status);
        Assert.Single(scheduler.Requests);
        Assert.Single(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenPackagePayloadIsInvalidJson_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New());
        package.PayloadJson = "{";
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("invalid", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenArtifactContainsUnsupportedTaskKind_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, HttpTask("task.http", 1))]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("TaskRuntimeAdapterNotConfigured", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenMessagingTaskUsesSynchronousDispatch_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, MessagingTask("task.sync", 1, TaskDispatchType.FireAndWait))]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("MessagingDispatchTypeNotSupported", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenMessagingTaskUsesUnsupportedRetryStrategy_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var retryPolicy = new RetryPolicyArtifact(
            1,
            RetryStrategyType.Exponential,
            new FixedRetryStrategyArtifact(Duration.FromSeconds(1)),
            [],
            true);
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, MessagingTask("task.retry", 1, TaskDispatchType.FireAndWaitCallback, retryPolicy))]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("RetryStrategyNotSupported", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenMessagingTaskUsesInvalidTimeout_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var timeoutPolicy = new TimeoutPolicyArtifact(
            Duration.FromSeconds(0),
            TimeoutBehavior.Fail,
            new FailTimeoutBehaviorPolicyArtifact("TIMEOUT"));
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, MessagingTask("task.timeout", 1, TaskDispatchType.FireAndWaitCallback, timeoutPolicy: timeoutPolicy))]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("TimeoutDurationInvalid", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenMessagingTaskTimeoutBehaviorDoesNotMatchPayload_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var timeoutPolicy = new TimeoutPolicyArtifact(
            Duration.FromSeconds(30),
            TimeoutBehavior.Fail,
            new WaitTimeoutBehaviorPolicyArtifact(OrchestrationActionOnTimeout.Block, Duration.FromSeconds(10)));
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, MessagingTask("task.timeout", 1, TaskDispatchType.FireAndWaitCallback, timeoutPolicy: timeoutPolicy))]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("TimeoutBehaviorMismatch", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenMessagingTriggerTopicIsMissing_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, MessagingTask("task.dispatch", 1, TaskDispatchType.FireAndWaitCallback))],
            triggers: [EventTrigger(string.Empty)]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("TriggerTopicMissing", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenMessagingRequestValidationHasNoDsl_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var configuration = new MessagingTaskConfigurationArtifact(
            "inventories.reserve",
            Version,
            SchemaBinding(validationEnabled: true))
        {
            RequestSchemaBinding = SchemaBinding(validationEnabled: true),
            RequestValidation = new ValidationArtifact(
                EngineType.DSL,
                new DslValidationConfigurationArtifact())
            {
                IsEnabled = true
            }
        };
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, MessagingTask("task.dispatch", 1, TaskDispatchType.FireAndWaitCallback, configuration: configuration))],
            triggers: [EventTrigger("events.sales.sale.created")]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("ValidationDslMissing", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenEnabledStageConditionHasNoExpression_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [StageWithCondition("stage-one", 1, EnabledCondition(string.Empty), MessagingTask("task.dispatch", 1, TaskDispatchType.FireAndWaitCallback))],
            triggers: [EventTrigger("events.sales.sale.created")]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("ConditionExpressionMissing", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenEnabledTaskTransformationHasNoDsl_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, MessagingTask("task.dispatch", 1, TaskDispatchType.FireAndWaitCallback, transformation: EnabledTransformation(string.Empty)))],
            triggers: [EventTrigger("events.sales.sale.created")]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("TransformationDslMissing", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    [Fact]
    public async Task DeployAsync_WhenMessagingTaskHasNoOptionalPolicies_AcceptsAndSchedulesProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, MessagingTask("task.dispatch", 1, TaskDispatchType.FireAndWaitCallback))],
            triggers: [EventTrigger("events.sales.sale.created")]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(RuntimeOrchestrationArtifactStatus.Pending.ToString(), result.Status);
        Assert.Single(repository.Artifacts);
        Assert.Single(scheduler.Requests);
    }

    [Fact]
    public async Task DeployAsync_WhenMessagingCompensationWaitsForCallback_RejectsWithoutSchedulingProjection()
    {
        var repository = new TestRuntimeArtifactDeploymentRepository();
        var scheduler = new RecordingRuntimeArtifactProjectionScheduler();
        var package = CreatePackage(
            "sales.sale.created",
            Version,
            "checksum-a",
            Id.New(),
            stages: [Stage("stage-one", 1, MessagingTask("task.compensated", 1, TaskDispatchType.FireAndWaitCallback, compensation: Compensation("task.compensated.undo", TaskDispatchType.FireAndWaitCallback)))]);
        var service = CreateService(repository, scheduler);

        var result = await service.DeployAsync(package, "design-a");

        Assert.False(result.Accepted);
        Assert.Equal("Rejected", result.Status);
        Assert.Contains("CompensationDispatchTypeNotSupported", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scheduler.Requests);
        Assert.Empty(repository.Artifacts);
    }

    private static RuntimeArtifactDeploymentService CreateService(
        IRuntimeArtifactRepository repository,
        IRuntimeArtifactProjectionScheduler scheduler,
        IRuntimeArtifactCompatibilityValidator? compatibilityValidator = null,
        RecordingRuntimeIngressConfigurationRepository? ingress = null,
        IOrchestrationInstanceRepository? instances = null,
        RecordingRuntimeArtifactDeploymentHistoryRepository? history = null,
        IRuntimeTriggerClaimRepository? triggerClaims = null,
        RuntimeArtifactApplicationContext? applicationContext = null)
    {
        if (instances is null)
        {
            instances = Substitute.For<IOrchestrationInstanceRepository>();
            instances.GetRecoverable(Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<OrchestrationInstance>());
        }
        return new RuntimeArtifactDeploymentService(
            repository,
            new NoopRuntimeStorageUnitOfWork(),
            scheduler,
            compatibilityValidator ?? new MessagingRuntimeArtifactCompatibilityValidator(),
            ingress ?? new RecordingRuntimeIngressConfigurationRepository(),
            new DefaultRuntimeArtifactSerializer(),
            instances,
            history ?? new RecordingRuntimeArtifactDeploymentHistoryRepository(),
            triggerClaims ?? new RecordingRuntimeTriggerClaimRepository(), applicationContext: applicationContext);
    }

    private static RuntimeOrchestrationArtifact CreateRuntimeArtifact(
        string key,
        SemanticVersion version,
        string checksum,
        RuntimeOrchestrationArtifactStatus status,
        long ingressGeneration,
        IReadOnlyList<TriggerBindingArtifact>? triggers = null)
    {
        var versionId = Id.New();
        return new RuntimeOrchestrationArtifact
        {
            Id = Id.New(),
            OrchestrationDefinitionKey = key,
            ArtifactType = "orchestration-version-snapshot",
            SourceOrchestrationVersionId = versionId,
            Version = version,
            ArtifactChecksum = new Checksum(checksum),
            ArtifactPayload = JsonSerializer.SerializeToNode(CreateArtifact(key, version, checksum, versionId, triggers: triggers), SerializerOptions)!,
            Status = status,
            IngressGeneration = ingressGeneration,
            IsActive = true,
            LoadedToCache = false,
            DeployedOnUtc = DateTime.UtcNow
        };
    }

    private static RuntimeArtifactDeliveryPackage CreatePackage(
        string key,
        SemanticVersion version,
        string checksum,
        Id versionId,
        string payloadChecksum = "",
        string payloadKey = "",
        IReadOnlyList<StageArtifact>? stages = null,
        IReadOnlyList<TriggerBindingArtifact>? triggers = null)
        => new()
        {
            ReleaseTargetId = Id.New().ToString(),
            ArtifactId = Id.New().ToString(),
            ArtifactType = "orchestration-version-snapshot",
            SchemaVersion = "1.0",
            OrchestrationDefinitionId = Id.New().ToString(),
            OrchestrationVersionId = versionId.ToString(),
            OrchestrationDefinitionKey = key,
            Version = version.ToString(),
            Checksum = checksum,
            PayloadJson = JsonSerializer.Serialize(
                CreateArtifact(
                    string.IsNullOrWhiteSpace(payloadKey) ? key : payloadKey,
                    version,
                    string.IsNullOrWhiteSpace(payloadChecksum) ? checksum : payloadChecksum,
                    versionId,
                    stages ?? [],
                    triggers ?? []),
                SerializerOptions),
            CorrelationId = Id.New().ToString(),
            PromotedBy = "tests",
            PromotedOnUtc = DateTime.UtcNow
        };

    private static OrchestrationArtifact CreateArtifact(
        string key,
        SemanticVersion version,
        string checksum,
        Id versionId,
        IReadOnlyList<StageArtifact>? stages = null,
        IReadOnlyList<TriggerBindingArtifact>? triggers = null)
        => new(
            Id.New(),
            versionId,
            key,
            key,
            "sales",
            version,
            new Checksum(checksum),
            triggers ?? [],
            [],
            stages ?? []);

    private static StageArtifact Stage(string key, int order, params TaskArtifact[] tasks)
        => new(Id.New(), key, key, order, true, DisabledCondition(), tasks, [], []);

    private static StageArtifact StageWithCondition(
        string key,
        int order,
        ExecutionConditionArtifact condition,
        params TaskArtifact[] tasks)
        => new(Id.New(), key, key, order, true, condition, tasks, [], []);

    private static TaskArtifact MessagingTask(
        string key,
        int order,
        TaskDispatchType dispatchType,
        RetryPolicyArtifact? retryPolicy = null,
        TimeoutPolicyArtifact? timeoutPolicy = null,
        CompensationArtifact? compensation = null,
        MessagingTaskConfigurationArtifact? configuration = null,
        TransformationArtifact? transformation = null)
        => new(
            Id.New(),
            key,
            key,
            order,
            string.Empty,
            TaskKind.Messaging,
            TaskExecutionMode.Sequential,
            null,
            DisabledCondition(),
            transformation ?? DisabledTransformation(),
            configuration ?? new MessagingTaskConfigurationArtifact(key, Version, null!),
            retryPolicy,
            timeoutPolicy,
            OnErrorPolicy.Stop,
            compensation,
            dispatchType,
            true);

    private static CompensationArtifact Compensation(string topic, TaskDispatchType dispatchType)
        => new(
            TaskKind.Messaging,
            DisabledTransformation(),
            DisabledCondition(),
            new MessagingTaskConfigurationArtifact(topic, Version, null!),
            null,
            null,
            dispatchType);

    private static TriggerBindingArtifact EventTrigger(string topic)
        => new(
            Id.New(),
            TriggerType.Event,
            new EventTriggerChannelArtifact(SchemaBinding(validationEnabled: false), topic, Version),
            true);

    private static RuntimeIngressConfiguration Ingress(Id artifactId, IngressKind kind)
        => new()
        {
            Id = Id.New(),
            RuntimeOrchestrationArtifactId = artifactId,
            ConfigurationKey = $"{kind}:{Guid.NewGuid():N}",
            IngressKind = kind,
            IngressTransport = IngressTransport.Messaging,
            SettingsPayload = "{}",
            IsActive = true,
            CreatedOnUtc = DateTime.UtcNow,
            UpdatedOnUtc = DateTime.UtcNow
        };

    private static RuntimeArtifactDeliveryPackage CreateLifecyclePackage(
        string key,
        SemanticVersion version,
        string targetArtifactChecksum,
        Id versionId,
        string artifactType,
        string operation)
    {
        var payload = new OrchestrationVersionLifecycleArtifact
        {
            Operation = operation,
            OrchestrationDefinitionId = Id.New().ToString(),
            OrchestrationDefinitionKey = key,
            OrchestrationVersionId = versionId.ToString(),
            Version = version.ToString(),
            TargetArtifactChecksum = targetArtifactChecksum,
        };
        var payloadJson = JsonSerializer.Serialize(payload, SerializerOptions);
        var checksum = SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson));
        return new RuntimeArtifactDeliveryPackage
        {
            ReleaseTargetId = Id.New().ToString(),
            ArtifactId = Id.New().ToString(),
            ArtifactType = artifactType,
            ReleaseStrategy = "Direct",
            SchemaVersion = "1.0",
            OrchestrationDefinitionId = payload.OrchestrationDefinitionId,
            OrchestrationVersionId = versionId.ToString(),
            OrchestrationDefinitionKey = key,
            Version = version.ToString(),
            Checksum = $"sha256:{Convert.ToHexString(checksum).ToLowerInvariant()}",
            PayloadJson = payloadJson,
            CorrelationId = Id.New().ToString(),
            PromotedBy = "tests",
            PromotedOnUtc = DateTime.UtcNow,
        };
    }

    private static string CalculateChecksum(string payload)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return $"sha256:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static SchemaBindingArtifact SchemaBinding(bool validationEnabled)
        => new(
            Id.New(),
            ElementType.Task,
            Id.New(),
            Id.New(),
            "sales.sale.created",
            Version,
            Id.New(),
            false)
        {
            IsValidationEnabled = validationEnabled,
            ContractKind = SchemaContractKind.CommandRequest
        };

    private static TaskArtifact HttpTask(string key, int order)
        => new(
            Id.New(),
            key,
            key,
            order,
            string.Empty,
            TaskKind.Http,
            TaskExecutionMode.Sequential,
            null,
            DisabledCondition(),
            DisabledTransformation(),
            new HttpTaskConfigurationArtifact(
                null!,
                "Services:Demo",
                "/demo",
                "POST",
                JsonNode.Parse("{}"),
                JsonNode.Parse("{}"),
                [200],
                true),
            null,
            null,
            OnErrorPolicy.Stop,
            null,
            TaskDispatchType.FireAndWait,
            true);

    private static ExecutionConditionArtifact DisabledCondition()
        => new(EngineType.DSL, new DslConditionConfigurationArtifact(new Expression(string.Empty)))
        {
            IsEnabled = false
        };

    private static ExecutionConditionArtifact EnabledCondition(string expression)
        => new(EngineType.DSL, new DslConditionConfigurationArtifact(new Expression(expression)))
        {
            IsEnabled = true
        };

    private static TransformationArtifact DisabledTransformation()
        => new(EngineType.DSL, new DslTransformationConfigurationArtifact())
        {
            IsEnabled = false
        };

    private static TransformationArtifact EnabledTransformation(string dsl)
        => new(EngineType.DSL, new DslTransformationConfigurationArtifact
        {
            Dsl = dsl
        })
        {
            IsEnabled = true
        };

    private sealed class AlwaysCompatibleRuntimeArtifactCompatibilityValidator : IRuntimeArtifactCompatibilityValidator
    {
        public Task<RuntimeArtifactCompatibilityValidationResult> ValidateAsync(
            JsonNode artifactPayload,
            CancellationToken cancellationToken = default)
            => Task.FromResult(RuntimeArtifactCompatibilityValidationResult.Success());
    }
}
