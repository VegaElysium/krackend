namespace Krackend.Sagas.Orchestrations.Tests.Messaging;

using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Client.Publishing;
using NSubstitute;
using Pigeon.Messaging;
using Pigeon.Messaging.Contracts;
using Pigeon.Messaging.Consuming.Dispatching;
using Pigeon.Messaging.Producing;
using System.Reflection;
using System.Text.Json;

/// <summary>Verifies response capture at the successful producer boundary.</summary>
public sealed class PigeonResponseRetentionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulPublishRetainsLogicalResponseWithConfiguredSerialization(bool isNull)
    {
        var context = new ConsumeContext();
        var result = new OrchestrationExecutionResultMetadata { Succeeded = true, Status = "Succeeded" };
        var serializer = Substitute.For<ISerializer>();
        serializer.Serialize(Arg.Any<object>()).Returns("{\"custom_name\":\"original\"}");
        var producer = Substitute.For<IProducer>();
        var publisher = CreatePublisher(context, result, serializer, producer);
        object? payload = isNull ? null : new { Name = "original" };

        await publisher.PublishAsync(payload!, Address());

        using var snapshot = JsonDocument.Parse(context.ReplyMetadata["Krackend.Orchestration.Response.v1"]);
        Assert.Equal(1, snapshot.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.True(snapshot.RootElement.GetProperty("result").GetProperty("Succeeded").GetBoolean());
        var retained = snapshot.RootElement.GetProperty("payload");
        if (isNull)
        {
            Assert.Equal(JsonValueKind.Null, retained.ValueKind);
            Assert.True(result.Metadata[OrchestrationMetadataConstants.OrchestrationPayloadWasNullMetadataKey]!.GetValue<bool>());
        }
        else
        {
            Assert.Equal("original", retained.GetProperty("custom_name").GetString());
            await producer.Received(1).PublishAsync(payload!, "replies", SemanticVersion.Parse("1.0.0"), Arg.Any<CancellationToken>());
            serializer.Received(1).Serialize(payload!);
        }
    }

    [Fact]
    public async Task FailedPublishDoesNotRetainSuccessfulResponse()
    {
        var context = new ConsumeContext();
        var serializer = Substitute.For<ISerializer>();
        serializer.Serialize(Arg.Any<object>()).Returns("{\"value\":42}");
        var producer = Substitute.For<IProducer>();
        producer.PublishAsync(Arg.Any<object>(), Arg.Any<string>(), Arg.Any<SemanticVersion>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("broker unavailable")));
        var publisher = CreatePublisher(context, new OrchestrationExecutionResultMetadata { Succeeded = true }, serializer, producer);

        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(new { Value = 42 }, Address()));

        Assert.DoesNotContain("Krackend.Orchestration.Response.v1", context.ReplyMetadata.Keys);
    }

    [Fact]
    public async Task InvalidSerializedResponseFailsBeforePublication()
    {
        var context = new ConsumeContext();
        var serializer = Substitute.For<ISerializer>();
        serializer.Serialize(Arg.Any<object>()).Returns("invalid JSON");
        var producer = Substitute.For<IProducer>();
        var publisher = CreatePublisher(context, new OrchestrationExecutionResultMetadata { Succeeded = true }, serializer, producer);

        await Assert.ThrowsAnyAsync<JsonException>(() => publisher.PublishAsync(new { Value = 42 }, Address()));

        await producer.DidNotReceive().PublishAsync(Arg.Any<object>(), Arg.Any<string>(), Arg.Any<SemanticVersion>(), Arg.Any<CancellationToken>());
        Assert.DoesNotContain("Krackend.Orchestration.Response.v1", context.ReplyMetadata.Keys);
    }

    private static IOrchestrationClientPublisher CreatePublisher(
        ConsumeContext context, OrchestrationExecutionResultMetadata result, ISerializer serializer, IProducer producer)
    {
        var accessor = Substitute.For<IConsumeContextAccessor>();
        accessor.ConsumeContext.Returns(context);
        var resultAccessor = Substitute.For<IOrchestrationExecutionResultMetadataAccessor>();
        resultAccessor.Get().Returns(result);
        var assembly = typeof(Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon.ServiceCollectionExtensions).Assembly;
        object Create(string name, params object[] arguments) => Activator.CreateInstance(
            assembly.GetType("Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon." + name, true)!,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, arguments, null)!;
        var settings = Create("DefaultMessagingReplyAddressSettingsSerializer");
        return (IOrchestrationClientPublisher)Create("PigeonOrchestrationClientPublisher", producer, settings, resultAccessor, accessor, serializer);
    }

    private static OrchestrationReplyAddress Address() => new()
    {
        Transport = OrchestrationTransportNames.Messaging,
        SettingsPayload = "{\"topic\":\"replies\",\"version\":\"1.0.0\"}"
    };
}
