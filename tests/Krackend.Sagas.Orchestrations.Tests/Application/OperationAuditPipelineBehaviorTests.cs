using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.Application;

/// <summary>Verifies direct command audit attribution and HTTP deduplication.</summary>
public sealed class OperationAuditPipelineBehaviorTests
{
    [Fact]
    public async Task DirectReviewCommandRecordsItsExplicitActor()
    {
        var store = Substitute.For<IOperationAuditStore>();
        var behavior = new OperationAuditPipelineBehavior<ApproveOrchestrationVersionReviewCommand, bool>(store);

        var result = await behavior.Handle(new ApproveOrchestrationVersionReviewCommand("review-1", "operator-42"),
            _ => Task.FromResult(true), CancellationToken.None);

        Assert.True(result);
        var call = Assert.Single(store.ReceivedCalls());
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("operator-42", auditEvent.Actor);
        Assert.Equal("approve", auditEvent.Action);
        Assert.Equal("review-1", auditEvent.ResourceId);
        Assert.Equal("succeeded", auditEvent.Result);
    }

    [Fact]
    public async Task HttpPrincipalOverridesSubmittedActorWhenNoBoundaryFilterRuns()
    {
        var store = Substitute.For<IOperationAuditStore>();
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "trusted-operator")], "host"))
        };
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(http);
        var behavior = new OperationAuditPipelineBehavior<ApproveOrchestrationVersionReviewCommand, bool>(store, accessor);

        await behavior.Handle(new ApproveOrchestrationVersionReviewCommand("review-1", "forged"),
            _ => Task.FromResult(false), CancellationToken.None);

        var call = Assert.Single(store.ReceivedCalls());
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("trusted-operator", auditEvent.Actor);
        Assert.Equal("failed", auditEvent.Result);
    }

    [Fact]
    public async Task HttpBoundaryPreventsDuplicateOperationEvents()
    {
        var store = Substitute.For<IOperationAuditStore>();
        var http = new DefaultHttpContext();
        http.Items["Krackend.ControlPlane.OperationAuditBoundary"] = true;
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(http);
        var behavior = new OperationAuditPipelineBehavior<ApproveOrchestrationVersionReviewCommand, bool>(store, accessor);

        var result = await behavior.Handle(new ApproveOrchestrationVersionReviewCommand("review-1", "operator-42"),
            _ => Task.FromResult(true), CancellationToken.None);

        Assert.True(result);
        Assert.Empty(store.ReceivedCalls());
    }

    [Fact]
    public async Task UnattributedDirectCommandIsRejectedBeforeMutation()
    {
        var store = Substitute.For<IOperationAuditStore>();
        var behavior = new OperationAuditPipelineBehavior<ApproveOrchestrationVersionReviewCommand, bool>(store);
        var invoked = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => behavior.Handle(
            new ApproveOrchestrationVersionReviewCommand("review-1", "web-ui"),
            _ => { invoked = true; return Task.FromResult(true); }, CancellationToken.None));

        Assert.False(invoked);
        Assert.Empty(store.ReceivedCalls());
    }
}
