namespace Krackend.Sagas.Orchestrations.FailureCohort.Tests;

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Krackend.Sagas.Orchestrations.Abstractions;
using Krackend.Sagas.Orchestrations.Abstractions.Artifacts;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Client.Operations;
using Krackend.Sagas.Orchestrations.Client.Errors;
using Krackend.Sagas.Orchestrations.Runtime.Buffering.Mule;
using Krackend.Sagas.Orchestrations.Runtime.DependencyInjection;
using Krackend.Sagas.Orchestrations.Runtime.Engine;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Dispatching.Messaging;
using Krackend.Sagas.Orchestrations.Runtime.Ingress;
using Krackend.Sagas.Orchestrations.Runtime.Ingress.Messaging;
using Krackend.Sagas.Orchestrations.Runtime.Messaging.Pigeon;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.DataProtection;
using Mule;
using Mule.InMemory;
using Pelican.Mediator;
using Pigeon.Messaging.Consuming.Dispatching;
using Pigeon.Messaging.Consuming.Management;
using Pigeon.Messaging.Contracts;
using Pigeon.Messaging.InMemory;
using Spider.Pipelines.Core;
using SquirrelBox;
using SquirrelBox.InMemory;
using SquirrelBox.Messaging;
using SquirrelBox.Messaging.Pigeon;
using TurtlePath.Spider;
using ContractVersion = Pigeon.Messaging.Contracts.SemanticVersion;
using ArtifactVersion = Krackend.Sagas.Orchestrations.Abstractions.Primitives.SemanticVersion;

/// <summary>Exercises Runtime-generated attempts through real in-process transport and callback consumers.</summary>
public sealed class RuntimeFailureDeliveryTests
{
    private const string RequestTopic = "ec111.runtime.request";
    private const string ReplyTopic = "ec111.runtime.reply";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeRetryGetsNewKeyWhileBrokerRedeliveryRetainsFailedOutcome(bool loseFirstAcknowledgement)
    {
        var probe = new Probe(loseFirstAcknowledgement);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Pigeon:Domain"] = "EC111.Runtime.Cohort"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(new TraceProvider(probe)));
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(probe);
        services.AddScoped<IConsumeExecutionInterceptor, LostAcknowledgement>();
        var runtime = services.AddKrackendOrchestrationsRuntime();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        runtime.AddPigeon(configuration, settings =>
        {
            settings.UseInMemoryBroker(broker => broker.RetryDelay = TimeSpan.FromMilliseconds(10));
            settings.ConfigureConsumerExecution(execution =>
                execution.AcknowledgementMode = MessageAcknowledgementMode.OnHandlerSuccess);
        });
        runtime.AddMule(mule => mule.UseInMemory());

        // Runtime and application consumers are distinct hosts. Each retains its
        // own production metadata interceptors; only the transport is shared.
        var consumers = new ServiceCollection();
        consumers.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(new TraceProvider(probe)));
        consumers.AddSingleton<IConfiguration>(configuration);
        consumers.AddSingleton(probe);
        consumers.AddSpider();
        consumers.AddPelican(typeof(RuntimeFailureDeliveryTests).Assembly);
        // Losing an acknowledgement after the real inbox/callback pipeline is
        // complete must cause broker redelivery, not another business execution.
        consumers.AddScoped<IConsumeExecutionInterceptor, LostAcknowledgement>();
        var pigeon = consumers.AddPigeon(configuration, settings =>
        {
            settings.UseInMemoryBroker(broker => broker.RetryDelay = TimeSpan.FromMilliseconds(10));
            settings.ConfigureConsumerExecution(execution =>
                execution.AcknowledgementMode = MessageAcknowledgementMode.OnHandlerSuccess);
        });
        {
            pigeon.AddConsumeHandler<JsonObject>(RequestTopic, ContractVersion.Default, "worker", async (context, message) =>
            {
                var inbox = context.Services.GetRequiredService<IInboxService>().Current;
                var metadata = context.GetMetadata<OrchestrationMessageMetadata>(OrchestrationMetadataConstants.OrchestrationMessageMetadataKey);
                probe.Executions.Enqueue(new Execution(context.MessageId, inbox.Entry.Id, inbox.EffectiveIdempotencyKey,
                    metadata.OrchestrationInstanceId, metadata.TaskExecutionId, metadata.Attempt, metadata.DispatchId,
                    context.RawMetadata.TryGetValue("message-id", out var wireIdentity) ? wireIdentity : null));
                await context.Services.GetRequiredService<ISpider>().AsMediator().UseOrchestration<BusinessRequest>()
                    .Send(new BusinessRequest(), context.CancellationToken);
            });
            pigeon.ForConsumer(RequestTopic, ContractVersion.Default, "worker").UseOrchestration();
        }
        consumers.AddMule(mule => mule.UseInMemory());
        Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon.ServiceCollectionExtensions.AddPigeon(
            consumers.AddKrackendOrchestrationsClient());
        consumers.Configure<OrchestrationClientErrorMappingOptions>(options =>
            options.Map<InvalidOperationException>("BusinessFailed", isRetryableCandidate: true));
        consumers.AddSquirrelBox().UseInMemory();
        consumers.AddSquirrelBoxMessaging(options =>
        {
            options.UseMessageIdWhenKeyIsMissing = true;
            options.AllowPayloadHashAsIdempotencyKey = false;
            options.ScanAssemblyContaining<RuntimePolicy>();
        });
        consumers.AddSquirrelBoxPigeon();

