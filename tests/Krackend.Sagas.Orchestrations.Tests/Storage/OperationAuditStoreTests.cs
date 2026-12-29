using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Infrastructure;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Security.Entities;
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

    [Fact]
    public async Task AuditFailureRollsBackBusinessWriteInSharedTransaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>().UseSqlite(connection).Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE AuditProbe (Id INTEGER PRIMARY KEY)");
        var unitOfWork = new EntityFrameworkControlPlaneUnitOfWork(db);
        var store = new EntityFrameworkOperationAuditStore(db);

        await Assert.ThrowsAsync<ArgumentException>(() => unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await db.Database.ExecuteSqlRawAsync("INSERT INTO AuditProbe (Id) VALUES (1)", token);
            await store.AppendAsync(CreateEvent("create") with { Actor = "web-ui" }, token);
        }));

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM AuditProbe";
        Assert.Equal(0L, (long)await command.ExecuteScalarAsync());
        Assert.True(await store.VerifyChainAsync());
    }

    [Fact]
    public async Task BusinessWriteAndAuditEventCommitTogether()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>().UseSqlite(connection).Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE AuditProbe (Id INTEGER PRIMARY KEY)");
        var unitOfWork = new EntityFrameworkControlPlaneUnitOfWork(db);
        var store = new EntityFrameworkOperationAuditStore(db);

        await unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await db.Database.ExecuteSqlRawAsync("INSERT INTO AuditProbe (Id) VALUES (1)", token);
            await store.AppendAsync(CreateEvent("create"), token);
        });

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM AuditProbe";
        Assert.Equal(1L, (long)await command.ExecuteScalarAsync());
        Assert.True(await store.VerifyChainAsync());
    }

    [Fact]
    public async Task TeamStateReferencesChangeWithPersistedTeamMetadata()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>().UseSqlite(connection).Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var id = new Id(Ulid.NewUlid());
        db.Teams.Add(new TeamEntity { Id = id, Key = "operators", DisplayName = "Operators",
            IsActive = true, CreatedOnUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var references = new EntityFrameworkOperationAuditResourceReferenceProvider(db);
        var before = await references.ReadAsync("teams", id.ToString());

        var team = await db.Teams.SingleAsync();
        team.DisplayName = "Platform Operators";
        await db.SaveChangesAsync();
        var after = await references.ReadAsync("teams", id.ToString());

        Assert.StartsWith("sha256:", before.Fingerprint);
        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
        Assert.Null(after.VersionId);
        Assert.Null(after.ArtifactId);
    }

    [Fact]
    public async Task RemovedTeamMemberHasNoAfterReference()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>().UseSqlite(connection).Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var teamId = new Id(Ulid.NewUlid());
        var memberId = new Id(Ulid.NewUlid());
        db.Teams.Add(new TeamEntity { Id = teamId, Key = "operators", DisplayName = "Operators",
            CreatedOnUtc = DateTime.UtcNow });
        db.TeamMembers.Add(new TeamMemberEntity { Id = memberId, TeamId = teamId,
            ExternalUserId = "operator-42", CreatedOnUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var references = new EntityFrameworkOperationAuditResourceReferenceProvider(db);
        var resourceId = $"{teamId}/operator-42";
        var before = await references.ReadAsync("members", resourceId);

        var member = await db.TeamMembers.SingleAsync();
        db.TeamMembers.Remove(member);
        await db.SaveChangesAsync();
        var after = await references.ReadAsync("members", resourceId);

        Assert.StartsWith("sha256:", before.Fingerprint);
        Assert.Null(after);
    }

    private static OperationAuditEvent CreateEvent(string action)
        => new("operator-42", action, "OrchestrationVersion", "version-1", "draft", "review", "version-1", null,
            "succeeded", Guid.NewGuid(), DateTime.UtcNow);
}
