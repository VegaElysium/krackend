namespace Krackend.Sagas.Orchestrations.ControlPlane.Auditing;

/// <summary>Reads a stable reference to an audited control-plane resource state.</summary>
public interface IOperationAuditResourceReferenceProvider
{
    /// <summary>Reads a resource fingerprint and associated version or artifact identifiers when available.</summary>
    Task<OperationAuditResourceReference> ReadAsync(string resourceType, string resourceId,
        CancellationToken cancellationToken = default);
}
