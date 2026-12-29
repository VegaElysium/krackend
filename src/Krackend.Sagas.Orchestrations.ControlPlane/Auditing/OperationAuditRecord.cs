namespace Krackend.Sagas.Orchestrations.ControlPlane.Auditing;

/// <summary>Represents an immutable operation event and its position in a verifiable hash chain.</summary>
public sealed record OperationAuditRecord(
    long Sequence,
    OperationAuditEvent Event,
    string PreviousHash,
    string Hash);
