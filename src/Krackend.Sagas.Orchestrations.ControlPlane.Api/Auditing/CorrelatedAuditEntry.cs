namespace Krackend.Sagas.Orchestrations.ControlPlane.Api.Auditing;

/// <summary>Exports the common identity and operation audit fields without event payloads.</summary>
public sealed record CorrelatedAuditEntry(
    string Stream,
    string ActorId,
    Guid CorrelationId,
    string Action,
    string Result,
    DateTimeOffset OccurredAt,
    string ResourceType = null,
    string ResourceId = null);
