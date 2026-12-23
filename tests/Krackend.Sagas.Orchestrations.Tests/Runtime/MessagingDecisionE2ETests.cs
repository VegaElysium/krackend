namespace Krackend.Sagas.Orchestrations.Tests.Runtime;

using Krackend.Sagas.Orchestrations.Abstractions.Artifacts;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Client.Errors;
using Krackend.Sagas.Orchestrations.Client.Operations;
using Krackend.Sagas.Orchestrations.Client.Publishing;
using Krackend.Sagas.Orchestrations.Runtime.Engine;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Control;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Coordination;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Conditions;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Dispatching;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Recovery;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Timeouts;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Transformations;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Validation;
using Krackend.Sagas.Orchestrations.Runtime.Ingress;
using Krackend.Sagas.Orchestrations.SchemaRegistry;
using Krackend.Sagas.Orchestrations.Tests.Client.Support;
using Krackend.Sagas.Orchestrations.Tests.Runtime.Fakes;
using Krackend.Sagas.Orchestrations.Tests.Runtime.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Pigeon.Messaging.Consuming.Dispatching;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

public sealed class MessagingDecisionE2ETests
{
    private static readonly SemanticVersion MessagingVersion = new(1, 0, 0);

    [Fact]
    public async Task AlreadyProcessedPigeonReplyCompletesWaitingTaskWithoutRetryOrCompensation()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.once", 1,
                retryPolicy: RetryPolicy(2, "TransientFailure"),
                timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(60), "TimedOut"),
                onErrorPolicy: OnErrorPolicy.StopAndCompensate))));
        await harness.StartAsync(BusinessPayload("trigger"), "correlation-duplicate");
        var command = Assert.Single(harness.Dispatcher.Commands);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, (await harness.GetTaskAsync(command)).Status);

        var services = new ServiceCollection();
        services.AddLogging();
        var clientBuilder = services.AddKrackendOrchestrationsClient();
        Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon.ServiceCollectionExtensions.AddPigeon(clientBuilder);
        services.Replace(ServiceDescriptor.Scoped<IOrchestrationClientPublisher, RecordingOrchestrationClientPublisher>());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var globalObserver = scope.ServiceProvider.GetServices<IConsumeDecisionObserver>()
            .Single(x => x.GetType().Name == "KrackendPigeonConsumeDecisionObserver");
        var replayObserverType = globalObserver.GetType().Assembly.GetType(
            "Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon.KrackendPigeonReplayDecisionObserver", true)!;
        var observer = (IConsumeDecisionObserver)Activator.CreateInstance(
            replayObserverType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, args: [globalObserver], culture: null)!;
        var context = new ConsumeContext();
        var field = typeof(ConsumeContext).GetField("_metadata", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var metadata = (ConcurrentDictionary<string, object>)field.GetValue(context)!;
        metadata[OrchestrationMetadataConstants.OrchestrationMessageMetadataKey] = command.MessageMetadata;
        var originalPayload = BusinessPayload("retained-response");
        var originalResult = Success("service-a", "operation-a");
        var decision = new PigeonConsumeDecisionResult(PigeonConsumeDecision.AckAndSkip)
        {
            Outcome = new PigeonConsumeOutcome { Kind = PigeonConsumeOutcomeKind.AlreadyProcessed },
            Metadata = new Dictionary<string, string>
            {
                ["SquirrelBox.Inbox.Completion.Metadata.v1"] = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["Krackend.Orchestration.Response.v1"] = JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1, payload = originalPayload, result = originalResult
                    })
                })
            }
        };

        var publisher = (RecordingOrchestrationClientPublisher)scope.ServiceProvider.GetRequiredService<IOrchestrationClientPublisher>();
        var observation = new ConsumeDecisionObservation(context, decision);
        await globalObserver.ObserveAsync(observation, CancellationToken.None);
        Assert.Equal(0, publisher.PublishCount);
        await observer.ObserveAsync(observation, CancellationToken.None);

        Assert.Equal(1, publisher.PublishCount);
        Assert.Same(command.MessageMetadata, publisher.MessageMetadata);
        Assert.Same(command.MessageMetadata.ReplyAddress, publisher.Address);
        Assert.True(JsonNode.DeepEquals(originalPayload, Assert.IsAssignableFrom<JsonNode>(publisher.Payload)));
        Assert.Equal(originalResult.CompletedOnUtc, publisher.ResultMetadata!.CompletedOnUtc);
        await harness.ForwardAsync(command, publisher.Payload as JsonNode, publisher.ResultMetadata);

        Assert.Equal(TaskExecutionStatus.Completed, (await harness.GetTaskAsync(command)).Status);
        Assert.Equal("retained-response", (await harness.GetAttemptAsync(command)).ResponsePayload!["value"]!.GetValue<string>());
        Assert.Equal(OrchestrationInstanceStatus.Completed, (await harness.GetInstanceAsync(command)).Status);
        Assert.Null((await harness.GetTaskAsync(command)).ResponseDeadlineUtc);
        Assert.Single(harness.Dispatcher.Commands);
        Assert.Empty(await harness.GetCompensationsAsync(command));
        var transitions = await harness.GetTransitionsAsync(command);
        Assert.Contains(transitions, x => x.TransitionType == "TaskCallbackCompleted");
        Assert.DoesNotContain(transitions, x => x.TransitionType is "TaskRetryScheduled" or "TaskTimedOut" or "TaskCallbackFailed");
    }

    [Fact]
    public async Task EngineCompletesConfiguredMessagingStagesWhenCallbacksSucceed()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.one", 1)),
            Stage("stage-two", 2, MessagingTask("task.two", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-1");

        Assert.Single(harness.Dispatcher.Commands);
        var firstCommand = harness.Dispatcher.Commands[0];
        Assert.Equal("task.one", firstCommand.TaskKey);

        await harness.ForwardAsync(firstCommand, BusinessPayload("response-one"), Success("service-a", "operation-a"));

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var secondCommand = harness.Dispatcher.Commands[1];
        Assert.Equal("task.two", secondCommand.TaskKey);

        await harness.ForwardAsync(secondCommand, BusinessPayload("response-two"), Success("service-b", "operation-b"));

        var instance = await harness.GetInstanceAsync(firstCommand);
        var firstAttempt = await harness.GetAttemptAsync(firstCommand);
        var transitions = await harness.GetTransitionsAsync(firstCommand);

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal("response-one", firstAttempt.ResponsePayload!["value"]!.GetValue<string>());
        Assert.False(firstAttempt.ResponsePayload.AsObject().ContainsKey(nameof(OrchestrationExecutionResultMetadata.Succeeded)));
        Assert.True(firstAttempt.Metadata["ExecutionSucceeded"]!.GetValue<bool>());
        Assert.Equal("operation-a", firstAttempt.Metadata["ExecutionOperationName"]!.GetValue<string>());
        Assert.Contains(transitions, transition => transition.TransitionType == "InstanceCompleted");
    }

    [Fact]
    public async Task EnginePropagatesTriggerMetadataAcrossAllMessagingCommands()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.one", 1)),
            Stage("stage-two", 2, MessagingTask("task.two", 1))));
        var propagationMetadata = new OrchestrationPropagationMetadata
        {
            Items =
            {
                ["audit.context"] = JsonNode.Parse("""{"requestId":"req-runtime-1","source":"sales-api"}"""),
                ["security.context"] = JsonNode.Parse("""{"tenant":"north"}""")
            }
        };

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-propagation", propagationMetadata);

        var firstCommand = harness.Dispatcher.Commands.Single();
        Assert.Equal("req-runtime-1", firstCommand.PropagationMetadata!.Items["audit.context"]!["requestId"]!.GetValue<string>());
        Assert.Equal("north", firstCommand.PropagationMetadata.Items["security.context"]!["tenant"]!.GetValue<string>());
        var firstDispatch = await harness
            .GetRequiredService<ITaskDispatchRepository>()
            .GetById(IdFrom(firstCommand.DispatchId));
        Assert.Equal(
            "req-runtime-1",
            firstDispatch.Metadata["audit.context"]!["requestId"]!.GetValue<string>());
        Assert.Equal(
            "north",
            firstDispatch.Metadata["security.context"]!["tenant"]!.GetValue<string>());
        Assert.Equal(
            "correlation-propagation",
            firstDispatch.Metadata[OrchestrationMetadataConstants.OrchestrationMessageMetadataKey]!
                ["correlationId"]!.GetValue<string>());
        Assert.Equal("built-in-local", firstDispatch.Metadata["Runtime.Delivery.ProviderKey"]!.GetValue<string>());
        Assert.Equal(firstCommand.DispatchId, firstDispatch.Metadata["Runtime.Delivery.Command"]!["dispatchId"]!.GetValue<string>());
        Assert.Equal(firstCommand.TaskKey, firstDispatch.Metadata["Runtime.Delivery.Command"]!["taskKey"]!.GetValue<string>());

        await harness.ForwardAsync(firstCommand, BusinessPayload("response-one"), Success("service-a", "operation-a"));

        var secondCommand = harness.Dispatcher.Commands[1];
        Assert.Equal("req-runtime-1", secondCommand.PropagationMetadata!.Items["audit.context"]!["requestId"]!.GetValue<string>());
        Assert.Equal("north", secondCommand.PropagationMetadata.Items["security.context"]!["tenant"]!.GetValue<string>());
        var secondDispatch = await harness
            .GetRequiredService<ITaskDispatchRepository>()
            .GetById(IdFrom(secondCommand.DispatchId));
        Assert.Equal(
            "req-runtime-1",
            secondDispatch.Metadata["audit.context"]!["requestId"]!.GetValue<string>());

        var instance = await harness.GetInstanceAsync(firstCommand);
        var storedPropagation = instance.Metadata[OrchestrationMetadataConstants.OrchestrationPropagationMetadataKey];
        Assert.Equal("req-runtime-1", storedPropagation!["items"]!["audit.context"]!["requestId"]!.GetValue<string>());
    }

    [Fact]
    public async Task EngineUsesTriggerMetadataCorrelationAndTraceWhenPromoting()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.one", 1))));
        var propagationMetadata = new OrchestrationPropagationMetadata
        {
            Items =
            {
                [OrchestrationMetadataConstants.TriggerMetadataKey] = new OrchestrationTriggerMetadata
                {
                    CorrelationId = "trigger-correlation-1",
                    TraceId = "trace-runtime-1",
                    EventId = "event-runtime-1",
                    IdempotencyKey = "idempotency-runtime-1"
                }.ToJson()
            }
        };

        await harness.StartAsync(BusinessPayload("trigger"), null, propagationMetadata);

        var firstCommand = harness.Dispatcher.Commands.Single();
        var instance = await harness.GetInstanceAsync(firstCommand);
        Assert.Equal("trigger-correlation-1", instance.CorrelationId);
        Assert.Equal("trigger-correlation-1", firstCommand.MessageMetadata!.CorrelationId);
        Assert.Equal("trace-runtime-1", instance.Metadata["TriggerTraceId"]!.GetValue<string>());
        Assert.Equal("idempotency-runtime-1", instance.Metadata["TriggerIdempotencyKey"]!.GetValue<string>());
        Assert.Equal(
            "trace-runtime-1",
            firstCommand.PropagationMetadata!.Items[OrchestrationMetadataConstants.TriggerMetadataKey]!
                [nameof(OrchestrationTriggerMetadata.TraceId)]!.GetValue<string>());
    }

    [Fact]
    public async Task EngineReusesPromotedInstanceWhenStartIdempotencyKeyIsRetried()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.one", 1))));
        const string startIdempotencyKey = "mule:TriggerSaga:trigger:artifact-1:correlation-retry";

        await harness.StartAsync(
            BusinessPayload("trigger"),
            "correlation-retry",
            startIdempotencyKey: startIdempotencyKey);
        await harness.StartAsync(
            BusinessPayload("trigger"),
            "correlation-retry",
            startIdempotencyKey: startIdempotencyKey);

        var instances = await harness.GetRequiredService<IOrchestrationInstanceRepository>().GetRecent();
        var instance = Assert.Single(instances);

        Assert.Single(harness.Dispatcher.Commands);
        Assert.Equal(harness.Dispatcher.Commands[0].OrchestrationInstanceId, instance.Id.ToString());
        Assert.Equal(startIdempotencyKey, instance.StartIdempotencyKey);
        Assert.Equal(startIdempotencyKey, instance.Metadata["StartIdempotencyKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task EngineReusesPromotedInstanceWhenTriggerIdempotencyMetadataIsRetried()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.one", 1))));
        var propagationMetadata = new OrchestrationPropagationMetadata
        {
            Items =
            {
                [OrchestrationMetadataConstants.TriggerMetadataKey] = new OrchestrationTriggerMetadata
                {
                    CorrelationId = "trigger-correlation-retry",
                    IdempotencyKey = "trigger-event-1"
                }.ToJson()
            }
        };

        await harness.StartAsync(BusinessPayload("trigger"), null, propagationMetadata);
        await harness.StartAsync(BusinessPayload("trigger"), null, propagationMetadata);

        var instances = await harness.GetRequiredService<IOrchestrationInstanceRepository>().GetRecent();
        var instance = Assert.Single(instances);

        Assert.Single(harness.Dispatcher.Commands);
        Assert.Equal($"trigger:{harness.ArtifactId}:trigger-event-1", instance.StartIdempotencyKey);
    }

    [Fact]
    public async Task EnginePromotesWhenTriggerValidationSucceedsAndPassesValidationContext()
    {
        OrchestrationValidationRequest? capturedRequest = null;
        var validationExecutor = Substitute.For<IOrchestrationValidationExecutor>();
        validationExecutor
            .ValidateAsync(
                Arg.Do<OrchestrationValidationRequest>(request => capturedRequest = request),
                Arg.Any<CancellationToken>())
            .Returns(OrchestrationValidationResult.Success());
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(
                [EventTrigger(validationEnabled: true)],
                Stage("stage-one", 1, MessagingTask("task.after.trigger.validation", 1))),
            services => services.Replace(ServiceDescriptor.Scoped(_ => validationExecutor)));

        await harness.StartAsync(BusinessPayload("validated-trigger"), "correlation-trigger-validation");

        Assert.NotNull(capturedRequest);
        Assert.Equal("Trigger", capturedRequest.Phase);
        Assert.NotNull(capturedRequest.Trigger);
        Assert.Equal("trigger payload validation", capturedRequest.ValidationDsl);
        Assert.Equal("validated-trigger", capturedRequest.Payload!["value"]!.GetValue<string>());
        Assert.Single(harness.Dispatcher.Commands);
    }

    [Fact]
    public async Task EngineRejectsPromotionWhenTriggerValidationFails()
    {
        var validationExecutor = Substitute.For<IOrchestrationValidationExecutor>();
        validationExecutor
            .ValidateAsync(Arg.Any<OrchestrationValidationRequest>(), Arg.Any<CancellationToken>())
            .Returns(OrchestrationValidationResult.Failure(
                string.Empty,
                string.Empty,
                new Dictionary<string, JsonNode> { ["field"] = JsonValue.Create("missing")! }));
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(
                [EventTrigger(validationEnabled: true)],
                Stage("stage-one", 1, MessagingTask("task.not.dispatched", 1))),
            services => services.Replace(ServiceDescriptor.Scoped(_ => validationExecutor)));

        await harness.StartAsync(BusinessPayload("invalid-trigger"), "correlation-trigger-invalid");

        var instances = await harness.GetRequiredService<IOrchestrationInstanceRepository>().GetRecent();
        Assert.Empty(instances);
        Assert.Empty(harness.Dispatcher.Commands);
    }

    [Fact]
    public async Task EngineRetriesCallbackFailureWhenExecutionErrorCodeIsRetryable()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.retryable",
                1,
                retryPolicy: RetryPolicy(1, "TransientFailure")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-2");

        var firstCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(firstCommand, null, Failure("TransientFailure", "temporary outage"));

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var retryCommand = harness.Dispatcher.Commands[1];
        Assert.Equal(2, retryCommand.MessageMetadata.Attempt);
        var retryDispatch = await harness
            .GetRequiredService<ITaskDispatchRepository>()
            .GetById(IdFrom(retryCommand.DispatchId));
        Assert.Equal(
            2,
            retryDispatch.Metadata[OrchestrationMetadataConstants.OrchestrationMessageMetadataKey]!
                ["attempt"]!.GetValue<int>());

        await harness.ForwardAsync(retryCommand, BusinessPayload("retry-response"), Success());

        var instance = await harness.GetInstanceAsync(firstCommand);
        var attempts = (await harness.GetAttemptsAsync(firstCommand)).OrderBy(x => x.AttemptNumber).ToArray();

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(2, attempts.Length);
        Assert.Equal(TaskExecutionStatus.Failed, attempts[0].Status);
        Assert.Equal("TransientFailure", attempts[0].ErrorCode);
        Assert.Equal(TaskExecutionStatus.Completed, attempts[1].Status);
    }

    [Fact]
    public async Task EngineSchedulesRetryUsingFixedRetryDelay()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.delayed.retry",
                1,
                retryPolicy: RetryPolicy(1, "TransientFailure")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-delayed-retry");

        var failedCommand = harness.Dispatcher.Commands.Single();
        var failedOnUtc = DateTimeOffset.UtcNow;
        await harness.ForwardAsync(failedCommand, null, Failure("TransientFailure", "temporary outage"));

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var retryCommand = harness.Dispatcher.Commands[1];

        Assert.Equal("task.delayed.retry", retryCommand.TaskKey);
        Assert.NotNull(retryCommand.ScheduledOnUtc);
        Assert.True(retryCommand.ScheduledOnUtc.Value >= failedOnUtc.AddMilliseconds(500));
        Assert.Equal(2, retryCommand.MessageMetadata.Attempt);
    }

    [Fact]
    public async Task EngineRetriesWhenClientMapsExceptionToRetryableErrorCode()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.client.retryable",
                1,
                retryPolicy: RetryPolicy(1, "InventoryUnavailable")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-client-retry");

        var firstCommand = harness.Dispatcher.Commands.Single();
        var clientReport = await CreateClientFailureReportAsync<ReserveInventoryRequest>(
            firstCommand.MessageMetadata,
            new TransientClientFailureException("inventory dependency unavailable"),
            options => options.Map<TransientClientFailureException>(
                "InventoryUnavailable",
                isRetryableCandidate: true));

        Assert.Null(clientReport.Payload);
        Assert.Equal("InventoryUnavailable", clientReport.ResultMetadata.ErrorCode);
        Assert.True(clientReport.ResultMetadata.IsRetryableCandidate);

        await harness.ForwardAsync(firstCommand, clientReport.Payload, clientReport.ResultMetadata);

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var retryCommand = harness.Dispatcher.Commands[1];
        Assert.Equal(2, retryCommand.MessageMetadata.Attempt);

        await harness.ForwardAsync(retryCommand, BusinessPayload("retry-response"), Success());

        var instance = await harness.GetInstanceAsync(firstCommand);
        var attempts = (await harness.GetAttemptsAsync(firstCommand)).OrderBy(x => x.AttemptNumber).ToArray();

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, attempts[0].Status);
        Assert.Equal("InventoryUnavailable", attempts[0].ErrorCode);
        Assert.True(attempts[0].Metadata["ExecutionIsRetryableCandidate"]!.GetValue<bool>());
        Assert.Equal(TaskExecutionStatus.Completed, attempts[1].Status);
    }

    [Fact]
    public async Task EngineStopsWhenFailureCodeIsNotRetryable()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.permanent",
                1,
                retryPolicy: RetryPolicy(2, "TransientFailure")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-3");

        var command = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(command, null, Failure("PermanentFailure", "do not retry"));

        var instance = await harness.GetInstanceAsync(command);
        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);

        Assert.Single(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(1, instance.TotalTaskCount);
        Assert.Equal(0, instance.CompletedTaskCount);
        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal("PermanentFailure", attempt.ErrorCode);
    }

    [Fact]
    public async Task EngineDoesNotRetryWhenRetryPolicyHasNoRetryableErrorCodes()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.no.retry.codes",
                1,
                retryPolicy: RetryPolicy(2)))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-no-retry-codes");

        var command = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(command, null, Failure("TransientFailure", "temporary outage"));

        var instance = await harness.GetInstanceAsync(command);
        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);

        Assert.Single(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal("TransientFailure", attempt.ErrorCode);
    }

    [Fact]
    public async Task EngineDoesNotRetryWhenClientMarksMatchingErrorCodeAsNonRetryable()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.nonretryable.hint",
                1,
                retryPolicy: RetryPolicy(2, "TransientFailure")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-nonretryable-hint");

        var command = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(
            command,
            null,
            Failure("TransientFailure", "client says no retry", isRetryableCandidate: false));

        var instance = await harness.GetInstanceAsync(command);
        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);

        Assert.Single(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal("TransientFailure", attempt.ErrorCode);
        Assert.False(attempt.Metadata["ExecutionIsRetryableCandidate"]!.GetValue<bool>());
    }

    [Fact]
    public async Task EngineTreatsATerminalPigeonIdempotencyRejectionAsAFailureInsteadOfATimeout()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.squirrelbox.rejected",
                1,
                retryPolicy: RetryPolicy(2, "SquirrelBox.Inbox.MissingIdempotencyKey")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-pigeon-rejection");

        var command = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(
            command,
            null,
            Failure(
                "SquirrelBox.Inbox.MissingIdempotencyKey",
                "The incoming message does not contain an idempotency key.",
                isRetryableCandidate: false));

        var instance = await harness.GetInstanceAsync(command);
        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.Single(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal("SquirrelBox.Inbox.MissingIdempotencyKey", attempt.ErrorCode);
        Assert.False(attempt.Metadata["ExecutionIsRetryableCandidate"]!.GetValue<bool>());
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskCallbackFailed");
        Assert.DoesNotContain(transitions, transition => transition.TransitionType == "TaskTimedOut");
    }

    [Fact]
    public async Task EngineStopsAfterRetryBudgetIsExhausted()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.exhausted",
                1,
                retryPolicy: RetryPolicy(1, "TransientFailure")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-4");

        var firstCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(firstCommand, null, Failure("TransientFailure", "first failure"));

        var retryCommand = harness.Dispatcher.Commands[1];
        await harness.ForwardAsync(retryCommand, null, Failure("TransientFailure", "second failure"));

        var instance = await harness.GetInstanceAsync(firstCommand);
        var task = await harness.GetTaskAsync(firstCommand);
        var attempts = await harness.GetAttemptsAsync(firstCommand);

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal(2, attempts.Count);
    }

    [Fact]
    public async Task EngineContinuesAfterNonRetryableFailureWhenTaskPolicyAllowsIt()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage(
                "stage-one",
                1,
                MessagingTask("task.optional", 1, onErrorPolicy: OnErrorPolicy.Continue),
                MessagingTask("task.required", 2))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-5");

        var optionalCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(optionalCommand, null, Failure("IgnoredFailure", "optional task failed"));

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var requiredCommand = harness.Dispatcher.Commands[1];
        Assert.Equal("task.required", requiredCommand.TaskKey);

        await harness.ForwardAsync(requiredCommand, BusinessPayload("required-response"), Success());

        var instance = await harness.GetInstanceAsync(optionalCommand);
        var optionalAttempt = await harness.GetAttemptAsync(optionalCommand);

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, optionalAttempt.Status);
        Assert.Equal("IgnoredFailure", optionalAttempt.ErrorCode);
    }

    [Fact]
    public async Task EngineCompensatesCompletedTasksWhenStopAndCompensateTaskFails()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.completed",
                1,
                compensation: Compensation("task.completed.undo"))),
            Stage("stage-two", 2, MessagingTask(
                "task.failing",
                1,
                onErrorPolicy: OnErrorPolicy.StopAndCompensate))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-6");

        var completedCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(completedCommand, BusinessPayload("completed-response"), Success());

        var failingCommand = harness.Dispatcher.Commands[1];
        await harness.ForwardAsync(failingCommand, null, Failure("PermanentFailure", "requires compensation"));

        var instance = await harness.GetInstanceAsync(completedCommand);
        var compensationCommand = harness.Dispatcher.Commands[2];

        Assert.Equal(OrchestrationInstanceStatus.Compensated, instance.Status);
        Assert.Equal("task.completed", compensationCommand.TaskKey);
        Assert.False(compensationCommand.AwaitResponse);
        Assert.Contains("task.completed.undo", compensationCommand.SettingsPayload);
    }

    [Fact]
    public async Task EngineDoesNotCreateDuplicateCompensationsWhenFailureCallbackIsRepeated()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.completed.once",
                1,
                compensation: Compensation("task.completed.once.undo"))),
            Stage("stage-two", 2, MessagingTask(
                "task.failing.once",
                1,
                onErrorPolicy: OnErrorPolicy.StopAndCompensate))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-compensation-idempotent");

        var completedCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(completedCommand, BusinessPayload("completed-response"), Success());

        var failingCommand = harness.Dispatcher.Commands[1];
        await harness.ForwardAsync(failingCommand, null, Failure("PermanentFailure", "requires compensation"));
        await harness.ForwardAsync(failingCommand, null, Failure("PermanentFailure", "duplicate failure callback"));

        await harness.WaitUntilAsync(async () =>
            (await harness.GetCompensationsAsync(completedCommand))
                .SingleOrDefault()?.Status == "Completed");
        await harness.WaitUntilAsync(async () =>
            (await harness.GetInstanceAsync(completedCommand)).Status == OrchestrationInstanceStatus.Compensated);

        var instance = await harness.GetInstanceAsync(completedCommand);
        var compensations = await harness.GetCompensationsAsync(completedCommand);
        var transitions = await harness.GetTransitionsAsync(completedCommand);

        Assert.Equal(OrchestrationInstanceStatus.Compensated, instance.Status);
        Assert.Single(compensations);
        Assert.Equal(1, harness.Dispatcher.Commands.Count(command =>
            command.TaskKey == "task.completed.once" && !command.AwaitResponse));
        Assert.Equal(1, transitions.Count(transition => transition.TransitionType == "CompensationDispatchRecovered"));
    }

    [Fact]
    public async Task EngineCompensatesWhenClientMapsExceptionToPermanentErrorCode()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.completed",
                1,
                compensation: Compensation("task.completed.undo"))),
            Stage("stage-two", 2, MessagingTask(
                "task.client.permanent",
                1,
                retryPolicy: RetryPolicy(2, "TransientFailure"),
                onErrorPolicy: OnErrorPolicy.StopAndCompensate))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-client-compensation");

        var completedCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(completedCommand, BusinessPayload("completed-response"), Success());

        var failingCommand = harness.Dispatcher.Commands[1];
        var clientReport = await CreateClientFailureReportAsync<CapturePaymentRequest>(
            failingCommand.MessageMetadata,
            new PermanentClientFailureException("payment rejected"),
            options => options.Map<PermanentClientFailureException>(
                "PaymentRejected",
                isRetryableCandidate: false));

        await harness.ForwardAsync(failingCommand, clientReport.Payload, clientReport.ResultMetadata);

        var instance = await harness.GetInstanceAsync(completedCommand);
        var failedAttempt = await harness.GetAttemptAsync(failingCommand);
        var compensationCommand = harness.Dispatcher.Commands[2];

        Assert.Equal(OrchestrationInstanceStatus.Compensated, instance.Status);
        Assert.Equal("PaymentRejected", failedAttempt.ErrorCode);
        Assert.False(failedAttempt.Metadata["ExecutionIsRetryableCandidate"]!.GetValue<bool>());
        Assert.Equal("task.completed", compensationCommand.TaskKey);
        Assert.False(compensationCommand.AwaitResponse);
    }

    [Fact]
    public async Task EngineIgnoresDuplicateCallbackAfterTaskAlreadyCompleted()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.once", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-7");

        var command = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(command, BusinessPayload("first-response"), Success());
        await harness.ForwardAsync(command, BusinessPayload("duplicate-response"), Failure("LateFailure", "duplicate"));

        var instance = await harness.GetInstanceAsync(command);
        var attempt = await harness.GetAttemptAsync(command);
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(1, instance.TotalTaskCount);
        Assert.Equal(1, instance.CompletedTaskCount);
        Assert.Equal("first-response", attempt.ResponsePayload!["value"]!.GetValue<string>());
        Assert.Equal(1, transitions.Count(transition => transition.TransitionType == "TaskCallbackCompleted"));
        Assert.DoesNotContain(transitions, transition => transition.TransitionType == "TaskCallbackFailed");
    }

    [Fact]
    public async Task EngineIgnoresCallbackWhenMetadataDoesNotMatchCurrentRuntimeState()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.current", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-invalid-callback");

        var command = harness.Dispatcher.Commands.Single();
        command.MessageMetadata.OrchestrationInstanceId = Id.New().ToString();
        await harness.ForwardAsync(command, BusinessPayload("invalid-callback"), Success());

        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.Equal(TaskExecutionStatus.WaitingResponse, task.Status);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, attempt.Status);
        Assert.DoesNotContain(transitions, transition => transition.TransitionType == "TaskCallbackCompleted");
    }

    [Fact]
    public async Task EngineIgnoresCallbackWhenDispatchIdDoesNotMatchRuntimeState()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.dispatch.guard", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-invalid-dispatch");

        var command = harness.Dispatcher.Commands.Single();
        command.MessageMetadata.DispatchId = Id.New().ToString();
        await harness.ForwardAsync(command, BusinessPayload("invalid-dispatch-callback"), Success());

        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.Equal(TaskExecutionStatus.WaitingResponse, task.Status);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, attempt.Status);
        Assert.DoesNotContain(transitions, transition => transition.TransitionType == "TaskCallbackCompleted");
    }

    [Fact]
    public async Task EngineIgnoresCallbackWhenAttemptNumberDoesNotMatchRuntimeState()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.attempt.guard", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-invalid-attempt");

        var command = harness.Dispatcher.Commands.Single();
        command.MessageMetadata.Attempt = 2;
        await harness.ForwardAsync(command, BusinessPayload("invalid-attempt-callback"), Success());

        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.Equal(TaskExecutionStatus.WaitingResponse, task.Status);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, attempt.Status);
        Assert.DoesNotContain(transitions, transition => transition.TransitionType == "TaskCallbackCompleted");
    }

    [Fact]
    public async Task EngineRejectsCallbackAsRetryableWhenDispatchStateIsNotReadyYet()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.callback.race", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-callback-race");

        await harness.WaitUntilAsync(() => Task.FromResult(harness.Dispatcher.Commands.Count == 1));
        var command = harness.Dispatcher.Commands.Single();
        await harness.WaitUntilAsync(async () =>
            (await harness.GetTaskAsync(command)).Status == TaskExecutionStatus.WaitingResponse);
        await harness.WaitUntilAsync(async () =>
            string.IsNullOrWhiteSpace((await harness.GetInstanceAsync(command)).ActiveLeaseId));
        var taskRepository = harness.Services.GetRequiredService<ITaskExecutionRepository>();
        var attemptRepository = harness.Services.GetRequiredService<ITaskExecutionAttemptRepository>();
        var dispatchRepository = harness.Services.GetRequiredService<ITaskDispatchRepository>();
        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);
        var dispatch = await dispatchRepository.GetById(IdFrom(command.DispatchId));

        task.Status = TaskExecutionStatus.Running;
        task.WaitingSinceUtc = null;
        attempt.Status = TaskExecutionStatus.Running;
        attempt.WaitingSinceUtc = null;
        dispatch.DispatchStatus = "Enqueued";
        dispatch.SentOnUtc = null;
        await taskRepository.Update(task);
        await attemptRepository.Update(attempt);
        await dispatchRepository.Update(dispatch);

        var exception = await Assert.ThrowsAsync<OrchestrationCallbackNotReadyException>(() =>
            harness.ForwardAsync(command, BusinessPayload("early-response"), Success()));

        Assert.Contains("before runtime state was ready", exception.Message, StringComparison.OrdinalIgnoreCase);

        var now = DateTime.UtcNow;
        task.Status = TaskExecutionStatus.WaitingResponse;
        task.WaitingSinceUtc = now;
        attempt.Status = TaskExecutionStatus.WaitingResponse;
        attempt.WaitingSinceUtc = now;
        dispatch.DispatchStatus = "WaitingResponse";
        dispatch.SentOnUtc = now;
        await taskRepository.Update(task);
        await attemptRepository.Update(attempt);
        await dispatchRepository.Update(dispatch);

        await ForwardEventuallyAsync(harness, command, BusinessPayload("retry-response"), Success());

        var completedTask = await harness.GetTaskAsync(command);
        var completedAttempt = await harness.GetAttemptAsync(command);
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.Equal(TaskExecutionStatus.Completed, completedTask.Status);
        Assert.Equal(TaskExecutionStatus.Completed, completedAttempt.Status);
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskCallbackCompleted");
    }

    [Fact]
    public async Task EngineRejectsCallbackWhenAnotherRuntimeNodeOwnsTheInstanceLease()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.lease.guard", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-callback-lease");

        var command = harness.Dispatcher.Commands.Single();
        var instanceId = IdFrom(command.OrchestrationInstanceId);
        var instanceRepository = harness.GetRequiredService<IOrchestrationInstanceRepository>();
        var lease = await instanceRepository.TryAcquireLease(
            instanceId,
            "other-runtime-node",
            DateTime.UtcNow,
            DateTime.UtcNow.AddMinutes(1));

        Assert.NotNull(lease);
        await Assert.ThrowsAsync<OrchestrationInstanceLeaseUnavailableException>(() =>
            harness.ForwardAsync(command, BusinessPayload("blocked-response"), Success()));

        var blockedTask = await harness.GetTaskAsync(command);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, blockedTask.Status);

        await instanceRepository.ReleaseLease(instanceId, "other-runtime-node");
        await harness.ForwardAsync(command, BusinessPayload("released-response"), Success());

        var instance = await harness.GetInstanceAsync(command);
        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
    }

    [Fact]
    public async Task EngineAppliesOnlyOneCallbackWhenMultipleRuntimeNodesRaceSameReply()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.concurrent.reply", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-concurrent-reply");

        var command = harness.Dispatcher.Commands.Single();
        var replies = Enumerable
            .Range(0, 12)
            .Select(index => CompleteReplyIgnoringLeaseContentionAsync(harness, command, index))
            .ToArray();

        await Task.WhenAll(replies);

        var instance = await harness.GetInstanceAsync(command);
        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(TaskExecutionStatus.Completed, task.Status);
        Assert.Equal(TaskExecutionStatus.Completed, attempt.Status);
        Assert.Single(transitions.Where(transition => transition.TransitionType == "TaskCallbackCompleted"));
    }

    [Fact]
    public async Task EngineRetriesDispatchFailureUsingPersistedAttemptErrorCode()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.dispatch",
                1,
                retryPolicy: RetryPolicy(1, "CommandDispatchFailed")))));
        harness.Dispatcher.FailNext(new TimeoutException("transport unavailable"));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-8");

        try
        {
            await harness.WaitUntilAsync(() => Task.FromResult(harness.Dispatcher.Commands.Count == 2));
        }
        catch (TimeoutException exception)
        {
            var first = harness.Dispatcher.Commands.Single();
            var task = await harness.GetTaskAsync(first);
            var currentInstance = await harness.GetInstanceAsync(first);
            var currentAttempts = await harness.GetAttemptsAsync(first);
            throw new InvalidOperationException(
                $"Commands={harness.Dispatcher.Commands.Count}; Task={task.Status}; Instance={currentInstance.Status}; Lease={currentInstance.ActiveLeaseId}; Attempts={string.Join(',', currentAttempts.Select(item => $"{item.AttemptNumber}:{item.Status}:{item.ErrorCode}"))}",
                exception);
        }
        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var retryCommand = harness.Dispatcher.Commands[1];
        Assert.Equal(2, retryCommand.MessageMetadata.Attempt);

        await harness.ForwardAsync(retryCommand, BusinessPayload("dispatch-response"), Success());

        var instance = await harness.GetInstanceAsync(retryCommand);
        var attempts = (await harness.GetAttemptsAsync(retryCommand)).OrderBy(x => x.AttemptNumber).ToArray();

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal("CommandDispatchFailed", attempts[0].ErrorCode);
        Assert.Equal(TaskExecutionStatus.Completed, attempts[1].Status);
    }

    private static async Task CompleteReplyIgnoringLeaseContentionAsync(
        MessagingEngineHarness harness,
        RemoteCommand command,
        int index)
    {
        try
        {
            await harness.ForwardAsync(
                command,
                BusinessPayload($"concurrent-response-{index}"),
                Success());
        }
        catch (OrchestrationInstanceLeaseUnavailableException)
        {
        }
    }

    private static async Task ForwardEventuallyAsync(
        MessagingEngineHarness harness,
        RemoteCommand command,
        JsonNode? payload,
        OrchestrationExecutionResultMetadata? resultMetadata)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                await harness.ForwardAsync(command, payload, resultMetadata);
                return;
            }
            catch (OrchestrationInstanceLeaseUnavailableException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
        }
    }

    [Fact]
    public async Task EngineRetriesPreparationFailureUsingPersistedAttemptErrorCode()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(
                Stage("stage-one", 1, MessagingTask(
                    "task.prepare",
                    1,
                    retryPolicy: RetryPolicy(1, "PreparationTransient")))),
            services =>
            {
                services.AddScoped<SequencedTaskDispatchRequestPayloadPreparer>();
                services.Replace(ServiceDescriptor.Scoped<ITaskDispatchRequestPayloadPreparer>(provider =>
                    provider.GetRequiredService<SequencedTaskDispatchRequestPayloadPreparer>()));
            });
        var preparer = harness.GetRequiredService<SequencedTaskDispatchRequestPayloadPreparer>();
        preparer.FailNext("PreparationTransient", "preparation dependency unavailable");

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-9");

        Assert.Single(harness.Dispatcher.Commands);
        var retryCommand = harness.Dispatcher.Commands.Single();
        Assert.Equal(2, retryCommand.MessageMetadata.Attempt);

        await harness.ForwardAsync(retryCommand, BusinessPayload("prepared-response"), Success());

        var instance = await harness.GetInstanceAsync(retryCommand);
        var attempts = (await harness.GetAttemptsAsync(retryCommand)).OrderBy(x => x.AttemptNumber).ToArray();

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal("PreparationTransient", attempts[0].ErrorCode);
        Assert.Equal(2, preparer.Calls);
    }

    [Fact]
    public async Task EngineMarksRetryConfigurationFailedWhenRetryingUnsupportedTaskKind()
    {
        var task = HttpTask(
            "task.http.retry.invalid",
            1,
            retryPolicy: RetryPolicy(2, "HttpTransient"));
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, task)));
        var seeded = await harness.SeedFailedTaskAsync("stage-one", task, "HttpTransient");

        await harness.Engine.OrchestrateAsync(new ForwardIntent
        {
            ArtifactId = harness.ArtifactId.ToString(),
            IngressTransport = IngressTransport.Messaging,
            MessageMetadata = new OrchestrationMessageMetadata
            {
                SagaId = seeded.Instance.SagaId,
                OrchestrationInstanceId = seeded.Instance.Id.ToString(),
                CorrelationId = seeded.Instance.CorrelationId
            },
            Payload = BusinessPayload("retry-signal")
        });

        var instance = await harness.GetRequiredService<IOrchestrationInstanceRepository>().GetById(seeded.Instance.Id);
        var persistedTask = await harness.GetRequiredService<ITaskExecutionRepository>().GetById(seeded.Task.Id);
        var attempts = await harness.GetRequiredService<ITaskExecutionAttemptRepository>().GetByTaskExecutionId(seeded.Task.Id);
        var transitions = await harness.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(seeded.Instance.Id);

        Assert.Empty(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, persistedTask.Status);
        Assert.True(persistedTask.Metadata["RetrySuppressed"]!.GetValue<bool>());
        Assert.Contains("No runtime task adapter is configured", persistedTask.Metadata["RetryConfigurationError"]!.GetValue<string>());
        Assert.Single(attempts);
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskRetryConfigurationFailed");
    }

    [Fact]
    public async Task EngineMarksRetryConfigurationFailedWhenMessagingRetryHasNoConfiguration()
    {
        var task = MisconfiguredMessagingTask(
            "task.messaging.retry.invalid",
            1,
            RetryPolicy(2, "MessagingTransient"));
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, task)));
        var seeded = await harness.SeedFailedTaskAsync("stage-one", task, "MessagingTransient");

        await harness.Engine.OrchestrateAsync(new ForwardIntent
        {
            ArtifactId = harness.ArtifactId.ToString(),
            IngressTransport = IngressTransport.Messaging,
            MessageMetadata = new OrchestrationMessageMetadata
            {
                SagaId = seeded.Instance.SagaId,
                OrchestrationInstanceId = seeded.Instance.Id.ToString(),
                CorrelationId = seeded.Instance.CorrelationId
            },
            Payload = BusinessPayload("retry-signal")
        });

        var instance = await harness.GetRequiredService<IOrchestrationInstanceRepository>().GetById(seeded.Instance.Id);
        var persistedTask = await harness.GetRequiredService<ITaskExecutionRepository>().GetById(seeded.Task.Id);
        var transitions = await harness.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(seeded.Instance.Id);

        Assert.Empty(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.True(persistedTask.Metadata["RetrySuppressed"]!.GetValue<bool>());
        Assert.Contains("does not contain messaging task configuration", persistedTask.Metadata["RetryConfigurationError"]!.GetValue<string>());
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskRetryConfigurationFailed");
    }

    [Fact]
    public async Task EngineMarksRetryPreparationFailedWhenRetryPayloadPreparationFails()
    {
        var task = MessagingTask(
            "task.retry.prepare.fail",
            1,
            retryPolicy: RetryPolicy(2, "PreparationTransient"));
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(Stage("stage-one", 1, task)),
            services =>
            {
                services.AddScoped<SequencedTaskDispatchRequestPayloadPreparer>();
                services.Replace(ServiceDescriptor.Scoped<ITaskDispatchRequestPayloadPreparer>(provider =>
                    provider.GetRequiredService<SequencedTaskDispatchRequestPayloadPreparer>()));
            });
        var preparer = harness.GetRequiredService<SequencedTaskDispatchRequestPayloadPreparer>();
        preparer.FailNext("RetryPreparationFailed", "retry payload cannot be prepared");
        var seeded = await harness.SeedFailedTaskAsync("stage-one", task, "PreparationTransient");

        await harness.Engine.OrchestrateAsync(new ForwardIntent
        {
            ArtifactId = harness.ArtifactId.ToString(),
            IngressTransport = IngressTransport.Messaging,
            MessageMetadata = new OrchestrationMessageMetadata
            {
                SagaId = seeded.Instance.SagaId,
                OrchestrationInstanceId = seeded.Instance.Id.ToString(),
                CorrelationId = seeded.Instance.CorrelationId
            },
            Payload = BusinessPayload("retry-signal")
        });

        var instance = await harness.GetRequiredService<IOrchestrationInstanceRepository>().GetById(seeded.Instance.Id);
        var attempts = (await harness.GetRequiredService<ITaskExecutionAttemptRepository>()
            .GetByTaskExecutionId(seeded.Task.Id)).OrderBy(x => x.AttemptNumber).ToArray();
        var dispatch = await harness.GetRequiredService<ITaskDispatchRepository>().GetByAttemptId(attempts[1].Id);
        var transitions = await harness.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(seeded.Instance.Id);

        Assert.Empty(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(2, attempts.Length);
        Assert.Equal("PreparationTransient", attempts[0].ErrorCode);
        Assert.Equal("RetryPreparationFailed", attempts[1].ErrorCode);
        Assert.Equal("RetryPreparationFailed", attempts[1].Metadata["PreparationErrorCode"]!.GetValue<string>());
        Assert.Equal("Failed", dispatch.DispatchStatus);
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskRetryPreparationFailed");
    }

    [Fact]
    public async Task EngineMarksRetryQueueFailedWhenCallbackRetryHasNoBackchannel()
    {
        var task = MessagingTask(
            "task.retry.no.backchannel",
            1,
            retryPolicy: RetryPolicy(1, "TransientFailure"));
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(Stage("stage-one", 1, task)),
            services => services.Replace(ServiceDescriptor.Scoped<IGetIngressConfigurationByArtifactAccessor, EmptyIngressConfigurationAccessor>()));
        var seeded = await harness.SeedFailedTaskAsync("stage-one", task, "TransientFailure");

        await harness.Engine.OrchestrateAsync(new ForwardIntent
        {
            ArtifactId = harness.ArtifactId.ToString(),
            IngressTransport = IngressTransport.Messaging,
            MessageMetadata = new OrchestrationMessageMetadata
            {
                SagaId = seeded.Instance.SagaId,
                OrchestrationInstanceId = seeded.Instance.Id.ToString(),
                CorrelationId = seeded.Instance.CorrelationId
            },
            Payload = BusinessPayload("retry-signal")
        });

        var instance = await harness.GetRequiredService<IOrchestrationInstanceRepository>().GetById(seeded.Instance.Id);
        var attempts = (await harness.GetRequiredService<ITaskExecutionAttemptRepository>()
            .GetByTaskExecutionId(seeded.Task.Id)).OrderBy(x => x.AttemptNumber).ToArray();
        var dispatch = await harness.GetRequiredService<ITaskDispatchRepository>().GetByAttemptId(attempts[1].Id);
        var transitions = await harness.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(seeded.Instance.Id);

        Assert.Empty(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal("CommandDispatchFailed", attempts[1].ErrorCode);
        Assert.Equal("Failed", dispatch.DispatchStatus);
        Assert.Contains("requires a backchannel reply address", dispatch.FailureReason, StringComparison.Ordinal);
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskRetryQueueFailed");
    }

    [Fact]
    public async Task EngineAllowsFireAndForgetRetryWithoutBackchannel()
    {
        var task = MessagingTask(
            "task.retry.fire.and.forget",
            1,
            retryPolicy: RetryPolicy(1, "TransientFailure"),
            dispatchType: TaskDispatchType.FireAndForget);
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(Stage("stage-one", 1, task)),
            services => services.Replace(ServiceDescriptor.Scoped<IGetIngressConfigurationByArtifactAccessor, EmptyIngressConfigurationAccessor>()));
        var seeded = await harness.SeedFailedTaskAsync("stage-one", task, "TransientFailure");

        await harness.Engine.OrchestrateAsync(new ForwardIntent
        {
            ArtifactId = harness.ArtifactId.ToString(),
            IngressTransport = IngressTransport.Messaging,
            MessageMetadata = new OrchestrationMessageMetadata
            {
                SagaId = seeded.Instance.SagaId,
                OrchestrationInstanceId = seeded.Instance.Id.ToString(),
                CorrelationId = seeded.Instance.CorrelationId
            },
            Payload = BusinessPayload("retry-signal")
        });

        var command = Assert.Single(harness.Dispatcher.Commands);
        var attempts = (await harness.GetRequiredService<ITaskExecutionAttemptRepository>()
            .GetByTaskExecutionId(seeded.Task.Id)).OrderBy(x => x.AttemptNumber).ToArray();
        var dispatch = await harness.GetRequiredService<ITaskDispatchRepository>().GetByAttemptId(attempts[1].Id);
        var transitions = await harness.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(seeded.Instance.Id);

        Assert.False(command.AwaitResponse);
        Assert.Null(command.MessageMetadata.ReplyAddress);
        Assert.Equal(2, command.MessageMetadata.Attempt);
        Assert.NotNull(command.ScheduledOnUtc);
        Assert.Equal(TaskExecutionStatus.Completed, attempts[1].Status);
        Assert.Equal("Completed", dispatch.DispatchStatus);
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskRetryScheduled");
    }

    [Fact]
    public async Task EngineFailsCallbackWithoutExecutionResultMetadata()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask("task.metadata", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-10");

        var command = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(command, BusinessPayload("untrusted-response"), null);

        var instance = await harness.GetInstanceAsync(command);
        var attempt = await harness.GetAttemptAsync(command);

        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal("MissingExecutionResultMetadata", attempt.ErrorCode);
        Assert.Equal("untrusted-response", attempt.ResponsePayload!["value"]!.GetValue<string>());
        Assert.False(attempt.ResponsePayload.AsObject().ContainsKey(nameof(OrchestrationExecutionResultMetadata.Status)));
    }

    [Fact]
    public async Task EngineFailsCallbackWhenConfiguredResponseValidationFails()
    {
        OrchestrationValidationRequest? capturedRequest = null;
        var validationExecutor = Substitute.For<IOrchestrationValidationExecutor>();
        validationExecutor
            .ValidateAsync(
                Arg.Do<OrchestrationValidationRequest>(request => capturedRequest = request),
                Arg.Any<CancellationToken>())
            .Returns(OrchestrationValidationResult.Failure(
                string.Empty,
                "response contract was not satisfied",
                new Dictionary<string, JsonNode> { ["field"] = JsonValue.Create("reserved")! }));
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(Stage("stage-one", 1, MessagingTaskWithResponseValidation("task.response.validation", 1))),
            services => services.Replace(ServiceDescriptor.Scoped(_ => validationExecutor)));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-response-validation");

        var command = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(command, BusinessPayload("invalid-response"), Success("inventory", "reserve"));

        var instance = await harness.GetInstanceAsync(command);
        var task = await harness.GetTaskAsync(command);
        var attempt = await harness.GetAttemptAsync(command);
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.NotNull(capturedRequest);
        Assert.Equal("Response", capturedRequest.Phase);
        Assert.Equal("response validation dsl", capturedRequest.ValidationDsl);
        Assert.Equal("invalid-response", capturedRequest.Payload!["value"]!.GetValue<string>());
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal("ResponseShapeInvalid", attempt.ErrorCode);
        Assert.Equal("Validation", attempt.Metadata["ExecutionErrorType"]!.GetValue<string>());
        Assert.Equal("reserved", attempt.Metadata["Execution.Validation.field"]!.GetValue<string>());
        Assert.Equal("invalid-response", attempt.ResponsePayload!["value"]!.GetValue<string>());
        Assert.False(attempt.ResponsePayload.AsObject().ContainsKey(nameof(OrchestrationExecutionResultMetadata.ErrorCode)));
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskCallbackFailed");
    }

    [Fact]
    public async Task EngineCompletesFireAndForgetTaskWithoutCallback()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.fire-and-forget",
                1,
                dispatchType: TaskDispatchType.FireAndForget))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-11");

        await harness.WaitUntilAsync(() => Task.FromResult(harness.Dispatcher.Commands.Count == 1));
        var command = harness.Dispatcher.Commands.Single();
        await harness.WaitUntilAsync(async () =>
            (await harness.GetInstanceAsync(command)).Status == OrchestrationInstanceStatus.Completed);
        var instance = await harness.GetInstanceAsync(command);
        var task = await harness.GetTaskAsync(command);

        Assert.False(command.AwaitResponse);
        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(TaskExecutionStatus.Completed, task.Status);
    }

    [Fact]
    public async Task TimeoutProcessorLeavesWaitingTaskUntilTimeoutIsDue()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.waiting",
                1,
                timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(60), "TIMEOUT")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-12");

        var command = harness.Dispatcher.Commands.Single();
        var task = await harness.GetTaskAsync(command);
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        var processed = await processor.ProcessDueTimeoutsAsync(task.WaitingSinceUtc!.Value.AddSeconds(59));
        task = await harness.GetTaskAsync(command);

        Assert.Equal(0, processed);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, task.Status);
        Assert.Single(harness.Dispatcher.Commands);
    }

    [Fact]
    public async Task TimeoutProcessorSkipsTaskWhenAnotherRuntimeNodeOwnsTheInstanceLease()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.timeout.lease.guard",
                1,
                timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(1), "TIMEOUT")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-timeout-lease");

        var command = harness.Dispatcher.Commands.Single();
        var task = await harness.GetTaskAsync(command);
        var instanceId = IdFrom(command.OrchestrationInstanceId);
        var instanceRepository = harness.GetRequiredService<IOrchestrationInstanceRepository>();
        var lease = await instanceRepository.TryAcquireLease(
            instanceId,
            "timer-on-other-runtime-node",
            DateTime.UtcNow,
            DateTime.UtcNow.AddMinutes(1));
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        var dueOnUtc = task.WaitingSinceUtc!.Value.AddSeconds(2);

        var blocked = await processor.ProcessDueTimeoutsAsync(dueOnUtc);
        var blockedTimeout = await processor.ProcessTaskTimeoutAsync(task.Id, dueOnUtc);
        task = await harness.GetTaskAsync(command);

        Assert.NotNull(lease);
        Assert.Equal(0, blocked);
        Assert.True(blockedTimeout.RetryRequired);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, task.Status);

        await instanceRepository.ReleaseLease(instanceId, "timer-on-other-runtime-node");

        var processed = await processor.ProcessDueTimeoutsAsync(dueOnUtc);
        task = await harness.GetTaskAsync(command);

        Assert.Equal(1, processed);
        Assert.Equal(TaskExecutionStatus.TimedOut, task.Status);
    }

    [Fact]
    public async Task TimeoutProcessorRetriesTimedOutTaskUsingConfiguredRetryBudget()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.timeout.retry",
                1,
                retryPolicy: RetryPolicy(1, "PaymentTemporaryFailure"),
                timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(1), "TaskTimedOut")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-13");

        var firstCommand = harness.Dispatcher.Commands.Single();
        var firstTask = await harness.GetTaskAsync(firstCommand);
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        var processed = await processor.ProcessDueTimeoutsAsync(firstTask.WaitingSinceUtc!.Value.AddSeconds(2));

        Assert.Equal(1, processed);
        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var retryCommand = harness.Dispatcher.Commands[1];
        Assert.Equal(2, retryCommand.MessageMetadata.Attempt);

        await harness.ForwardAsync(retryCommand, BusinessPayload("timeout-retry-response"), Success());

        var instance = await harness.GetInstanceAsync(firstCommand);
        var attempts = (await harness.GetAttemptsAsync(firstCommand)).OrderBy(x => x.AttemptNumber).ToArray();
        var transitions = await harness.GetTransitionsAsync(firstCommand);

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(TaskExecutionStatus.TimedOut, attempts[0].Status);
        Assert.Equal("TaskTimedOut", attempts[0].ErrorCode);
        Assert.Equal(TaskExecutionStatus.Completed, attempts[1].Status);
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskTimedOut");
    }

    [Fact]
    public async Task TimeoutProcessorCommitsTimeoutStateBeforeAdvancingTheSaga()
    {
        var unitOfWork = new RecordingTimeoutStorageUnitOfWork();
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(
                Stage("stage-one", 1, MessagingTask(
                    "task.timeout.transaction",
                    1,
                    retryPolicy: RetryPolicy(1, "PaymentTemporaryFailure"),
                    timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(1), "TaskTimedOut")))),
            services => services.Replace(
                ServiceDescriptor.Scoped<IRuntimeStorageUnitOfWork>(_ => unitOfWork)));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-timeout-transaction");

        var command = harness.Dispatcher.Commands.Single();
        var task = await harness.GetTaskAsync(command);
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        unitOfWork.Operations.Clear();

        await processor.ProcessDueTimeoutsAsync(task.WaitingSinceUtc!.Value.AddSeconds(2));

        await harness.WaitUntilAsync(
            () => Task.FromResult(harness.Dispatcher.Commands.Count == 2),
            TimeSpan.FromSeconds(15));
        Assert.Equal(["Begin", "Defer", "Save", "Commit"], unitOfWork.Operations.Take(4));
        Assert.Equal(2, harness.Dispatcher.Commands.Count);
    }

    [Fact]
    public async Task EngineIgnoresStaleLateSuccessFromTimedOutAttemptAfterRetryWasDispatched()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.timeout.stale.callback",
                1,
                retryPolicy: RetryPolicy(1, "TIMEOUT"),
                timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(1), "TIMEOUT")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-stale-timeout-callback");

        var firstCommand = harness.Dispatcher.Commands.Single();
        var firstTask = await harness.GetTaskAsync(firstCommand);
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        await processor.ProcessDueTimeoutsAsync(firstTask.WaitingSinceUtc!.Value.AddSeconds(2));

        var retryCommand = harness.Dispatcher.Commands[1];
        await harness.ForwardAsync(firstCommand, BusinessPayload("late-first-attempt"), Success());

        var taskAfterLateCallback = await harness.GetTaskAsync(firstCommand);
        var attemptsAfterLateCallback = (await harness.GetAttemptsAsync(firstCommand))
            .OrderBy(x => x.AttemptNumber)
            .ToArray();
        var transitionsAfterLateCallback = await harness.GetTransitionsAsync(firstCommand);

        Assert.Equal(TaskExecutionStatus.WaitingResponse, taskAfterLateCallback.Status);
        Assert.Equal(TaskExecutionStatus.TimedOut, attemptsAfterLateCallback[0].Status);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, attemptsAfterLateCallback[1].Status);
        Assert.DoesNotContain(
            transitionsAfterLateCallback,
            transition =>
                transition.TransitionType == "TaskCallbackCompleted" &&
                transition.TaskExecutionAttemptId == attemptsAfterLateCallback[0].Id);

        await harness.ForwardAsync(retryCommand, BusinessPayload("retry-response"), Success());

        var instance = await harness.GetInstanceAsync(firstCommand);
        var attempts = (await harness.GetAttemptsAsync(firstCommand)).OrderBy(x => x.AttemptNumber).ToArray();

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(TaskExecutionStatus.TimedOut, attempts[0].Status);
        Assert.Equal(TaskExecutionStatus.Completed, attempts[1].Status);
    }

    [Fact]
    public async Task TimeoutProcessorContinuesAfterTimedOutTaskWhenTaskPolicyAllowsIt()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage(
                "stage-one",
                1,
                MessagingTask(
                    "task.timeout.optional",
                    1,
                    onErrorPolicy: OnErrorPolicy.Continue,
                    timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(1), "TIMEOUT")),
                MessagingTask("task.after-timeout", 2))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-14");

        var firstCommand = harness.Dispatcher.Commands.Single();
        var firstTask = await harness.GetTaskAsync(firstCommand);
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        await processor.ProcessDueTimeoutsAsync(firstTask.WaitingSinceUtc!.Value.AddSeconds(2));

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var secondCommand = harness.Dispatcher.Commands[1];
        Assert.Equal("task.after-timeout", secondCommand.TaskKey);

        await harness.ForwardAsync(secondCommand, BusinessPayload("after-timeout-response"), Success());

        var instance = await harness.GetInstanceAsync(firstCommand);
        var timedOutAttempt = await harness.GetAttemptAsync(firstCommand);

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(TaskExecutionStatus.TimedOut, timedOutAttempt.Status);
    }

    [Fact]
    public async Task TimeoutProcessorCompensatesCompletedTasksWhenTimedOutTaskRequiresCompensation()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.completed",
                1,
                compensation: Compensation("task.completed.undo"))),
            Stage("stage-two", 2, MessagingTask(
                "task.timeout.compensate",
                1,
                onErrorPolicy: OnErrorPolicy.StopAndCompensate,
                timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(1), "TIMEOUT")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-15");

        var completedCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(completedCommand, BusinessPayload("completed-response"), Success());

        var waitingCommand = harness.Dispatcher.Commands[1];
        var waitingTask = await harness.GetTaskAsync(waitingCommand);
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        await processor.ProcessDueTimeoutsAsync(waitingTask.WaitingSinceUtc!.Value.AddSeconds(2));

        var instance = await harness.GetInstanceAsync(completedCommand);
        var compensationCommand = harness.Dispatcher.Commands[2];

        Assert.Equal(OrchestrationInstanceStatus.Compensated, instance.Status);
        Assert.Equal("task.completed", compensationCommand.TaskKey);
        Assert.Contains("task.completed.undo", compensationCommand.SettingsPayload);
    }

    [Fact]
    public async Task TimeoutProcessorAppliesWaitGraceBeforeContinueDecision()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage(
                "stage-one",
                1,
                MessagingTask(
                    "task.timeout.wait",
                    1,
                    timeoutPolicy: WaitTimeoutPolicy(
                        Duration.FromSeconds(1),
                        Duration.FromSeconds(10),
                        OrchestrationActionOnTimeout.Continue)),
                MessagingTask("task.after-wait", 2))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-16");

        var firstCommand = harness.Dispatcher.Commands.Single();
        var firstTask = await harness.GetTaskAsync(firstCommand);
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        var firstProcessed = await processor.ProcessDueTimeoutsAsync(firstTask.WaitingSinceUtc!.Value.AddSeconds(2));
        var stillWaiting = await harness.GetTaskAsync(firstCommand);
        var secondProcessed = await processor.ProcessDueTimeoutsAsync(firstTask.WaitingSinceUtc!.Value.AddSeconds(5));

        Assert.Equal(1, firstProcessed);
        Assert.Equal(0, secondProcessed);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, stillWaiting.Status);
        Assert.Single(harness.Dispatcher.Commands);

        await processor.ProcessDueTimeoutsAsync(firstTask.WaitingSinceUtc!.Value.AddSeconds(13));

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        Assert.Equal("task.after-wait", harness.Dispatcher.Commands[1].TaskKey);
    }

    [Fact]
    public async Task TimeoutProcessorUsesReconcileRetryPolicyForTimedOutTask()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.timeout.reconcile",
                1,
                timeoutPolicy: ReconcileTimeoutPolicy(
                    Duration.FromSeconds(1),
                    RetryPolicy(1, "TaskTimedOut"))))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-17");

        var firstCommand = harness.Dispatcher.Commands.Single();
        var firstTask = await harness.GetTaskAsync(firstCommand);
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        await processor.ProcessDueTimeoutsAsync(firstTask.WaitingSinceUtc!.Value.AddSeconds(2));

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        Assert.Equal(2, harness.Dispatcher.Commands[1].MessageMetadata.Attempt);
    }

    [Fact]
    public async Task TimeoutProcessorCompletesWhenReconcileRetryEventuallySucceeds()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.timeout.reconcile.success",
                1,
                timeoutPolicy: ReconcileTimeoutPolicy(
                    Duration.FromSeconds(1),
                    RetryPolicy(1, "TaskTimedOut"))))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-reconcile-success");

        var firstCommand = harness.Dispatcher.Commands.Single();
        var firstTask = await harness.GetTaskAsync(firstCommand);
        var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
        await processor.ProcessDueTimeoutsAsync(firstTask.WaitingSinceUtc!.Value.AddSeconds(2));

        var retryCommand = harness.Dispatcher.Commands[1];
        await harness.ForwardAsync(retryCommand, BusinessPayload("reconcile-response"), Success());

        var instance = await harness.GetInstanceAsync(firstCommand);
        var attempts = (await harness.GetAttemptsAsync(firstCommand)).OrderBy(x => x.AttemptNumber).ToArray();

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(TaskExecutionStatus.TimedOut, attempts[0].Status);
        Assert.Equal(TaskExecutionStatus.Completed, attempts[1].Status);
    }

    [Fact]
    public async Task EngineSkipsStageWhenExecutionConditionIsFalseAndContinues()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-skipped", 1, EnabledCondition("false"), MessagingTask("task.not.sent", 1)),
            Stage("stage-next", 2, MessagingTask("task.after.stage.skip", 1),
                MessagingTask("task.disabled", 2) with { IsEnabled = false }),
            Stage("stage-disabled", 3, MessagingTask("task.in.disabled.stage", 1)) with { IsEnabled = false }));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-stage-condition");

        var command = harness.Dispatcher.Commands.Single();
        Assert.Equal("task.after.stage.skip", command.TaskKey);

        await harness.ForwardAsync(command, BusinessPayload("stage-condition-response"), Success());

        var instance = await harness.GetInstanceAsync(command);
        var stages = (await harness.GetStagesAsync(command)).OrderBy(x => x.Order).ToArray();
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(StageExecutionStatus.Skipped, stages[0].Status);
        Assert.Equal(StageExecutionStatus.Completed, stages[1].Status);
        Assert.Equal(2, instance.TotalTaskCount);
        Assert.Equal(2, instance.CompletedTaskCount);
        Assert.Contains(transitions, transition => transition.TransitionType == "StageSkipped");
    }

    [Fact]
    public async Task EngineFailsStageWhenEnabledConditionCannotBeEvaluated()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-expression", 1, EnabledCondition("$trigger.value == 'allowed'"), MessagingTask("task.not.sent", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-stage-condition-failure");

        var instanceRepository = harness.GetRequiredService<IOrchestrationInstanceRepository>();
        var instance = (await instanceRepository.GetRecent()).Single();
        var stages = await harness.GetRequiredService<IStageExecutionRepository>().GetByInstanceId(instance.Id);
        var transitions = await harness.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(instance.Id);

        Assert.Empty(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.Failed, instance.Status);
        Assert.Equal(StageExecutionStatus.Failed, stages.Single().Status);
        Assert.Contains(transitions, transition => transition.TransitionType == "StageConditionFailed");
    }

    [Fact]
    public async Task EngineSkipsTaskWhenExecutionConditionIsFalseAndContinues()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage(
                "stage-one",
                1,
                MessagingTask("task.skipped", 1, executionCondition: EnabledCondition("false")),
                MessagingTask("task.after.task.skip", 2))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-task-condition");

        var command = harness.Dispatcher.Commands.Single();
        Assert.Equal("task.after.task.skip", command.TaskKey);

        await harness.ForwardAsync(command, BusinessPayload("task-condition-response"), Success());

        var instance = await harness.GetInstanceAsync(command);
        var tasks = (await harness.GetTasksAsync(command)).OrderBy(x => x.TaskKey).ToArray();
        var transitions = await harness.GetTransitionsAsync(command);

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Contains(tasks, task => task.TaskKey == "task.skipped" && task.Status == TaskExecutionStatus.Skipped);
        Assert.Contains(tasks, task => task.TaskKey == "task.after.task.skip" && task.Status == TaskExecutionStatus.Completed);
        Assert.Equal(2, instance.TotalTaskCount);
        Assert.Equal(2, instance.CompletedTaskCount);
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskSkipped");
    }

    [Fact]
    public async Task EngineFailsTaskWhenExecutionConditionCannotBeEvaluated()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage(
                "stage-one",
                1,
                MessagingTask("task.condition.failure", 1, executionCondition: EnabledCondition("$trigger.value == 'allowed'")))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-task-condition-failure");

        var instanceRepository = harness.GetRequiredService<IOrchestrationInstanceRepository>();
        var instance = (await instanceRepository.GetRecent()).Single();
        var tasks = await harness.GetRequiredService<ITaskExecutionRepository>().GetByInstanceId(instance.Id);
        var transitions = await harness.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(instance.Id);
        var task = tasks.Single();

        Assert.Empty(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.Failed, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal("task.condition.failure", task.TaskKey);
        Assert.True(task.Metadata.ContainsKey("ConditionErrorCode"));
        Assert.True(task.Metadata["RetrySuppressed"]!.GetValue<bool>());
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskConditionFailed");
    }

    [Fact]
    public async Task EngineFailsUnsupportedTaskKindWithoutDispatchingCommand()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage(
                "stage-one",
                1,
                HttpTask("task.http.unsupported", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-unsupported-task");

        var instanceRepository = harness.GetRequiredService<IOrchestrationInstanceRepository>();
        var instance = (await instanceRepository.GetRecent()).Single();
        var tasks = await harness.GetRequiredService<ITaskExecutionRepository>().GetByInstanceId(instance.Id);
        var transitions = await harness.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(instance.Id);
        var task = tasks.Single();

        Assert.Empty(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal(TaskKind.Http, task.TaskKind);
        Assert.Equal("TaskRuntimeAdapterNotConfigured", task.Metadata["ExecutionErrorCode"]!.GetValue<string>());
        Assert.True(task.Metadata["RetrySuppressed"]!.GetValue<bool>());
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskDispatchAdapterMissing");
    }

    [Fact]
    public async Task EngineFailsCallbackTaskWhenBackchannelIsMissing()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(
                Stage(
                    "stage-one",
                    1,
                    MessagingTask("task.no.backchannel", 1))),
            services =>
            {
                services.Replace(ServiceDescriptor.Scoped<IGetIngressConfigurationByArtifactAccessor>(_ =>
                    new StaticIngressConfigurationByArtifactAccessor([])));
            });

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-missing-backchannel");

        var instanceRepository = harness.GetRequiredService<IOrchestrationInstanceRepository>();
        var instance = (await instanceRepository.GetRecent()).Single();
        var tasks = await harness.GetRequiredService<ITaskExecutionRepository>().GetByInstanceId(instance.Id);
        var dispatches = await harness.GetRequiredService<ITaskDispatchRepository>().GetScheduledOlderThan(DateTime.UtcNow.AddMinutes(1));
        var transitions = await harness.GetRequiredService<IExecutionTransitionRepository>().GetByInstanceId(instance.Id);
        var task = tasks.Single();
        var dispatch = dispatches.Single();

        Assert.Empty(harness.Dispatcher.Commands);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        Assert.Equal(TaskExecutionStatus.Failed, task.Status);
        Assert.Equal("Failed", dispatch.DispatchStatus);
        Assert.Contains("requires a backchannel reply address", dispatch.FailureReason, StringComparison.Ordinal);
        Assert.Contains(transitions, transition => transition.TransitionType == "TaskDispatchQueueFailed");
    }

    [Fact]
    public async Task EngineNavigatesForwardBranchAndSkipsIntermediateStages()
    {
        var sourceStageId = Id.New();
        var targetStageId = Id.New();
        var branch = new BranchRuleArtifact(
            Id.New(),
            ElementType.Stage,
            sourceStageId,
            EnabledCondition("true"),
            ElementType.Stage,
            targetStageId);

        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(sourceStageId, "stage-source", 1, [], [branch], MessagingTask("task.source", 1)),
            Stage("stage-middle", 2, MessagingTask("task.middle", 1)),
            StageWithGraph(targetStageId, "stage-target", 3, [], [], MessagingTask("task.target", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-branch");

        var sourceCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(sourceCommand, BusinessPayload("source-response"), Success());

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var targetCommand = harness.Dispatcher.Commands[1];
        Assert.Equal("task.target", targetCommand.TaskKey);

        await harness.ForwardAsync(targetCommand, BusinessPayload("target-response"), Success());

        var instance = await harness.GetInstanceAsync(sourceCommand);
        var stages = (await harness.GetStagesAsync(sourceCommand)).OrderBy(x => x.Order).ToArray();
        var transitions = await harness.GetTransitionsAsync(sourceCommand);

        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Contains(stages, stage => stage.StageKey == "stage-middle" && stage.Status == StageExecutionStatus.Skipped);
        Assert.Equal(3, instance.TotalTaskCount);
        Assert.Equal(3, instance.CompletedTaskCount);
        Assert.DoesNotContain(harness.Dispatcher.Commands, command => command.TaskKey == "task.middle");
        Assert.Contains(transitions, transition => transition.TransitionType == "BranchTaken");
    }

    [Fact]
    public async Task EngineFailsStageWhenBranchConditionCannotBeEvaluated()
    {
        var sourceStageId = Id.New();
        var targetStageId = Id.New();
        var branch = new BranchRuleArtifact(
            Id.New(),
            ElementType.Stage,
            sourceStageId,
            EnabledCondition("$trigger.value == 'allowed'"),
            ElementType.Stage,
            targetStageId);

        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(sourceStageId, "stage-source", 1, [], [branch], MessagingTask("task.source", 1)),
            StageWithGraph(targetStageId, "stage-target", 2, [], [], MessagingTask("task.target", 1))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-branch-failure");

        var sourceCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(sourceCommand, BusinessPayload("source-response"), Success());

        var instance = await harness.GetInstanceAsync(sourceCommand);
        var stages = await harness.GetStagesAsync(sourceCommand);
        var sourceStage = stages.Single(stage => stage.StageKey == "stage-source");
        var transitions = await harness.GetTransitionsAsync(sourceCommand);

        Assert.Equal(OrchestrationInstanceStatus.Failed, instance.Status);
        Assert.Equal(StageExecutionStatus.Failed, sourceStage.Status);
        Assert.Equal("ConditionAdapterNotConfigured", sourceStage.Metadata["BranchErrorCode"]!.GetValue<string>());
        Assert.Contains("requires a DSL condition adapter", sourceStage.Metadata["BranchErrorMessage"]!.GetValue<string>());
        Assert.DoesNotContain(harness.Dispatcher.Commands, command => command.TaskKey == "task.target");
        Assert.Contains(transitions, transition => transition.TransitionType == "BranchEvaluationFailed");
    }

    [Fact]
    public async Task EngineDispatchesParallelTasksAndWaitsForAllBeforeContinuing()
    {
        var groupId = Id.New();

        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(
                Id.New(),
                "stage-parallel",
                1,
                [new ParallelGroupArtifact(groupId, ParallelJoinPolicy.WaitAll, null)],
                [],
                MessagingTask("task.parallel.a", 1, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.parallel.b", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.parallel.c", 3, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.after.parallel", 4))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-parallel");

        Assert.Equal(3, harness.Dispatcher.Commands.Count);
        var firstParallel = harness.Dispatcher.Commands.Single(command => command.TaskKey == "task.parallel.a");
        var secondParallel = harness.Dispatcher.Commands.Single(command => command.TaskKey == "task.parallel.b");
        var thirdParallel = harness.Dispatcher.Commands.Single(command => command.TaskKey == "task.parallel.c");
        Assert.Equal(firstParallel.Payload, secondParallel.Payload);
        Assert.Equal(firstParallel.Payload, thirdParallel.Payload);

        await harness.ForwardAsync(firstParallel, BusinessPayload("parallel-a"), Success());
        Assert.Equal(3, harness.Dispatcher.Commands.Count);
        Assert.Equal(1, (await harness.GetInstanceAsync(firstParallel)).CompletedTaskCount);

        await harness.ForwardAsync(secondParallel, BusinessPayload("parallel-b"), Success());
        Assert.Equal(3, harness.Dispatcher.Commands.Count);
        await harness.ForwardAsync(thirdParallel, BusinessPayload("parallel-c"), Success());

        Assert.Equal(4, harness.Dispatcher.Commands.Count);
        var afterParallel = harness.Dispatcher.Commands[3];
        Assert.Equal("task.after.parallel", afterParallel.TaskKey);

        await harness.ForwardAsync(afterParallel, BusinessPayload("after-parallel"), Success());

        var instance = await harness.GetInstanceAsync(firstParallel);
        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
        Assert.Equal(4, instance.TotalTaskCount);
        Assert.Equal(4, instance.CompletedTaskCount);
    }

    [Fact]
    public async Task EngineHonorsConfiguredParallelAgentLimit()
    {
        var groupId = Id.New();

        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(
                Id.New(),
                "stage-throttled-parallel",
                1,
                [new ParallelGroupArtifact(groupId, ParallelJoinPolicy.WaitAll, 1)],
                [],
                MessagingTask("task.parallel.one", 1, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.parallel.two", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.after.parallel.limit", 3))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-parallel-limit");

        Assert.Single(harness.Dispatcher.Commands);
        var firstParallel = harness.Dispatcher.Commands[0];
        Assert.Equal("task.parallel.one", firstParallel.TaskKey);

        await harness.ForwardAsync(firstParallel, BusinessPayload("parallel-one"), Success());

        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var secondParallel = harness.Dispatcher.Commands[1];
        Assert.Equal("task.parallel.two", secondParallel.TaskKey);

        await harness.ForwardAsync(secondParallel, BusinessPayload("parallel-two"), Success());

        Assert.Equal(3, harness.Dispatcher.Commands.Count);
        var afterParallel = harness.Dispatcher.Commands[2];
        Assert.Equal("task.after.parallel.limit", afterParallel.TaskKey);

        await harness.ForwardAsync(afterParallel, BusinessPayload("after-parallel-limit"), Success());

        var instance = await harness.GetInstanceAsync(firstParallel);
        Assert.Equal(OrchestrationInstanceStatus.Completed, instance.Status);
    }

    [Theory]
    [InlineData(OnErrorPolicy.Stop)]
    [InlineData(OnErrorPolicy.Continue)]
    public async Task ParallelFailureDoesNotFinishOrStopOtherTasksBeforeTheyRespond(OnErrorPolicy policy)
    {
        var groupId = Id.New();
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(Id.New(), "stage-parallel", 1,
                [new ParallelGroupArtifact(groupId, ParallelJoinPolicy.WaitAll, null)], [],
                MessagingTask("task.fail", 1, onErrorPolicy: policy, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.other1", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.other2", 3, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId))));

        await harness.StartAsync(BusinessPayload("trigger"), "parallel-failure-barrier");
        var failed = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.fail");
        var other1 = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.other1");
        var other2 = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.other2");
        await harness.ForwardAsync(failed, null, Failure("PermanentFailure", "failed"));
        Assert.Equal(OrchestrationInstanceStatus.Running, (await harness.GetInstanceAsync(failed)).Status);
        await harness.ForwardAsync(other1, BusinessPayload("one"), Success());
        Assert.Equal(OrchestrationInstanceStatus.Running, (await harness.GetInstanceAsync(failed)).Status);
        await harness.ForwardAsync(other2, BusinessPayload("two"), Success());
        Assert.Equal(TaskExecutionStatus.Completed, (await harness.GetTaskAsync(other1)).Status);
        Assert.Equal(TaskExecutionStatus.Completed, (await harness.GetTaskAsync(other2)).Status);
        Assert.Equal(policy == OnErrorPolicy.Continue ? OrchestrationInstanceStatus.Completed : OrchestrationInstanceStatus.DeadLettered,
            (await harness.GetInstanceAsync(failed)).Status);
    }

    [Fact]
    public async Task ParallelFailureStillDispatchesRemainingMembersWhenConcurrencyIsLimited()
    {
        var group = Id.New();
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(Id.New(), "limited-group", 1, [new ParallelGroupArtifact(group, ParallelJoinPolicy.WaitAll, 2)], [],
                MessagingTask("task.fail", 1, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.active", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.pending", 3, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group))));
        await harness.StartAsync(BusinessPayload("trigger"), "parallel-limited-failure");
        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        var failed = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.fail");
        var active = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.active");
        await harness.ForwardAsync(failed, null, Failure("PermanentFailure", "failed"));
        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        await harness.ForwardAsync(active, BusinessPayload("active"), Success());
        var pending = Assert.Single(harness.Dispatcher.Commands.Where(x => x.TaskKey == "task.pending"));
        Assert.Equal(OrchestrationInstanceStatus.Running, (await harness.GetInstanceAsync(failed)).Status);
        await harness.ForwardAsync(pending, BusinessPayload("pending"), Success());
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, (await harness.GetInstanceAsync(failed)).Status);
    }

    [Fact]
    public async Task ParallelRetryOnlyReexecutesTheFailedTaskAndWaitsForAllMembers()
    {
        var group = Id.New();
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(Id.New(), "parallel-retry", 1, [new ParallelGroupArtifact(group, ParallelJoinPolicy.WaitAll, null)], [],
                MessagingTask("task.retry", 1, retryPolicy: RetryPolicy(1, "TransientFailure"), executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.other1", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.other2", 3, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group))));
        await harness.StartAsync(BusinessPayload("trigger"), "parallel-retry");
        var failed = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.retry");
        var other1 = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.other1");
        var other2 = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.other2");
        await harness.ForwardAsync(failed, null, Failure("TransientFailure", "retry", true));
        var retry = harness.Dispatcher.Commands.Last();
        Assert.Equal("task.retry", retry.TaskKey);
        Assert.Equal(4, harness.Dispatcher.Commands.Count);
        await harness.ForwardAsync(other2, BusinessPayload("two"), Success());
        await harness.ForwardAsync(retry, BusinessPayload("retry succeeded"), Success());
        Assert.Equal(OrchestrationInstanceStatus.Running, (await harness.GetInstanceAsync(failed)).Status);
        await harness.ForwardAsync(other1, BusinessPayload("one"), Success());
        Assert.Equal(OrchestrationInstanceStatus.Completed, (await harness.GetInstanceAsync(failed)).Status);
        Assert.Equal(4, harness.Dispatcher.Commands.Count);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task ReconcileProcessesBothOverdueParallelTasksWhenOneRetries(bool missingWaitingTimestamp, bool processDirectly, bool missingDeadline)
    {
        var group = Id.New();
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(Id.New(), "parallel-overdue", 1, [new ParallelGroupArtifact(group, ParallelJoinPolicy.WaitAll, null)], [],
                MessagingTask("task.retry", 1, retryPolicy: RetryPolicy(1, "TIMEOUT"),
                    timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(60), "TIMEOUT"), executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.other", 2, timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(60), "TIMEOUT"),
                    executionMode: TaskExecutionMode.Parallel, parallelGroupId: group))));
        await harness.StartAsync(BusinessPayload("trigger"), "parallel-overdue");
        var retryCommand = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.retry");
        var otherCommand = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.other");
        var repository = harness.GetRequiredService<ITaskExecutionRepository>();
        var attemptRepository = harness.GetRequiredService<ITaskExecutionAttemptRepository>();
        var dispatchRepository = harness.GetRequiredService<ITaskDispatchRepository>();
        foreach (var command in new[] { retryCommand, otherCommand })
        {
            var task = await harness.GetTaskAsync(command);
            var sentOnUtc = DateTime.UtcNow.AddMinutes(-2);
            var attempt = await harness.GetAttemptAsync(command);
            var dispatch = await dispatchRepository.GetById(attempt.DispatchId!.Value);
            attempt.WaitingSinceUtc = sentOnUtc;
            dispatch.SentOnUtc = sentOnUtc;
            await attemptRepository.Update(attempt);
            harness.SeedDispatchSnapshot(dispatch);
            task.WaitingSinceUtc = missingWaitingTimestamp ? null : sentOnUtc;
            task.ResponseDeadlineUtc = missingDeadline ? null : sentOnUtc.AddSeconds(60);
            task.TimeoutActionId = null;
            await repository.Update(task);
        }

        if (processDirectly)
        {
            var processor = harness.GetRequiredService<IOrchestrationTimeoutProcessor>();
            foreach (var command in new[] { retryCommand, otherCommand })
                Assert.True((await processor.ProcessTaskTimeoutAsync((await harness.GetTaskAsync(command)).Id, DateTime.UtcNow)).Applied);
        }
        else
        {
            var instance = await harness.GetInstanceAsync(retryCommand);
            var result = await harness.GetRequiredService<IOrchestrationReconciliationService>().ReconcileAsync(instance.Id.ToString());
            Assert.Equal("Recovered", result.Status);
        }
        Assert.Contains(harness.Dispatcher.Commands, command => command.TaskKey == "task.retry" && command.MessageMetadata.Attempt == 2);
        Assert.Equal(TaskExecutionStatus.TimedOut, (await harness.GetTaskAsync(otherCommand)).Status);
        Assert.Equal(TaskExecutionStatus.TimedOut, (await harness.GetAttemptsAsync(retryCommand)).Single(x => x.AttemptNumber == 1).Status);
    }

    [Fact]
    public async Task TimeoutDoesNotApplyAnOlderAttemptWhenCurrentAttemptIsMissing()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage", 1, MessagingTask("task", 1, timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(60), "TIMEOUT")))));
        await harness.StartAsync(BusinessPayload("trigger"), "missing-current-attempt");
        var command = Assert.Single(harness.Dispatcher.Commands);
        var task = await harness.GetTaskAsync(command);
        task.LastAttemptNumber = 2;
        task.ResponseDeadlineUtc = DateTime.UtcNow.AddMinutes(-1);
        await harness.GetRequiredService<ITaskExecutionRepository>().Update(task);

        var result = await harness.GetRequiredService<IOrchestrationTimeoutProcessor>().ProcessTaskTimeoutAsync(task.Id, DateTime.UtcNow);

        Assert.False(result.Applied);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, (await harness.GetAttemptAsync(command)).Status);
        Assert.Single(harness.Dispatcher.Commands);
    }

    [Fact]
    public async Task ParallelTimeoutDoesNotCancelOtherMembersOrCompleteTheStage()
    {
        var group = Id.New();
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(Id.New(), "parallel-timeout", 1, [new ParallelGroupArtifact(group, ParallelJoinPolicy.WaitAll, null)], [],
                MessagingTask("task.timeout", 1, timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(60), "TIMEOUT"), executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.other1", 2, timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(120), "TIMEOUT"), executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.other2", 3, timeoutPolicy: TimeoutPolicy(Duration.FromSeconds(120), "TIMEOUT"), executionMode: TaskExecutionMode.Parallel, parallelGroupId: group))));
        await harness.StartAsync(BusinessPayload("trigger"), "parallel-timeout");
        var timedOut = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.timeout");
        var other1 = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.other1");
        var other2 = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.other2");
        var task = await harness.GetTaskAsync(timedOut);
        var result = await harness.GetRequiredService<IOrchestrationTimeoutProcessor>()
            .ProcessTaskTimeoutAsync(task.Id, task.WaitingSinceUtc!.Value.AddSeconds(61));
        Assert.True(result.Applied);
        Assert.Equal(OrchestrationInstanceStatus.Running, (await harness.GetInstanceAsync(timedOut)).Status);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, (await harness.GetTaskAsync(other1)).Status);
        Assert.Equal(TaskExecutionStatus.WaitingResponse, (await harness.GetTaskAsync(other2)).Status);
        await harness.ForwardAsync(other1, BusinessPayload("one"), Success());
        await harness.ForwardAsync(other2, BusinessPayload("two"), Success());
        Assert.Equal(OrchestrationInstanceStatus.Idle, (await harness.GetInstanceAsync(timedOut)).Status);
    }

    [Fact]
    public async Task RecoveredTaskInLaterGroupWaitsForEarlierGroup()
    {
        var firstGroup = Id.New(); var secondGroup = Id.New();
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(Id.New(), "ordered-groups", 1,
                [new ParallelGroupArtifact(firstGroup, ParallelJoinPolicy.WaitAll, null), new ParallelGroupArtifact(secondGroup, ParallelJoinPolicy.WaitAll, null)], [],
                MessagingTask("first.one", 1, executionMode: TaskExecutionMode.Parallel, parallelGroupId: firstGroup),
                MessagingTask("first.two", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: firstGroup),
                MessagingTask("second.one", 3, executionMode: TaskExecutionMode.Parallel, parallelGroupId: secondGroup))));
        await harness.StartAsync(BusinessPayload("trigger"), "ordered-group-recovery");
        var first = harness.Dispatcher.Commands.Single(x => x.TaskKey == "first.one");
        var second = harness.Dispatcher.Commands.Single(x => x.TaskKey == "first.two");
        var instance = await harness.GetInstanceAsync(first);
        var stage = (await harness.GetStagesAsync(first)).Single();
        var cancelled = new TaskExecution
        {
            Id = Id.New(), OrchestrationInstanceId = instance.Id, StageExecutionId = stage.Id, TaskKey = "second.one",
            TaskKind = TaskKind.Messaging, ParallelGroupId = secondGroup, Status = TaskExecutionStatus.Cancelled,
            LastAttemptNumber = 1, CorrelationId = instance.CorrelationId
        };
        cancelled.Metadata["Recovery.ResumeCancelled"] = JsonValue.Create(true);
        await harness.Services.GetRequiredService<ITaskExecutionRepository>().Create(cancelled);
        await harness.ForwardAsync(first, BusinessPayload("one"), Success());
        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        await harness.ForwardAsync(second, BusinessPayload("two"), Success());
        var resumed = Assert.Single(harness.Dispatcher.Commands.Where(x => x.TaskKey == "second.one"));
        await harness.ForwardAsync(resumed, BusinessPayload("resumed"), Success());
        Assert.Equal(OrchestrationInstanceStatus.Completed, (await harness.GetInstanceAsync(first)).Status);
    }

    [Fact]
    public async Task RecoverRetriesAllFailedParallelMembersWithoutRepeatingSuccessfulMembers()
    {
        var group = Id.New();
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(Id.New(), "multiple-failures", 1, [new ParallelGroupArtifact(group, ParallelJoinPolicy.WaitAll, null)], [],
                MessagingTask("task.fail1", 1, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.fail2", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.success", 3, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group))));
        await harness.StartAsync(BusinessPayload("trigger"), "parallel-multiple-failures");
        var first = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.fail1");
        var second = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.fail2");
        var success = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.success");
        await harness.ForwardAsync(first, null, Failure("PermanentFailure", "one"));
        await harness.ForwardAsync(second, null, Failure("PermanentFailure", "two"));
        await harness.ForwardAsync(success, BusinessPayload("success"), Success());
        var instance = await harness.GetInstanceAsync(first);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        var recovery = await harness.GetRequiredService<IOrchestrationRecoveryService>().RecoverTerminalAsync(instance.Id.ToString());
        Assert.True(recovery.Succeeded, recovery.Message);
        var replays = harness.Dispatcher.Commands.Skip(3).ToArray();
        Assert.Equal(2, replays.Length);
        Assert.DoesNotContain(replays, x => x.TaskKey == "task.success");
        foreach (var replay in replays) await harness.ForwardAsync(replay, BusinessPayload(replay.TaskKey), Success());
        Assert.Equal(OrchestrationInstanceStatus.Completed, (await harness.GetInstanceAsync(first)).Status);
    }

    [Fact]
    public async Task RecoverMultipleFailedParallelMembersRespectsConcurrencyLimit()
    {
        var group = Id.New();
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(Id.New(), "limited-recovery", 1, [new ParallelGroupArtifact(group, ParallelJoinPolicy.WaitAll, 1)], [],
                MessagingTask("task.fail1", 1, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.fail2", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group),
                MessagingTask("task.success", 3, executionMode: TaskExecutionMode.Parallel, parallelGroupId: group))));
        await harness.StartAsync(BusinessPayload("trigger"), "parallel-limited-recovery");
        var first = Assert.Single(harness.Dispatcher.Commands);
        await harness.ForwardAsync(first, null, Failure("PermanentFailure", "one"));
        var second = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.fail2");
        await harness.ForwardAsync(second, null, Failure("PermanentFailure", "two"));
        var success = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.success");
        await harness.ForwardAsync(success, BusinessPayload("success"), Success());
        var instance = await harness.GetInstanceAsync(first);
        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        var recovery = await harness.GetRequiredService<IOrchestrationRecoveryService>().RecoverTerminalAsync(instance.Id.ToString());
        Assert.True(recovery.Succeeded, recovery.Message);
        Assert.Equal(4, harness.Dispatcher.Commands.Count);
        var replay1 = harness.Dispatcher.Commands[3];
        await harness.ForwardAsync(replay1, BusinessPayload("replay1"), Success());
        Assert.Equal(5, harness.Dispatcher.Commands.Count);
        var replay2 = harness.Dispatcher.Commands[4];
        Assert.NotEqual(replay1.TaskKey, replay2.TaskKey);
        await harness.ForwardAsync(replay2, BusinessPayload("replay2"), Success());
        Assert.Equal(OrchestrationInstanceStatus.Completed, (await harness.GetInstanceAsync(first)).Status);
    }

    [Theory]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, true, false, false, false, false)]
    [InlineData(true, true, true, false, false, false)]
    [InlineData(true, false, false, true, false, false)]
    [InlineData(true, false, false, false, true, false)]
    [InlineData(false, false, false, false, true, false)]
    [InlineData(true, false, false, false, true, true)]
    public async Task RecoverParallelGroupResumesOnlyConfirmedCancelledDeliveries(bool confirmedCancellation, bool alreadyCompleted, bool laterStageExecuted, bool failedStage, bool reconcile, bool idle)
    {
        var groupId = Id.New();
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(Id.New(), "stage-parallel", 1,
                [new ParallelGroupArtifact(groupId, ParallelJoinPolicy.WaitAll, null)], [],
                MessagingTask("task.fail", 1, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.other1", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.other2", 3, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId))));
        await harness.StartAsync(BusinessPayload("trigger"), "parallel-recovery");
        await harness.WaitUntilAsync(() => Task.FromResult(harness.Dispatcher.Commands.Count == 3));
        var failed = harness.Dispatcher.Commands.Single(x => x.TaskKey == "task.fail");
        var others = harness.Dispatcher.Commands.Where(x => x.TaskKey != "task.fail").ToArray();
        await harness.WaitUntilAsync(async () =>
            (await harness.GetTasksAsync(failed)).All(task => task.Status == TaskExecutionStatus.WaitingResponse));
        await harness.ForwardAsync(failed, null, Failure("PermanentFailure", "failed"));
        var instance = await harness.GetInstanceAsync(failed);
        instance.Status = idle ? OrchestrationInstanceStatus.Idle : reconcile ? OrchestrationInstanceStatus.Running : alreadyCompleted ? OrchestrationInstanceStatus.Completed : OrchestrationInstanceStatus.DeadLettered;
        if (alreadyCompleted) { instance.CompletedOnUtc = DateTime.UtcNow; instance.FinalOutcome = "Completed"; }
        await harness.Services.GetRequiredService<IOrchestrationInstanceRepository>().Update(instance);
        var taskRepository = harness.Services.GetRequiredService<ITaskExecutionRepository>();
        var attemptRepository = harness.Services.GetRequiredService<ITaskExecutionAttemptRepository>();
        var dispatchRepository = harness.Services.GetRequiredService<ITaskDispatchRepository>();
        if (failedStage)
        {
            var stage = (await harness.GetStagesAsync(failed)).Single();
            stage.Status = StageExecutionStatus.Failed;
            await harness.Services.GetRequiredService<IStageExecutionRepository>().Update(stage);
        }
        if (alreadyCompleted || reconcile)
        {
            var failedTask = await harness.GetTaskAsync(failed);
            failedTask.Status = TaskExecutionStatus.Completed;
            await taskRepository.Update(failedTask);
            var stage = (await harness.GetStagesAsync(failed)).Single();
            stage.Status = alreadyCompleted ? StageExecutionStatus.Completed : StageExecutionStatus.Running;
            stage.CompletedOnUtc = alreadyCompleted ? DateTime.UtcNow : null;
            await harness.Services.GetRequiredService<IStageExecutionRepository>().Update(stage);
            if (laterStageExecuted)
                await harness.Services.GetRequiredService<IStageExecutionRepository>().Create(new StageExecution
                {
                    Id = Id.New(), OrchestrationInstanceId = instance.Id, StageKey = "later-stage", Order = stage.Order + 1,
                    Status = StageExecutionStatus.Completed
                });
        }
        foreach (var command in others)
        {
            var task = await harness.GetTaskAsync(command);
            var attempt = await harness.GetAttemptAsync(command);
            var dispatch = await dispatchRepository.GetById(new Id(Ulid.Parse(command.DispatchId)));
            task.Status = TaskExecutionStatus.Cancelled;
            attempt.Status = TaskExecutionStatus.Cancelled;
            dispatch.DispatchStatus = "Cancelled";
            dispatch.SentOnUtc = null;
            dispatch.PhysicalCancellationPending = false;
            dispatch.PhysicalCancellationCompletedOnUtc = DateTime.UtcNow;
            dispatch.Metadata["Recovery.DispatchCancellationProviderStatus"] = JsonValue.Create(confirmedCancellation ? "Cancelled" : "TooLate");
            await taskRepository.Update(task);
            await attemptRepository.Update(attempt);
            harness.SeedDispatchSnapshot(dispatch);
        }

        var recovery = harness.Services.GetRequiredService<IOrchestrationRecoveryService>();
        OrchestrationRecoveryResult result;
        if (reconcile)
        {
            var reconciliation = await harness.Services.GetRequiredService<IOrchestrationReconciliationService>().ReconcileAsync(instance.Id.ToString());
            result = reconciliation.Findings.Any(x => x.Status == "Intervention")
                ? OrchestrationRecoveryResult.Rejected(instance.Id.ToString(), instance.Status.ToString(), string.Join(" ", reconciliation.Findings.Select(x => x.Message)))
                : OrchestrationRecoveryResult.Success(instance.Id.ToString(), instance.Status.ToString(), "Reconciled.");
        }
        else if (confirmedCancellation && !alreadyCompleted && !failedStage)
        {
            var concurrent = await Task.WhenAll(recovery.RecoverTerminalAsync(instance.Id.ToString()),
                recovery.RecoverTerminalAsync(instance.Id.ToString()));
            result = Assert.Single(concurrent, x => x.Succeeded);
            Assert.Single(concurrent, x => !x.Succeeded);
        }
        else result = await recovery.RecoverTerminalAsync(instance.Id.ToString());
        if (!confirmedCancellation || laterStageExecuted)
        {
            Assert.False(result.Succeeded);
            Assert.Contains(laterStageExecuted ? "later" : "uncertain", result.Message);
            Assert.Equal(3, harness.Dispatcher.Commands.Count);
            Assert.Equal(reconcile ? OrchestrationInstanceStatus.Running : alreadyCompleted ? OrchestrationInstanceStatus.Completed : OrchestrationInstanceStatus.DeadLettered,
                (await harness.GetInstanceAsync(failed)).Status);
            return;
        }

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(alreadyCompleted || reconcile ? 5 : 6, harness.Dispatcher.Commands.Count);
        var replays = harness.Dispatcher.Commands.Skip(3).ToArray();
        Assert.Equal(alreadyCompleted || reconcile ? 2 : 3, replays.Select(x => x.TaskKey).Distinct().Count());
        foreach (var command in replays)
            await harness.ForwardAsync(command, BusinessPayload(command.TaskKey), Success());
        Assert.Equal(OrchestrationInstanceStatus.Completed, (await harness.GetInstanceAsync(failed)).Status);
        foreach (var command in others)
            Assert.Equal(TaskExecutionStatus.Completed, (await harness.GetTaskAsync(command)).Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EngineRecordsLateParallelSuccessWithoutReactivatingDeadLetteredSaga(bool logicallyCancelled, bool staleAttempt)
    {
        var groupId = Id.New();

        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            StageWithGraph(
                Id.New(),
                "stage-parallel",
                1,
                [new ParallelGroupArtifact(groupId, ParallelJoinPolicy.WaitAll, null)],
                [],
                MessagingTask("task.parallel.fail", 1, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId),
                MessagingTask("task.parallel.late", 2, executionMode: TaskExecutionMode.Parallel, parallelGroupId: groupId))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-parallel-late");

        var failedCommand = harness.Dispatcher.Commands.Single(command => command.TaskKey == "task.parallel.fail");
        var lateCommand = harness.Dispatcher.Commands.Single(command => command.TaskKey == "task.parallel.late");

        await harness.ForwardAsync(failedCommand, null, Failure("PermanentFailure", "parallel task failed"));
        var deadLettered = await harness.GetInstanceAsync(failedCommand);
        deadLettered.Status = OrchestrationInstanceStatus.DeadLettered;
        await harness.Services.GetRequiredService<IOrchestrationInstanceRepository>().Update(deadLettered);
        if (logicallyCancelled)
        {
            var task = await harness.GetTaskAsync(lateCommand);
            var attempt = await harness.GetAttemptAsync(lateCommand);
            var dispatches = harness.Services.GetRequiredService<ITaskDispatchRepository>();
            var dispatch = await dispatches.GetById(new Id(Ulid.Parse(lateCommand.DispatchId)));
            task.Status = TaskExecutionStatus.Cancelled;
            attempt.Status = TaskExecutionStatus.Cancelled;
            if (staleAttempt) task.LastAttemptNumber = attempt.AttemptNumber + 1;
            dispatch.DispatchStatus = "Cancelled";
            dispatch.Metadata["Recovery.DispatchCancellationReason"] = JsonValue.Create("instance entered dead letter");
            await harness.Services.GetRequiredService<ITaskExecutionRepository>().Update(task);
            await harness.Services.GetRequiredService<ITaskExecutionAttemptRepository>().Update(attempt);
            await dispatches.Update(dispatch);
        }
        await harness.ForwardAsync(lateCommand, BusinessPayload("late-success"), Success());
        await harness.ForwardAsync(lateCommand, BusinessPayload("late-success"), Success());

        var instance = await harness.GetInstanceAsync(failedCommand);
        var lateTask = await harness.GetTaskAsync(lateCommand);
        var transitions = await harness.GetTransitionsAsync(failedCommand);

        Assert.Equal(OrchestrationInstanceStatus.DeadLettered, instance.Status);
        if (staleAttempt)
        {
            Assert.Equal(TaskExecutionStatus.Cancelled, lateTask.Status);
            Assert.DoesNotContain(transitions, transition => transition.TaskExecutionId == lateTask.Id && transition.TransitionType == "TaskCallbackCompleted");
            return;
        }
        Assert.Equal(TaskExecutionStatus.Completed, lateTask.Status);
        Assert.Equal("late-success", (await harness.GetAttemptAsync(lateCommand)).ResponsePayload!["value"]!.GetValue<string>());
        Assert.Single(transitions.Where(transition =>
            transition.TaskExecutionId == lateTask.Id &&
            transition.TransitionType == "TaskCallbackCompleted"));
    }

    [Fact]
    public async Task EngineSkipsCompensationWhenCompensationConditionIsFalse()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.completed",
                1,
                compensation: Compensation("task.completed.undo", EnabledCondition("false")))),
            Stage("stage-two", 2, MessagingTask(
                "task.failing",
                1,
                onErrorPolicy: OnErrorPolicy.StopAndCompensate))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-compensation-skip");

        var completedCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(completedCommand, BusinessPayload("completed-response"), Success());

        var failingCommand = harness.Dispatcher.Commands[1];
        await harness.ForwardAsync(failingCommand, null, Failure("PermanentFailure", "requires compensation"));

        var instance = await harness.GetInstanceAsync(completedCommand);
        var compensations = await harness.GetCompensationsAsync(completedCommand);
        var transitions = await harness.GetTransitionsAsync(completedCommand);

        Assert.Equal(OrchestrationInstanceStatus.Compensated, instance.Status);
        Assert.Equal(2, harness.Dispatcher.Commands.Count);
        Assert.Equal("Skipped", compensations.Single().Status);
        Assert.Contains(transitions, transition => transition.TransitionType == "CompensationSkipped");
    }

    [Fact]
    public async Task EngineFailsCompensationWhenCompensationConditionCannotBeEvaluated()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.completed",
                1,
                compensation: Compensation("task.completed.undo", EnabledCondition("$trigger.value == 'allowed'")))),
            Stage("stage-two", 2, MessagingTask(
                "task.failing",
                1,
                onErrorPolicy: OnErrorPolicy.StopAndCompensate))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-compensation-condition-failure");

        var completedCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(completedCommand, BusinessPayload("completed-response"), Success());

        var failingCommand = harness.Dispatcher.Commands[1];
        await harness.ForwardAsync(failingCommand, null, Failure("PermanentFailure", "requires compensation"));

        var instance = await harness.GetInstanceAsync(completedCommand);
        var compensations = await harness.GetCompensationsAsync(completedCommand);
        var transitions = await harness.GetTransitionsAsync(completedCommand);
        var compensation = compensations.Single();

        Assert.Equal(OrchestrationInstanceStatus.Failed, instance.Status);
        Assert.Equal("Failed", compensation.Status);
        Assert.Equal("ConditionAdapterNotConfigured", compensation.Metadata["ConditionErrorCode"]!.GetValue<string>());
        Assert.True(instance.Metadata["Compensation.TerminalFailure"]!.GetValue<bool>());
        Assert.DoesNotContain(harness.Dispatcher.Commands, command => command.TaskKey == "task.completed" && !command.AwaitResponse);
        Assert.Contains(transitions, transition => transition.TransitionType == "CompensationConditionFailed");
    }

    [Fact]
    public async Task EngineFailsWhenCompensationDispatchFails()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            Stage("stage-one", 1, MessagingTask(
                "task.completed",
                1,
                compensation: Compensation("task.completed.undo"))),
            Stage("stage-two", 2, MessagingTask(
                "task.failing",
                1,
                onErrorPolicy: OnErrorPolicy.StopAndCompensate))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-compensation-failure");

        var completedCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(completedCommand, BusinessPayload("completed-response"), Success());

        harness.Dispatcher.FailNextMatching(
            command => command.TaskKey == "task.completed" && !command.AwaitResponse,
            new TimeoutException("compensation broker unavailable"));
        var failingCommand = harness.Dispatcher.Commands[1];
        await harness.ForwardAsync(failingCommand, null, Failure("PermanentFailure", "requires compensation"));

        await harness.WaitUntilAsync(async () =>
            (await harness.GetTransitionsAsync(completedCommand))
                .Any(transition => transition.TransitionType == "CompensationDispatchRecoveryFailed"));

        var instance = await harness.GetInstanceAsync(completedCommand);
        var compensations = await harness.GetCompensationsAsync(completedCommand);
        var transitions = await harness.GetTransitionsAsync(completedCommand);

        Assert.Equal(OrchestrationInstanceStatus.Failed, instance.Status);
        Assert.Equal("Failed", compensations.Single().Status);
        Assert.Equal("compensation broker unavailable", compensations.Single().ErrorMessage);
        Assert.Contains(transitions, transition => transition.TransitionType == "CompensationDispatchRecoveryFailed");
    }

    [Fact]
    public async Task EngineRunsTriggerCompensationWhenSagaFailsBeforeAnyForwardTaskCanBeCompensated()
    {
        using var harness = await MessagingEngineHarness.CreateAsync(CreateArtifact(
            [EventTrigger(validationEnabled: false, compensation: Compensation("trigger.undo"))],
            Stage("stage-one", 1, MessagingTask(
                "task.failing",
                1,
                onErrorPolicy: OnErrorPolicy.StopAndCompensate))));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-trigger-compensation");

        var failingCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(failingCommand, null, Failure("PermanentFailure", "requires trigger compensation"));

        await harness.WaitUntilAsync(async () =>
            (await harness.GetTransitionsAsync(failingCommand))
                .Any(transition => transition.TransitionType == "CompensationDispatchRecovered"));
        await harness.WaitUntilAsync(async () =>
            (await harness.GetInstanceAsync(failingCommand)).Status == OrchestrationInstanceStatus.Compensated);

        var instance = await harness.GetInstanceAsync(failingCommand);
        var compensations = await harness.GetCompensationsAsync(failingCommand);
        var compensationCommand = harness.Dispatcher.Commands.Last();
        var transitions = await harness.GetTransitionsAsync(failingCommand);
        var compensation = compensations.Single();

        Assert.Equal(OrchestrationInstanceStatus.Compensated, instance.Status);
        Assert.Equal("Completed", compensation.Status);
        Assert.Equal("Trigger", compensation.Metadata["SourceElementType"]!.GetValue<string>());
        Assert.StartsWith("trigger:", compensationCommand.TaskKey, StringComparison.Ordinal);
        Assert.Contains("trigger.undo", compensationCommand.SettingsPayload);
        Assert.Contains(transitions, transition => transition.TransitionType == "CompensationDispatchRecovered");
    }

    [Fact]
    public async Task EngineAppliesCompensationTransformationBeforeDispatchingUndoCommand()
    {
        OrchestrationTransformationRequest? capturedRequest = null;
        var transformationExecutor = Substitute.For<IOrchestrationTransformationExecutor>();
        transformationExecutor.TransformAsync(
                Arg.Do<OrchestrationTransformationRequest>(request => capturedRequest = request),
                Arg.Any<CancellationToken>())
            .Returns(OrchestrationTransformationResult.Success(JsonNode.Parse("""{"undoPayload":"mapped"}""")));
        using var harness = await MessagingEngineHarness.CreateAsync(
            CreateArtifact(
                Stage("stage-one", 1, MessagingTask(
                    "task.completed",
                    1,
                    compensation: Compensation("task.completed.undo", transformation: EnabledTransformation()))),
                Stage("stage-two", 2, MessagingTask(
                    "task.failing",
                    1,
                    onErrorPolicy: OnErrorPolicy.StopAndCompensate))),
            services => services.Replace(ServiceDescriptor.Scoped(_ => transformationExecutor)));

        await harness.StartAsync(BusinessPayload("trigger"), "correlation-compensation-transform");

        var completedCommand = harness.Dispatcher.Commands.Single();
        await harness.ForwardAsync(completedCommand, BusinessPayload("completed-response"), Success());

        var failingCommand = harness.Dispatcher.Commands[1];
        await harness.ForwardAsync(failingCommand, null, Failure("PermanentFailure", "requires compensation"));

        var compensationCommand = harness.Dispatcher.Commands.Last();
        var compensations = await harness.GetCompensationsAsync(completedCommand);

        Assert.NotNull(capturedRequest);
        Assert.Equal("task.completed", capturedRequest.Task.Key);
        Assert.Equal("mapped", JsonNode.Parse(compensationCommand.Payload)!["undoPayload"]!.GetValue<string>());
        Assert.Equal("mapped", compensations.Single().RequestPayload!["undoPayload"]!.GetValue<string>());
    }

    private static OrchestrationArtifact CreateArtifact(params StageArtifact[] stages)
        => new(
            Id.New(),
            Id.New(),
            "test.orchestration",
            "Test Orchestration",
            "test",
            MessagingVersion,
            new Checksum($"messaging-decision-e2e-{Guid.NewGuid():N}"),
            [],
            [],
            stages);

    private static OrchestrationArtifact CreateArtifact(
        IReadOnlyList<TriggerBindingArtifact> triggers,
        params StageArtifact[] stages)
        => new(
            Id.New(),
            Id.New(),
            "test.orchestration",
            "Test Orchestration",
            "test",
            MessagingVersion,
            new Checksum($"messaging-decision-e2e-{Guid.NewGuid():N}"),
            triggers,
            [],
            stages);

    private static TriggerBindingArtifact EventTrigger(
        bool validationEnabled,
        CompensationArtifact? compensation = null)
    {
        var schemaBinding = new SchemaBindingArtifact(
            Id.New(),
            ElementType.Orchestration,
            Id.New(),
            Id.New(),
            "events.test.trigger",
            MessagingVersion,
            Id.New(),
            true)
        {
            ContractKind = SchemaContractKind.Event,
            IsValidationEnabled = false
        };
        var channel = new EventTriggerChannelArtifact(
            schemaBinding,
            "events.test.trigger",
            MessagingVersion)
        {
            Validation = new ValidationArtifact(
                EngineType.DSL,
                new DslValidationConfigurationArtifact
                {
                    Dsl = "trigger payload validation"
                })
            {
                IsEnabled = validationEnabled,
                ErrorCode = "TriggerInvalid"
            }
        };

        return new TriggerBindingArtifact(
            Id.New(),
            TriggerType.Event,
            channel,
            true,
            "Test event trigger",
            compensation);
    }

    private static StageArtifact Stage(string key, int order, params TaskArtifact[] tasks)
        => new(Id.New(), key, key, order, true, ExecutionCondition(), tasks, [], []);

    private static StageArtifact Stage(
        string key,
        int order,
        ExecutionConditionArtifact condition,
        params TaskArtifact[] tasks)
        => new(Id.New(), key, key, order, true, condition, tasks, [], []);

    private static StageArtifact StageWithGraph(
        Id id,
        string key,
        int order,
        IReadOnlyList<ParallelGroupArtifact> parallelGroups,
        IReadOnlyList<BranchRuleArtifact> branchRules,
        params TaskArtifact[] tasks)
        => new(id, key, key, order, true, ExecutionCondition(), tasks, parallelGroups, branchRules);

    private static TaskArtifact MessagingTask(
        string key,
        int order,
        RetryPolicyArtifact? retryPolicy = null,
        TimeoutPolicyArtifact? timeoutPolicy = null,
        OnErrorPolicy onErrorPolicy = OnErrorPolicy.Stop,
        CompensationArtifact? compensation = null,
        TaskDispatchType dispatchType = TaskDispatchType.FireAndWaitCallback,
        TaskExecutionMode executionMode = TaskExecutionMode.Sequential,
        Id? parallelGroupId = null,
        ExecutionConditionArtifact? executionCondition = null)
        => new(
            Id.New(),
            key,
            key,
            order,
            string.Empty,
            TaskKind.Messaging,
            executionMode,
            parallelGroupId,
            executionCondition ?? ExecutionCondition(),
            Transformation(),
            new MessagingTaskConfigurationArtifact(key, MessagingVersion, null!),
            retryPolicy,
            timeoutPolicy,
            onErrorPolicy,
            compensation,
            dispatchType,
            true);

    private static TaskArtifact MessagingTaskWithResponseValidation(
        string key,
        int order)
    {
        var responseBinding = new SchemaBindingArtifact(
            Id.New(),
            ElementType.Task,
            Id.New(),
            Id.New(),
            $"{key}.reply",
            MessagingVersion,
            Id.New(),
            true)
        {
            ContractKind = SchemaContractKind.CommandResponse,
            IsValidationEnabled = false
        };
        var configuration = new MessagingTaskConfigurationArtifact(key, MessagingVersion, null!)
        {
            ResponseSchemaBinding = responseBinding,
            ResponseValidation = new ValidationArtifact(
                EngineType.DSL,
                new DslValidationConfigurationArtifact { Dsl = "response validation dsl" })
            {
                IsEnabled = true,
                ErrorCode = "ResponseShapeInvalid"
            }
        };

        return new TaskArtifact(
            Id.New(),
            key,
            key,
            order,
            string.Empty,
            TaskKind.Messaging,
            TaskExecutionMode.Sequential,
            null,
            ExecutionCondition(),
            Transformation(),
            configuration,
            null,
            null,
            OnErrorPolicy.Stop,
            null,
            TaskDispatchType.FireAndWaitCallback,
            true);
    }

    private static TaskArtifact HttpTask(
        string key,
        int order,
        RetryPolicyArtifact? retryPolicy = null)
        => new(
            Id.New(),
            key,
            key,
            order,
            string.Empty,
            TaskKind.Http,
            TaskExecutionMode.Sequential,
            null,
            ExecutionCondition(),
            Transformation(),
            null!,
            retryPolicy,
            null,
            OnErrorPolicy.Stop,
            null,
            TaskDispatchType.FireAndWaitCallback,
            true);

    private static TaskArtifact MisconfiguredMessagingTask(
        string key,
        int order,
        RetryPolicyArtifact retryPolicy)
        => new(
            Id.New(),
            key,
            key,
            order,
            string.Empty,
            TaskKind.Messaging,
            TaskExecutionMode.Sequential,
            null,
            ExecutionCondition(),
            Transformation(),
            null!,
            retryPolicy,
            null,
            OnErrorPolicy.Stop,
            null,
            TaskDispatchType.FireAndWaitCallback,
            true);

    private static TransformationArtifact Transformation()
        => new(EngineType.DSL, new DslTransformationConfigurationArtifact());

    private static TransformationArtifact EnabledTransformation(string dsl = "map compensation")
        => new(EngineType.DSL, new DslTransformationConfigurationArtifact { Dsl = dsl })
        {
            IsEnabled = true
        };

    private static ExecutionConditionArtifact ExecutionCondition()
        => new(EngineType.DSL, new DslConditionConfigurationArtifact(new Expression("true")));

    private static ExecutionConditionArtifact EnabledCondition(string expression)
        => new(EngineType.DSL, new DslConditionConfigurationArtifact(new Expression(expression)))
        {
            IsEnabled = true
        };

    private static RetryPolicyArtifact RetryPolicy(int maxRetries, params string[] retryableErrorCodes)
        => new(
            maxRetries,
            RetryStrategyType.Fixed,
            new FixedRetryStrategyArtifact(Duration.FromSeconds(1)),
            retryableErrorCodes,
            true);

    private static TimeoutPolicyArtifact TimeoutPolicy(Duration timeout, string errorCode)
        => new(timeout, TimeoutBehavior.Fail, new FailTimeoutBehaviorPolicyArtifact(errorCode));

    private static TimeoutPolicyArtifact WaitTimeoutPolicy(
        Duration timeout,
        Duration waitingTime,
        OrchestrationActionOnTimeout orchestrationAction)
        => new(
            timeout,
            TimeoutBehavior.Wait,
            new WaitTimeoutBehaviorPolicyArtifact(orchestrationAction, waitingTime));

    private static TimeoutPolicyArtifact ReconcileTimeoutPolicy(Duration timeout, RetryPolicyArtifact retryPolicy)
        => new(
            timeout,
            TimeoutBehavior.Reconcile,
            new ReconcileTimeoutBehaviorPolicyArtifact(OrchestrationActionOnTimeout.Block, retryPolicy));

    private static CompensationArtifact Compensation(
        string topic,
        ExecutionConditionArtifact? executionCondition = null,
        TransformationArtifact? transformation = null)
        => new(
            TaskKind.Messaging,
            transformation ?? Transformation(),
            executionCondition ?? ExecutionCondition(),
            new MessagingTaskConfigurationArtifact(topic, MessagingVersion, null!),
            null,
            null,
            TaskDispatchType.FireAndForget);

    private static OrchestrationExecutionResultMetadata Success(
        string? serviceName = null,
        string? operationName = null)
        => new()
        {
            Succeeded = true,
            Status = "Succeeded",
            ServiceName = serviceName,
            OperationName = operationName,
            CompletedOnUtc = DateTime.UtcNow
        };

    private static OrchestrationExecutionResultMetadata Failure(
        string errorCode,
        string errorMessage,
        bool? isRetryableCandidate = null)
        => new()
        {
            Succeeded = false,
            Status = "Failed",
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            IsRetryableCandidate = isRetryableCandidate,
            CompletedOnUtc = DateTime.UtcNow
        };

    private static JsonNode BusinessPayload(string value)
        => JsonNode.Parse($$"""{"value":"{{value}}"}""")!;

    private static Id IdFrom(string value)
        => new(Ulid.Parse(value));

    private static async Task<ClientFailureReport> CreateClientFailureReportAsync<TRequest>(
        OrchestrationMessageMetadata messageMetadata,
        Exception exception,
        Action<OrchestrationClientErrorMappingOptions> configureErrorMapping)
    {
        var services = new ServiceCollection();
        services.AddKrackendOrchestrationsClient(configureErrorMapping);
        services.Replace(ServiceDescriptor.Scoped<IOrchestrationClientPublisher, RecordingOrchestrationClientPublisher>());

        using var scope = services.BuildServiceProvider().CreateScope();
        scope.ServiceProvider
            .GetRequiredService<IOrchestrationMessageMetadataSetter>()
            .Set(messageMetadata);

        var client = scope.ServiceProvider.GetRequiredService<IOrchestrationOperationClient>();
        client.Begin<TRequest>();

        await client.ReportFailureAsync<TRequest>(exception);

        client.Close();

        var publisher = (RecordingOrchestrationClientPublisher)scope.ServiceProvider.GetRequiredService<IOrchestrationClientPublisher>();
        var payload = publisher.Payload is JsonNode jsonNode ? jsonNode : null;
        return new ClientFailureReport(payload, publisher.ResultMetadata!);
    }

    private sealed record ClientFailureReport(
        JsonNode? Payload,
        OrchestrationExecutionResultMetadata ResultMetadata);

    private sealed record ReserveInventoryRequest;

    private sealed record CapturePaymentRequest;

    private sealed class TransientClientFailureException : Exception
    {
        public TransientClientFailureException(string message)
            : base(message)
        {
        }
    }

    private sealed class PermanentClientFailureException : Exception
    {
        public PermanentClientFailureException(string message)
            : base(message)
        {
        }
    }

    private sealed class EmptyIngressConfigurationAccessor : IGetIngressConfigurationByArtifactAccessor
    {
        public Task<IReadOnlyCollection<IngressConfiguration>> GetConfigurationAsync(
            string artifactId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<IngressConfiguration>>(Array.Empty<IngressConfiguration>());
    }

    private sealed class RecordingTimeoutStorageUnitOfWork : IRuntimeStorageUnitOfWork
    {
        public List<string> Operations { get; } = [];

        public bool PreferBatchedEngineActivations => false;

        public bool AutoSaveChanges => true;

        public Task<IRuntimeStorageTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        {
            Operations.Add("Begin");
            return Task.FromResult<IRuntimeStorageTransaction>(new Transaction(Operations));
        }

        public IDisposable DeferAutoSave()
        {
            Operations.Add("Defer");
            return new NoopDisposable();
        }

        public Task SaveChanges(CancellationToken cancellationToken = default)
        {
            Operations.Add("Save");
            return Task.CompletedTask;
        }

        private sealed class Transaction : IRuntimeStorageTransaction
        {
            private readonly List<string> _operations;

            public Transaction(List<string> operations)
            {
                _operations = operations;
            }

            public Task CommitAsync(CancellationToken cancellationToken = default)
            {
                _operations.Add("Commit");
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync()
                => ValueTask.CompletedTask;
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
