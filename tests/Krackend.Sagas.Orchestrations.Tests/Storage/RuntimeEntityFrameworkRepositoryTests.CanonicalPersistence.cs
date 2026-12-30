using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Infrastructure;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework;
using Krackend.Sagas.Orchestrations.Abstractions.Artifacts;
using Krackend.Sagas.Orchestrations.Runtime.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.Storage;

/// <summary>Verifies canonical writes and backward-compatible transport projections.</summary>
public sealed partial class RuntimeEntityFrameworkRepositoryTests
{
    /// <summary>Every successful attempt retains its terminal outcome across a fresh storage scope.</summary>
    [Fact]
    public async Task SuccessfulAttemptOutcomeIsDurable()
    {
        await using var provider = CreateProvider();
        var attempt = new TaskExecutionAttempt
        {
            Id = Id.New(), TaskExecutionId = Id.New(), AttemptNumber = 2,
            Status = TaskExecutionStatus.WaitingResponse, StartedOnUtc = DateTime.UtcNow
        };
        using (var scope = provider.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<ITaskExecutionAttemptRepository>();
            await repository.Create(attempt);
            attempt.Status = TaskExecutionStatus.Completed;
            attempt.CompletedOnUtc = DateTime.UtcNow;
            attempt.ResponsePayload = JsonNode.Parse("""{"outcome":"retained"}""");
            await repository.Update(attempt);
        }
        using var readScope = provider.CreateScope();
        var saved = await readScope.ServiceProvider.GetRequiredService<ITaskExecutionAttemptRepository>().GetById(attempt.Id);
        Assert.Equal(TaskExecutionStatus.Completed, saved.Status);
        Assert.Equal("retained", saved.ResponsePayload!["outcome"]!.GetValue<string>());
    }

    /// <summary>Successful dispatches retain their terminal publication outcome.</summary>
    [Fact]
    public async Task SuccessfulDispatchOutcomeIsDurable()
    {
        await using var provider = CreateProvider();
        var dispatch = new TaskDispatch
        {
            Id = Id.New(), TaskExecutionAttemptId = Id.New(), Destination = "test.route",
            DispatchType = "Messaging", DispatchStatus = "Scheduled", ScheduledOnUtc = DateTime.UtcNow
        };
        using (var scope = provider.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();
            await repository.Create(dispatch);
            dispatch.DispatchStatus = "Acknowledged";
            dispatch.AcknowledgedOnUtc = DateTime.UtcNow;
            await repository.Update(dispatch);
        }
        using var readScope = provider.CreateScope();
        var saved = await readScope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>().GetById(dispatch.Id);
        Assert.Equal("Acknowledged", saved.DispatchStatus);
        Assert.Equal(dispatch.AcknowledgedOnUtc, saved.AcknowledgedOnUtc);
    }

