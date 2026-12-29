using System.Text.Json;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Contracts.Events;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Core;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Storage;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.Distribution;

public sealed class ArtifactPublicationApplicationServiceTests
{
    [Theory]
    [InlineData("deploy")]
    [InlineData("disable")]
    [InlineData("retire")]
    public async Task DirectLifecyclePublicationRecordsTheArtifactAndActor(string action)
    {
        var repository = new RecordingArtifactRepository();
        var store = Substitute.For<IOperationAuditStore>();
        var service = CreateService(repository, new ControlPlaneOperationAuditWriter(store));

        string versionId;
        if (action == "deploy")
        {
            var integrationEvent = DeploymentEvent();
            versionId = integrationEvent.OrchestrationVersionId;
            await service.PublishDeployment(integrationEvent);
        }
        else if (action == "disable")
        {
            var integrationEvent = DeprecationEvent();
            versionId = integrationEvent.OrchestrationVersionId;
            await service.PublishDeprecation(integrationEvent);
        }
        else
        {
            var integrationEvent = ArchiveEvent();
            versionId = integrationEvent.OrchestrationVersionId;
            await service.PublishArchive(integrationEvent);
        }

        var artifact = Assert.Single(repository.CreatedArtifacts);
        var call = Assert.Single(store.ReceivedCalls());
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("tester", auditEvent.Actor);
        Assert.Equal(action, auditEvent.Action);
        Assert.Equal(versionId, auditEvent.VersionId);
        Assert.Equal(artifact.Id.ToString(), auditEvent.ArtifactId);
        Assert.Null(auditEvent.BeforeReference);
    }

    [Fact]
    public async Task DirectLifecyclePublicationRejectsPlaceholderBeforeCreatingArtifact()
    {
        var repository = new RecordingArtifactRepository();
        var store = Substitute.For<IOperationAuditStore>();
        var service = CreateService(repository, new ControlPlaneOperationAuditWriter(store));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PublishDeployment(
            DeploymentEvent() with { Actor = "web-ui" }));

