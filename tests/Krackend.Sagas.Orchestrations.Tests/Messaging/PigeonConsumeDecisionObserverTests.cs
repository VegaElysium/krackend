namespace Krackend.Sagas.Orchestrations.Tests.Messaging;

using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Client.Publishing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Pigeon.Messaging.Consuming.Dispatching;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Verifies terminal consume decisions and retained orchestration responses.</summary>
public sealed class PigeonConsumeDecisionObserverTests
{
    private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public async Task AlreadyProcessedAckPublishesSuccessAndRestoresScopes()
    {
        var priorMessage = new OrchestrationMessageMetadata { CorrelationId = "prior" };
        var priorResult = new OrchestrationExecutionResultMetadata { Status = "prior" };
        var priorPropagation = new OrchestrationPropagationMetadata { Items = { ["prior"] = JsonValue.Create("value") } };
        var messageScope = new MessageMetadataScope(priorMessage);
        var resultScope = new ResultMetadataScope(priorResult);
        var propagationScope = new PropagationMetadataScope(priorPropagation);
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var observer = CreateReplayObserver(publisher, messageScope, resultScope, propagationScope);
        var metadata = CreateOrchestrationMetadata();
        var context = new ConsumeContext { RawMetadata = new Dictionary<string, string> { ["audit.context"] = "{\"request\":\"req-1\"}" } };
        SetOrchestrationMetadata(context, metadata);
        var before = DateTime.UtcNow;

        await observer.ObserveAsync(AlreadyProcessed(context), CancellationToken.None);

        var after = DateTime.UtcNow;
        Assert.Equal(1, publisher.PublishCount);
        Assert.Null(publisher.Payload);
        Assert.Same(metadata.ReplyAddress, publisher.Address);
        Assert.Same(metadata, publisher.MessageMetadata);
        Assert.Equal("saga-1", publisher.MessageMetadata!.SagaId);
        Assert.Equal("instance-1", publisher.MessageMetadata.OrchestrationInstanceId);
        Assert.Equal("task-1", publisher.MessageMetadata.TaskExecutionId);
        Assert.Equal(3, publisher.MessageMetadata.Attempt);
        Assert.True(publisher.ResultMetadata!.Succeeded);
        Assert.Equal("AlreadyProcessed", publisher.ResultMetadata.Status);
        Assert.Null(publisher.ResultMetadata.ErrorCode);
        Assert.Null(publisher.ResultMetadata.IsRetryableCandidate);
        Assert.InRange(publisher.ResultMetadata.CompletedOnUtc!.Value, before, after);
        Assert.Equal(DateTimeKind.Utc, publisher.ResultMetadata.CompletedOnUtc.Value.Kind);
        Assert.Equal("req-1", publisher.PropagationMetadata!.Items["audit.context"]!["request"]!.GetValue<string>());
        Assert.Same(priorMessage, messageScope.Value);
        Assert.Same(priorResult, resultScope.Value);
        Assert.Equal("value", propagationScope.Value.Items["prior"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, null, null)]
    [InlineData(true, "", "{}")]
    [InlineData(true, "messaging", "")]
    public async Task AlreadyProcessedWithoutValidReplyAddressIsIgnored(bool hasMetadata, string? transport, string? settings)
    {
        var messageScope = new MessageMetadataScope(new OrchestrationMessageMetadata());
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        if (hasMetadata)
            SetOrchestrationMetadata(context, new OrchestrationMessageMetadata
            {
                ReplyAddress = transport is null ? null! : new OrchestrationReplyAddress { Transport = transport, SettingsPayload = settings! }
            });

        await CreateReplayObserver(publisher, messageScope, resultScope, propagationScope).ObserveAsync(AlreadyProcessed(context), CancellationToken.None);

        Assert.Equal(0, publisher.PublishCount);
    }

    [Fact]
    public async Task AlreadyProcessedPublishFailurePropagatesAndRestoresScopes()
    {
        var priorMessage = new OrchestrationMessageMetadata { CorrelationId = "prior" };
        var priorResult = new OrchestrationExecutionResultMetadata { Status = "prior" };
        var messageScope = new MessageMetadataScope(priorMessage);
        var resultScope = new ResultMetadataScope(priorResult);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope, throwOnPublish: true);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateReplayObserver(publisher, messageScope, resultScope, propagationScope)
            .ObserveAsync(AlreadyProcessed(context), CancellationToken.None).AsTask());

