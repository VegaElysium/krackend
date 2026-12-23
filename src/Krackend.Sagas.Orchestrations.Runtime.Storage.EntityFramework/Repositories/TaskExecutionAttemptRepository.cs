using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.HotState;

namespace Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Repositories;

internal sealed class TaskExecutionAttemptRepository : RuntimeRepositoryBase, ITaskExecutionAttemptRepository, ITaskExecutionAttemptBatchReader, ITaskExecutionAttemptSummaryBatchReader
{
    private readonly IRuntimeHotStateStore _hotState;
    private readonly RuntimeMutationLeaseScope _mutationLease;

    public TaskExecutionAttemptRepository(
        RuntimeDbContext dbContext,
        IRuntimeStorageUnitOfWork unitOfWork,
        IRuntimeHotStateStore hotState = null,
        RuntimeMutationLeaseScope mutationLease = null)
        : base(dbContext, unitOfWork)
    {
        _hotState = hotState;
        _mutationLease = mutationLease;
    }

    public async Task Create(TaskExecutionAttempt attempt, CancellationToken cancellationToken = default)
    {
        DbContext.TaskExecutionAttempts.Add(attempt);
        await SaveChanges(cancellationToken);
    }

    public async Task Update(TaskExecutionAttempt attempt, CancellationToken cancellationToken = default)
    {
        if (attempt.Id == attempt.TaskExecutionId
            && await DbContext.TaskExecutionAttempts.FindAsync([attempt.Id], cancellationToken) is null)
        {
            var task = DbContext.TaskExecutions.Local.FirstOrDefault(x => x.Id == attempt.TaskExecutionId)
                ?? await DbContext.TaskExecutions.FirstOrDefaultAsync(
                    x => x.Id == attempt.TaskExecutionId, cancellationToken);
            if (task is not null && EmbeddedTaskTransportState.IsEmbedded(task))
            {
                EmbeddedTaskTransportState.StoreAttempt(task, attempt);
                await SaveChanges(cancellationToken);
                return;
            }
        }

        if (DbContext.Entry(attempt).State == EntityState.Detached)
        {
            DetachLocalTrackedEntity(DbContext.TaskExecutionAttempts, attempt);
            DbContext.TaskExecutionAttempts.Update(attempt);
        }
        await SaveChanges(cancellationToken);
    }

    public async Task<TaskExecutionAttempt> GetById(Id attemptId, CancellationToken cancellationToken = default)
    {
        var pending = DbContext.TaskExecutionAttempts.Local.FirstOrDefault(attempt => attempt.Id == attemptId);
        if (pending is not null && (_mutationLease?.Current is not null || DbContext.Entry(pending).State != EntityState.Unchanged)) return pending;
        if (_hotState?.IsEnabled == true)
        {
            var hot = RuntimeHotStateEntityCodec.Deserialize<TaskExecutionAttempt>(
                await _hotState.TryReadAsync(typeof(TaskExecutionAttempt).FullName!, attemptId.ToString(), cancellationToken));
            if (hot is not null) return hot;
        }
        var attempt = await DbContext.TaskExecutionAttempts.FindAsync([attemptId], cancellationToken);
        if (attempt is not null) return attempt;
        // Historical embedded rows remain readable without a storage-mode switch.
        {
            var task = await DbContext.TaskExecutions.FindAsync([attemptId], cancellationToken);
            if (task is not null && EmbeddedTaskTransportState.TryReadAttempt(task, out attempt)) return attempt;
        }
        throw new KeyNotFoundException($"Task execution attempt '{attemptId}' was not found.");
    }

    public async Task<TaskExecutionAttempt> GetByDispatchId(Id dispatchId, CancellationToken cancellationToken = default)
    {
        if (_hotState?.IsEnabled == true)
        {
            var hot = RuntimeHotStateEntityCodec.Deserialize<TaskExecutionAttempt>(
                await _hotState.TryReadByIndexAsync(typeof(TaskExecutionAttempt).FullName!, "dispatch", dispatchId.ToString(), cancellationToken));
            if (hot is not null) return hot;
        }
        var attempt = await DbContext.TaskExecutionAttempts.FirstOrDefaultAsync(
            x => x.DispatchId == dispatchId, cancellationToken);
        if (attempt is not null) return attempt;
        {
            var task = await DbContext.TaskExecutions.FindAsync([dispatchId], cancellationToken);
            if (task is not null && EmbeddedTaskTransportState.TryReadAttempt(task, out attempt)) return attempt;
        }
        throw new KeyNotFoundException($"Task execution attempt for dispatch '{dispatchId}' was not found.");
    }