    /// <summary>Routine and operational transitions share the same durable history contract.</summary>
    [Theory]
    [InlineData("TaskCompleted")]
    [InlineData("TaskRetryScheduled")]
    [InlineData("TaskTimedOut")]
    [InlineData("CompensationCompleted")]
    [InlineData("TaskRecovered")]
    public async Task LifecycleTransitionIsAlwaysDurable(string transitionType)
    {
        await using var provider = CreateProvider();
        var instanceId = Id.New();
        using (var scope = provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IExecutionTransitionRepository>().Create(new ExecutionTransition
            {
                Id = Id.New(), OrchestrationInstanceId = instanceId,
                TransitionType = transitionType, OccurredOnUtc = DateTime.UtcNow
            });
        using var readScope = provider.CreateScope();
        var saved = await readScope.ServiceProvider.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(instanceId);
        Assert.Equal(transitionType, Assert.Single(saved).TransitionType);
    }

    /// <summary>Batch and point reads include old embedded attempts without enabling a storage mode.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmbeddedLegacyAttemptHasConsistentPointBatchAndSummaryReads(bool compressed)
    {
        await using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RuntimeDbContext>();
        var task = new TaskExecution { Id = Id.New(), TaskKey = "legacy.task", Status = TaskExecutionStatus.WaitingResponse, LastAttemptNumber = 1 };
        var attempt = new TaskExecutionAttempt { Id = task.Id, TaskExecutionId = task.Id, DispatchId = task.Id, AttemptNumber = 1, Status = TaskExecutionStatus.WaitingResponse };
        var dispatch = new TaskDispatch { Id = task.Id, TaskExecutionAttemptId = task.Id, DispatchType = "Messaging", DispatchStatus = "Sent", CommandId = "legacy-command", Destination = "legacy.route" };
        StoreLegacyTransport(task, attempt, dispatch, compressed);
        db.TaskExecutions.Add(task);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repository = scope.ServiceProvider.GetRequiredService<ITaskExecutionAttemptRepository>();
        var batch = await ((ITaskExecutionAttemptBatchReader)repository).GetByTaskExecutionIds([task.Id]);
        var summaries = await ((ITaskExecutionAttemptSummaryBatchReader)repository).GetSummariesByTaskExecutionIds([task.Id]);
        Assert.Equal((await repository.GetById(task.Id)).Id, Assert.Single(batch).Id);
        Assert.Equal(task.Id, Assert.Single(summaries).DispatchId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqliteAttemptBatchesPreserveEmbeddedHistoryAlongsideCanonicalRetry(bool compressed)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var provider = CreateProvider(configureDbContext: options => options.UseSqlite(connection));
        var task = new TaskExecution { Id = Id.New(), TaskKey = "legacy.task", LastAttemptNumber = 2 };
        var retry = new TaskExecutionAttempt
        {
            Id = Id.New(), TaskExecutionId = task.Id, DispatchId = Id.New(), AttemptNumber = 2
        };
        var canonicalDispatch = new TaskDispatch
        {
            Id = Id.New(), TaskExecutionAttemptId = task.Id, DispatchType = "Messaging",
            Destination = "canonical.route", DispatchStatus = "Acknowledged"
        };
        StoreLegacyTransport(task,
            new TaskExecutionAttempt
            {
                Id = task.Id, TaskExecutionId = task.Id, DispatchId = task.Id, AttemptNumber = 1,
                ResponsePayload = JsonNode.Parse("""{"legacy":true}""")
            },
            new TaskDispatch
            {
                Id = task.Id, TaskExecutionAttemptId = task.Id, DispatchType = "Messaging",
                Destination = "legacy.route", DispatchStatus = "Acknowledged"
            },
            compressed);

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RuntimeDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.AddRange(task, retry, canonicalDispatch);
            await db.SaveChangesAsync();
        }

        using var readScope = provider.CreateScope();
        var repository = readScope.ServiceProvider.GetRequiredService<ITaskExecutionAttemptRepository>();
        var attempts = await ((ITaskExecutionAttemptBatchReader)repository).GetByTaskExecutionIds([task.Id]);
        var legacy = Assert.Single(attempts, attempt => attempt.Id == task.Id);
        Assert.True(legacy.ResponsePayload!["legacy"]!.GetValue<bool>());
        Assert.Equal(retry.DispatchId, Assert.Single(attempts, attempt => attempt.Id == retry.Id).DispatchId);

        var summaries = await ((ITaskExecutionAttemptSummaryBatchReader)repository).GetSummariesByTaskExecutionIds([task.Id]);
        Assert.Equal(2, summaries.Count);
        Assert.Equal(task.Id, Assert.Single(summaries, attempt => attempt.Id == task.Id).DispatchId);
        Assert.Equal(retry.DispatchId, Assert.Single(summaries, attempt => attempt.Id == retry.Id).DispatchId);
        Assert.All(summaries, attempt => Assert.Null(attempt.ResponsePayload));

        var dispatchReader = (ITaskDispatchBatchReader)readScope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();
        var dispatches = await dispatchReader.GetByAttemptIds([task.Id]);
        Assert.Equal(2, dispatches.Count);
        Assert.Equal("legacy.route", Assert.Single(dispatches, dispatch => dispatch.Id == task.Id).Destination);
        Assert.Equal("canonical.route", Assert.Single(dispatches, dispatch => dispatch.Id == canonicalDispatch.Id).Destination);
    }

    /// <summary>Old dispatches are visible through both batch lookup contracts.</summary>
    [Fact]
    public async Task EmbeddedLegacyDispatchAppearsInBatchReads()
    {
        await using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RuntimeDbContext>();
        var task = new TaskExecution { Id = Id.New(), TaskKey = "legacy.task", Status = TaskExecutionStatus.WaitingResponse, LastAttemptNumber = 1 };
        StoreLegacyTransport(task,
            new TaskExecutionAttempt { Id = task.Id, TaskExecutionId = task.Id, AttemptNumber = 1 },
            new TaskDispatch { Id = task.Id, TaskExecutionAttemptId = task.Id, DispatchType = "Messaging", DispatchStatus = "Sent", CommandId = "legacy-command", Destination = "legacy.route" });
        db.TaskExecutions.Add(task);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var reader = (ITaskDispatchBatchReader)scope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();
        Assert.Equal(task.Id, Assert.Single(await reader.GetByIds([task.Id])).Id);
        Assert.Equal(task.Id, Assert.Single(await reader.GetByAttemptIds([task.Id])).Id);
    }

    /// <summary>A quiesced relational migration retains identities and payloads and is idempotent.</summary>
    [Fact]
    public async Task LegacyTransportMigrationIsDurableAndIdempotentOnSqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var provider = CreateProvider(configureDbContext: options => options.UseSqlite(connection));
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RuntimeDbContext>();
        await db.Database.EnsureCreatedAsync();
        var now = DateTime.UtcNow;
        var artifact = RuntimeArtifact(new SemanticVersion(1, 0, 0), RuntimeOrchestrationArtifactStatus.Ready);
        var instance = Instance(artifact.Id, OrchestrationInstanceStatus.Running, now);
        var stage = new StageExecution { Id = Id.New(), OrchestrationInstanceId = instance.Id, StageKey = "migration.stage", Order = 1, Status = StageExecutionStatus.Running };
        var task = new TaskExecution
        {
            Id = Id.New(), OrchestrationInstanceId = instance.Id, StageExecutionId = stage.Id,
            TaskKey = "migration.task", TaskKind = TaskKind.Messaging, ExecutionMode = TaskExecutionMode.Sequential,
            Status = TaskExecutionStatus.Completed, LastAttemptNumber = 1
        };
        StoreLegacyTransport(task,
            new TaskExecutionAttempt { Id = task.Id, TaskExecutionId = task.Id, AttemptNumber = 1, Status = TaskExecutionStatus.Completed, ResponsePayload = JsonNode.Parse("""{"result":"retained"}""") },
            new TaskDispatch { Id = task.Id, TaskExecutionAttemptId = task.Id, DispatchType = "Messaging", Destination = "migration.route", DispatchStatus = "Acknowledged", CommandId = "migration-command" }, compressed: true);
        db.AddRange(artifact, instance, stage, task);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var processor = scope.ServiceProvider.GetRequiredService<IRuntimeTransportMigrationProcessor>();

        var first = await processor.MigrateQuiescedBatchAsync();
        var repeat = await processor.MigrateQuiescedBatchAsync();

        Assert.Equal(new RuntimeTransportMigrationResult(1, 1, 1, 1, 0), first);
        Assert.Equal(new RuntimeTransportMigrationResult(1, 0, 0, 0, 0), repeat);
        db.ChangeTracker.Clear();
        Assert.Equal("retained", (await db.TaskExecutionAttempts.SingleAsync()).ResponsePayload!["result"]!.GetValue<string>());
        Assert.Equal(task.Id, (await db.TaskDispatches.SingleAsync()).TaskExecutionAttemptId);
        var migratedTask = await db.TaskExecutions.SingleAsync();
        Assert.False(migratedTask.Metadata.ContainsKey("Runtime.Transport.Current"));
        Assert.True(migratedTask.Metadata.ContainsKey("Runtime.Transport.LegacyArchive"));
    }

