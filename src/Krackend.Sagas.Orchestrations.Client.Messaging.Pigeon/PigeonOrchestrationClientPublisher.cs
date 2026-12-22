namespace Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon;

using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Client.Publishing;
using global::Pigeon.Messaging.Producing;
using global::Pigeon.Messaging.Contracts;
using global::Pigeon.Messaging;
using global::Pigeon.Messaging.Consuming.Dispatching;
using System.Text.Json.Nodes;

/// <summary>Publishes orchestration replies and retains their serialized replay result.</summary>
internal sealed class PigeonOrchestrationClientPublisher : IOrchestrationClientPublisher
{
    private readonly IProducer _producer;
    private readonly IMessagingReplyAddressSettingsSerializer _settingsSerializer;
    private readonly IOrchestrationExecutionResultMetadataAccessor _resultMetadataAccessor;
    private readonly IConsumeContextAccessor _consumeContextAccessor;
    private readonly ISerializer _serializer;

    public PigeonOrchestrationClientPublisher(
        IProducer producer,
        IMessagingReplyAddressSettingsSerializer settingsSerializer,
        IOrchestrationExecutionResultMetadataAccessor resultMetadataAccessor)
        : this(producer, settingsSerializer, resultMetadataAccessor, null, null)
    {
    }

    public PigeonOrchestrationClientPublisher(
        IProducer producer,
        IMessagingReplyAddressSettingsSerializer settingsSerializer,
        IOrchestrationExecutionResultMetadataAccessor resultMetadataAccessor,
        IConsumeContextAccessor consumeContextAccessor,
        ISerializer serializer)
    {
        _producer = producer ?? throw new ArgumentNullException(nameof(producer));
        _settingsSerializer = settingsSerializer ?? throw new ArgumentNullException(nameof(settingsSerializer));
        _resultMetadataAccessor = resultMetadataAccessor ?? throw new ArgumentNullException(nameof(resultMetadataAccessor));
        _consumeContextAccessor = consumeContextAccessor;
        _serializer = serializer;
    }

    public async Task PublishAsync(object payload, OrchestrationReplyAddress address, CancellationToken cancellationToken = default)
    {
        if (address is null)
        {
            throw new ArgumentNullException(nameof(address));
        }

        if (!string.Equals(address.Transport, OrchestrationTransportNames.Messaging, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException($"Pigeon cannot publish orchestration replies for transport '{address.Transport}'.");
        }

        var settings = _settingsSerializer.Deserialize(address.SettingsPayload);
        var version = SemanticVersion.Parse(settings.Version);
        var preparedPayload = PreparePayload(payload);
        var context = _consumeContextAccessor?.ConsumeContext;
        var result = context is not null && _serializer is not null ? _resultMetadataAccessor.Get() : null;
        var response = context is not null && result is not null && _serializer is not null
            ? PigeonOrchestrationResponseSnapshot.Capture(payload, result, _serializer)
            : null;
        await _producer.PublishAsync(preparedPayload, settings.Topic, version, cancellationToken);
        if (response is not null)
            context.ReplyMetadata[PigeonOrchestrationResponseSnapshot.ResponseMetadataKey] = response;
    }

    private object PreparePayload(object payload)
    {
        if (payload is not null)
        {
            return payload;
        }

        var resultMetadata = _resultMetadataAccessor.Get();
        if (resultMetadata is not null)
        {
            resultMetadata.Metadata[OrchestrationMetadataConstants.OrchestrationPayloadWasNullMetadataKey] =
                JsonValue.Create(true);
        }

        return new JsonObject();
    }
}
