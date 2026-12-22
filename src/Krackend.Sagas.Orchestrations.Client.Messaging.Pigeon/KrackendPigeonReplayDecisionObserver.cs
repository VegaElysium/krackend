namespace Krackend.Sagas.Orchestrations.Client.Messaging.Pigeon;

using global::Pigeon.Messaging.Consuming.Dispatching;

/// <summary>Replays completed responses only for an explicitly opted-in consumer route.</summary>
internal sealed class KrackendPigeonReplayDecisionObserver : IConsumeDecisionObserver
{
    private readonly KrackendPigeonConsumeDecisionObserver _completionPublisher;

    public KrackendPigeonReplayDecisionObserver(KrackendPigeonConsumeDecisionObserver completionPublisher)
    {
        _completionPublisher = completionPublisher ?? throw new ArgumentNullException(nameof(completionPublisher));
    }

    public async ValueTask ObserveAsync(ConsumeDecisionObservation observation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.Result.Decision == PigeonConsumeDecision.AckAndSkip &&
            observation.Result.Outcome?.Kind == PigeonConsumeOutcomeKind.AlreadyProcessed)
        {
            await _completionPublisher.PublishAlreadyProcessedAsync(observation, cancellationToken).ConfigureAwait(false);
        }
    }
}