    /// <summary>A damaged projection is reported without inventing rows or discarding its original data.</summary>
    [Fact]
    public async Task LegacyTransportMigrationPreservesUnresolvedProjection()
    {
        await using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RuntimeDbContext>();
        var task = new TaskExecution { Id = Id.New(), TaskKey = "damaged.legacy" };
        task.Metadata["Runtime.Transport.Current"] = JsonValue.Create("br1:invalid-compressed-projection");
        db.TaskExecutions.Add(task);
        await db.SaveChangesAsync();
        var result = await scope.ServiceProvider.GetRequiredService<IRuntimeTransportMigrationProcessor>().MigrateQuiescedBatchAsync();
        Assert.Equal(1, result.UnresolvedProjections);
        Assert.Empty(await db.TaskExecutionAttempts.ToArrayAsync());
        Assert.Empty(await db.TaskDispatches.ToArrayAsync());
        Assert.True(task.Metadata.ContainsKey("Runtime.Transport.Current"));
    }

    /// <summary>Canonical transport remains queryable before its acknowledged hot-state journal projects to SQL.</summary>
    [Fact]
    public async Task UnprojectedCanonicalTransportSupportsPointBatchAndCallbackReads()
    {
        var instance = Instance(Id.New(), OrchestrationInstanceStatus.Running, DateTime.UtcNow);
        var stage = new StageExecution { Id = Id.New(), OrchestrationInstanceId = instance.Id, StageKey = "hot.stage", Order = 1, Status = StageExecutionStatus.Running };
        var task = new TaskExecution { Id = Id.New(), OrchestrationInstanceId = instance.Id, StageExecutionId = stage.Id, TaskKey = "hot.task", Status = TaskExecutionStatus.WaitingResponse, LastAttemptNumber = 1 };
        var attempt = new TaskExecutionAttempt { Id = Id.New(), TaskExecutionId = task.Id, AttemptNumber = 1, Status = TaskExecutionStatus.WaitingResponse };
        var dispatch = new TaskDispatch { Id = Id.New(), TaskExecutionAttemptId = attempt.Id, DispatchType = "Messaging", Destination = "hot.route", DispatchStatus = "WaitingResponse" };
        attempt.DispatchId = dispatch.Id;
        var records = new[] { HotRecord(instance, instance.Id), HotRecord(stage, instance.Id), HotRecord(task, instance.Id), HotRecord(attempt, instance.Id), HotRecord(dispatch, instance.Id) };
        var hot = Substitute.For<IRuntimeHotStateStore>();
        hot.IsEnabled.Returns(true);
        hot.TryReadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(records.FirstOrDefault(record => record.EntityType == call.ArgAt<string>(0) && record.EntityId == call.ArgAt<string>(1))));
        hot.ReadByInstanceAsync(Arg.Any<string>(), instance.Id, Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyCollection<RuntimeHotStateRecord>>(records.Where(record => record.EntityType == call.ArgAt<string>(0)).ToArray()));
        hot.TryReadByIndexAsync(typeof(TaskDispatch).FullName!, "attempt", attempt.Id.ToString(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RuntimeHotStateRecord?>(records.Single(record => record.EntityId == dispatch.Id.ToString())));
        await using var provider = CreateProvider(hotState: hot);
        using var scope = provider.CreateScope();
        var attempts = scope.ServiceProvider.GetRequiredService<ITaskExecutionAttemptRepository>();
        var dispatches = scope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();

        Assert.Equal(attempt.Id, (await attempts.GetById(attempt.Id)).Id);
        Assert.Equal(attempt.Id, Assert.Single(await ((ITaskExecutionAttemptBatchReader)attempts).GetByTaskExecutionIds([task.Id])).Id);
        Assert.Equal(dispatch.Id, (await dispatches.GetById(dispatch.Id)).Id);
        Assert.Equal(dispatch.Id, Assert.Single(await ((ITaskDispatchBatchReader)dispatches).GetByIds([dispatch.Id])).Id);
        Assert.Equal(dispatch.Id, Assert.Single(await ((ITaskDispatchBatchReader)dispatches).GetByAttemptIds([attempt.Id])).Id);
        Assert.Equal(task.Id, (await ((ITaskDispatchExecutionStateReader)dispatches).GetExecutionState(dispatch.Id)).Task.Id);
        Assert.NotNull(await ((ITaskDispatchCallbackExecutionStateReader)dispatches).GetCallbackExecutionState(dispatch.Id));
        await Assert.ThrowsAsync<RuntimeStateConflictException>(() => ((ITaskDispatchIdentifiedCallbackExecutionStateReader)dispatches)
            .GetCallbackExecutionState(Id.New(), task.Id, dispatch.Id));
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<RuntimeDbContext>().TaskDispatches.ToArrayAsync());
    }

    /// <summary>Publication updates the entire unprojected graph through the store's fenced commit-and-release boundary.</summary>
    [Fact]
    public async Task UnprojectedPublicationCommitsTheWholeWaitingGraphUnderItsLease()
    {
        var instance = Instance(Id.New(), OrchestrationInstanceStatus.Running, DateTime.UtcNow);
        var stage = new StageExecution { Id = Id.New(), OrchestrationInstanceId = instance.Id, StageKey = "hot.stage", Order = 1, Status = StageExecutionStatus.Running };
        var task = new TaskExecution { Id = Id.New(), OrchestrationInstanceId = instance.Id, StageExecutionId = stage.Id, TaskKey = "hot.task", Status = TaskExecutionStatus.Running, LastAttemptNumber = 1 };
        var attempt = new TaskExecutionAttempt { Id = Id.New(), TaskExecutionId = task.Id, AttemptNumber = 1, Status = TaskExecutionStatus.Running };
        var dispatch = new TaskDispatch { Id = Id.New(), TaskExecutionAttemptId = attempt.Id, DispatchType = "Messaging", Destination = "hot.route", DispatchStatus = "Scheduled" };
        attempt.DispatchId = dispatch.Id;
        var records = new[] { HotRecord(instance, instance.Id), HotRecord(stage, instance.Id), HotRecord(task, instance.Id), HotRecord(attempt, instance.Id), HotRecord(dispatch, instance.Id) };
        var hot = Substitute.For<IRuntimeHotStateStore>();
        hot.IsEnabled.Returns(true);
        hot.TryReadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(records.FirstOrDefault(record => record.EntityType == call.ArgAt<string>(0) && record.EntityId == call.ArgAt<string>(1))));
        hot.TryAcquireLeaseAsync(instance.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        IReadOnlyCollection<RuntimeHotStateMutation>? committed = null;
        hot.CommitAndReleaseAsync(Arg.Any<IReadOnlyCollection<RuntimeHotStateMutation>>(), instance.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => { committed = call.ArgAt<IReadOnlyCollection<RuntimeHotStateMutation>>(0); return Task.FromResult(2L); });
        await using var provider = CreateProvider(hotState: hot);
        using var scope = provider.CreateScope();
        var publication = (ITaskDispatchAwaitedPublicationRepository)scope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();

        Assert.True(await publication.TryConfirmAwaitedPublication(dispatch.Id, task.Id, attempt.Id, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(1)));

        Assert.NotNull(committed);
        Assert.Equal(3, committed.Count);
        Assert.All(committed, mutation => Assert.Equal(instance.Id.ToString(), mutation.InstanceId));
        var dispatchMutation = Assert.Single(committed.Where(mutation => mutation.EntityType == typeof(TaskDispatch).FullName));
        using var payload = JsonDocument.Parse(dispatchMutation.Payload);
        Assert.Equal("WaitingResponse", payload.RootElement.GetProperty("dispatchStatus").GetString());
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<RuntimeDbContext>().TaskDispatches.ToArrayAsync());
    }

    /// <summary>An unprojected callback retains its first receipt and only matching cleanup clears the pending payload.</summary>
    [Fact]
    public async Task UnprojectedCallbackKeepsItsFirstReceiptUntilMatchingCleanup()
    {
        var instance = Instance(Id.New(), OrchestrationInstanceStatus.Running, DateTime.UtcNow);
        var stage = new StageExecution { Id = Id.New(), OrchestrationInstanceId = instance.Id, StageKey = "hot.stage", Order = 1, Status = StageExecutionStatus.Running };
        var task = new TaskExecution { Id = Id.New(), OrchestrationInstanceId = instance.Id, StageExecutionId = stage.Id, TaskKey = "hot.task", Status = TaskExecutionStatus.WaitingResponse, LastAttemptNumber = 1 };
        var attempt = new TaskExecutionAttempt { Id = Id.New(), TaskExecutionId = task.Id, AttemptNumber = 1, Status = TaskExecutionStatus.WaitingResponse };
        var dispatch = new TaskDispatch { Id = Id.New(), TaskExecutionAttemptId = attempt.Id, DispatchType = "Messaging", Destination = "hot.route", DispatchStatus = "WaitingResponse" };
        attempt.DispatchId = dispatch.Id;
        var records = new[] { HotRecord(instance, instance.Id), HotRecord(stage, instance.Id), HotRecord(task, instance.Id), HotRecord(attempt, instance.Id), HotRecord(dispatch, instance.Id) }
            .ToDictionary(record => record.EntityType + ":" + record.EntityId);
        var hot = Substitute.For<IRuntimeHotStateStore>();
        hot.IsEnabled.Returns(true);
        hot.TryReadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(records.GetValueOrDefault(call.ArgAt<string>(0) + ":" + call.ArgAt<string>(1))));
        hot.TryAcquireLeaseAsync(instance.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        hot.ReleaseLeaseAsync(instance.Id, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        hot.CommitAndReleaseAsync(Arg.Any<IReadOnlyCollection<RuntimeHotStateMutation>>(), instance.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                foreach (var mutation in call.ArgAt<IReadOnlyCollection<RuntimeHotStateMutation>>(0))
                    records[mutation.EntityType + ":" + mutation.EntityId] = new(mutation.EntityType, mutation.EntityId, mutation.InstanceId, mutation.Operation, mutation.Payload, 2);
                return Task.FromResult(2L);
            });
        await using var provider = CreateProvider(hotState: hot);
        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();
        var callbacks = (ITaskDispatchCallbackReceiptRepository)repository;
        var first = await callbacks.TryAcceptCallback(dispatch.Id, "first-receipt", "{\"original\":true}", DateTime.UtcNow);
        var duplicate = await callbacks.TryAcceptCallback(dispatch.Id, "second-receipt", "{\"replacement\":true}", DateTime.UtcNow);
        Assert.Equal("first-receipt", first.CallbackReceiptId);
        Assert.Equal("first-receipt", duplicate.CallbackReceiptId);
        Assert.Equal("{\"original\":true}", duplicate.PendingCallbackPayload);
        await callbacks.CompleteCallback(dispatch.Id, "wrong-receipt");
        Assert.True((await repository.GetById(dispatch.Id)).CallbackPending);
        await callbacks.CompleteCallback(dispatch.Id, "first-receipt");
        var completed = await repository.GetById(dispatch.Id);
        Assert.False(completed.CallbackPending);
        Assert.Null(completed.PendingCallbackPayload);
        Assert.Equal("first-receipt", completed.CallbackReceiptId);
        await hot.Received(2).CommitAndReleaseAsync(Arg.Any<IReadOnlyCollection<RuntimeHotStateMutation>>(), instance.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MigratedWaitingDispatchSupportsIdentifiedCallbackRead(bool compressed)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var provider = CreateProvider(configureDbContext: options => options.UseSqlite(connection));
        var artifact = RuntimeArtifact(new SemanticVersion(1, 0, 0), RuntimeOrchestrationArtifactStatus.Ready);
        var instance = Instance(artifact.Id, OrchestrationInstanceStatus.Running, DateTime.UtcNow);
        var stage = new StageExecution
        {
            Id = Id.New(), OrchestrationInstanceId = instance.Id, StageKey = "migration.stage",
            Order = 1, Status = StageExecutionStatus.Running
        };
        var task = new TaskExecution
        {
            Id = Id.New(), OrchestrationInstanceId = instance.Id, StageExecutionId = stage.Id,
            TaskKey = "migration.waiting", TaskKind = TaskKind.Messaging, AwaitResponse = true,
            Status = TaskExecutionStatus.WaitingResponse, LastAttemptNumber = 1
        };
        StoreLegacyTransport(task,
            new TaskExecutionAttempt
            {
                Id = task.Id, TaskExecutionId = task.Id, DispatchId = task.Id, AttemptNumber = 1,
                Status = TaskExecutionStatus.WaitingResponse
            },
            new TaskDispatch
            {
                Id = task.Id, TaskExecutionAttemptId = task.Id, DispatchType = "Messaging",
                Destination = "migration.route", DispatchStatus = "WaitingResponse", CommandId = "migration-wait"
            }, compressed);

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RuntimeDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.AddRange(artifact, instance, stage, task);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var migration = scope.ServiceProvider.GetRequiredService<IRuntimeTransportMigrationProcessor>();
            Assert.Equal(new RuntimeTransportMigrationResult(1, 1, 1, 1, 0), await migration.MigrateQuiescedBatchAsync());
            Assert.Equal(new RuntimeTransportMigrationResult(1, 0, 0, 0, 0), await migration.MigrateQuiescedBatchAsync());
        }

        using var readScope = provider.CreateScope();
        var repository = readScope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();
        Assert.Equal(task.Id, (await repository.GetById(task.Id)).Id);
        Assert.Equal(task.Id, (await ((ITaskDispatchExecutionStateReader)repository).GetExecutionState(task.Id)).Attempt.Id);

        var callbacks = (ITaskDispatchIdentifiedCallbackExecutionStateReader)repository;
        var callback = await callbacks.GetCallbackExecutionState(instance.Id, task.Id, task.Id);
        Assert.Equal(task.Id, callback.ExecutionState.Attempt.Id);
        Assert.Equal("WaitingResponse", callback.ExecutionState.Dispatch.DispatchStatus);
        Assert.Equal(task.Id, Assert.Single(callback.ExecutionGraph.StageTasks).Id);
        Assert.False(callback.ExecutionState.Task.Metadata.ContainsKey("Runtime.Transport.Current"));
        await Assert.ThrowsAsync<RuntimeStateConflictException>(() => callbacks.GetCallbackExecutionState(instance.Id, Id.New(), task.Id));
    }

    [Fact]
    public async Task CanonicalPublicationReceiptIsVisibleAcrossDispatchReadersAndDiagnostics()
    {
        var (hot, instance, dispatch) = CreateReceiptCapableHotDispatch();
        await using var provider = CreateProvider(hotState: hot);
        var publishedOnUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        using (var writeScope = provider.CreateScope())
        {
            var repository = writeScope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();
            await ((ITaskDispatchPublicationReceiptRepository)repository).RecordPublicationReceipt(dispatch.Id, publishedOnUtc);
        }

        using var readScope = provider.CreateScope();
        var services = readScope.ServiceProvider;
        var reader = services.GetRequiredService<ITaskDispatchRepository>();
        var execution = await ((ITaskDispatchExecutionStateReader)reader).GetExecutionState(dispatch.Id);
        var point = await reader.GetById(dispatch.Id);
        var batch = (ITaskDispatchBatchReader)reader;
        var byId = Assert.Single(await batch.GetByIds([dispatch.Id]));
        var byAttempt = Assert.Single(await batch.GetByAttemptIds([dispatch.TaskExecutionAttemptId]));
        var diagnostics = ActivatorUtilities.CreateInstance<RuntimeDiagnosticsReader>(services);
        var detail = await diagnostics.GetDetail(instance.Id.ToString());
        var diagnosticDispatch = Assert.Single(Assert.Single(detail.Tasks).Attempts).Dispatch;

        Assert.Equal(publishedOnUtc, execution.Dispatch.SentOnUtc);
        Assert.Equal(new DateTime?[] { publishedOnUtc, publishedOnUtc, publishedOnUtc, publishedOnUtc },
            new[] { point.SentOnUtc, byId.SentOnUtc, byAttempt.SentOnUtc, diagnosticDispatch.SentOnUtc });
        Assert.Equal("QueuePending", point.DispatchStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanonicalHotPublicationPersistsCompletedStatusAndPreservesFirstReceipt(bool insideActivation)
    {
        var (hot, instance, dispatch) = CreateReceiptCapableHotDispatch();
        var fences = (IRuntimeHotStateOptimisticGraphStore)hot;
        await using var provider = CreateProvider(hotState: hot);
        var publishedOnUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        using (var writeScope = provider.CreateScope())
        {
            var repository = writeScope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();
            var confirmation = (ITaskDispatchPublicationStateRepository)repository;
            await ((ITaskDispatchPublicationReceiptRepository)repository).RecordPublicationReceipt(dispatch.Id, publishedOnUtc);
            if (insideActivation)
            {
                var services = writeScope.ServiceProvider;
                var graph = await fences.ReadGraphFenceAsync(instance.Id);
                var lease = new OrchestrationInstanceLease(
                    instance.Id, "publication-activation", publishedOnUtc, publishedOnUtc.AddMinutes(1));
                using var activation = services.GetRequiredService<RuntimeMutationLeaseScope>().Enter(lease, graph);
                var unitOfWork = services.GetRequiredService<IRuntimeStorageUnitOfWork>();
                await using var transaction = await unitOfWork.BeginTransactionAsync();
                using (unitOfWork.DeferAutoSave())
                {
                    Assert.True(await confirmation.TryConfirmPublication(dispatch.Id, "Completed", publishedOnUtc.AddSeconds(1)));
                    await unitOfWork.SaveChanges();
                }
                await transaction.CommitAsync();
            }
            else
            {
                Assert.True(await confirmation.TryConfirmPublication(dispatch.Id, "Completed", publishedOnUtc.AddSeconds(1)));
            }
        }

        using var readScope = provider.CreateScope();
        var reader = readScope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();
        var stored = await reader.GetById(dispatch.Id);
        Assert.Equal("Completed", stored.DispatchStatus);
        Assert.Equal(publishedOnUtc, stored.SentOnUtc);
        Assert.Equal("callback-receipt", stored.CallbackReceiptId);
        Assert.True(stored.CallbackPending);
        Assert.False(await ((ITaskDispatchPublicationStateRepository)reader)
            .TryConfirmPublication(dispatch.Id, "WaitingResponse", publishedOnUtc.AddSeconds(2)));
        await fences.Received(1).CommitFencedAsync(Arg.Any<IReadOnlyCollection<RuntimeHotStateMutation>>(),
            instance.Id, 1, Arg.Any<CancellationToken>());
    }

    /// <summary>Legacy task cache reads project a receipt recorded after the task was cached.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedLegacyPublicationReceiptIsVisibleAcrossDispatchReaders(bool compressed)
    {
        var (hot, _, dispatch) = CreateReceiptCapableHotDispatch(embeddedLegacy: true, compressed: compressed);
        await using var provider = CreateProvider(hotState: hot);
        using var readScope = provider.CreateScope();
        var services = readScope.ServiceProvider;
        var db = services.GetRequiredService<RuntimeDbContext>();
        var task = await services.GetRequiredService<ITaskExecutionRepository>().GetById(dispatch.Id);
        db.TaskExecutions.Add(task);
        await db.SaveChangesAsync();
        Assert.True(task.Metadata.ContainsKey("Runtime.Transport.Current"));
        Assert.Null(dispatch.SentOnUtc);
        Assert.Empty(await db.TaskDispatches.ToArrayAsync());
        Assert.Null(await hot.TryReadAsync(typeof(TaskDispatch).FullName!, dispatch.Id.ToString()));

        var publishedOnUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        using (var writeScope = provider.CreateScope())
        {
            var writer = writeScope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>();
            await ((ITaskDispatchPublicationReceiptRepository)writer).RecordPublicationReceipt(dispatch.Id, publishedOnUtc);
        }
        Assert.Equal(publishedOnUtc,
            await ((IRuntimeHotStateDispatchReceiptStore)hot).TryReadDispatchPublicationAsync(dispatch.Id));

        var reader = services.GetRequiredService<ITaskDispatchRepository>();
        var point = await reader.GetById(dispatch.Id);
        var byAttempt = await reader.GetByAttemptId(dispatch.TaskExecutionAttemptId);
        var batch = (ITaskDispatchBatchReader)reader;
        var byIds = Assert.Single(await batch.GetByIds([dispatch.Id]));
        var byAttempts = Assert.Single(await batch.GetByAttemptIds([dispatch.TaskExecutionAttemptId]));
        var execution = await ((ITaskDispatchExecutionStateReader)reader).GetExecutionState(dispatch.Id);

        Assert.Equal(publishedOnUtc, byIds.SentOnUtc);
        Assert.Equal(publishedOnUtc, execution.Dispatch.SentOnUtc);
        Assert.Equal(new DateTime?[] { publishedOnUtc, publishedOnUtc, publishedOnUtc },
            new[] { point.SentOnUtc, byAttempt.SentOnUtc, byAttempts.SentOnUtc });
        Assert.Equal("QueuePending", point.DispatchStatus);
        Assert.Empty(await db.TaskDispatches.ToArrayAsync());
    }

    private static (IRuntimeHotStateStore Store, OrchestrationInstance Instance, TaskDispatch Dispatch) CreateReceiptCapableHotDispatch(
        bool embeddedLegacy = false, bool compressed = false)
    {
        var instance = Instance(Id.New(), OrchestrationInstanceStatus.Running, DateTime.UtcNow);
        var stage = new StageExecution
        {
            Id = Id.New(), OrchestrationInstanceId = instance.Id, StageKey = "hot.stage",
            Order = 1, Status = StageExecutionStatus.Running
        };
        var task = new TaskExecution
        {
            Id = Id.New(), OrchestrationInstanceId = instance.Id, StageExecutionId = stage.Id,
            TaskKey = "hot.task", Status = TaskExecutionStatus.Running, LastAttemptNumber = 1
        };
        var attempt = new TaskExecutionAttempt
        {
            Id = embeddedLegacy ? task.Id : Id.New(), TaskExecutionId = task.Id, AttemptNumber = 1, Status = TaskExecutionStatus.Running
        };
        var dispatch = new TaskDispatch
        {
            Id = embeddedLegacy ? task.Id : Id.New(), TaskExecutionAttemptId = attempt.Id, DispatchType = "Messaging",
            Destination = "hot.route", DispatchStatus = "QueuePending", CallbackReceiptId = "callback-receipt",
            CallbackPending = true
        };
        attempt.DispatchId = dispatch.Id;
        if (embeddedLegacy) StoreLegacyTransport(task, attempt, dispatch, compressed);
        var entities = embeddedLegacy ? new object[] { instance, stage, task }
            : new object[] { instance, stage, task, attempt, dispatch };
        var records = entities.Select(entity => HotRecord(entity, instance.Id))
            .ToDictionary(record => (record.EntityType, record.EntityId));
        var hot = Substitute.For<IRuntimeHotStateStore, IRuntimeHotStateDispatchReceiptStore, IRuntimeHotStateOptimisticGraphStore>();
        hot.IsEnabled.Returns(true);
        hot.TryReadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(records.GetValueOrDefault((call.ArgAt<string>(0), call.ArgAt<string>(1)))));
        hot.ReadByInstanceAsync(Arg.Any<string>(), instance.Id, Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyCollection<RuntimeHotStateRecord>>(records.Values
                .Where(record => record.EntityType == call.ArgAt<string>(0)).ToArray()));
        hot.TryReadByIndexAsync(typeof(TaskDispatch).FullName!, "attempt", attempt.Id.ToString(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(records.GetValueOrDefault((typeof(TaskDispatch).FullName!, dispatch.Id.ToString()))));
        long version = 1;
        var fences = (IRuntimeHotStateOptimisticGraphStore)hot;
        fences.ReadGraphFenceAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new RuntimeHotStateLeaseGraph(version, records.Values.ToArray(), true)));
        fences.CommitFencedAsync(Arg.Any<IReadOnlyCollection<RuntimeHotStateMutation>>(), instance.Id,
                Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Assert.Equal(version, call.Arg<long>());
                version++;
                foreach (var mutation in call.ArgAt<IReadOnlyCollection<RuntimeHotStateMutation>>(0))
                    records[(mutation.EntityType, mutation.EntityId)] = new(mutation.EntityType, mutation.EntityId,
                        mutation.InstanceId ?? instance.Id.ToString(), mutation.Operation, mutation.Payload, version);
                return Task.FromResult(version);
            });

        DateTime? firstPublication = null;
        var receipts = (IRuntimeHotStateDispatchReceiptStore)hot;
        receipts.RecordDispatchPublicationAsync(dispatch.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                firstPublication ??= call.Arg<DateTime>();
                return Task.CompletedTask;
            });
        receipts.TryReadDispatchPublicationAsync(dispatch.Id, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(firstPublication));

        return (hot, instance, dispatch);
    }

    private static RuntimeHotStateRecord HotRecord(object entity, Id instanceId)
    {
        var payload = JsonSerializer.SerializeToNode(entity, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        foreach (var property in entity.GetType().GetProperties())
            if (property.GetValue(entity) is Id id)
                payload[JsonNamingPolicy.CamelCase.ConvertName(property.Name)] = id.ToString();
        return new(entity.GetType().FullName!, entity.GetType().GetProperty("Id")!.GetValue(entity)!.ToString()!,
            instanceId.ToString(), RuntimeHotStateOperation.Upsert, payload.ToJsonString(), 1);
    }

    private static void StoreLegacyTransport(TaskExecution task, TaskExecutionAttempt attempt, TaskDispatch dispatch, bool compressed = false)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        var root = new JsonObject
        {
            ["attempt"] = JsonSerializer.SerializeToNode(attempt, options),
            ["dispatch"] = JsonSerializer.SerializeToNode(dispatch, options)
        };
        if (!compressed) { task.Metadata["Runtime.Transport.Current"] = root; return; }
        using var output = new MemoryStream();
        using (var compressor = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            compressor.Write(Encoding.UTF8.GetBytes(root.ToJsonString()));
        task.Metadata["Runtime.Transport.Current"] = JsonValue.Create("br1:" + Convert.ToBase64String(output.ToArray()));
    }
}