        var artifactId = Id.New();
        var ingress = new IngressConfiguration
        {
            Id = "ec111-backchannel", ArtifactId = artifactId.ToString(), ConfigurationKey = "ec111-backchannel",
            IngressKind = IngressKind.Backchannel, IngressTransport = IngressTransport.Messaging,
            OrchestrationDefinitionKey = "ec111", OrchestrationVersion = "1.0.0", DeployedOnUtc = DateTime.UtcNow,
            SettingsPayload = "{\"topic\":\"ec111.runtime.reply\",\"version\":\"1.0.0\"}"
        };
        services.Replace(ServiceDescriptor.Singleton<IGetIngressConfigurationByArtifactAccessor>(new IngressSettings(ingress)));
        await using var provider = services.BuildServiceProvider();
        var sharedBroker = provider.GetRequiredService<IInMemoryBroker>();
        consumers.Replace(ServiceDescriptor.Singleton(sharedBroker.GetType(), sharedBroker));
        consumers.Replace(ServiceDescriptor.Singleton<IInMemoryBroker>(sharedBroker));
        await using var consumerProvider = consumers.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var task = new TaskArtifact(Id.New(), "business", "Business", 1, "", TaskKind.Messaging,
                TaskExecutionMode.Sequential, null, null!, null!,
                new MessagingTaskConfigurationArtifact(RequestTopic, new ArtifactVersion(1, 0, 0), null),
                new RetryPolicyArtifact(1, RetryStrategyType.Fixed,
                    new FixedRetryStrategyArtifact(Duration.FromSeconds(0)), ["BusinessFailed"], true),
                null!, OnErrorPolicy.Stop, null!, TaskDispatchType.FireAndWaitCallback, true);
            var artifact = new OrchestrationArtifact(Id.New(), Id.New(), "ec111", "EC111", "tests",
                new ArtifactVersion(1, 0, 0), new Checksum("ec111-runtime-cohort"), [], [],
                [new StageArtifact(Id.New(), "stage", "Stage", 1, true, null!, [task], [], [])]);
            await scope.ServiceProvider.GetRequiredService<IRuntimeArtifactRepository>().Upsert(new RuntimeOrchestrationArtifact
            {
                Id = artifactId, OrchestrationDefinitionKey = artifact.Key, ArtifactType = "orchestration-version-snapshot",
                SourceOrchestrationVersionId = artifact.OrchestrationVersionId, Version = artifact.Version,
                ArtifactChecksum = artifact.Checksum, ArtifactPayload = JsonSerializer.SerializeToNode(artifact, new JsonSerializerOptions(JsonSerializerDefaults.Web))!,
                Status = RuntimeOrchestrationArtifactStatus.Ready, IngressGeneration = 1, IsActive = true,
                DeployedOnUtc = DateTime.UtcNow
            });
        }
        var hosts = provider.GetServices<IHostedService>().Concat(consumerProvider.GetServices<IHostedService>()).ToArray();
        var started = new List<IHostedService>();
        try
        {
            foreach (var host in hosts) { await host.StartAsync(CancellationToken.None); started.Add(host); }
            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IMessagingIngressAdapter>().ConnectAsync(new MessagingConfiguration
                {
                    ConnectorId = ingress.Id, ArtifactId = ingress.ArtifactId, Topic = ReplyTopic, Version = "1.0.0",
                    IngressKind = IngressKind.Backchannel, IngressTransport = IngressTransport.Messaging,
                    OrchestrationDefinitionKey = "ec111", OrchestrationVersion = "1.0.0", DeployedOnUtc = ingress.DeployedOnUtc,
                    SettingsPayload = ingress.SettingsPayload
                });
                await scope.ServiceProvider.GetRequiredService<ISagaEngine>().StartOrchestrationAsync(new StartIntent
                {
                    ArtifactId = artifactId.ToString(), Payload = new JsonObject { ["orderId"] = "order-7" },
                    IngressTransport = IngressTransport.Messaging,
                    PropagationMetadata = new OrchestrationPropagationMetadata
                    {
                        Items = { ["message-id"] = JsonValue.Create("upstream-trigger-delivery")! }
                    }
                });
            }
            try
            {
                await WaitUntilAsync(async () =>
                {
                    if (probe.Executions.Count < 2) return false;
                    using var scope = provider.CreateScope();
                    var first = probe.Executions.First();
                    var attempts = await scope.ServiceProvider.GetRequiredService<ITaskExecutionAttemptRepository>()
                        .GetByTaskExecutionId(ParseId(first.TaskId));
                    var broker = provider.GetRequiredService<IInMemoryBroker>();
                    return attempts.Count == 2 && attempts.All(attempt => attempt.Status == TaskExecutionStatus.Failed)
                        && (!loseFirstAcknowledgement || broker.Deliveries.Any(delivery => delivery.Topic == RequestTopic && delivery.Attempt == 2 && delivery.Completed));
                });
            }
            catch (TimeoutException error)
            {
                using var scope = provider.CreateScope();
                var instances = await scope.ServiceProvider.GetRequiredService<IOrchestrationInstanceRepository>().GetRecent();
                var tasks = new List<TaskExecution>();
                foreach (var instance in instances)
                    tasks.AddRange(await scope.ServiceProvider.GetRequiredService<ITaskExecutionRepository>().GetByInstanceId(instance.Id));
                var dispatches = new List<TaskDispatch>();
                foreach (var task in tasks)
                    foreach (var attempt in await scope.ServiceProvider.GetRequiredService<ITaskExecutionAttemptRepository>().GetByTaskExecutionId(task.Id))
                        if (attempt.DispatchId is { } dispatchId)
                            dispatches.Add(await scope.ServiceProvider.GetRequiredService<ITaskDispatchRepository>().GetById(dispatchId));
                throw new TimeoutException(JsonSerializer.Serialize(new
                {
                    executions = probe.Executions.ToArray(), callbacks = probe.Callbacks.Count, logs = probe.Logs.ToArray(),
                    instances = instances.Select(instance => new { instance.Status, instance.ErrorSummary }),
                    tasks = tasks.Select(task => new { task.Status, task.LastAttemptNumber, task.Metadata }),
                    dispatches = dispatches.Select(dispatch => new { dispatch.DispatchStatus, dispatch.SentOnUtc, dispatch.Metadata }),
                    adapter = scope.ServiceProvider.GetRequiredService<IMessagingDispatchAdapter>().GetType().FullName,
                    deliveries = provider.GetRequiredService<IInMemoryBroker>().Deliveries,
                    published = provider.GetRequiredService<IInMemoryBroker>().PublishedMessages.Select(message => new { message.Id, message.Route })
                }), error);
            }

            var executions = probe.Executions.ToArray();
            Assert.Equal(2, executions.Length);
            Assert.Equal(new[] { 1, 2 }, executions.Select(execution => execution.Attempt).Order());
            Assert.Equal(executions[0].TaskId, executions[1].TaskId);
            Assert.NotEqual(executions[0].Key, executions[1].Key);
            Assert.All(executions, execution =>
            {
                Assert.False(string.IsNullOrWhiteSpace(execution.WireIdentity));
                Assert.Equal(execution.WireIdentity, execution.Key);
                Assert.Contains(execution.DispatchId, execution.Key);
                Assert.Contains(":attempt:" + execution.Attempt, execution.Key);
            });
            using var inspection = provider.CreateScope();
            using var consumerInspection = consumerProvider.CreateScope();
            var inboxService = consumerInspection.ServiceProvider.GetRequiredService<IInboxService>();
            foreach (var execution in executions)
            {
                var entry = await inboxService.GetAsync(execution.InboxId);
                Assert.Equal(InboxStatus.Failed, entry.Status);
                Assert.True(entry.FailureDetails.IsReported);
                Assert.Equal("Business operation failed.", entry.FailureDetails.ErrorMessage);
            }
            var retained = probe.Callbacks.ToArray();
            Assert.True(retained.Length >= (loseFirstAcknowledgement ? 3 : 2));
            Assert.All(retained, callback => Assert.False(callback.Result.Succeeded));
            var savedAttempts = await inspection.ServiceProvider.GetRequiredService<ITaskExecutionAttemptRepository>()
                .GetByTaskExecutionId(ParseId(executions[0].TaskId));
            Assert.All(savedAttempts, attempt => Assert.Equal("BusinessFailed", attempt.ErrorCode));
            if (loseFirstAcknowledgement)
            {
                var sameAttempt = retained.Where(callback => callback.Attempt == 1).ToArray();
                Assert.Equal(2, sameAttempt.Length);
                Assert.Equal(sameAttempt[0].Result.CompletedOnUtc, sameAttempt[1].Result.CompletedOnUtc);
                Assert.Equal(sameAttempt[0].Result.ErrorCode, sameAttempt[1].Result.ErrorCode);
                var broker = provider.GetRequiredService<IInMemoryBroker>();
                var firstPublication = broker.PublishedMessages.First(message => message.Route.Topic == RequestTopic);
                var deliveries = broker.Deliveries.Where(delivery => delivery.Topic == RequestTopic && delivery.MessageId == firstPublication.Id).ToArray();
                Assert.Equal(2, deliveries.Length);
            }
        }
        finally
        {
            foreach (var host in started.AsEnumerable().Reverse()) await host.StopAsync(CancellationToken.None);
        }
    }

    private static Id ParseId(string value) => new(System.Ulid.Parse(value));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Real Runtime retry/callback pipeline did not complete.");
            await Task.Delay(20);
        }
    }

    private sealed record Execution(string? MessageId, System.Ulid InboxId, string Key, string InstanceId, string TaskId, int Attempt, string DispatchId, string? WireIdentity);
    private sealed class Probe(bool loseAck)
    {
        public bool LoseAck { get; } = loseAck;
        public int Lost;
        public ConcurrentQueue<Execution> Executions { get; } = new();
        public ConcurrentQueue<(int Attempt, OrchestrationExecutionResultMetadata Result)> Callbacks { get; } = new();
        public ConcurrentQueue<string> Logs { get; } = new();
    }

    private sealed class TraceProvider(Probe probe) : ILoggerProvider
    {
        public ILogger CreateLogger(string category) => new TraceLogger(probe, category);
        public void Dispose() { }
    }
    private sealed class TraceLogger(Probe probe, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Debug;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (IsEnabled(level) && probe.Logs.Count < 150) probe.Logs.Enqueue(category + ": " + format(state, error) + " " + error);
        }
    }

    private sealed class LostAcknowledgement(Probe probe) : IConsumeExecutionInterceptor
    {
        public async ValueTask InvokeAsync(ConsumeContext context, ConsumeExecutionDelegate next, CancellationToken token = default)
        {
            var metadata = context.GetMetadata<OrchestrationMessageMetadata>(OrchestrationMetadataConstants.OrchestrationMessageMetadataKey);
            if (context.Topic == ReplyTopic)
                probe.Callbacks.Enqueue((metadata.Attempt, context.GetMetadata<OrchestrationExecutionResultMetadata>(OrchestrationMetadataConstants.OrchestrationExecutionResultMetadataKey)));
            await next(context, token);
            if (context.Topic == RequestTopic && metadata.Attempt == 1 && probe.LoseAck && Interlocked.Exchange(ref probe.Lost, 1) == 0)
                throw new IOException("Synthetic lost transport acknowledgement after persisted reported failure.");
        }
    }

    private sealed class IngressSettings(IngressConfiguration configuration) : IGetIngressConfigurationByArtifactAccessor
    {
        public Task<IReadOnlyCollection<IngressConfiguration>> GetConfigurationAsync(string artifactId, CancellationToken token = default)
            => Task.FromResult<IReadOnlyCollection<IngressConfiguration>>([configuration]);
    }

    public sealed record BusinessRequest : IRequest;
    public sealed class BusinessHandler : IRequestHandler<BusinessRequest>
    {
        public Task Handle(BusinessRequest request, CancellationToken token = default)
            => throw new InvalidOperationException("Business operation failed.");
    }
    public sealed class RuntimePolicy : InboxMessagePolicyProfile
    {
        public override void Configure(InboxMessagePolicyProfileBuilder builder) => builder.ForTopic(RequestTopic);
    }
}
