using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Auditing;

/// <summary>Persists immutable operation events in a concurrency checked hash chain.</summary>
public sealed class EntityFrameworkOperationAuditStore : IOperationAuditStore
{
    private static readonly string GenesisHash = new('0', 64);
    private readonly ControlPlaneDbContext _db;

    /// <summary>Initializes the audit store with the shared control-plane context.</summary>
    public EntityFrameworkOperationAuditStore(ControlPlaneDbContext db)
        => _db = db ?? throw new ArgumentNullException(nameof(db));

    /// <inheritdoc />
    public async Task<OperationAuditRecord> AppendAsync(OperationAuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        Validate(auditEvent);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var ownsTransaction = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null;
            await using var transaction = ownsTransaction
                ? await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                : null;
            try
            {
                var head = await _db.OperationAuditChainHead.SingleAsync(x => x.Id == 1, cancellationToken);
                var payload = JsonSerializer.Serialize(auditEvent);
                var sequence = checked(head.Sequence + 1);
                var previousHash = head.Hash;
                var hash = ComputeHash(sequence, previousHash, payload);
                _db.OperationAuditEvents.Add(new OperationAuditEntity
                {
                    Id = sequence,
                    Sequence = sequence,
                    Payload = payload,
                    PreviousHash = previousHash,
                    Hash = hash
                });
                head.Sequence = sequence;
                head.Hash = hash;
                await _db.SaveChangesAsync(cancellationToken);
                if (transaction is not null)
                    await transaction.CommitAsync(cancellationToken);
                return new OperationAuditRecord(sequence, auditEvent, previousHash, hash);
            }
            catch (DbUpdateConcurrencyException) when (ownsTransaction && attempt < 2)
            {
                if (transaction is not null)
                    await transaction.RollbackAsync(cancellationToken);
                _db.ChangeTracker.Clear();
            }
        }

        throw new InvalidOperationException("The operation audit chain could not be advanced.");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OperationAuditRecord>> ReadRecentAsync(int take, CancellationToken cancellationToken = default)
    {
        if (take is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(take));

        var rows = await _db.OperationAuditEvents.AsNoTracking()
            .OrderByDescending(x => x.Sequence).Take(take).ToListAsync(cancellationToken);
        return rows.Select(ToRecord).ToArray();
    }

    /// <inheritdoc />
    public async Task<bool> VerifyChainAsync(CancellationToken cancellationToken = default)
    {
        var head = await _db.OperationAuditChainHead.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken);
        var rows = await _db.OperationAuditEvents.AsNoTracking().OrderBy(x => x.Sequence)
            .ToListAsync(cancellationToken);
        var expectedHash = GenesisHash;
        long expectedSequence = 0;
        foreach (var row in rows)
        {
            expectedSequence++;
            if (row.Sequence != expectedSequence || row.PreviousHash != expectedHash ||
                row.Hash != ComputeHash(row.Sequence, row.PreviousHash, row.Payload))
                return false;
            expectedHash = row.Hash;
        }

        return head.Sequence == expectedSequence && head.Hash == expectedHash;
    }

    private static OperationAuditRecord ToRecord(OperationAuditEntity row)
        => new(row.Sequence, JsonSerializer.Deserialize<OperationAuditEvent>(row.Payload)!, row.PreviousHash, row.Hash);

    private static string ComputeHash(long sequence, string previousHash, string payload)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{sequence}:{previousHash}:{payload}")));

    private static void Validate(OperationAuditEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrWhiteSpace(value.Actor) || value.Actor.Length > 128 ||
            value.Actor is "web-ui" or "api" || value.Actor.Any(char.IsControl))
            throw new ArgumentException("An authenticated audit actor is required.", nameof(value));
        if (string.IsNullOrWhiteSpace(value.Action) || value.Action.Length > 64 ||
            string.IsNullOrWhiteSpace(value.ResourceType) || value.ResourceType.Length > 128 ||
            value.ResourceId?.Length > 512 || value.BeforeReference?.Length > 512 ||
            value.AfterReference?.Length > 512 || value.VersionId?.Length > 128 ||
            value.ArtifactId?.Length > 128 ||
            string.IsNullOrWhiteSpace(value.Result) || value.Result.Length > 64 ||
            value.CorrelationId == Guid.Empty || value.OccurredOnUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("The operation audit event is invalid.", nameof(value));
    }
}
