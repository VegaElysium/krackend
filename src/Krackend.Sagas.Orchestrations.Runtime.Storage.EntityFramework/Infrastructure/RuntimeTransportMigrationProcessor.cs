using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.HotState;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Infrastructure;

/// <summary>Materializes legacy identities, archives the original projection and refreshes its cache after durable commit.</summary>
internal sealed class RuntimeTransportMigrationProcessor(RuntimeDbContext db, IRuntimeHotStateStore hotState) : IRuntimeTransportMigrationProcessor
{
    public async Task<RuntimeTransportMigrationResult> MigrateQuiescedBatchAsync(
        int skip = 0, int take = 250, CancellationToken cancellationToken = default)
    {
        if (skip < 0 || take is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(take));
        var tasks = await db.TaskExecutions.OrderBy(task => task.Id).Skip(skip).Take(take).ToArrayAsync(cancellationToken);
        var ids = tasks.Select(task => task.Id).ToArray();
        var attempts = (await db.TaskExecutionAttempts.Where(attempt => ids.Contains(attempt.Id))
            .Select(attempt => attempt.Id).ToArrayAsync(cancellationToken)).ToHashSet();
        var dispatches = (await db.TaskDispatches.Where(dispatch => ids.Contains(dispatch.Id))
            .Select(dispatch => dispatch.Id).ToArrayAsync(cancellationToken)).ToHashSet();
        var migratedAttempts = 0;
        var migratedDispatches = 0;
        var archived = 0;
        var unresolved = 0;
        foreach (var task in tasks)
        {
            if (!EmbeddedTaskTransportState.IsEmbedded(task)) continue;
            var hasAttempt = EmbeddedTaskTransportState.TryReadAttempt(task, out var attempt);
            var hasDispatch = EmbeddedTaskTransportState.TryReadDispatch(task, out var dispatch);
            // A partially written or damaged legacy projection stays visible for deliberate recovery.
            if (!hasAttempt || !hasDispatch) { unresolved++; continue; }
            if (attempts.Add(attempt.Id)) { db.TaskExecutionAttempts.Add(attempt); migratedAttempts++; }
            if (dispatches.Add(dispatch.Id)) { db.TaskDispatches.Add(dispatch); migratedDispatches++; }
            var metadata = task.Metadata.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone());
            metadata.TryAdd("Runtime.Transport.LegacyArchive", metadata[EmbeddedTaskTransportState.MetadataKey]);
            metadata.Remove(EmbeddedTaskTransportState.MetadataKey);
            task.Metadata = metadata;
            archived++;
        }
        // SaveChanges commits the relational batch atomically before cache publication.
        await db.SaveChangesAsync(cancellationToken);
        if (hotState.IsEnabled)
            foreach (var task in tasks.Where(task => task.Metadata.ContainsKey("Runtime.Transport.LegacyArchive")))
                await hotState.CommitAsync([RuntimeHotStateEntityCodec.CreateCacheMutation(task)], cancellationToken);
        return new(tasks.Length, migratedAttempts, migratedDispatches, archived, unresolved);
    }
}
