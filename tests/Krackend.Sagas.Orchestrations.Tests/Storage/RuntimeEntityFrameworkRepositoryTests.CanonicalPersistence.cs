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
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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
