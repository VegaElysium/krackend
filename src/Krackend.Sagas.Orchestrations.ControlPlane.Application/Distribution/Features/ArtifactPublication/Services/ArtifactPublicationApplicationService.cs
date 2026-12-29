using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Contracts.Events;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Core;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
using System.Text.Json.Nodes;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution;

/// <summary>
/// Creates distribution artifacts from design lifecycle operations.
/// </summary>
public sealed class ArtifactPublicationApplicationService : IArtifactPublicationApplicationService
{
    private readonly IArtifactBuilder<OrchestrationVersionDeployedEvent> _deploymentBuilder;
    private readonly IArtifactBuilder<OrchestrationVersionDeprecatedEvent> _deprecationBuilder;
    private readonly IArtifactBuilder<OrchestrationVersionArchivedEvent> _archiveBuilder;
    private readonly IEnumerable<IArtifactValidationPolicy> _policies;
    private readonly IArtifactRepository _artifactRepository;
    private readonly ControlPlaneOperationAuditWriter _auditWriter;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArtifactPublicationApplicationService"/> class.
    /// </summary>
    public ArtifactPublicationApplicationService(
        IArtifactBuilder<OrchestrationVersionDeployedEvent> deploymentBuilder,
        IArtifactBuilder<OrchestrationVersionDeprecatedEvent> deprecationBuilder,
        IArtifactBuilder<OrchestrationVersionArchivedEvent> archiveBuilder,
        IEnumerable<IArtifactValidationPolicy> policies,
        IArtifactRepository artifactRepository,
        ControlPlaneOperationAuditWriter auditWriter = null)
    {
        _deploymentBuilder = deploymentBuilder ?? throw new ArgumentNullException(nameof(deploymentBuilder));
        _deprecationBuilder = deprecationBuilder ?? throw new ArgumentNullException(nameof(deprecationBuilder));
        _archiveBuilder = archiveBuilder ?? throw new ArgumentNullException(nameof(archiveBuilder));
        _policies = policies ?? throw new ArgumentNullException(nameof(policies));
        _artifactRepository = artifactRepository ?? throw new ArgumentNullException(nameof(artifactRepository));
        _auditWriter = auditWriter;
    }

    /// <inheritdoc />
    public Task PublishDeployment(OrchestrationVersionDeployedEvent deployment, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        return Publish(() => _deploymentBuilder.Build(deployment), deployment.Actor, deployment.OrchestrationVersionId,
            deployment.CorrelationId, "deploy", cancellationToken);
    }

    /// <inheritdoc />
    public Task PublishDeprecation(OrchestrationVersionDeprecatedEvent deprecation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deprecation);
        return Publish(() => _deprecationBuilder.Build(deprecation), deprecation.Actor, deprecation.OrchestrationVersionId,
            deprecation.CorrelationId, "disable", cancellationToken);
    }

    /// <inheritdoc />
    public Task PublishArchive(OrchestrationVersionArchivedEvent archive, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(archive);
        return Publish(() => _archiveBuilder.Build(archive), archive.Actor, archive.OrchestrationVersionId,
            archive.CorrelationId, "retire", cancellationToken);
    }

    private async Task Publish(Func<Artifact> build, string actor, string versionId, string correlation,
        string action, CancellationToken cancellationToken)
    {
        _auditWriter?.EnsureActor(actor);
        var correlationId = Guid.TryParse(correlation, out var parsed) ? parsed : Guid.NewGuid();
        Artifact candidate = null;
        var produced = false;
        try
        {
            if (_auditWriter is null)
                await BuildAndAudit(cancellationToken);
            else
                await _auditWriter.ExecuteInTransactionAsync(BuildAndAudit, cancellationToken);
        }
        catch when (!produced)
        {
            if (_auditWriter is not null)
                await _auditWriter.RecordAsync(actor, action, "Artifact", candidate?.Id.ToString() ?? versionId,
                    versionId, candidate?.Id.ToString(), "failed", CancellationToken.None, correlationId);
            throw;
        }

        async Task BuildAndAudit(CancellationToken token)
        {
            candidate = build();
            var artifact = await GetOrCreateArtifact(candidate, actor, token);
            produced = true;
            if (_auditWriter is not null)
                await _auditWriter.RecordAsync(actor, action, "Artifact", artifact.Id.ToString(),
                    versionId, artifact.Id.ToString(), "succeeded", token, correlationId);
        }
    }

    private async Task<Artifact> GetOrCreateArtifact(Artifact candidate, string actor, CancellationToken cancellationToken)
    {
        Validate(candidate);

        var existing = await _artifactRepository.GetLatestForOrchestrationVersion(
            new Id(Ulid.Parse(candidate.OrchestrationVersionId)),
            candidate.ArtifactType,
            cancellationToken);

        if (existing is not null && string.Equals(existing.Checksum, candidate.Checksum, StringComparison.Ordinal))
        {
            return existing;
        }

        // Keep event provenance outside the immutable execution payload/checksum.
        // A replay keeps the existing artifact and its original actor unchanged.
        var metadata = string.IsNullOrWhiteSpace(candidate.Metadata)
            ? new JsonObject()
            : JsonNode.Parse(candidate.Metadata) as JsonObject
                ?? throw new InvalidOperationException("Artifact metadata must be a JSON object.");
        metadata["actor"] = string.IsNullOrWhiteSpace(actor) ? null : actor;
        candidate.Metadata = metadata.ToJsonString();

        await _artifactRepository.Create(candidate, cancellationToken);
        return candidate;
    }

    private void Validate(Artifact artifact)
    {
        foreach (var policy in _policies.Where(x => x.CanValidate(artifact.ArtifactType)))
        {
            policy.Validate(artifact);
        }
    }

}
