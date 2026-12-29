using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Design.Entities;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Distribution.Entities;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Infrastructure;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Security.Entities;
using Microsoft.EntityFrameworkCore;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Auditing;

/// <summary>Fingerprints persisted control-plane state before and after an audited mutation.</summary>
public sealed class EntityFrameworkOperationAuditResourceReferenceProvider : IOperationAuditResourceReferenceProvider
{
    private readonly ControlPlaneDbContext _db;

    /// <summary>Initializes the reference provider with the shared transactional context.</summary>
    public EntityFrameworkOperationAuditResourceReferenceProvider(ControlPlaneDbContext db)
        => _db = db ?? throw new ArgumentNullException(nameof(db));

    /// <inheritdoc />
    public async Task<OperationAuditResourceReference> ReadAsync(string resourceType, string resourceId,
        CancellationToken cancellationToken = default)
    {
        var type = resourceType.ToLowerInvariant();
        if (type.Contains("orchestrationnodepolicy"))
        {
            var nodes = await _db.OrchestrationAllowedRuntimeNodes.AsNoTracking()
                .Where(row => row.OrchestrationDefinitionId == resourceId)
                .Select(row => row.RuntimeNodeId).ToArrayAsync(cancellationToken);
            var canonical = JsonSerializer.Serialize(nodes.Select(node => node.ToString())
                .OrderBy(node => node, StringComparer.Ordinal));
            return new OperationAuditResourceReference(Fingerprint(canonical), null, null);
        }
        object entity;
        if (type.Contains("member") && resourceId.Contains('/'))
        {
            var parts = resourceId.Split('/', 2);
            if (!Ulid.TryParse(parts[0], out var teamId)) return null;
            var parsedTeamId = new Id(teamId);
            entity = await _db.TeamMembers.AsNoTracking().SingleOrDefaultAsync(
                member => member.TeamId == parsedTeamId && member.ExternalUserId == parts[1], cancellationToken);
        }
        else
        {
            if (!Ulid.TryParse(resourceId, out var parsed)) return null;
            var id = new Id(parsed);
            entity = type.Contains("release-target") || type.Contains("releasetarget")
            ? await FindAsync<ReleaseTargetEntity>(id, cancellationToken)
            : type.Contains("review") ? await FindAsync<OrchestrationVersionReviewEntity>(id, cancellationToken)
            : type.Contains("version") ? await FindAsync<OrchestrationVersionEntity>(id, cancellationToken)
            : type.Contains("orchestration") ? await FindAsync<OrchestrationDefinitionEntity>(id, cancellationToken)
            : type.Contains("member") ? await FindAsync<TeamMemberEntity>(id, cancellationToken)
            : type.Contains("team") ? await FindAsync<TeamEntity>(id, cancellationToken)
            : type.Contains("domain") ? await FindAsync<DomainEntity>(id, cancellationToken)
            : type.Contains("metadata") ? await FindAsync<MetadataDescriptorEntity>(id, cancellationToken)
            : type.Contains("stage") ? await FindAsync<StageDefinitionEntity>(id, cancellationToken)
            : type.Contains("trigger") ? await FindAsync<TriggerBindingEntity>(id, cancellationToken)
            : type.Contains("task") ? await FindAsync<TaskDefinitionEntity>(id, cancellationToken)
            : type.Contains("release") || type.Contains("promotion") ? await FindAsync<ReleaseEntity>(id, cancellationToken)
            : null;
        }
        if (entity is null) return null;

        var properties = _db.Model.FindEntityType(entity.GetType())!.GetProperties()
            .Where(property => property.PropertyInfo is not null && IsAuditable(property.Name))
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToDictionary(property => property.Name,
                property => Format(property.PropertyInfo!.GetValue(entity)), StringComparer.Ordinal);
        var fingerprint = Fingerprint(JsonSerializer.Serialize(properties));
        var versionId = entity switch
        {
            OrchestrationVersionEntity version => version.Id.ToString(),
            OrchestrationVersionReviewEntity review => review.OrchestrationVersionId.ToString(),
            StageDefinitionEntity stage => stage.OrchestrationVersionId.ToString(),
            TriggerBindingEntity trigger => trigger.OrchestrationVersionId.ToString(),
            _ => null
        };
        var artifactId = entity switch
        {
            ReleaseEntity release => release.ArtifactId.ToString(),
            ReleaseTargetEntity target => target.ArtifactId.ToString(),
            _ => null
        };
        return new OperationAuditResourceReference(fingerprint, versionId, artifactId);
    }

    private Task<TEntity> FindAsync<TEntity>(Id id, CancellationToken cancellationToken) where TEntity : class
        => _db.Set<TEntity>().AsNoTracking().SingleOrDefaultAsync(
            entity => EF.Property<Id>(entity, "Id") == id, cancellationToken);

    private static string Fingerprint(string canonical)
        => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

    private static bool IsAuditable(string name)
        => !name.Contains("Password", StringComparison.OrdinalIgnoreCase) &&
           !name.Contains("Secret", StringComparison.OrdinalIgnoreCase) &&
           !name.Contains("Credential", StringComparison.OrdinalIgnoreCase) &&
           !name.Contains("Payload", StringComparison.OrdinalIgnoreCase) &&
           (!name.Contains("Token", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("ConcurrencyToken", StringComparison.OrdinalIgnoreCase));

    private static string Format(object value) => value switch
    {
        null => "<null>",
        DateTime date => date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        IEnumerable<string> values => JsonSerializer.Serialize(values),
        byte[] bytes => Convert.ToHexString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>"
    };
}
