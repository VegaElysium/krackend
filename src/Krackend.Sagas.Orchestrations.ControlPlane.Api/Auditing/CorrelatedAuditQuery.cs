using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Api.Auditing;

/// <summary>Combines bounded identity and operation audit results without sharing their stores.</summary>
public sealed class CorrelatedAuditQuery
{
    private readonly IOperationAuditStore _operations;
    private readonly IIdentityAuditSource _identity;

    /// <summary>Initializes the query with an optional host identity source.</summary>
    public CorrelatedAuditQuery(IOperationAuditStore operations, IIdentityAuditSource identity = null)
    {
        _operations = operations ?? throw new ArgumentNullException(nameof(operations));
        _identity = identity;
    }

    /// <summary>Returns up to 100 newest allowlisted events, filtered by actor and/or correlation ID.</summary>
    public async Task<IReadOnlyList<CorrelatedAuditEntry>> ReadAsync(
        int take = 25, string actorId = null, Guid? correlationId = null, CancellationToken cancellationToken = default)
    {
        if (take is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(take));
        if (actorId is not null && (string.IsNullOrWhiteSpace(actorId) || actorId.Length > 128 || actorId.Any(char.IsControl)))
            throw new ArgumentException("Actor ID must be a nonempty identifier of at most 128 characters.", nameof(actorId));
        if (correlationId == Guid.Empty)
            throw new ArgumentException("Correlation ID must be nonempty.", nameof(correlationId));

        var operations = await _operations.ReadRecentAsync(100, cancellationToken);
        var identity = _identity is null ? Array.Empty<IdentityAuditEntry>()
            : await _identity.ReadRecentAsync(100, cancellationToken);
        var entries = operations.Select(record => new CorrelatedAuditEntry(
                "operation", record.Event.Actor, record.Event.CorrelationId, record.Event.Action,
                record.Event.Result, new DateTimeOffset(DateTime.SpecifyKind(record.Event.OccurredOnUtc, DateTimeKind.Utc)),
                record.Event.ResourceType, record.Event.ResourceId))
            .Concat(identity.Select(record => new CorrelatedAuditEntry(
                "identity", record.ActorId, record.CorrelationId, record.Action, record.Result,
                record.OccurredAt)))
            .Where(record => (actorId is null || string.Equals(record.ActorId, actorId, StringComparison.Ordinal)) &&
                (!correlationId.HasValue || record.CorrelationId == correlationId))
            .OrderByDescending(record => record.OccurredAt)
            .Take(take)
            .ToArray();
        return entries;
    }
}
