namespace Krackend.Sagas.Orchestrations.FailureCohort.Tests;

using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Client.Operations;
using Krackend.Sagas.Orchestrations.Client.Publishing;
using Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Pelican.Mediator;
using Pigeon.Messaging;
using Pigeon.Messaging.Consuming.Dispatching;
using Pigeon.Messaging.Contracts;
using Pigeon.Messaging.Producing;
using Spider.Pipelines.Core;
using SquirrelBox;
using SquirrelBox.InMemory;
using SquirrelBox.Messaging;
using SquirrelBox.Messaging.Pigeon;
using SquirrelBox.Mule;
using TurtlePath.Spider;

/// <summary>Exercises the real Spider, Pigeon and SquirrelBox source cohort in process.</summary>
public sealed class FailureDeliveryTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReportedBusinessFailureStaysFailedAndDuplicateReplaysFailure(bool deferred, bool squirrelFirst)
    {
        using var fixture = new Fixture(squirrelFirst);
        using var scope = fixture.Provider.CreateScope();
        var context = fixture.CreateContext(scope.ServiceProvider, 1, deferred);
        var inbox = scope.ServiceProvider.GetRequiredService<IInboxService>();
        var decision = ActivatorUtilities.CreateInstance<SquirrelBoxPigeonDecisionInterceptor>(scope.ServiceProvider);
        // Deferred replay is opened by the Mule owner, rather than broker decisions.
        if (deferred)
            await inbox.OpenOrContinueAsync(new InboxOpenRequest
            {
                Source = "pigeon", Operation = "orders:1.0.0/billing/Request", IdempotencyKey = "order-7",
                Payload = context.Message, Owner = "mule", ExecutionMode = InboxExecutionMode.Deferred
            });
        else
            Assert.Equal(PigeonConsumeDecision.Continue, (await decision.InterceptAsync(context)).Decision);
        var entryId = inbox.Current.Entry.Id;

        await fixture.Execute(context);

        var saved = await inbox.GetAsync(entryId);
        Assert.Equal(InboxStatus.Failed, saved.Status);
        Assert.Equal("Business operation failed.", saved.FailureDetails.ErrorMessage);
        Assert.Equal(typeof(InvalidOperationException).FullName, saved.FailureDetails.ErrorType);
        Assert.True(saved.FailureDetails.IsReported);
        Assert.Null(inbox.Current);
        Assert.Null(saved.CompletedOnUtc);
        Assert.Equal(1, fixture.HandlerCalls);
        Assert.Single(fixture.Callbacks);
        Assert.False(fixture.Callbacks[0].Succeeded);

        using var duplicateScope = fixture.Provider.CreateScope();
        var duplicateContext = fixture.CreateContext(duplicateScope.ServiceProvider, 2, false);
        var duplicate = await ActivatorUtilities.CreateInstance<SquirrelBoxPigeonDecisionInterceptor>(duplicateScope.ServiceProvider)
            .InterceptAsync(duplicateContext);
        Assert.Equal(PigeonConsumeDecision.AckAndSkip, duplicate.Decision);
        Assert.Equal(PigeonConsumeOutcomeKind.AlreadyProcessed, duplicate.Outcome.Kind);
        var observerType = typeof(Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon.ServiceCollectionExtensions).Assembly
            .GetType("Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon.KrackendPigeonConsumeDecisionObserver", true)!;
        var observer = ActivatorUtilities.CreateInstance(duplicateScope.ServiceProvider, observerType);
        await (Task)observerType.GetMethod("PublishAlreadyProcessedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(observer, [new ConsumeDecisionObservation(duplicateContext, duplicate), CancellationToken.None])!;

        Assert.Equal(1, fixture.HandlerCalls);
        Assert.Equal(2, fixture.Callbacks.Count);
        Assert.All(fixture.Callbacks, callback => Assert.False(callback.Succeeded));
        Assert.Equal(fixture.Callbacks[0].ErrorCode, fixture.Callbacks[1].ErrorCode);
        Assert.Equal(fixture.Callbacks[0].CompletedOnUtc, fixture.Callbacks[1].CompletedOnUtc);
        Assert.Equal(new[] { "reply.1", "reply.2" }, fixture.Topics);
    }

    [Fact]
    public async Task ExplicitNewExecutionKeyAllowsAnIntentionalNewBusinessAttempt()
    {
        using var fixture = new Fixture(false);
        using (var first = fixture.Provider.CreateScope())
        {
            var context = fixture.CreateContext(first.ServiceProvider, 1, false);
            await ActivatorUtilities.CreateInstance<SquirrelBoxPigeonDecisionInterceptor>(first.ServiceProvider).InterceptAsync(context);
            await fixture.Execute(context);
        }
        using var retry = fixture.Provider.CreateScope();
        var retryContext = fixture.CreateContext(retry.ServiceProvider, 2, false, "order-7.retry-2");
        var decision = await ActivatorUtilities.CreateInstance<SquirrelBoxPigeonDecisionInterceptor>(retry.ServiceProvider)
            .InterceptAsync(retryContext);

        Assert.Equal(PigeonConsumeDecision.Continue, decision.Decision);
        await fixture.Execute(retryContext);

        Assert.Equal(2, fixture.HandlerCalls);
        Assert.Equal(2, fixture.Callbacks.Count);
    }

    [Fact]
    public async Task FailedPublicationLeavesFailedInboxAndConsumerRetryOwnership()
    {
        using var fixture = new Fixture(false) { PublicationFails = true };
        using var scope = fixture.Provider.CreateScope();
        var context = fixture.CreateContext(scope.ServiceProvider, 1, false);
        await ActivatorUtilities.CreateInstance<SquirrelBoxPigeonDecisionInterceptor>(scope.ServiceProvider).InterceptAsync(context);
        var inbox = scope.ServiceProvider.GetRequiredService<IInboxService>();
        var entryId = inbox.Current.Entry.Id;

        var exception = await Assert.ThrowsAsync<AggregateException>(() => fixture.Execute(context));

        Assert.IsType<InvalidOperationException>(exception.InnerExceptions[0]);
        Assert.IsType<IOException>(exception.InnerExceptions[1]);
        var saved = await inbox.GetAsync(entryId);
        Assert.Equal(InboxStatus.Failed, saved.Status);
        Assert.False(saved.FailureDetails.IsReported);
        using var duplicateScope = fixture.Provider.CreateScope();
        var duplicate = await ActivatorUtilities.CreateInstance<SquirrelBoxPigeonDecisionInterceptor>(duplicateScope.ServiceProvider)
            .InterceptAsync(fixture.CreateContext(duplicateScope.ServiceProvider, 2, false));
        Assert.Equal(PigeonConsumeDecision.Continue, duplicate.Decision);
        Assert.Empty(fixture.Callbacks);
    }

    private sealed class Fixture : IDisposable
    {
        private ConsumeContext _current = null!;
        public ServiceProvider Provider { get; }
        public int HandlerCalls { get; private set; }
        public bool PublicationFails { get; init; }
        public List<OrchestrationExecutionResultMetadata> Callbacks { get; } = new();
        public List<string> Topics { get; } = new();

        public Fixture(bool squirrelFirst)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSpider();
            services.AddPelican(typeof(FailureDeliveryTests).Assembly);
            services.AddSquirrelBox().UseInMemory();
            services.AddSquirrelBoxMessaging(options => options.ScanAssemblyContaining<FailurePolicy>());
            services.AddSingleton(Substitute.For<IInboxMuleScheduler>());
            services.AddSingleton(Substitute.For<IPigeonConsumeEnvelopeFactory>());
            services.AddSingleton(Options.Create(new SquirrelBoxPigeonOptions()));
            if (squirrelFirst)
                services.AddScoped<IConsumeExecutionInterceptor, SquirrelBoxPigeonExecutionInterceptor>();
            services.AddKrackendOrchestrationsClient().AddPigeon();
            if (!squirrelFirst)
                services.AddScoped<IConsumeExecutionInterceptor, SquirrelBoxPigeonExecutionInterceptor>();
            var accessor = Substitute.For<IConsumeContextAccessor>();
            accessor.ConsumeContext.Returns(_ => _current);
            services.AddSingleton(accessor);
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var serializer = Substitute.For<ISerializer>();
            serializer.Serialize(Arg.Any<object>()).Returns(call => JsonSerializer.Serialize(call.Arg<object>(), json));
            services.AddSingleton(serializer);
            var producer = Substitute.For<IProducer>();
            producer.PublishAsync(Arg.Any<object>(), Arg.Any<string>(), Arg.Any<SemanticVersion>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    if (PublicationFails) throw new IOException("Publication failed.");
                    Callbacks.Add(_current.Services.GetRequiredService<IOrchestrationExecutionResultMetadataAccessor>().Get());
                    Topics.Add(call.Arg<string>());
                    return ValueTask.CompletedTask;
                });
            services.AddSingleton(producer);
            Provider = services.BuildServiceProvider();
        }

        public ConsumeContext CreateContext(IServiceProvider services, int attempt, bool deferred, string key = "order-7")
        {
            var raw = new Dictionary<string, string>();
            new SquirrelBoxMessageMetadata { Metadata = new SquirrelBoxMetadata { IdempotencyKey = key } }.WriteTo(raw);
            _current = new ConsumeContext
            {
                Services = services, Topic = "orders", Subscription = "billing", MessageVersion = SemanticVersion.Parse("1.0.0"),
                Message = new Request(), MessageType = typeof(Request), Operation = "Request", RawMetadata = raw,
                ExecutionSource = deferred ? ConsumeExecutionSource.DeferredReplay : default
            };
            var cache = (ConcurrentDictionary<string, object>)typeof(ConsumeContext)
                .GetField("_metadata", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_current)!;
            cache[OrchestrationMetadataConstants.OrchestrationMessageMetadataKey] = new OrchestrationMessageMetadata
            {
                SagaId = "saga", OrchestrationInstanceId = "instance", TaskExecutionId = "task", Attempt = attempt,
                ReplyAddress = new OrchestrationReplyAddress
                {
                    Transport = OrchestrationTransportNames.Messaging,
                    SettingsPayload = JsonSerializer.Serialize(new { topic = "reply." + attempt, version = "1.0.0" })
                }
            };
            return _current;
        }

        public async Task Execute(ConsumeContext context)
        {
            ConsumeExecutionDelegate next = async (ctx, _) =>
            {
                HandlerCalls++;
                await ctx.Services.GetRequiredService<ISpider>().AsMediator().UseOrchestration<Request>()
                    .Send((Request)ctx.Message, CancellationToken.None);
            };
            foreach (var interceptor in context.Services.GetServices<IConsumeExecutionInterceptor>().Reverse())
            {
                var remaining = next;
                next = (ctx, token) => interceptor.InvokeAsync(ctx, remaining, token);
            }
            await next(context, CancellationToken.None);
        }

        public void Dispose() => Provider.Dispose();
    }

    /// <summary>Provides the failing business request for this source-cohort test.</summary>
    public sealed record Request : IRequest;

    /// <summary>Fails the business operation independently of callback publication.</summary>
    public sealed class RequestHandler : IRequestHandler<Request>
    {
        public Task Handle(Request request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Business operation failed.");
    }

    /// <summary>Enables idempotency for the test route.</summary>
    public sealed class FailurePolicy : InboxMessagePolicyProfile
    {
        public override void Configure(InboxMessagePolicyProfileBuilder builder) => builder.ForTopic("orders");
    }
}
