using Krackend.Sagas.Orchestrations.WolfAuth;
using NSubstitute;
using WolfAuth;

namespace Krackend.Sagas.Orchestrations.Tests.Security;

/// <summary>Verifies the optional WolfAuth adapter exports only correlated allowlisted fields.</summary>
public sealed class WolfAuthIdentityAuditSourceTests
{
    [Fact]
    public async Task AdapterOmitsMetadataMessagesAndUncorrelatedRecords()
    {
        var correlation = Guid.NewGuid();
        var store = Substitute.For<IWolfAuthAuditStore>();
        store.GetRecentAsync(1000, Arg.Any<CancellationToken>()).Returns(new WolfAuthAuditRecord[]
        {
            new()
            {
                Action = WolfAuthAuditAction.SubjectProvisioned,
                ActorSubjectId = new WolfAuthSubjectId("subject-1"),
                Message = "private-message",
                Metadata = new Dictionary<string, string>
                {
                    ["correlationId"] = correlation.ToString("N"),
                    ["credential"] = "private-credential"
                }
            },
            new()
            {
                Action = WolfAuthAuditAction.SubjectDeactivated,
                Metadata = new Dictionary<string, string>()
            }
        });

        var result = await new WolfAuthIdentityAuditSource(store).ReadRecentAsync(100);

        var entry = Assert.Single(result);
        Assert.Equal("subject-1", entry.ActorId);
        Assert.Equal(correlation, entry.CorrelationId);
        Assert.Equal("SubjectProvisioned", entry.Action);
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
    }
}
