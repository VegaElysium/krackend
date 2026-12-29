using Krackend.Sagas.Orchestrations.ControlPlane.Api.Auditing;

namespace Krackend.Sagas.Orchestrations.WolfAuth;

/// <summary>Adapts WolfAuth's recent identity audit records to Krackend's allowlisted query contract.</summary>
public sealed class WolfAuthIdentityAuditSource : IIdentityAuditSource
{
    private readonly global::WolfAuth.IWolfAuthAuditStore _store;

    /// <summary>Initializes the adapter with the host-configured WolfAuth audit store.</summary>
    public WolfAuthIdentityAuditSource(global::WolfAuth.IWolfAuthAuditStore store)
        => _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <inheritdoc />
    public async Task<IReadOnlyList<IdentityAuditEntry>> ReadRecentAsync(int take, CancellationToken cancellationToken = default)
    {
        if (take is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(take));

        var records = await _store.GetRecentAsync(1000, cancellationToken);
        return records
            .Where(record => record.Action != global::WolfAuth.WolfAuthAuditAction.AuthorizationEvaluated)
            .Select(record =>
            {
                var actor = record.ActorSubjectId?.Value ??
                    (record.Metadata.TryGetValue("actor", out var marker) && marker is "system" or "unknown"
                        ? marker : "unknown");
                return Guid.TryParse(record.Metadata.GetValueOrDefault("correlationId"), out var correlationId) &&
                    correlationId != Guid.Empty && actor.Length <= 128 && !actor.Any(char.IsControl)
                    ? new IdentityAuditEntry(actor, correlationId, record.Action.ToString(),
                        record.Succeeded ? "succeeded" : "failed", record.OccurredAt)
                    : null;
            })
            .Where(entry => entry is not null)
            .Take(take)
            .ToArray();
    }
}
