namespace Krackend.Sagas.Orchestrations.ControlPlane.Auditing;

/// <summary>Describes a completed control-plane operation without storing request payloads or credentials.</summary>
public sealed record OperationAuditEvent(
    string Actor,
    string Action,
    string ResourceType,
    string ResourceId,
    string BeforeVersion,
    string AfterVersion,
    string ArtifactId,
    string Result,
    Guid CorrelationId,
    DateTime OccurredOnUtc);
