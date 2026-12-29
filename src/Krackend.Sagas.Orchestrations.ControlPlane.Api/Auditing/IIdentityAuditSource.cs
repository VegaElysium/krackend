namespace Krackend.Sagas.Orchestrations.ControlPlane.Api.Auditing;

/// <summary>Supplies bounded identity events without exposing WolfAuth storage to Krackend.</summary>
public interface IIdentityAuditSource
{
    /// <summary>Returns the newest identity events with only allowlisted fields.</summary>
    Task<IReadOnlyList<IdentityAuditEntry>> ReadRecentAsync(int take, CancellationToken cancellationToken = default);
}
