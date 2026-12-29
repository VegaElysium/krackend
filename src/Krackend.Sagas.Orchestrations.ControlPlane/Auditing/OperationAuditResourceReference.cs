namespace Krackend.Sagas.Orchestrations.ControlPlane.Auditing;

/// <summary>Identifies a persisted resource state without copying its content into the audit event.</summary>
public sealed record OperationAuditResourceReference(string Fingerprint, string VersionId, string ArtifactId);