    public async Task<IReadOnlyCollection<TaskExecutionAttempt>> GetByTaskExecutionId(Id taskExecutionId, CancellationToken cancellationToken = default)
    {
        var attempts = await DbContext.TaskExecutionAttempts
            .Where(x => x.TaskExecutionId == taskExecutionId)
            .OrderBy(x => x.AttemptNumber)
            .ToListAsync(cancellationToken);
        {
            var task = await DbContext.TaskExecutions.FindAsync([taskExecutionId], cancellationToken);
            if (task is not null && EmbeddedTaskTransportState.TryReadAttempt(task, out var embedded) &&
                attempts.All(x => x.Id != embedded.Id))
                attempts.Add(embedded);
        }
        return attempts.Concat(await ReadHot([taskExecutionId], cancellationToken))
            .GroupBy(attempt => attempt.Id).Select(group => group.Last()).OrderBy(attempt => attempt.AttemptNumber).ToArray();
    }

    public async Task<IReadOnlyCollection<TaskExecutionAttempt>> GetByTaskExecutionIds(
        IReadOnlyCollection<Id> taskExecutionIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(taskExecutionIds);
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<TaskExecutionAttempt>();
        foreach (var batch in taskExecutionIds.Distinct().Chunk(200))
        {
            var attempts = DbContext.TaskExecutionAttempts.AsNoTracking().Where(x => batch.Contains(x.TaskExecutionId));
            results.AddRange(await ReadAttemptBatch(attempts, batch, summariesOnly: false, cancellationToken));
        }
        return results.Concat(await ReadHot(taskExecutionIds, cancellationToken))
            .GroupBy(attempt => attempt.Id).Select(group => group.Last()).ToArray();
    }

    public async Task<IReadOnlyCollection<TaskExecutionAttempt>> GetSummariesByTaskExecutionIds(
        IReadOnlyCollection<Id> taskExecutionIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(taskExecutionIds);
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<TaskExecutionAttempt>();
        foreach (var batch in taskExecutionIds.Distinct().Chunk(200))
        {
            var summaries = DbContext.TaskExecutionAttempts.AsNoTracking().Where(x => batch.Contains(x.TaskExecutionId));
            results.AddRange(await ReadAttemptBatch(summaries, batch, summariesOnly: true, cancellationToken));
        }
        return results.Concat((await ReadHot(taskExecutionIds, cancellationToken)).Select(ToSummary))
            .GroupBy(attempt => attempt.Id).Select(group => group.Last()).ToArray();
    }

    private async Task<IReadOnlyCollection<TaskExecutionAttempt>> ReadAttemptBatch(
        IQueryable<TaskExecutionAttempt> query, Id[] taskIds, bool summariesOnly, CancellationToken cancellationToken)
    {
        var attempts = new List<TaskExecutionAttempt>();
        var legacyTasks = new List<TaskExecution>();
        if (DbContext.Database.IsRelational())
        {
            if (summariesOnly)
                query = query.Select(attempt => new TaskExecutionAttempt
                {
                    Id = attempt.Id, TaskExecutionId = attempt.TaskExecutionId, DispatchId = attempt.DispatchId,
                    AttemptNumber = attempt.AttemptNumber, Status = attempt.Status, StartedOnUtc = attempt.StartedOnUtc,
                    WaitingSinceUtc = attempt.WaitingSinceUtc, CompletedOnUtc = attempt.CompletedOnUtc,
                    FailedOnUtc = attempt.FailedOnUtc, TimedOutOnUtc = attempt.TimedOutOnUtc,
                    ErrorCode = attempt.ErrorCode, ErrorMessage = attempt.ErrorMessage
                });

            // An independent retry can coexist with its embedded historical attempt.
            // Fetch the owning task's projection alongside canonical rows in the same query.
            var rows = await (from attempt in query
                              join task in DbContext.TaskExecutions.AsNoTracking()
                                  .Where(task => !DbContext.TaskExecutionAttempts.Any(canonical => canonical.Id == task.Id))
                                  on attempt.TaskExecutionId equals task.Id into matchingTasks
                              from task in matchingTasks.DefaultIfEmpty()
                              select new
                              {
                                  Attempt = attempt,
                                  LegacyTask = task == null ? null : new TaskExecution
                                  {
                                      Id = task.Id, TaskKey = task.TaskKey, LastAttemptNumber = task.LastAttemptNumber,
                                      Status = task.Status, Metadata = task.Metadata
                                  }
                              }).ToArrayAsync(cancellationToken);
            attempts.AddRange(rows.Select(row => row.Attempt));
            legacyTasks.AddRange(rows.Select(row => row.LegacyTask).Where(task => task is not null));
            taskIds = taskIds.Except(attempts.Select(attempt => attempt.TaskExecutionId)).ToArray();
        }
        else
        {
            attempts.AddRange(summariesOnly
                ? await ReadDocumentSummaries(query, cancellationToken)
                : await query.ToArrayAsync(cancellationToken));
        }

        if (taskIds.Length > 0)
            legacyTasks.AddRange(await DbContext.TaskExecutions.AsNoTracking()
                .Where(task => taskIds.Contains(task.Id)).ToArrayAsync(cancellationToken));

        var canonicalIds = attempts.Select(attempt => attempt.Id).ToHashSet();
        foreach (var task in legacyTasks.DistinctBy(task => task.Id))
            if (!canonicalIds.Contains(task.Id) && EmbeddedTaskTransportState.TryReadAttempt(task, out var attempt))
                attempts.Add(summariesOnly ? ToSummary(attempt) : attempt);
        return attempts;
    }

