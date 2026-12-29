using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Krackend.Sagas.Orchestrations.Tests.Storage;

/// <summary>Verifies durable audit records and detection of changed or missing events.</summary>
public sealed class OperationAuditStoreTests
{
    [Fact]
    public async Task AppendedEventsCanBeReadAndVerifiedFromANewContext()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>().UseSqlite(connection).Options;
        await using (var db = new ControlPlaneDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            var store = new EntityFrameworkOperationAuditStore(db);
            var first = await store.AppendAsync(CreateEvent("create"));
            var second = await store.AppendAsync(CreateEvent("approve"));
            Assert.Equal(first.Hash, second.PreviousHash);
        }

        await using var reopened = new ControlPlaneDbContext(options);
        var reader = new EntityFrameworkOperationAuditStore(reopened);
        Assert.True(await reader.VerifyChainAsync());
        Assert.Equal(["approve", "create"], (await reader.ReadRecentAsync(2)).Select(x => x.Event.Action));
    }

    [Fact]
    public async Task ChangedEventIsDetectedAndTrackedUpdateIsRejected()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>().UseSqlite(connection).Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var store = new EntityFrameworkOperationAuditStore(db);
        await store.AppendAsync(CreateEvent("submit"));
        await db.Database.ExecuteSqlRawAsync("UPDATE OperationAuditEvents SET Payload = 'changed' WHERE Sequence = 1");
        Assert.False(await store.VerifyChainAsync());
    }

    [Fact]
    public async Task PlaceholderActorIsRejected()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>().UseSqlite(connection).Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var store = new EntityFrameworkOperationAuditStore(db);
        await Assert.ThrowsAsync<ArgumentException>(() => store.AppendAsync(CreateEvent("create") with { Actor = "web-ui" }));
        Assert.True(await store.VerifyChainAsync());
    }

    private static OperationAuditEvent CreateEvent(string action)
        => new("operator-42", action, "OrchestrationVersion", "version-1", "draft", "review", "version-1", null,
            "succeeded", Guid.NewGuid(), DateTime.UtcNow);
}
