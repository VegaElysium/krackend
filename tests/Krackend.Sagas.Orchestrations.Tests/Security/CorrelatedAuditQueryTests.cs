using Krackend.Sagas.Orchestrations.ControlPlane.Api.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.Security;

/// <summary>Verifies bounded audit correlation and the optional identity source.</summary>
public sealed class CorrelatedAuditQueryTests
{
    [Fact]
    public async Task QueryReturnsOnlyOperationEventsWithoutIdentitySource()
    {
        var correlation = Guid.NewGuid();
        var store = Store(new OperationAuditEvent("operator-1", "edit", "Team", "team-1", null, null,
            null, null, "succeeded", correlation, DateTime.UtcNow));

        var result = await new CorrelatedAuditQuery(store).ReadAsync(actorId: "operator-1");

        var entry = Assert.Single(result);
        Assert.Equal("operation", entry.Stream);
        Assert.Equal("operator-1", entry.ActorId);
        Assert.Equal(correlation, entry.CorrelationId);
        Assert.Equal("team-1", entry.ResourceId);
    }

    [Fact]
    public async Task QueryCorrelatesIdentityAndOperationWithoutExportingSourceMetadata()
    {
        var correlation = Guid.NewGuid();
        var store = Store(new OperationAuditEvent("operator-1", "edit", "Team", "team-1", null, null,
            null, null, "succeeded", correlation, DateTime.UtcNow));
        var identity = Substitute.For<IIdentityAuditSource>();
        identity.ReadRecentAsync(100, Arg.Any<CancellationToken>()).Returns(new IdentityAuditEntry[]
        {
            new("operator-1", correlation, "SignInSucceeded", "succeeded", DateTimeOffset.UtcNow),
            new("operator-2", Guid.NewGuid(), "SignedOut", "succeeded", DateTimeOffset.UtcNow)
        });

        var result = await new CorrelatedAuditQuery(store, identity).ReadAsync(
            actorId: "operator-1", correlationId: correlation);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, entry => entry.Stream == "identity");
        Assert.Contains(result, entry => entry.Stream == "operation");
        Assert.DoesNotContain("Metadata", string.Join(',', typeof(CorrelatedAuditEntry).GetProperties().Select(x => x.Name)));
        Assert.DoesNotContain("Payload", string.Join(',', typeof(CorrelatedAuditEntry).GetProperties().Select(x => x.Name)));
    }

    [Fact]
    public async Task QueryRejectsUnboundedOrInvalidFilters()
    {
        var query = new CorrelatedAuditQuery(Store());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => query.ReadAsync(take: 101));
        await Assert.ThrowsAsync<ArgumentException>(() => query.ReadAsync(actorId: "bad\nactor"));
        await Assert.ThrowsAsync<ArgumentException>(() => query.ReadAsync(correlationId: Guid.Empty));
    }

    [Fact]
    public void HttpCorrelationUsesHostIdAndReusesItWithinRequest()
    {
        var expected = Guid.NewGuid();
        var http = new DefaultHttpContext();
        http.Request.Headers["X-Correlation-Id"] = expected.ToString("N");
        var resolver = new OperationAuditCorrelation();

        Assert.Equal(expected, resolver.Resolve(http));
        http.Request.Headers["X-Correlation-Id"] = Guid.NewGuid().ToString("D");
        Assert.Equal(expected, resolver.Resolve(http));
        Assert.Equal(expected.ToString("D"), http.Response.Headers["X-Correlation-Id"]);
    }

    private static IOperationAuditStore Store(params OperationAuditEvent[] events)
    {
        var store = Substitute.For<IOperationAuditStore>();
        store.ReadRecentAsync(100, Arg.Any<CancellationToken>()).Returns(events
            .Select((auditEvent, index) => new OperationAuditRecord(index + 1, auditEvent, "", ""))
            .ToArray());
        return store;
    }
}
