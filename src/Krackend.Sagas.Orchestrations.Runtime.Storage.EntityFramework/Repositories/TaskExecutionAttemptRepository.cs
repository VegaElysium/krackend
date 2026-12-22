using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Repositories;

internal sealed class TaskExecutionAttemptRepository : RuntimeRepositoryBase, ITaskExecutionAttemptRepository, ITaskExecutionAttemptBatchReader, ITaskExecutionAttemptSummaryBatchReader
{

    public TaskExecutionAttemptRepository(
        RuntimeDbContext dbContext,
        IRuntimeStorageUnitOfWork unitOfWork)
        : base(dbContext, unitOfWork)
    {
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
        return attempts.OrderBy(x => x.AttemptNumber).ToArray();
    }

    public async Task<IReadOnlyCollection<TaskExecutionAttempt>> GetByTaskExecutionIds(
        IReadOnlyCollection<Id> taskExecutionIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(taskExecutionIds);
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<TaskExecutionAttempt>();
        foreach (var batch in taskExecutionIds.Distinct().Chunk(200))
        {
            results.AddRange(await DbContext.TaskExecutionAttempts.AsNoTracking()
                .Where(x => batch.Contains(x.TaskExecutionId)).ToArrayAsync(cancellationToken));
            var tasks = await DbContext.TaskExecutions.AsNoTracking()
                .Where(x => batch.Contains(x.Id)).ToArrayAsync(cancellationToken);
            foreach (var task in tasks)
                if (EmbeddedTaskTransportState.TryReadAttempt(task, out var embedded)
                    && results.All(attempt => attempt.Id != embedded.Id)) results.Add(embedded);
        }
        return results;
    }

    public async Task<IReadOnlyCollection<TaskExecutionAttempt>> GetSummariesByTaskExecutionIds(
        IReadOnlyCollection<Id> taskExecutionIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(taskExecutionIds);
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<TaskExecutionAttempt>();
        foreach (var batch in taskExecutionIds.Distinct().Chunk(200))
        {
            var rows = await DbContext.TaskExecutionAttempts.AsNoTracking()
                .Where(x => batch.Contains(x.TaskExecutionId))
                .Select(x => new
                {
                    x.Id, x.TaskExecutionId, x.DispatchId, x.AttemptNumber, x.Status, x.StartedOnUtc, x.WaitingSinceUtc,
                    x.CompletedOnUtc, x.FailedOnUtc, x.TimedOutOnUtc, x.ErrorCode, x.ErrorMessage
                }).ToArrayAsync(cancellationToken);
            results.AddRange(rows.Select(x => new TaskExecutionAttempt
            {
                Id = x.Id, TaskExecutionId = x.TaskExecutionId, DispatchId = x.DispatchId, AttemptNumber = x.AttemptNumber,
                Status = x.Status, StartedOnUtc = x.StartedOnUtc, WaitingSinceUtc = x.WaitingSinceUtc,
                CompletedOnUtc = x.CompletedOnUtc, FailedOnUtc = x.FailedOnUtc, TimedOutOnUtc = x.TimedOutOnUtc,
                ErrorCode = x.ErrorCode, ErrorMessage = x.ErrorMessage
            }));
            var tasks = await DbContext.TaskExecutions.AsNoTracking()
                .Where(x => batch.Contains(x.Id)).ToArrayAsync(cancellationToken);
            foreach (var task in tasks)
                if (EmbeddedTaskTransportState.TryReadAttempt(task, out var embedded)
                    && results.All(attempt => attempt.Id != embedded.Id))
                    results.Add(new TaskExecutionAttempt
                    {
                        Id = embedded.Id, TaskExecutionId = embedded.TaskExecutionId,
                        DispatchId = embedded.DispatchId, AttemptNumber = embedded.AttemptNumber,
                        Status = embedded.Status, StartedOnUtc = embedded.StartedOnUtc,
                        WaitingSinceUtc = embedded.WaitingSinceUtc, CompletedOnUtc = embedded.CompletedOnUtc,
                        FailedOnUtc = embedded.FailedOnUtc, TimedOutOnUtc = embedded.TimedOutOnUtc,
                        ErrorCode = embedded.ErrorCode, ErrorMessage = embedded.ErrorMessage
                    });
        }
        return results;
    }

    public async Task<IReadOnlyCollection<TaskExecutionAttempt>> GetWaitingResponseOlderThan(DateTime dueBeforeUtc, CancellationToken cancellationToken = default)
        => await DbContext.TaskExecutionAttempts.AsNoTracking()
            .Where(x => x.Status == TaskExecutionStatus.WaitingResponse && x.WaitingSinceUtc <= dueBeforeUtc)
            .ToArrayAsync(cancellationToken);
}
