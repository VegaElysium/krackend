using System.Net;
using System.Text.Json;
using Krackend.Sagas.Orchestrations.Abstractions.Distribution;
using Krackend.Sagas.Orchestrations.Abstractions.Distribution.Security;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using NSubstitute;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Core;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Enums;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Storage;
using Krackend.Sagas.Orchestrations.Tests.SchemaRegistry;

namespace Krackend.Sagas.Orchestrations.Tests.Distribution;

public sealed class ArtifactDeliveryApplicationServiceTests
{
    [Fact]
    public async Task DirectPushRecordsTheResultAndArtifact()
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        var store = Substitute.For<IOperationAuditStore>();
        var service = CreateService(state, auditWriter: new ControlPlaneOperationAuditWriter(store));

        var result = await service.Push(state.Target.Id.ToString(), "operator-7");

        var calls = store.ReceivedCalls().ToArray();
        Assert.Equal(2, calls.Length);
        var attempt = Assert.IsType<OperationAuditEvent>(calls[0].GetArguments()[0]);
        Assert.Equal("attempted", attempt.Result);
        var auditEvent = Assert.IsType<OperationAuditEvent>(calls[1].GetArguments()[0]);
        Assert.Equal(attempt.CorrelationId, auditEvent.CorrelationId);
        Assert.Equal("operator-7", auditEvent.Actor);
        Assert.Equal("push", auditEvent.Action);
        Assert.Equal(state.Target.Id.ToString(), auditEvent.ResourceId);
        Assert.Equal(result.ArtifactId, auditEvent.ArtifactId);
        Assert.Equal(result.Succeeded ? "succeeded" : "failed", auditEvent.Result);
    }

    [Fact]
    public async Task UnattributedDirectPushIsRejectedBeforeDelivery()
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        var store = Substitute.For<IOperationAuditStore>();
        var service = CreateService(state, auditWriter: new ControlPlaneOperationAuditWriter(store));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Push(state.Target.Id.ToString()));

        Assert.Empty(store.ReceivedCalls());
    }

    [Fact]
    public async Task PullPreservesOriginalReleaseActorAndTimestampAcrossReads()
    {
        var state = CreateState(DistributionMode.HybridSync);
        var service = CreateService(state);

        var first = await service.GetForPull(state.Node.Id.ToString(), state.Target.Id.ToString());
        var second = await service.GetForPull(state.Node.Id.ToString(), state.Target.Id.ToString());

        Assert.Equal(state.Release.RequestedBy, first.PromotedBy);
        Assert.Equal(state.Release.CreatedAtUtc, first.PromotedOnUtc);
        Assert.Equal(first.PromotedBy, second.PromotedBy);
        Assert.Equal(first.PromotedOnUtc, second.PromotedOnUtc);
    }

    [Fact]
    public async Task PullRejectsReleaseProvenanceFromAnotherArtifact()
    {
        var state = CreateState(DistributionMode.HybridSync);
        state.Release.ArtifactId = Id.New();

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService(state)
            .GetForPull(state.Node.Id.ToString(), state.Target.Id.ToString()));
    }

    [Fact]
    public async Task LegacyTargetWithoutReleaseDoesNotInventAnActorOrTimestamp()
    {
        var state = CreateState(DistributionMode.HybridSync);
        state.Target.ReleaseId = null;

        var package = await CreateService(state).GetForPull(state.Node.Id.ToString(), state.Target.Id.ToString());

        Assert.Empty(package.PromotedBy);
        Assert.Equal(default, package.PromotedOnUtc);
    }

    [Fact]
    public async Task PushMakesPullOnlyTargetsAvailableWithoutCallingRuntime()
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        var service = CreateService(state);

        var result = await service.Push(state.Target.Id.ToString(), "tester");

        Assert.True(result.Succeeded);
        Assert.Equal("AvailableForPull", result.Status);
        Assert.Equal(ReleaseTargetStatus.AvailableForPull, state.Target.Status);
        Assert.NotNull(state.Target.AvailableAtUtc);
        var attempt = Assert.Single(state.Attempts);
        Assert.Equal("MakeAvailableForPull", attempt.Action);
        Assert.Equal("tester", attempt.InitiatedBy);
        Assert.Equal(state.Target.Id, attempt.ReleaseTargetId);
        Assert.True(attempt.Succeeded);
        Assert.True(attempt.FinishedAtUtc >= attempt.StartedAtUtc);
        Assert.Empty(attempt.ExternalReference);
        Assert.NotEqual(state.Release.RequestedBy, attempt.InitiatedBy);
        var recorded = Assert.Single(await new ReleaseTargetApplicationService(state.ReleaseTargets).GetAttempts(state.Target.Id.ToString()));
        Assert.Equal("tester", recorded.InitiatedBy);
        Assert.Equal("MakeAvailableForPull", recorded.Action);
    }

    [Fact]
    public async Task RepeatedPullAvailabilityRequestsRecordEachInitiatorWithoutChangingOriginalAvailability()
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        var service = CreateService(state);

        await service.Push(state.Target.Id.ToString(), "first-operator");
        var availableAt = state.Target.AvailableAtUtc;
        await service.Push(state.Target.Id.ToString(), "second-operator");

        Assert.Equal(availableAt, state.Target.AvailableAtUtc);
        Assert.Equal(["first-operator", "second-operator"], state.Attempts.Select(attempt => attempt.InitiatedBy));
        Assert.All(state.Attempts, attempt => Assert.Equal("MakeAvailableForPull", attempt.Action));
        Assert.False(state.Artifact.IsPublished);
    }

    [Theory]
    [InlineData("storage")]
    [InlineData("unsupported")]
    [InlineData("cancelled")]
    public async Task PullAvailabilityFailureDoesNotFallbackToIndependentTargetOrFailureAttemptWrites(string failure)
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        state.AtomicFailure = failure switch
        {
            "unsupported" => new NotSupportedException("Atomic provider missing"),
            "cancelled" => new OperationCanceledException(),
            _ => new InvalidOperationException("Attempt insert interrupted")
        };
        await Assert.ThrowsAsync(state.AtomicFailure.GetType(), () => CreateService(state).Push(state.Target.Id.ToString(), "operator"));
        Assert.Equal(ReleaseTargetStatus.Pending, state.Target.Status);
        Assert.Null(state.Target.AvailableAtUtc);
        Assert.Empty(state.Attempts);
        Assert.Equal(0, state.LegacyWrites);
        Assert.False(state.Artifact.IsPublished);
    }

    [Fact]
    public async Task PushMarksAlreadyActivatedTargetsAsPublished()
    {
        var state = CreateState(DistributionMode.DesignPublishesToRuntime);
        state.Target.Status = ReleaseTargetStatus.Activated;
        state.Target.ActivationStatus = ActivationStatus.Activated;
        state.Target.RuntimeVersionApplied = "runtime-artifact-1";
        var service = CreateService(state);

        var result = await service.Push(state.Target.Id.ToString(), "tester");

        Assert.True(result.Succeeded);
        Assert.Equal("Activated", result.Status);
        Assert.True(state.Artifact.IsPublished);
        Assert.Equal(ReleaseStatus.Completed, state.ReleaseStatus);
    }

    [Fact]
    public async Task PushSendsAuthenticatedPackageAndMarksReadyRuntimeAsActivated()
    {
        var state = CreateState(DistributionMode.DesignPublishesToRuntime);
        var handler = new RecordingHttpMessageHandler(_ => RecordingHttpMessageHandler.Json(JsonSerializer.Serialize(new RuntimeArtifactDeploymentResult
        {
            Accepted = true,
            RuntimeArtifactId = "runtime-artifact-1",
            Status = "Ready",
            Message = "ready"
        })));
        var service = CreateService(state, handler);

        var result = await service.Push(state.Target.Id.ToString(), "tester");

        Assert.True(result.Succeeded);
        Assert.Equal("Activated", result.Status);
        Assert.Equal("runtime-artifact-1", result.ExternalReference);
        Assert.Equal(new Uri("https://runtime.local/runtime/artifacts/deploy"), handler.RequestUri);
        Assert.Equal("Bearer", handler.LastAuthorizationScheme);
        var delivered = JsonSerializer.Deserialize<RuntimeArtifactDeliveryPackage>(handler.LastRequestBody);
        Assert.NotNull(delivered);
        Assert.Equal(state.Target.ReleaseId!.Value.ToString(), delivered.ReleaseId);
        Assert.Equal(state.Target.RolloutGroup, delivered.ReleaseStrategy);
        Assert.Equal(ReleaseTargetStatus.Activated, state.Target.Status);
        Assert.Equal(ActivationStatus.Activated, state.Target.ActivationStatus);
        Assert.True(state.Artifact.IsPublished);
        Assert.Single(state.Attempts);
        Assert.True(state.Attempts.Single().Succeeded);
    }

    [Fact]
    public async Task PushDeliversCompactLifecycleArtifactsWithoutExpandingTheirPayload()
    {
        var state = CreateState(DistributionMode.DesignPublishesToRuntime);
        state.Artifact.ArtifactType = "orchestration-version.deprecated";
        state.Artifact.Payload = """
            {"artifactKind":"orchestration-version-lifecycle","operation":"deprecate","orchestrationDefinitionKey":"sales.sale.created"}
            """;
        var handler = new RecordingHttpMessageHandler(_ => RecordingHttpMessageHandler.Json(JsonSerializer.Serialize(new RuntimeArtifactDeploymentResult
        {
            Accepted = true,
            RuntimeArtifactId = "runtime-artifact-1",
            Status = "Ready"
        })));
        var service = CreateService(state, handler);

        var result = await service.Push(state.Target.Id.ToString(), "tester");

        Assert.True(result.Succeeded);
        var delivered = JsonSerializer.Deserialize<RuntimeArtifactDeliveryPackage>(handler.LastRequestBody);
        Assert.NotNull(delivered);
        Assert.Equal("orchestration-version.deprecated", delivered!.ArtifactType);
        Assert.Equal(state.Artifact.Payload, delivered.PayloadJson);
        Assert.Equal("sales.sale.created", delivered.OrchestrationDefinitionKey);
    }

    [Theory]
    [InlineData("orchestration-version.archived", ReleaseTargetStatus.Activated)]
    [InlineData("orchestration-version.new", ReleaseTargetStatus.Delivered)]
    public async Task PushRecognizesRetiredOnlyForArchiveArtifacts(string artifactType, ReleaseTargetStatus expectedStatus)
    {
        var state = CreateState(DistributionMode.DesignPublishesToRuntime);
        state.Artifact.ArtifactType = artifactType;
        var handler = new RecordingHttpMessageHandler(_ => RecordingHttpMessageHandler.Json(JsonSerializer.Serialize(new RuntimeArtifactDeploymentResult
        {
            Accepted = true, RuntimeArtifactId = "runtime-artifact-1", Status = "Retired"
        })));

        var result = await CreateService(state, handler).Push(state.Target.Id.ToString(), "tester");

        Assert.True(result.Succeeded);
        Assert.Equal(expectedStatus, state.Target.Status);
        Assert.Equal(expectedStatus == ReleaseTargetStatus.Activated, state.Artifact.IsPublished);
    }

    [Fact]
    public async Task PushMarksAcceptedRuntimeAsDeliveredWhileActivationContinues()
    {
        var state = CreateState(DistributionMode.DesignPublishesToRuntime);
        var handler = new RecordingHttpMessageHandler(_ => RecordingHttpMessageHandler.Json(JsonSerializer.Serialize(new RuntimeArtifactDeploymentResult
        {
            Accepted = true,
            RuntimeArtifactId = "runtime-artifact-1",
            Status = "Pending",
            Message = "accepted"
        })));
        var service = CreateService(state, handler);

        var result = await service.Push(state.Target.Id.ToString(), "tester");

        Assert.True(result.Succeeded);
        Assert.Equal("Delivered", result.Status);
        Assert.Equal(ReleaseTargetStatus.Delivered, state.Target.Status);
        Assert.Equal(ActivationStatus.Activating, state.Target.ActivationStatus);
        Assert.Null(state.Target.ActivatedAtUtc);
        Assert.False(state.Artifact.IsPublished);
        Assert.Equal(ReleaseStatus.Completed, state.ReleaseStatus);
    }

    [Fact]
    public async Task PushFailsVisiblyButKeepsPullFallbackForHybridNodesWhenRuntimeRejectsPackage()
    {
        var state = CreateState(DistributionMode.HybridSync);
        var handler = new RecordingHttpMessageHandler(_ => RecordingHttpMessageHandler.Json("Runtime rejected", HttpStatusCode.BadRequest));
        var service = CreateService(state, handler);

        var result = await service.Push(state.Target.Id.ToString(), "tester");

        Assert.False(result.Succeeded);
        Assert.Equal("Failed", result.Status);
        Assert.Equal(ReleaseTargetStatus.Failed, state.Target.Status);
        Assert.Equal(ActivationStatus.ActivationFailed, state.Target.ActivationStatus);
        Assert.NotNull(state.Target.AvailableAtUtc);
        Assert.Equal(ReleaseStatus.Failed, state.ReleaseStatus);
        Assert.Contains("Runtime rejected", state.Target.FailureReason, StringComparison.Ordinal);
        Assert.Single(state.Attempts);
        Assert.False(state.Attempts.Single().Succeeded);

        var fallbackPackage = await service.GetForPull(state.Node.Id.ToString(), state.Target.Id.ToString());
        Assert.Equal(state.Target.Id.ToString(), fallbackPackage.ReleaseTargetId);
    }

    [Fact]
    public async Task PushMarksPushOnlyTargetFailedWhenRuntimeCannotAcceptPackage()
    {
        var state = CreateState(DistributionMode.DesignPublishesToRuntime);
        var handler = new RecordingHttpMessageHandler(_ => RecordingHttpMessageHandler.Json("""{"accepted":false,"message":"not ready"}"""));
        var service = CreateService(state, handler);

        var result = await service.Push(state.Target.Id.ToString(), "tester");

        Assert.False(result.Succeeded);
        Assert.Equal("Failed", result.Status);
        Assert.Equal(ReleaseTargetStatus.Failed, state.Target.Status);
        Assert.Equal(ReleaseStatus.Failed, state.ReleaseStatus);
        Assert.Contains("not ready", state.Target.FailureReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ConnectionCredentialStatus.Missing, "https://runtime.local", "outbound credential")]
    [InlineData(ConnectionCredentialStatus.Active, "", "endpoint base URI")]
    public async Task PushMarksPushOnlyTargetFailedWhenRuntimeNodeCannotBeCalled(
        ConnectionCredentialStatus outboundStatus,
        string endpoint,
        string expectedMessage)
    {
        var state = CreateState(DistributionMode.DesignPublishesToRuntime);
        state.Node.OutboundCredentialStatus = outboundStatus;
        state.Node.EndpointBaseUri = endpoint;
        var service = CreateService(state);

        var result = await service.Push(state.Target.Id.ToString(), "tester");

        Assert.False(result.Succeeded);
        Assert.Equal("Failed", result.Status);
        Assert.Equal(ReleaseTargetStatus.Failed, state.Target.Status);
        Assert.Equal(ReleaseStatus.Failed, state.ReleaseStatus);
        Assert.Contains(expectedMessage, result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(state.Attempts);
        Assert.False(state.Attempts.Single().Succeeded);
    }

    [Theory]
    [InlineData(RuntimeNodeStatus.Pending, false, "not enabled")]
    [InlineData(RuntimeNodeStatus.Enabled, true, "was deleted")]
    public async Task PushMarksTargetFailedWhenRuntimeNodeCannotDistribute(
        RuntimeNodeStatus status,
        bool isDeleted,
        string expectedMessage)
    {
        var state = CreateState(DistributionMode.DesignPublishesToRuntime);
        state.Node.Status = status;
        state.Node.IsDeleted = isDeleted;
        var service = CreateService(state);

        var result = await service.Push(state.Target.Id.ToString(), "tester");

        Assert.False(result.Succeeded);
        Assert.Equal("Failed", result.Status);
        Assert.Contains(expectedMessage, result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ReleaseStatus.Failed, state.ReleaseStatus);
    }

    [Fact]
    public async Task PullQueriesPromotePendingTargetsAndRejectInvalidTargets()
    {
        var state = CreateState(DistributionMode.HybridSync);
        var service = CreateService(state);

        var pending = await service.GetPendingForPull(state.Node.Id.ToString());
        var package = await service.GetForPull(state.Node.Id.ToString(), state.Target.Id.ToString());

        Assert.Single(pending);
        Assert.Equal(state.Target.Id.ToString(), package.ReleaseTargetId);
        Assert.Equal(ReleaseTargetStatus.AvailableForPull, state.Target.Status);

        var otherNode = RuntimeNode(DistributionMode.HybridSync);
        state.Nodes[otherNode.Id] = otherNode;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetForPull(otherNode.Id.ToString(), state.Target.Id.ToString()));

        state.Node.DistributionMode = DistributionMode.DesignPublishesToRuntime;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPendingForPull(state.Node.Id.ToString()));
    }

    [Fact]
    public async Task GetForPullPromotesPendingTargetBeforeBuildingPackage()
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        var service = CreateService(state);

        var package = await service.GetForPull(state.Node.Id.ToString(), state.Target.Id.ToString());

        Assert.Equal(state.Target.Id.ToString(), package.ReleaseTargetId);
        Assert.Equal(ReleaseTargetStatus.AvailableForPull, state.Target.Status);
        Assert.NotNull(state.Target.AvailableAtUtc);
    }

    [Fact]
    public async Task GetPendingForPullSkipsPushScheduledTargetsWhenNodeIsNotHybrid()
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        state.Target.Status = ReleaseTargetStatus.PushScheduled;
        var service = CreateService(state);

        var pending = await service.GetPendingForPull(state.Node.Id.ToString());

        Assert.Empty(pending);
        Assert.Equal(ReleaseTargetStatus.PushScheduled, state.Target.Status);
        Assert.Null(state.Target.AvailableAtUtc);
    }

    [Theory]
    [InlineData(DistributionMode.HybridSync, true)]
    [InlineData(DistributionMode.RuntimeFetchesFromDesign, false)]
    public async Task PendingPageIncludesOnlyEligibleTargetsAndOmitsPayload(DistributionMode mode, bool included)
    {
        var state = CreateState(mode);
        state.Target.Status = ReleaseTargetStatus.PushScheduled;
        var page = await CreateService(state).GetPendingForPullPage(state.Node.Id.ToString(), 1, 25);
        Assert.Equal(included ? 1 : 0, page.TotalRows);
        if (included)
        {
            var summary = Assert.Single(page.Items);
            Assert.Equal(state.Target.Id.ToString(), summary.ReleaseTargetId);
            Assert.Equal(state.Target.ReleaseId.ToString(), summary.ReleaseId);
            Assert.Equal(state.Target.RolloutGroup, summary.ReleaseStrategy);
            Assert.Equal("orchestration-version-snapshot", summary.ArtifactType);
            Assert.Equal(ReleaseTargetStatus.PushScheduled, state.Target.Status);
            Assert.DoesNotContain("Payload", System.Text.Json.JsonSerializer.Serialize(page));
        }
        else Assert.Empty(page.Items);
    }

    [Fact]
    public async Task GetForPullRejectsTargetsThatAreNotAvailableForPull()
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        state.Target.Status = ReleaseTargetStatus.Delivered;
        var service = CreateService(state);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GetForPull(state.Node.Id.ToString(), state.Target.Id.ToString()));

        Assert.Equal("Release target is not available for pull.", exception.Message);
    }

    [Theory]
    [InlineData("Ready", ReleaseTargetStatus.Activated, ActivationStatus.Activated, true)]
    [InlineData("Activating", ReleaseTargetStatus.Acknowledged, ActivationStatus.Activating, false)]
    public async Task AcknowledgePullUpdatesTargetAndReleaseStatus(string runtimeStatus, ReleaseTargetStatus expectedTarget, ActivationStatus expectedActivation, bool published)
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        var service = CreateService(state);

        var result = await service.AcknowledgePull(state.Node.Id.ToString(), state.Target.Id.ToString(), "runtime-artifact-1", runtimeStatus);

        Assert.True(result.Succeeded);
        Assert.Equal(expectedTarget, state.Target.Status);
        Assert.Equal(expectedActivation, state.Target.ActivationStatus);
        Assert.Equal(published, state.Artifact.IsPublished);
        Assert.Equal(ReleaseStatus.Completed, state.ReleaseStatus);
    }

    [Theory]
    [InlineData("orchestration-version.archived", ReleaseTargetStatus.Activated)]
    [InlineData("orchestration-version.new", ReleaseTargetStatus.Acknowledged)]
    public async Task AcknowledgePullRecognizesRetiredOnlyForArchiveArtifacts(string artifactType, ReleaseTargetStatus expectedStatus)
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        state.Artifact.ArtifactType = artifactType;

        var result = await CreateService(state).AcknowledgePull(state.Node.Id.ToString(), state.Target.Id.ToString(), "runtime-artifact-1", "Retired");

        Assert.True(result.Succeeded);
        Assert.Equal(expectedStatus, state.Target.Status);
        Assert.Equal(expectedStatus == ReleaseTargetStatus.Activated, state.Artifact.IsPublished);
    }

    [Fact]
    public async Task AcknowledgePullRejectsTargetsFromAnotherRuntimeNode()
    {
        var state = CreateState(DistributionMode.RuntimeFetchesFromDesign);
        var otherNode = RuntimeNode(DistributionMode.RuntimeFetchesFromDesign);
        var service = CreateService(state);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AcknowledgePull(otherNode.Id.ToString(), state.Target.Id.ToString(), "runtime-artifact-1", "Ready"));

        Assert.Equal("Release target does not belong to the runtime node.", exception.Message);
    }

    [Fact]
    public void DeploymentResponseHelpersHandleEmptyInvalidAndPlainTextRuntimeBodies()
    {
        Assert.Null(InvokePrivateStatic<RuntimeArtifactDeploymentResult>("TryReadDeploymentResponse", " "));
        Assert.Null(InvokePrivateStatic<RuntimeArtifactDeploymentResult>("TryReadDeploymentResponse", "not-json"));
        Assert.Null(InvokePrivateStatic<RuntimeArtifactDeploymentResult>("TryReadDeploymentResponse", """{"accepted":"""));

        Assert.Null(InvokePrivateStatic<string>("ExtractRuntimeError", " "));
        Assert.Equal("runtime failed", InvokePrivateStatic<string>("ExtractRuntimeError", "\r\n runtime failed \n details"));
        Assert.Equal(new string('x', 500), InvokePrivateStatic<string>("ExtractRuntimeError", new string('x', 510)));
        Assert.Null(InvokePrivateStatic<string>("ExtractRuntimeError", "\r\n\t\r\n"));
        Assert.Null(InvokePrivateStatic<string>("ExtractRuntimeError", " \n runtime failed"));
    }

    [Theory]
    [InlineData("""{"Key":"pascal-root"}""", "fallback", "pascal-root")]
    [InlineData("""{"key":"lower-key"}""", "fallback", "lower-key")]
    [InlineData("""{"orchestrationDefinitionKey":"camel-key"}""", "fallback", "camel-key")]
    [InlineData("""{"artifactKind":"orchestration-version-lifecycle","orchestrationDefinitionKey":"lifecycle-key"}""", "fallback", "lifecycle-key")]
    [InlineData("""{"OrchestrationDefinitionKey":"pascal-key"}""", "fallback", "pascal-key")]
    [InlineData("""{"orchestrationDefinitionId":"camel-id"}""", "fallback", "camel-id")]
    [InlineData("""{"OrchestrationDefinitionId":"pascal-id"}""", "fallback", "pascal-id")]
    [InlineData("""{}""", "fallback", "fallback")]
    [InlineData("null", "fallback", "fallback")]
    public void PackageHelpersExtractDefinitionKeysFromSupportedPayloadShapes(
        string payload,
        string fallback,
        string expected)
    {
        var key = InvokePrivateStatic<string>("ExtractOrchestrationDefinitionKey", payload, fallback);

        Assert.Equal(expected, key);
    }

    [Fact]
    public void PackageHelpersRejectMissingDefinitionKeyWhenFallbackIsBlank()
    {
        var exception = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            InvokePrivateStatic<string>("ExtractOrchestrationDefinitionKey", """{}""", null!));

        Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.Equal(
            "Artifact payload does not contain orchestration definition key.",
            exception.InnerException!.Message);
    }

    [Theory]
    [InlineData("""{"key":"orders.created"}""", "orders.created")]
    [InlineData("""{"orchestrationDefinitionKey":"orders.updated"}""", "orders.updated")]
    [InlineData("""{"OrchestrationDefinitionId":"orders.deleted"}""", "orders.deleted")]
    [InlineData("""{}""", "fallback.definition")]
    public void PackageHelpersExtractDefinitionKeyFromSupportedPayloadShapes(string payload, string expected)
    {
        var key = InvokePrivateStatic<string>("ExtractOrchestrationDefinitionKey", payload, "fallback.definition");

        Assert.Equal(expected, key);
    }

    [Fact]
    public void PackageHelpersReadRuntimeDeploymentResponsesAndErrorsDefensively()
    {
        var blankResponse = InvokePrivateStatic<RuntimeArtifactDeploymentResult?>("TryReadDeploymentResponse", " ");
        var textResponse = InvokePrivateStatic<RuntimeArtifactDeploymentResult?>("TryReadDeploymentResponse", "accepted");
        var invalidJsonResponse = InvokePrivateStatic<RuntimeArtifactDeploymentResult?>("TryReadDeploymentResponse", """{"accepted":""");
        var jsonResponse = InvokePrivateStatic<RuntimeArtifactDeploymentResult?>(
            "TryReadDeploymentResponse",
            """{"accepted":true,"runtimeArtifactId":"runtime-1","status":"Ready"}""");
        var blankError = InvokePrivateStatic<string?>("ExtractRuntimeError", " ");
        var multilineError = InvokePrivateStatic<string?>("ExtractRuntimeError", "\r\n first line \n second line");
        var longError = InvokePrivateStatic<string?>("ExtractRuntimeError", new string('x', 520));

        Assert.Null(blankResponse);
        Assert.Null(textResponse);
        Assert.Null(invalidJsonResponse);
        Assert.True(jsonResponse!.Accepted);
        Assert.Equal("runtime-1", jsonResponse.RuntimeArtifactId);
        Assert.Null(blankError);
        Assert.Equal("first line", multilineError);
        Assert.Equal(500, longError!.Length);
    }

    [Fact]
    public void PackageHelpersResolvePullAvailabilityByTargetStatusAndRuntimeMode()
    {
        var pullNode = RuntimeNode(DistributionMode.RuntimeFetchesFromDesign);
        var hybridNode = RuntimeNode(DistributionMode.HybridSync);
        var target = new ReleaseTarget { Status = ReleaseTargetStatus.AvailableForPull };

        Assert.True(InvokePrivateStatic<bool>("IsTargetAvailableForPull", pullNode, target));

        target.Status = ReleaseTargetStatus.Pending;
        Assert.True(InvokePrivateStatic<bool>("IsTargetAvailableForPull", pullNode, target));

        target.Status = ReleaseTargetStatus.PushScheduled;
        Assert.False(InvokePrivateStatic<bool>("IsTargetAvailableForPull", pullNode, target));
        Assert.True(InvokePrivateStatic<bool>("IsTargetAvailableForPull", hybridNode, target));

        target.Status = ReleaseTargetStatus.Failed;
        Assert.True(InvokePrivateStatic<bool>("IsTargetAvailableForPull", hybridNode, target));
    }

    [Fact]
    public void PackageHelpersBuildCustomDeployUrisAndReadyStateAliases()
    {
        var node = RuntimeNode(DistributionMode.DesignPublishesToRuntime);
        node.EndpointBaseUri = "https://runtime.local/";
        node.EndpointApiPath = "/custom/deploy/";

        var uri = InvokePrivateStatic<Uri>("BuildDeployUri", node);
        var ready = InvokePrivateStatic<bool>("IsRuntimeReady", "Activated", "orchestration-version.new");
        var mixedCaseReady = InvokePrivateStatic<bool>("IsRuntimeReady", "rEaDy", "orchestration-version.new");
        var notReady = InvokePrivateStatic<bool>("IsRuntimeReady", "Pending", "orchestration-version.new");

        Assert.Equal(new Uri("https://runtime.local/custom/deploy"), uri);
        Assert.True(ready);
        Assert.True(mixedCaseReady);
        Assert.False(notReady);
    }

    private static T? InvokePrivateStatic<T>(string methodName, params object[] arguments)
    {
        var method = typeof(ArtifactDeliveryApplicationService).GetMethod(
            methodName,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        return (T?)method.Invoke(null, arguments);
    }

    private static ArtifactDeliveryApplicationService CreateService(
        DeliveryState state,
        RecordingHttpMessageHandler? handler = null,
        ControlPlaneOperationAuditWriter? auditWriter = null)
    {
        handler ??= new RecordingHttpMessageHandler(_ => RecordingHttpMessageHandler.Json(JsonSerializer.Serialize(new RuntimeArtifactDeploymentResult
        {
            Accepted = true,
            RuntimeArtifactId = "runtime-artifact-1",
            Status = "Accepted"
        })));

        return new ArtifactDeliveryApplicationService(
            new HttpClient(handler),
            state.ReleaseTargets,
            state.Releases,
            state.Artifacts,
            state.RuntimeNodes,
            new RecordingRuntimeAccessTokenProvider(),
            auditWriter);
    }

    private static DeliveryState CreateState(DistributionMode mode)
    {
        var node = RuntimeNode(mode);
        var artifact = new Artifact
        {
            Id = Id.New(),
            OrchestrationDefinitionId = "definition-1",
            OrchestrationVersionId = "version-1",
            OrchestrationDisplayName = "Sale Created",
            VersionLabel = "1.0.0",
            VersionNumber = "1.0.0",
            ArtifactType = "orchestration-version-snapshot",
            SchemaVersion = "1.0.0",
            Payload = """{"Key":"sales.sale.created"}""",
            Metadata = "{}",
            SourceEvent = "OrchestrationVersionDeployed",
            SourceVersion = "1.0.0",
            Checksum = "checksum",
            CreatedAtUtc = DateTime.UtcNow
        };
        var target = new ReleaseTarget
        {
            Id = Id.New(),
            RuntimeNodeId = node.Id,
            ArtifactId = artifact.Id,
            ReleaseId = Id.New(),
            RolloutGroup = "Direct",
            Status = ReleaseTargetStatus.Pending,
            ActivationStatus = ActivationStatus.NotActivated,
            AssignedAtUtc = DateTime.UtcNow,
            FailureReason = string.Empty,
            RuntimeVersionApplied = string.Empty,
            CorrelationId = "correlation"
        };
        var state = new DeliveryState(node, artifact, target);
        state.Nodes[node.Id] = node;
        state.ArtifactRows[artifact.Id] = artifact;
        state.Targets[target.Id] = target;
        return state;
    }

    private static RuntimeNode RuntimeNode(DistributionMode mode)
        => new()
        {
            Id = Id.New(),
            Name = "Local Runtime",
            Code = "local-runtime",
            DistributionMode = mode,
            EndpointBaseUri = "https://runtime.local",
            EndpointApiPath = string.Empty,
            Status = RuntimeNodeStatus.Enabled,
            IsEnabled = true,
            Description = "Runtime node",
            AccessTokenTtlSeconds = 86_400,
            TokenRefreshSkewSeconds = 300,
            TokenValidationCacheTtlSeconds = 300,
            InboundCredentialStatus = ConnectionCredentialStatus.Active,
            OutboundCredentialStatus = ConnectionCredentialStatus.Active,
            RegisteredAtUtc = DateTime.UtcNow
        };

    private sealed class DeliveryState
    {
        public DeliveryState(RuntimeNode node, Artifact artifact, ReleaseTarget target)
        {
            Node = node;
            Artifact = artifact;
            Target = target;
            Release = new Release
            {
                Id = target.ReleaseId!.Value, ArtifactId = artifact.Id,
                RequestedBy = "release-operator", CreatedAtUtc = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc)
            };
            RuntimeNodes = new RuntimeNodeRepository(Nodes);
            Artifacts = new ArtifactRepository(ArtifactRows);
            Releases = new ReleaseRepository(this);
            ReleaseTargets = new ReleaseTargetRepository(this);
        }

        public RuntimeNode Node { get; }

        public Artifact Artifact { get; }

        public ReleaseTarget Target { get; }

        public Release Release { get; }

        public Dictionary<Id, RuntimeNode> Nodes { get; } = new();

        public Dictionary<Id, Artifact> ArtifactRows { get; } = new();

        public Dictionary<Id, ReleaseTarget> Targets { get; } = new();

        public List<ReleaseAttempt> Attempts { get; } = new();

        public ReleaseStatus? ReleaseStatus { get; set; }

        public IRuntimeNodeRepository RuntimeNodes { get; }

        public IArtifactRepository Artifacts { get; }

        public IReleaseRepository Releases { get; }

        public IReleaseTargetRepository ReleaseTargets { get; }
        public Exception AtomicFailure { get; set; }
        public int LegacyWrites { get; set; }
    }

    private sealed class RuntimeNodeRepository : IRuntimeNodeRepository
    {
        private readonly Dictionary<Id, RuntimeNode> _nodes;

        public RuntimeNodeRepository(Dictionary<Id, RuntimeNode> nodes) => _nodes = nodes;

        public Task Create(RuntimeNode runtimeNode, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Update(RuntimeNode runtimeNode, CancellationToken cancellationToken = default)
        {
            _nodes[runtimeNode.Id] = runtimeNode;
            return Task.CompletedTask;
        }

        public Task SetStatus(Id runtimeNodeId, RuntimeNodeStatus status, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task SoftDelete(Id runtimeNodeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<RuntimeNode> GetById(Id runtimeNodeId, CancellationToken cancellationToken = default) => Task.FromResult(_nodes[runtimeNodeId]);

        public Task<RuntimeNode> GetByCode(string code, CancellationToken cancellationToken = default) => Task.FromResult(_nodes.Values.First(x => x.Code == code));

        public Task<RuntimeNode> GetByInboundClientId(string clientId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PagedResult<RuntimeNode>> GetAll(PagedSettings pagedSettings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ArtifactRepository : IArtifactRepository
    {
        private readonly Dictionary<Id, Artifact> _artifacts;

        public ArtifactRepository(Dictionary<Id, Artifact> artifacts) => _artifacts = artifacts;

        public Task Create(Artifact artifact, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task SetPublished(Id artifactId, bool isPublished, CancellationToken cancellationToken = default)
        {
            _artifacts[artifactId].IsPublished = isPublished;
            _artifacts[artifactId].PublishedAtUtc = isPublished ? DateTime.UtcNow : null;
            return Task.CompletedTask;
        }

        public Task<Artifact> GetById(Id artifactId, CancellationToken cancellationToken = default) => Task.FromResult(_artifacts[artifactId]);

        public Task<Artifact> GetLatestForOrchestrationVersion(Id orchestrationVersionId, string artifactType, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PagedResult<Artifact>> GetAll(PagedSettings pagedSettings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ReleaseRepository : IReleaseRepository
    {
        private readonly DeliveryState _state;

        public ReleaseRepository(DeliveryState state) => _state = state;

        public Task Create(Release promotion, IReadOnlyCollection<ReleasePlanTarget> targets, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task ApplyTargetStatus(Id releaseId, Id runtimeNodeId, ReleaseStatus status, CancellationToken cancellationToken = default)
        {
            _state.ReleaseStatus = status;
            return Task.CompletedTask;
        }

        public Task<Release> GetById(Id promotionId, CancellationToken cancellationToken = default) => Task.FromResult(_state.Release);

        public Task<IReadOnlyCollection<ReleasePlanTarget>> GetTargets(Id promotionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PagedResult<Release>> GetAll(PagedSettings pagedSettings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ReleaseTargetRepository : IReleaseTargetRepository
    {
        private readonly DeliveryState _state;

        public ReleaseTargetRepository(DeliveryState state) => _state = state;

        public Task Create(ReleaseTarget assignment, CancellationToken cancellationToken = default)
        {
            _state.Targets[assignment.Id] = assignment;
            return Task.CompletedTask;
        }

        public Task Update(ReleaseTarget assignment, CancellationToken cancellationToken = default)
        {
            _state.LegacyWrites++;
            _state.Targets[assignment.Id] = assignment;
            return Task.CompletedTask;
        }

        public Task AddAttempt(ReleaseAttempt attempt, CancellationToken cancellationToken = default)
        {
            _state.LegacyWrites++;
            _state.Attempts.Add(attempt);
            return Task.CompletedTask;
        }

        public Task<ReleaseTarget> MakeAvailableForPull(Id assignmentId, ReleaseAttempt attempt, CancellationToken cancellationToken = default)
        {
            if (_state.AtomicFailure is not null) throw _state.AtomicFailure;
            cancellationToken.ThrowIfCancellationRequested();
            var target = _state.Targets[assignmentId];
            target.Status = ReleaseTargetStatus.AvailableForPull;
            target.AvailableAtUtc ??= attempt.FinishedAtUtc;
            _state.Attempts.Add(attempt);
            return Task.FromResult(target);
        }

        public Task<ReleaseTarget> GetById(Id assignmentId, CancellationToken cancellationToken = default) => Task.FromResult(_state.Targets[assignmentId]);

        public Task<ReleaseTarget> GetByArtifactAndRuntimeNode(Id artifactId, Id runtimeNodeId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyCollection<ReleaseAttempt>> GetAttempts(Id assignmentId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<ReleaseAttempt>>(_state.Attempts.Where(x => x.ReleaseTargetId == assignmentId).ToArray());

        public Task<IReadOnlyCollection<ReleaseTarget>> GetPendingForRuntimeNode(Id runtimeNodeId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<ReleaseTarget>>(
                _state.Targets.Values.Where(x => x.RuntimeNodeId == runtimeNodeId && x.Status is ReleaseTargetStatus.Pending or ReleaseTargetStatus.PushScheduled or ReleaseTargetStatus.AvailableForPull or ReleaseTargetStatus.Failed).ToArray());

        public Task<PagedResult<ReleaseTarget>> SearchPendingForRuntimeNode(Id runtimeNodeId, bool includeScheduled, int pageNumber, int pageSize, CancellationToken cancellationToken = default)
        {
            var rows = _state.Targets.Values.Where(x => x.RuntimeNodeId == runtimeNodeId &&
                (x.Status is ReleaseTargetStatus.Pending or ReleaseTargetStatus.AvailableForPull ||
                    includeScheduled && x.Status is ReleaseTargetStatus.PushScheduled or ReleaseTargetStatus.Failed)).ToArray();
            return Task.FromResult(new PagedResult<ReleaseTarget>(pageNumber, Math.Max(1, (int)Math.Ceiling(rows.Length / (double)pageSize)), rows.Length, pageSize,
                rows.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToArray()));
        }

        public Task<PagedResult<ReleaseTarget>> GetAll(PagedSettings pagedSettings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingRuntimeAccessTokenProvider : IRuntimeAccessTokenProvider
    {
        public Task AttachTokenAsync(HttpRequestMessage request, RuntimeNode node, IReadOnlyCollection<ArtifactDeliveryScope> scopes, CancellationToken cancellationToken = default)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token");
            return Task.CompletedTask;
        }
    }
}