    private static async Task<TaskExecutionAttempt[]> ReadDocumentSummaries(
        IQueryable<TaskExecutionAttempt> query, CancellationToken cancellationToken)
    {
        // Mongo's projection serializer exposes the converted field as Id. Keep
        // the projected member's type aligned and carry nullability separately.
        var rows = await query.Select(attempt => new
        {
            attempt.Id, attempt.TaskExecutionId, DispatchId = attempt.DispatchId ?? default(Id),
            HasDispatchId = attempt.DispatchId != null, attempt.AttemptNumber, attempt.Status,
            attempt.StartedOnUtc, attempt.WaitingSinceUtc, attempt.CompletedOnUtc, attempt.FailedOnUtc,
            attempt.TimedOutOnUtc, attempt.ErrorCode, attempt.ErrorMessage
        }).ToArrayAsync(cancellationToken);
        return rows.Select(row => new TaskExecutionAttempt
        {
            Id = row.Id, TaskExecutionId = row.TaskExecutionId,
            DispatchId = row.HasDispatchId ? row.DispatchId : null, AttemptNumber = row.AttemptNumber,
            Status = row.Status, StartedOnUtc = row.StartedOnUtc, WaitingSinceUtc = row.WaitingSinceUtc,
            CompletedOnUtc = row.CompletedOnUtc, FailedOnUtc = row.FailedOnUtc, TimedOutOnUtc = row.TimedOutOnUtc,
            ErrorCode = row.ErrorCode, ErrorMessage = row.ErrorMessage
        }).ToArray();
    }

    private static TaskExecutionAttempt ToSummary(TaskExecutionAttempt attempt) => new()
    {
        Id = attempt.Id, TaskExecutionId = attempt.TaskExecutionId, DispatchId = attempt.DispatchId,
        AttemptNumber = attempt.AttemptNumber, Status = attempt.Status, StartedOnUtc = attempt.StartedOnUtc,
        WaitingSinceUtc = attempt.WaitingSinceUtc, CompletedOnUtc = attempt.CompletedOnUtc,
        FailedOnUtc = attempt.FailedOnUtc, TimedOutOnUtc = attempt.TimedOutOnUtc,
        ErrorCode = attempt.ErrorCode, ErrorMessage = attempt.ErrorMessage
    };

    private async Task<IReadOnlyCollection<TaskExecutionAttempt>> ReadHot(IReadOnlyCollection<Id> taskIds, CancellationToken cancellationToken)
    {
        if (_hotState?.IsEnabled != true) return [];
        var owners = new HashSet<Id>();
        foreach (var taskId in taskIds.Distinct())
        {
            var task = RuntimeHotStateEntityCodec.Deserialize<TaskExecution>(
                await _hotState.TryReadAsync(typeof(TaskExecution).FullName!, taskId.ToString(), cancellationToken))
                ?? await DbContext.TaskExecutions.AsNoTracking().FirstOrDefaultAsync(task => task.Id == taskId, cancellationToken);
            if (task is not null) owners.Add(task.OrchestrationInstanceId);
        }
        var result = new List<TaskExecutionAttempt>();
        foreach (var owner in owners)
            result.AddRange((await _hotState.ReadByInstanceAsync(typeof(TaskExecutionAttempt).FullName!, owner, cancellationToken))
                .Select(RuntimeHotStateEntityCodec.Deserialize<TaskExecutionAttempt>)
                .Where(attempt => attempt is not null && taskIds.Contains(attempt.TaskExecutionId)));
        return result;
    }

    public async Task<IReadOnlyCollection<TaskExecutionAttempt>> GetWaitingResponseOlderThan(DateTime dueBeforeUtc, CancellationToken cancellationToken = default)
        => await DbContext.TaskExecutionAttempts.AsNoTracking()
            .Where(x => x.Status == TaskExecutionStatus.WaitingResponse && x.WaitingSinceUtc <= dueBeforeUtc)
            .ToArrayAsync(cancellationToken);
}