        Assert.Empty(repository.CreatedArtifacts);
        Assert.Empty(store.ReceivedCalls());
    }

    [Fact]
    public async Task EventActorIsAuthoritativeWhileCustomBuilderMetadataIsPreserved()
    {
        var repository = new RecordingArtifactRepository();
        var integrationEvent = DeploymentEvent();
        var candidate = ArtifactFor(integrationEvent, integrationEvent.Checksum);
        candidate.Metadata = """{"actor":"incorrect","custom":{"tracking":42}}""";
        var builder = Substitute.For<IArtifactBuilder<OrchestrationVersionDeployedEvent>>();
        builder.Build(integrationEvent).Returns(candidate);
        var factory = new ArtifactFactory();
        var service = new ArtifactPublicationApplicationService(builder,
            new DeprecatedArtifactBuilder(factory), new ArchivedArtifactBuilder(factory), [], repository);

        await service.PublishDeployment(integrationEvent);

        using var metadata = JsonDocument.Parse(Assert.Single(repository.CreatedArtifacts).Metadata);
        Assert.Equal("tester", metadata.RootElement.GetProperty("actor").GetString());
        Assert.Equal(42, metadata.RootElement.GetProperty("custom").GetProperty("tracking").GetInt32());
        Assert.Equal(integrationEvent.ArtifactPayloadJson, candidate.Payload);
        Assert.Equal(integrationEvent.Checksum, candidate.Checksum);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("not-json")]
    public async Task InvalidBuilderMetadataCannotBePersistedWithoutAuditProvenance(string metadata)
    {
        var repository = new RecordingArtifactRepository();
        var integrationEvent = DeploymentEvent();
        var candidate = ArtifactFor(integrationEvent, integrationEvent.Checksum);
        candidate.Metadata = metadata;
        var builder = Substitute.For<IArtifactBuilder<OrchestrationVersionDeployedEvent>>();
        builder.Build(integrationEvent).Returns(candidate);
        var factory = new ArtifactFactory();
        var service = new ArtifactPublicationApplicationService(builder,
            new DeprecatedArtifactBuilder(factory), new ArchivedArtifactBuilder(factory), [], repository);

        await Assert.ThrowsAnyAsync<Exception>(() => service.PublishDeployment(integrationEvent));

        Assert.Empty(repository.CreatedArtifacts);
    }

    [Fact]
    public async Task PublishDeploymentCreatesValidatedArtifactWithLifecycleMetadata()
    {
        var repository = new RecordingArtifactRepository();
        var service = CreateService(repository);
        var occurredAtUtc = DateTime.UtcNow.AddMinutes(-7);
        var integrationEvent = DeploymentEvent(occurredAtUtc: occurredAtUtc);

        await service.PublishDeployment(integrationEvent);

        var artifact = Assert.Single(repository.CreatedArtifacts);
        Assert.Equal(integrationEvent.OrchestrationVersionId, artifact.OrchestrationVersionId);
        Assert.Equal(integrationEvent.OrchestrationDefinitionId, artifact.OrchestrationDefinitionId);
        Assert.Equal(integrationEvent.OrchestrationDisplayName, artifact.OrchestrationDisplayName);
        Assert.Equal(integrationEvent.VersionLabel, artifact.VersionLabel);
        Assert.Equal(integrationEvent.VersionNumber, artifact.VersionNumber);
        Assert.Equal("orchestration-version.new", artifact.ArtifactType);
        Assert.Equal("1.0", artifact.SchemaVersion);
        Assert.Equal(integrationEvent.ArtifactPayloadJson, artifact.Payload);
        Assert.Equal(integrationEvent.Checksum, artifact.Checksum);
        Assert.False(artifact.IsPublished);
        Assert.Null(artifact.PublishedAtUtc);
        Assert.Equal(nameof(OrchestrationVersionDeployedEvent), artifact.SourceEvent);
        Assert.Equal(integrationEvent.VersionNumber, artifact.SourceVersion);

        using var metadata = JsonDocument.Parse(artifact.Metadata);
        Assert.Equal(nameof(OrchestrationVersionDeployedEvent), metadata.RootElement.GetProperty("sourceEvent").GetString());
        Assert.Equal(occurredAtUtc, metadata.RootElement.GetProperty("occurredAtUtc").GetDateTime());
        Assert.Equal(integrationEvent.Actor, metadata.RootElement.GetProperty("actor").GetString());
    }

    [Fact]
    public async Task PublishDeploymentIsIdempotentWhenLatestArtifactHasSameChecksum()
    {
        var repository = new RecordingArtifactRepository();
        var service = CreateService(repository);
        var integrationEvent = DeploymentEvent(checksum: "same-checksum");
        var existing = ArtifactFor(integrationEvent, checksum: "same-checksum");
        existing.Metadata = """{"actor":"original-operator","custom":"preserved"}""";
        repository.LatestArtifacts[(integrationEvent.OrchestrationVersionId, "orchestration-version.new")] = existing;

        await service.PublishDeployment(integrationEvent);

        Assert.Empty(repository.CreatedArtifacts);
        Assert.Equal("""{"actor":"original-operator","custom":"preserved"}""", existing.Metadata);
    }

    [Fact]
    public async Task PublishDeploymentCreatesNewArtifactWhenLatestChecksumDiffers()
    {
        var repository = new RecordingArtifactRepository();
        var service = CreateService(repository);
        var integrationEvent = DeploymentEvent(checksum: "new-checksum");
        repository.LatestArtifacts[(integrationEvent.OrchestrationVersionId, "orchestration-version.new")] = ArtifactFor(
            integrationEvent,
            checksum: "old-checksum");

        await service.PublishDeployment(integrationEvent);

        var artifact = Assert.Single(repository.CreatedArtifacts);
        Assert.Equal("new-checksum", artifact.Checksum);
    }

    [Theory]
    [InlineData("deprecated")]
    [InlineData("archived")]
    public async Task PublishLifecycleChangesCreatesArtifactFromMatchingEvent(string lifecycle)
    {
        var repository = new RecordingArtifactRepository();
        var service = CreateService(repository);

        if (lifecycle == "deprecated")
        {
            await service.PublishDeprecation(DeprecationEvent());
        }
        else
        {
            await service.PublishArchive(ArchiveEvent());
        }

        var artifact = Assert.Single(repository.CreatedArtifacts);
        Assert.Equal(
            lifecycle == "deprecated"
                ? nameof(OrchestrationVersionDeprecatedEvent)
                : nameof(OrchestrationVersionArchivedEvent),
            artifact.SourceEvent);
        Assert.Equal(
            lifecycle == "deprecated"
                ? "orchestration-version.deprecated"
                : "orchestration-version.archived",
            artifact.ArtifactType);
        using var payload = JsonDocument.Parse(artifact.Payload);
        Assert.Equal("orchestration-version-lifecycle", payload.RootElement.GetProperty("artifactKind").GetString());
        Assert.Equal(lifecycle == "deprecated" ? "deprecate" : "archive", payload.RootElement.GetProperty("operation").GetString());
        Assert.False(payload.RootElement.TryGetProperty("stageDefinitions", out _));
        using var metadata = JsonDocument.Parse(artifact.Metadata);
        Assert.Equal("tester", metadata.RootElement.GetProperty("actor").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    public async Task PublishDeploymentRejectsInvalidJsonPayloads(string payload)
    {
        var repository = new RecordingArtifactRepository();
        var service = CreateService(repository);
        var integrationEvent = DeploymentEvent(payload: payload);

        await Assert.ThrowsAnyAsync<Exception>(() => service.PublishDeployment(integrationEvent));

        Assert.Empty(repository.CreatedArtifacts);
    }

    [Fact]
    public void BuildersRejectNullEvents()
    {
        var factory = new ArtifactFactory();

        Assert.Throws<ArgumentNullException>(() => new DeployedArtifactBuilder(factory).Build(null!));
        Assert.Throws<ArgumentNullException>(() => new DeprecatedArtifactBuilder(factory).Build(null!));
        Assert.Throws<ArgumentNullException>(() => new ArchivedArtifactBuilder(factory).Build(null!));
    }

    private static ArtifactPublicationApplicationService CreateService(IArtifactRepository repository,
        ControlPlaneOperationAuditWriter? auditWriter = null)
    {
        var factory = new ArtifactFactory();
        return new ArtifactPublicationApplicationService(
            new DeployedArtifactBuilder(factory),
            new DeprecatedArtifactBuilder(factory),
            new ArchivedArtifactBuilder(factory),
            [new JsonArtifactValidationPolicy()],
            repository,
            auditWriter);
    }

    private static OrchestrationVersionDeployedEvent DeploymentEvent(
        string? versionId = null,
        string payload = """{"Key":"sales.sale.created"}""",
        string checksum = "checksum",
        DateTime? occurredAtUtc = null)
        => new(
            versionId ?? Id.New().ToString(),
            "sales.sale.created",
            "Sale Created",
            "1.0.0",
            "1.0.0",
            payload,
            checksum,
            "tester",
            "correlation-1",
            occurredAtUtc ?? DateTime.UtcNow);

    private static OrchestrationVersionDeprecatedEvent DeprecationEvent()
        => new(
            Id.New().ToString(),
            "sales.sale.created",
            "Sale Created",
            "1.0.0",
            "1.0.0",
            LifecyclePayload("deprecate"),
            "action-checksum",
            "tester",
            "correlation-1",
            DateTime.UtcNow);

    private static OrchestrationVersionArchivedEvent ArchiveEvent()
        => new(
            Id.New().ToString(),
            "sales.sale.created",
            "Sale Created",
            "1.0.0",
            "1.0.0",
            LifecyclePayload("archive"),
            "action-checksum",
            "tester",
            "correlation-1",
            DateTime.UtcNow);

    private static string LifecyclePayload(string operation)
        => $$"""{"artifactKind":"orchestration-version-lifecycle","operation":"{{operation}}","orchestrationDefinitionKey":"sales.sale.created"}""";

    private static Artifact ArtifactFor(OrchestrationVersionDeployedEvent integrationEvent, string checksum)
        => new()
        {
            Id = Id.New(),
            OrchestrationVersionId = integrationEvent.OrchestrationVersionId,
            OrchestrationDefinitionId = integrationEvent.OrchestrationDefinitionId,
            OrchestrationDisplayName = integrationEvent.OrchestrationDisplayName,
            VersionLabel = integrationEvent.VersionLabel,
            VersionNumber = integrationEvent.VersionNumber,
            ArtifactType = "orchestration-version.new",
            SchemaVersion = "1.0",
            Payload = integrationEvent.ArtifactPayloadJson,
            Metadata = "{}",
            SourceEvent = nameof(OrchestrationVersionDeployedEvent),
            SourceVersion = integrationEvent.VersionNumber,
            Checksum = checksum,
            IsPublished = false,
            CreatedAtUtc = DateTime.UtcNow
        };

    private sealed class RecordingArtifactRepository : IArtifactRepository
    {
        public Dictionary<(string OrchestrationVersionId, string ArtifactType), Artifact> LatestArtifacts { get; } = new();

        public List<Artifact> CreatedArtifacts { get; } = new();

        public Task Create(Artifact artifact, CancellationToken cancellationToken = default)
        {
            CreatedArtifacts.Add(artifact);
            LatestArtifacts[(artifact.OrchestrationVersionId, artifact.ArtifactType)] = artifact;
            return Task.CompletedTask;
        }

        public Task SetPublished(Id artifactId, bool isPublished, CancellationToken cancellationToken = default)
        {
            var artifact = CreatedArtifacts.SingleOrDefault(x => x.Id == artifactId);
            if (artifact is not null)
            {
                artifact.IsPublished = isPublished;
            }

            return Task.CompletedTask;
        }

        public Task<Artifact> GetById(Id artifactId, CancellationToken cancellationToken = default)
            => Task.FromResult(CreatedArtifacts.Single(x => x.Id == artifactId));

        public Task<Artifact> GetLatestForOrchestrationVersion(
            Id orchestrationVersionId,
            string artifactType,
            CancellationToken cancellationToken = default)
            => Task.FromResult(LatestArtifacts.GetValueOrDefault((orchestrationVersionId.ToString(), artifactType))!);

        public Task<PagedResult<Artifact>> GetAll(PagedSettings pagedSettings, CancellationToken cancellationToken = default)
            => Task.FromResult(new PagedResult<Artifact>(
                pagedSettings.PageNumber,
                1,
                CreatedArtifacts.Count,
                pagedSettings.PageSize,
                CreatedArtifacts));
    }
}
