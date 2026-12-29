namespace Krackend.Sagas.Orchestrations.ControlPlane.Api.Auditing;

/// <summary>Describes the allowlisted identity audit fields supplied by an optional host adapter.</summary>
public sealed record IdentityAuditEntry(
    string ActorId,
    Guid CorrelationId,
    string Action,
    string Result,
    DateTimeOffset OccurredAt);
