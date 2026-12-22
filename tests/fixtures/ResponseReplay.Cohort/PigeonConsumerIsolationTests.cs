using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Client.DependencyInjection;
using Krackend.Sagas.Orchestrations.Client.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Mule;
using Mule.InMemory;
using Pigeon.Messaging.Consuming.Management;
using Pigeon.Messaging.Contracts;
using Pigeon.Messaging.InMemory;
using Pigeon.Messaging.Producing;
using SquirrelBox;
using SquirrelBox.InMemory;
using SquirrelBox.Messaging;
using SquirrelBox.Messaging.Pigeon;

/// <summary>Verifies opt-in isolation between concurrent consumers of the same message.</summary>
public sealed class PigeonConsumerIsolationTests
{
    private const string RequestTopic = "krackend.test.isolation.request";
    private const string PassiveRequestTopic = "krackend.test.isolation.passive";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptingInOneConsumerDoesNotEnableAnother(bool concurrentConsumers)
    {
        const string replyTopic = "krackend.test.isolation.reply";
        var replies = new ConcurrentQueue<(JsonObject Payload, int Attempt)>();
        var enabledExecutions = 0;
        var passiveExecutions = 0;
        var entered = 0;
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task EnterTogether()
        {
            if (!concurrentConsumers) return;
            if (Interlocked.Increment(ref entered) == 2) bothEntered.SetResult();
            await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSquirrelBox().UseInMemory();
        services.AddMule(mule => mule.UseInMemory());
        services.AddSquirrelBoxMessaging(options =>
        {
            options.UseMessageIdWhenKeyIsMissing = false;
            options.ScanAssemblyContaining<IsolationPolicy>();
        });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Pigeon:Domain"] = "Krackend.Consumer.Isolation.Tests"
        }).Build();
        var pigeon = services.AddPigeon(configuration, settings =>
        {
            settings.ConfigureConsumerExecution(execution => execution.AcknowledgementMode = MessageAcknowledgementMode.OnHandlerSuccess);
            settings.UseInMemoryBroker();
        });
        pigeon.AddConsumeHandler<JsonObject>(RequestTopic, SemanticVersion.Default, "enabled", async (context, _) =>
        {
            Interlocked.Increment(ref enabledExecutions);
            await EnterTogether();
            var client = context.Services.GetRequiredService<IOrchestrationOperationClient>();
            client.Begin<JsonObject>();
            try { await client.ReportSuccessAsync<JsonObject, JsonObject>(new JsonObject { ["accepted"] = true }); }
            finally { client.Close(); }
        });
        var passiveTopic = concurrentConsumers ? PassiveRequestTopic : RequestTopic;
        pigeon.AddConsumeHandler<JsonObject>(passiveTopic, SemanticVersion.Default, "passive", async (_, _) =>
        {
            Interlocked.Increment(ref passiveExecutions);
            await EnterTogether();
        });
        pigeon.ForConsumer(RequestTopic, SemanticVersion.Default, "enabled").UseOrchestration();
        pigeon.AddConsumeHandler<JsonObject>(replyTopic, SemanticVersion.Default, "runtime", (context, _) =>
        {
            replies.Enqueue(((JsonObject)context.Message, context.GetMetadata<OrchestrationMessageMetadata>(
                OrchestrationMetadataConstants.OrchestrationMessageMetadataKey).Attempt));
            return Task.CompletedTask;
        });
        Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon.ServiceCollectionExtensions.AddPigeon(services.AddKrackendOrchestrationsClient());
        services.AddSquirrelBoxPigeon();
        await using var provider = services.BuildServiceProvider();
        var hosts = provider.GetServices<IHostedService>().ToArray();
        foreach (var host in hosts) await host.StartAsync(CancellationToken.None);
        try
        {
            using var scope = provider.CreateScope();
            var metadata = new OrchestrationMessageMetadata
            {
                SagaId = "saga-1", OrchestrationInstanceId = "instance-1", TaskExecutionId = "task-1", Attempt = 1,
                ReplyAddress = new OrchestrationReplyAddress
                {
                    Transport = OrchestrationTransportNames.Messaging,
                    SettingsPayload = "{\"topic\":\"krackend.test.isolation.reply\",\"version\":\"1.0.0\"}"
                }
            };
            scope.ServiceProvider.GetRequiredService<IOrchestrationMessageMetadataSetter>().Set(metadata);
            var producer = scope.ServiceProvider.GetRequiredService<IProducer>();
            var broker = provider.GetRequiredService<IInMemoryBroker>();
            async Task PublishRequests()
            {
                var enabled = producer.PublishAsync(new JsonObject { ["orderId"] = "order-1" }, RequestTopic).AsTask();
                if (concurrentConsumers)
                    await Task.WhenAll(enabled, producer.PublishAsync(new JsonObject { ["orderId"] = "order-1" }, passiveTopic).AsTask());
                else
                    await enabled;
            }
            bool IsRequest(string topic) => topic == RequestTopic || topic == PassiveRequestTopic;
            await PublishRequests();
            await WaitUntilAsync(() => replies.Count == 1 && broker.Deliveries.Count(x => IsRequest(x.Topic) && x.Completed) == 2);
            metadata.Attempt = 3;
            await PublishRequests();
            await WaitUntilAsync(() => replies.Count == 2 && broker.Deliveries.Count(x => IsRequest(x.Topic) && x.Completed) == 4);

            Assert.DoesNotContain(broker.Deliveries, delivery => IsRequest(delivery.Topic) && delivery.Failed);
            Assert.Equal(1, enabledExecutions);
            Assert.Equal(1, passiveExecutions);
            var callbacks = replies.ToArray();
            Assert.Equal(2, callbacks.Length);
            Assert.Equal(callbacks[0].Payload.ToJsonString(), callbacks[1].Payload.ToJsonString());
            Assert.True(callbacks[1].Payload["accepted"]!.GetValue<bool>());
            Assert.Equal(3, callbacks[1].Attempt);
        }
        finally
        {
            foreach (var host in hosts.Reverse()) await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Expected isolated consumer callbacks were not received.");
            await Task.Delay(25);
        }
    }

    /// <summary>Enables inbox processing for the two isolated subscriptions.</summary>
    public sealed class IsolationPolicy : InboxMessagePolicyProfile
    {
        public override void Configure(InboxMessagePolicyProfileBuilder builder)
        {
            builder.ForTopic(RequestTopic);
            builder.ForTopic(PassiveRequestTopic);
        }
    }
}
