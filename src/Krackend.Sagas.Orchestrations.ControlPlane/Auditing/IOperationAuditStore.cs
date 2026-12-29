namespace Krackend.Sagas.Orchestrations.ControlPlane.Auditing;

/// <summary>Appends operation events and verifies the durable audit chain.</summary>
public interface IOperationAuditStore
{
    /// <summary>Appends one event after the preceding committed event.</summary>
    Task<OperationAuditRecord> AppendAsync(OperationAuditEvent auditEvent, CancellationToken cancellationToken = default);

    /// <summary>Returns the newest events, bounded by the requested count.</summary>
    Task<IReadOnlyList<OperationAuditRecord>> ReadRecentAsync(int take, CancellationToken cancellationToken = default);

    /// <summary>Verifies that every stored event links to the preceding event and matches its recorded hash.</summary>
    Task<bool> VerifyChainAsync(CancellationToken cancellationToken = default);
}
