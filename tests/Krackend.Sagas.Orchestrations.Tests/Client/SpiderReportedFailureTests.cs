namespace Krackend.Sagas.Orchestrations.Tests.Client;

using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Client.Operations;
using Krackend.Sagas.Orchestrations.Client.Publishing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spider.Pipelines.Core;
using Spider.Pipelines.Extensions;
using Spider.Pipelines.PostProcessing;
using Spider.Pipelines.PreProcessing;

/// <summary>Verifies failure and retry ownership for every Spider orchestration overload.</summary>
public sealed class SpiderReportedFailureTests
{
    /// <summary>Gets all supported request, response and routing overloads.</summary>
    public static TheoryData<int> Variants => new() { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task ReportedFailurePreservesBusinessExceptionAndFailureState(int variant)
    {
        var client = Substitute.For<IOrchestrationOperationClient>();
        var (handler, context) = Configure(variant, client, backchannel: true);
        using var provider = (ServiceProvider)context.Services;
        var original = context.Exception;

        await handler(context, new PostProcessArguments());

        Assert.Equal(ResultState.Failure, context.ResultState);
        var reported = Assert.IsType<OrchestrationFailureReportedException>(context.Exception);
        Assert.Same(original, reported.InnerException);
        Assert.Equal("Krackend.Orchestrator", reported.Data["SquirrelBox.Inbox.ReportedFailure.v1"]);
        client.Received(1).Close();
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task PublicationFailurePreservesBothErrorsAndDoesNotTransferRetryOwnership(int variant)
    {
        var client = Substitute.For<IOrchestrationOperationClient>();
        var transport = new IOException("Callback publication failed.");
        client.ReportFailureAsync(Arg.Any<Type>(), Arg.Any<Exception>(),
            Arg.Any<OrchestrationOperationOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(transport));
        var (handler, context) = Configure(variant, client, backchannel: true);
        using var provider = (ServiceProvider)context.Services;
        var original = context.Exception;

        var error = await Assert.ThrowsAsync<AggregateException>(() => handler(context, new PostProcessArguments()));

        Assert.Equal(new[] { original, transport }, error.InnerExceptions);
        Assert.Equal(ResultState.Failure, context.ResultState);
        Assert.Same(original, context.Exception);
        Assert.False(error.Data.Contains("SquirrelBox.Inbox.ReportedFailure.v1"));
        client.Received(1).Close();
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task FailureWithoutBackchannelRetainsConsumerOwnership(int variant)
    {
        var client = Substitute.For<IOrchestrationOperationClient>();
        var (handler, context) = Configure(variant, client, backchannel: false);
        using var provider = (ServiceProvider)context.Services;
        var original = context.Exception;

        await handler(context, new PostProcessArguments());

        Assert.Equal(ResultState.Failure, context.ResultState);
        Assert.Same(original, context.Exception);
        client.Received(1).Close();
    }

    private static (FailurePostProcessDelegate<Request>, Context<Request>) Configure(
        int variant, IOrchestrationOperationClient client, bool backchannel)
    {
        var metadata = Substitute.For<IOrchestrationMessageMetadataAccessor>();
        metadata.Get().Returns(new OrchestrationMessageMetadata
        {
            ReplyAddress = backchannel ? new OrchestrationReplyAddress
            {
                Transport = "messaging", SettingsPayload = "{\"topic\":\"reply\"}"
            } : null
        });
        var provider = new ServiceCollection().AddSingleton(client).AddSingleton(metadata).BuildServiceProvider();
        FailurePostProcessDelegate<Request> handler = null!;
        if (variant < 5)
        {
            var builder = Substitute.For<IPipelineBuilder<Request>>();
            var post = Substitute.For<IPostProcessConfiguration<Request>>();
            post.OnFailure(Arg.Do<FailurePostProcessDelegate<Request>>(value => handler = value)).Returns(post);
            builder.OnPostProcess(Arg.Do<Action<IPostProcessConfiguration<Request>>>(value => value(post))).Returns(builder);
            switch (variant)
            {
                case 0: builder.UseOrchestration(); break;
                case 1: builder.UseOrchestration("events"); break;
                case 2: builder.UseOrchestration(value => (object)value); break;
                case 3: builder.UseOrchestration(value => (object)value, "events"); break;
                case 4: builder.UseOrchestration(routes => routes.When(_ => true, "events")); break;
            }
        }
        else
        {
            var builder = Substitute.For<IPipelineBuilder<Request, Response>>();
            var post = Substitute.For<IPostProcessConfiguration<Request, Response>>();
            post.OnFailure(Arg.Do<FailurePostProcessDelegate<Request>>(value => handler = value)).Returns(post);
            builder.OnPostProcess(Arg.Do<Action<IPostProcessConfiguration<Request, Response>>>(value => value(post))).Returns(builder);
            switch (variant)
            {
                case 5: builder.UseOrchestration(); break;
                case 6: builder.UseOrchestration("events"); break;
                case 7: builder.UseOrchestration(value => (object)value); break;
                case 8: builder.UseOrchestration(value => (object)value, "events"); break;
                case 9: builder.UseOrchestration((request, response) => (object)response); break;
                case 10: builder.UseOrchestration((request, response) => (object)response, "events"); break;
                case 11: builder.UseOrchestration(routes => routes.When((_, _) => true, "events")); break;
            }
        }
        var context = new Context<Request>(new Request(), provider);
        context.Failure(new InvalidOperationException("Business operation failed."));
        return (handler, context);
    }

    /// <summary>Provides a visible request type for intercepted generic pipeline contracts.</summary>
    public sealed record Request;
    /// <summary>Provides a visible response type for intercepted generic pipeline contracts.</summary>
    public sealed record Response;
}