        Assert.Same(priorMessage, messageScope.Value);
        Assert.Same(priorResult, resultScope.Value);
    }

    [Fact]
    public async Task AlreadyProcessedLogsSuccessfulReplyAndIdentity()
    {
        var messageScope = new MessageMetadataScope(new OrchestrationMessageMetadata());
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var loggerFactory = new CapturingLoggerFactory();
        var context = new ConsumeContext { Topic = "orders", Subscription = "billing", MessageId = "message-1" };
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());

        await CreateReplayObserver(publisher, messageScope, resultScope, propagationScope, loggerFactory)
            .ObserveAsync(AlreadyProcessed(context), CancellationToken.None);

        var log = Assert.Single(loggerFactory.Logger.Messages);
        Assert.Contains("saga-1", log);
        Assert.Contains("instance-1", log);
        Assert.Contains("task-1", log);
        Assert.Contains("Attempt=3", log);
        Assert.Contains("Decision=AckAndSkip", log);
        Assert.Contains("Outcome=AlreadyProcessed", log);
    }

    private static ConsumeDecisionObservation AlreadyProcessed(
        ConsumeContext context,
        object? payload = null,
        OrchestrationExecutionResultMetadata? result = null)
        => new(context, new PigeonConsumeDecisionResult(PigeonConsumeDecision.AckAndSkip)
        {
            Outcome = new PigeonConsumeOutcome { Kind = PigeonConsumeOutcomeKind.AlreadyProcessed },
            Metadata = new Dictionary<string, string>
            {
                ["SquirrelBox.Inbox.Completion.Metadata.v1"] = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["Krackend.Orchestration.Response.v1"] = JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1,
                        payload,
                        result = result ?? new OrchestrationExecutionResultMetadata
                        {
                            Succeeded = true, Status = "Succeeded", CompletedOnUtc = DateTime.UtcNow
                        }
                    })
                })
            }
        });

    [Fact]
    public async Task AlreadyProcessedReplaysOriginalBusinessResponseAndCompletionTime()
    {
        var messageScope = new MessageMetadataScope(null);
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());
        var completed = DateTime.UtcNow.AddDays(-1);
        var result = new OrchestrationExecutionResultMetadata { Succeeded = true, Status = "Succeeded", CompletedOnUtc = completed };

        await CreateReplayObserver(publisher, messageScope, resultScope, propagationScope).ObserveAsync(
            AlreadyProcessed(context, new { orderId = "order-7", totals = new { amount = 42.5m } }, result), CancellationToken.None);

        var payload = Assert.IsType<JsonObject>(publisher.Payload);
        Assert.Equal("order-7", payload["orderId"]!.GetValue<string>());
        Assert.Equal(42.5m, payload["totals"]!["amount"]!.GetValue<decimal>());
        Assert.Equal(completed, publisher.ResultMetadata!.CompletedOnUtc);
        Assert.Equal(3, publisher.MessageMetadata!.Attempt);
        Assert.DoesNotContain("Krackend.Orchestration.Response.v1", JsonSerializer.Serialize(publisher.ResultMetadata));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-json")]
    [InlineData("null")]
    [InlineData("{\"Krackend.Orchestration.Response.v1\":\"{}\"}")]
    [InlineData("{\"Krackend.Orchestration.Response.v1\":\"{\\\"schemaVersion\\\":2,\\\"payload\\\":{},\\\"result\\\":{\\\"Succeeded\\\":true}}\"}")]
    public async Task AlreadyProcessedWithoutRetainedResponsePublishesExplicitFailure(string? completion)
    {
        var messageScope = new MessageMetadataScope(null);
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());
        var metadata = new Dictionary<string, string>();
        if (completion is not null) metadata["SquirrelBox.Inbox.Completion.Metadata.v1"] = completion;
        var observation = new ConsumeDecisionObservation(context, new PigeonConsumeDecisionResult(PigeonConsumeDecision.AckAndSkip)
        {
            Outcome = new PigeonConsumeOutcome { Kind = PigeonConsumeOutcomeKind.AlreadyProcessed }, Metadata = metadata
        });

        await CreateReplayObserver(publisher, messageScope, resultScope, propagationScope).ObserveAsync(observation, CancellationToken.None);

        Assert.False(publisher.ResultMetadata!.Succeeded);
        Assert.Equal("ReplayUnavailable", publisher.ResultMetadata.Status);
        Assert.Equal("Krackend.ResponseReplay.Unavailable", publisher.ResultMetadata.ErrorCode);
        Assert.False(publisher.ResultMetadata.IsRetryableCandidate);
    }

    [Fact]
    public async Task AlreadyProcessedPreservesOriginalFailure()
    {
        var messageScope = new MessageMetadataScope(null);
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());
        var failure = new OrchestrationExecutionResultMetadata { Succeeded = false, Status = "Rejected", ErrorCode = "Order.Invalid" };

        await CreateReplayObserver(publisher, messageScope, resultScope, propagationScope).ObserveAsync(
            AlreadyProcessed(context, new { reason = "invalid" }, failure), CancellationToken.None);

        Assert.False(publisher.ResultMetadata!.Succeeded);
        Assert.Equal("Rejected", publisher.ResultMetadata.Status);
        Assert.Equal("Order.Invalid", publisher.ResultMetadata.ErrorCode);
    }

    [Fact]
    public async Task RejectedDecisionPublishesTypedFailureAndRestoresTheScope()
    {
        var priorMessage = new OrchestrationMessageMetadata { CorrelationId = "prior" };
        var priorResult = new OrchestrationExecutionResultMetadata { Status = "prior" };
        var priorPropagation = new OrchestrationPropagationMetadata
        {
            Items = { ["prior.context"] = JsonValue.Create("prior") }
        };
        var messageScope = new MessageMetadataScope(priorMessage);
        var resultScope = new ResultMetadataScope(priorResult);
        var propagationScope = new PropagationMetadataScope(priorPropagation);
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var observer = CreateObserver(publisher, messageScope, resultScope, propagationScope);
        var orchestrationMetadata = CreateOrchestrationMetadata();
        var context = new ConsumeContext
        {
            RawMetadata = new Dictionary<string, string>
            {
                ["SquirrelBoxMetadata"] = "{\"inbox\":\"inbox-1\"}",
                ["audit.context"] = "{\"request\":\"req-1\"}"
            }
        };
        context.ReplyMetadata["SquirrelBoxMetadata"] = "{\"outbox\":\"outbox-1\"}";
        SetOrchestrationMetadata(context, orchestrationMetadata);
        var observation = new ConsumeDecisionObservation(
            context,
            new PigeonConsumeDecisionResult(PigeonConsumeDecision.Reject, "handler rejected")
            {
                Outcome = new PigeonConsumeOutcome
                {
                    Kind = PigeonConsumeOutcomeKind.Rejected,
                    Failure = new PigeonConsumeFailure
                    {
                        Code = "ValidationFailed",
                        Type = "ValidationException",
                        Message = "A required field is missing.",
                        // Pigeon owns the terminal decision and explicitly
                        // marks this failure as retryable.
                        IsRetryable = true
                    }
                },
                Metadata = new Dictionary<string, string>
                {
                    ["SquirrelBoxMetadata"] = "{\"decision\":\"saved\"}"
                }
            });

        await observer.ObserveAsync(observation, CancellationToken.None);

        Assert.Equal(1, publisher.PublishCount);
        Assert.Null(publisher.Payload);
        Assert.Same(orchestrationMetadata.ReplyAddress, publisher.Address);
        Assert.Same(orchestrationMetadata, publisher.MessageMetadata);
        Assert.False(publisher.ResultMetadata!.Succeeded);
        Assert.Equal("Rejected", publisher.ResultMetadata.Status);
        Assert.Equal("ValidationFailed", publisher.ResultMetadata.ErrorCode);
        Assert.Equal("ValidationException", publisher.ResultMetadata.ErrorType);
        Assert.Equal("A required field is missing.", publisher.ResultMetadata.ErrorMessage);
        Assert.True(publisher.ResultMetadata.IsRetryableCandidate);
        Assert.NotNull(publisher.ResultMetadata.CompletedOnUtc);
        Assert.Equal("{\"decision\":\"saved\"}", publisher.ResultMetadata.Metadata["Krackend.Pigeon.Decision.Metadata"]!["SquirrelBoxMetadata"]!.GetValue<string>());
        Assert.Equal("{\"outbox\":\"outbox-1\"}", publisher.ResultMetadata.Metadata["Krackend.Pigeon.Reply.Metadata"]!["SquirrelBoxMetadata"]!.GetValue<string>());
        Assert.Equal("inbox-1", publisher.PropagationMetadata!.Items["SquirrelBoxMetadata"]!["inbox"]!.GetValue<string>());
        Assert.Equal("req-1", publisher.PropagationMetadata.Items["audit.context"]!["request"]!.GetValue<string>());
        Assert.Same(priorMessage, messageScope.Value);
        Assert.Same(priorResult, resultScope.Value);
        Assert.Equal("prior", propagationScope.Value.Items["prior.context"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(PigeonConsumeDecision.Continue)]
    [InlineData(PigeonConsumeDecision.AckAndSkip)]
    [InlineData(PigeonConsumeDecision.Retry)]
    [InlineData(PigeonConsumeDecision.Defer)]
    public async Task NonRejectedDecisionsDoNotPublishAnOrchestrationFailure(PigeonConsumeDecision decision)
    {
        var messageScope = new MessageMetadataScope(new OrchestrationMessageMetadata());
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var observer = CreateObserver(publisher, messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());

        await observer.ObserveAsync(
            new ConsumeDecisionObservation(context, new PigeonConsumeDecisionResult(decision, "not terminal")),
            CancellationToken.None);

        Assert.Equal(0, publisher.PublishCount);
    }

    [Theory]
    [InlineData(PigeonConsumeDecision.AckAndSkip)]
    [InlineData(PigeonConsumeDecision.Retry)]
    [InlineData(PigeonConsumeDecision.Defer)]
    [InlineData(PigeonConsumeDecision.Reject)]
    public async Task TypedRejectionPublishesRegardlessOfSettlement(PigeonConsumeDecision decision)
    {
        var messageScope = new MessageMetadataScope(new OrchestrationMessageMetadata());
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var observer = CreateObserver(publisher, messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());

        await observer.ObserveAsync(new ConsumeDecisionObservation(context, new PigeonConsumeDecisionResult(decision, "rejected")
        {
            Outcome = new PigeonConsumeOutcome
            {
                Kind = PigeonConsumeOutcomeKind.Rejected,
                Failure = new PigeonConsumeFailure { Code = "typed.failure", IsRetryable = false }
            }
        }), CancellationToken.None);

        Assert.Equal(1, publisher.PublishCount);
        Assert.Equal("typed.failure", publisher.ResultMetadata!.ErrorCode);
    }

    [Theory]
    [InlineData(PigeonConsumeOutcomeKind.Unspecified)]
    [InlineData(PigeonConsumeOutcomeKind.Skipped)]
    [InlineData(PigeonConsumeOutcomeKind.AlreadyProcessed)]
    [InlineData(PigeonConsumeOutcomeKind.RetryRequested)]
    [InlineData(PigeonConsumeOutcomeKind.Deferred)]
    public async Task NonRejectedTypedOutcomeNeverPublishesFailureEvenWhenSettlementIsReject(PigeonConsumeOutcomeKind kind)
    {
        var messageScope = new MessageMetadataScope(new OrchestrationMessageMetadata());
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var observer = CreateObserver(publisher, messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());

        await observer.ObserveAsync(new ConsumeDecisionObservation(context, new PigeonConsumeDecisionResult(PigeonConsumeDecision.Reject, "settlement")
        {
            Outcome = new PigeonConsumeOutcome { Kind = kind }
        }), CancellationToken.None);

        Assert.Equal(0, publisher.PublishCount);
    }

    [Fact]
    public async Task RejectedDecisionWithoutAReplyAddressIsIgnored()
    {
        var messageScope = new MessageMetadataScope(new OrchestrationMessageMetadata());
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var observer = CreateObserver(publisher, messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, new OrchestrationMessageMetadata { SagaId = "saga-1" });

        await observer.ObserveAsync(
            new ConsumeDecisionObservation(context, new PigeonConsumeDecisionResult(PigeonConsumeDecision.Reject, "rejected")),
            CancellationToken.None);

        Assert.Equal(0, publisher.PublishCount);
    }

    [Fact]
    public async Task RejectedDecisionWithoutOrchestrationMetadataIsIgnored()
    {
        var messageScope = new MessageMetadataScope(new OrchestrationMessageMetadata());
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var observer = CreateObserver(publisher, messageScope, resultScope, propagationScope);

        await observer.ObserveAsync(
            new ConsumeDecisionObservation(new ConsumeContext(), new PigeonConsumeDecisionResult(PigeonConsumeDecision.Reject, "rejected")),
            CancellationToken.None);

        Assert.Equal(0, publisher.PublishCount);
    }

    [Fact]
    public async Task RejectedDecisionUsesFallbackFailureDetailsAndOmitsBlankMetadata()
    {
        var messageScope = new MessageMetadataScope(new OrchestrationMessageMetadata());
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var observer = CreateObserver(publisher, messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        context.ReplyMetadata[" "] = "ignored";
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());

        await observer.ObserveAsync(
            new ConsumeDecisionObservation(
                context,
                new PigeonConsumeDecisionResult(PigeonConsumeDecision.Reject, "business rule rejected")
                {
                    Metadata = new Dictionary<string, string> { [" "] = "ignored" }
                }),
            CancellationToken.None);

        Assert.Equal(1, publisher.PublishCount);
        Assert.Equal("Pigeon.Consume.Rejected", publisher.ResultMetadata!.ErrorCode);
        Assert.Equal("business rule rejected", publisher.ResultMetadata.ErrorMessage);
        Assert.Null(publisher.ResultMetadata.ErrorType);
        Assert.False(publisher.ResultMetadata.Metadata.ContainsKey("Krackend.Pigeon.Decision.Metadata"));
        Assert.False(publisher.ResultMetadata.Metadata.ContainsKey("Krackend.Pigeon.Reply.Metadata"));
        Assert.Null(resultScope.Value);
    }

    [Fact]
    public async Task RejectedDecisionRestoresScopesWhenPublishingFails()
    {
        var priorMessage = new OrchestrationMessageMetadata { CorrelationId = "prior" };
        var priorPropagation = new OrchestrationPropagationMetadata
        {
            Items = { ["prior.context"] = JsonValue.Create("prior") }
        };
        var messageScope = new MessageMetadataScope(priorMessage);
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(priorPropagation);
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope, throwOnPublish: true);
        var observer = CreateObserver(publisher, messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());

        await Assert.ThrowsAsync<InvalidOperationException>(() => observer.ObserveAsync(
            new ConsumeDecisionObservation(context, new PigeonConsumeDecisionResult(PigeonConsumeDecision.Reject, "rejected")),
            CancellationToken.None).AsTask());

        Assert.Equal(1, publisher.PublishCount);
        Assert.Same(priorMessage, messageScope.Value);
        Assert.Null(resultScope.Value);
        Assert.Equal("prior", propagationScope.Value.Items["prior.context"]!.GetValue<string>());
    }

    [Fact]
    public async Task RejectedDecisionUsesTheSameCallbackIdentityOnRedelivery()
    {
        var messageScope = new MessageMetadataScope(new OrchestrationMessageMetadata());
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var observer = CreateObserver(publisher, messageScope, resultScope, propagationScope);
        var metadata = CreateOrchestrationMetadata();
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, metadata);
        var observation = new ConsumeDecisionObservation(
            context,
            new PigeonConsumeDecisionResult(PigeonConsumeDecision.Reject, "terminal")
            {
                Outcome = new PigeonConsumeOutcome
                {
                    Kind = PigeonConsumeOutcomeKind.Rejected,
                    Failure = new PigeonConsumeFailure { Code = "InboxRejected", IsRetryable = false }
                }
            });

        await observer.ObserveAsync(observation, CancellationToken.None);
        var first = Assert.IsType<OrchestrationMessageMetadata>(publisher.MessageMetadata);
        await observer.ObserveAsync(observation, CancellationToken.None);

        Assert.Equal(2, publisher.PublishCount);
        Assert.Equal(first.SagaId, publisher.MessageMetadata!.SagaId);
        Assert.Equal(first.OrchestrationInstanceId, publisher.MessageMetadata.OrchestrationInstanceId);
        Assert.Equal(first.TaskExecutionId, publisher.MessageMetadata.TaskExecutionId);
        Assert.Equal(first.Attempt, publisher.MessageMetadata.Attempt);
        Assert.False(publisher.ResultMetadata!.IsRetryableCandidate);
    }

    [Fact]
    public async Task GlobalObserverDoesNotReplayWithoutConsumerOptIn()
    {
        var messageScope = new MessageMetadataScope(null);
        var resultScope = new ResultMetadataScope(null);
        var propagationScope = new PropagationMetadataScope(new OrchestrationPropagationMetadata());
        var publisher = new RecordingPublisher(messageScope, resultScope, propagationScope);
        var context = new ConsumeContext();
        SetOrchestrationMetadata(context, CreateOrchestrationMetadata());

        await CreateObserver(publisher, messageScope, resultScope, propagationScope).ObserveAsync(
            AlreadyProcessed(context, new { accepted = true }), CancellationToken.None);

        Assert.Equal(0, publisher.PublishCount);
    }

    private static IConsumeDecisionObserver CreateReplayObserver(
        RecordingPublisher publisher,
        MessageMetadataScope messageScope,
        ResultMetadataScope resultScope,
        PropagationMetadataScope propagationScope,
        ILoggerFactory? loggerFactory = null)
    {
        var completionPublisher = CreateObserver(publisher, messageScope, resultScope, propagationScope, loggerFactory);
        var type = completionPublisher.GetType().Assembly.GetType(
            "Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon.KrackendPigeonReplayDecisionObserver", true)!;
        return (IConsumeDecisionObserver)Activator.CreateInstance(type, InstanceFlags, null, [completionPublisher], null)!;
    }

    private static IConsumeDecisionObserver CreateObserver(
        RecordingPublisher publisher,
        MessageMetadataScope messageScope,
        ResultMetadataScope resultScope,
        PropagationMetadataScope propagationScope,
        ILoggerFactory? loggerFactory = null)
    {
        var type = Assembly.Load("Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon").GetType(
            "Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon.KrackendPigeonConsumeDecisionObserver",
            throwOnError: true)!;
        return (IConsumeDecisionObserver)Activator.CreateInstance(
            type,
            InstanceFlags,
            binder: null,
            args:
            [
                publisher,
                messageScope,
                messageScope,
                resultScope,
                resultScope,
                propagationScope,
                propagationScope,
                loggerFactory ?? NullLoggerFactory.Instance
            ],
            culture: null)!;
    }

    private static OrchestrationMessageMetadata CreateOrchestrationMetadata()
        => new()
        {
            SagaId = "saga-1",
            OrchestrationInstanceId = "instance-1",
            CorrelationId = "correlation-1",
            TaskExecutionId = "task-1",
            Attempt = 3,
            ReplyAddress = new OrchestrationReplyAddress
            {
                Transport = OrchestrationTransportNames.Messaging,
                SettingsPayload = "{\"topic\":\"sales.reply\",\"version\":\"1.0.0\"}"
            }
        };

    private static void SetOrchestrationMetadata(ConsumeContext context, OrchestrationMessageMetadata metadata)
    {
        var field = typeof(ConsumeContext).GetField("_metadata", InstanceFlags)!;
        var values = (ConcurrentDictionary<string, object>)field.GetValue(context)!;
        values[OrchestrationMetadataConstants.OrchestrationMessageMetadataKey] = metadata;
    }

    private sealed class RecordingPublisher : IOrchestrationClientPublisher
    {
        private readonly MessageMetadataScope _messageScope;
        private readonly ResultMetadataScope _resultScope;
        private readonly PropagationMetadataScope _propagationScope;

        private readonly bool _throwOnPublish;

        public RecordingPublisher(
            MessageMetadataScope messageScope,
            ResultMetadataScope resultScope,
            PropagationMetadataScope propagationScope,
            bool throwOnPublish = false)
        {
            _messageScope = messageScope;
            _resultScope = resultScope;
            _propagationScope = propagationScope;
            _throwOnPublish = throwOnPublish;
        }

        public int PublishCount { get; private set; }
        public object? Payload { get; private set; }
        public OrchestrationReplyAddress? Address { get; private set; }
        public OrchestrationMessageMetadata? MessageMetadata { get; private set; }
        public OrchestrationExecutionResultMetadata? ResultMetadata { get; private set; }
        public OrchestrationPropagationMetadata? PropagationMetadata { get; private set; }

        public Task PublishAsync(object payload, OrchestrationReplyAddress address, CancellationToken cancellationToken = default)
        {
            PublishCount++;
            Payload = payload;
            Address = address;
            MessageMetadata = _messageScope.Value;
            ResultMetadata = _resultScope.Value;
            PropagationMetadata = _propagationScope.Value.Clone();
            if (_throwOnPublish)
            {
                throw new InvalidOperationException("Pigeon publish failed.");
            }
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public CapturingLogger Logger { get; } = new();
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => Logger;
        public void Dispose() { }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class MessageMetadataScope : IOrchestrationMessageMetadataAccessor, IOrchestrationMessageMetadataSetter
    {
        public MessageMetadataScope(OrchestrationMessageMetadata value) => Value = value;
        public OrchestrationMessageMetadata Value { get; private set; }
        public OrchestrationMessageMetadata Get() => Value;
        public void Set(OrchestrationMessageMetadata metadata) => Value = metadata;
    }

    private sealed class ResultMetadataScope : IOrchestrationExecutionResultMetadataAccessor, IOrchestrationExecutionResultMetadataSetter
    {
        public ResultMetadataScope(OrchestrationExecutionResultMetadata? value) => Value = value;
        public OrchestrationExecutionResultMetadata? Value { get; private set; }
        public OrchestrationExecutionResultMetadata Get() => Value!;
        public void Set(OrchestrationExecutionResultMetadata metadata) => Value = metadata;
        public void Clear() => Value = null;
    }

    private sealed class PropagationMetadataScope : IOrchestrationPropagationMetadataAccessor, IOrchestrationPropagationMetadataSetter
    {
        public PropagationMetadataScope(OrchestrationPropagationMetadata value) => Value = value.Clone();
        public OrchestrationPropagationMetadata Value { get; private set; }
        public OrchestrationPropagationMetadata Get() => Value.Clone();
        public void Set(OrchestrationPropagationMetadata metadata) => Value = metadata.Clone();
        public void Clear() => Value = new OrchestrationPropagationMetadata();
    }
}
