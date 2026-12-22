namespace Krackend.Sagas.Orchestrations.Client.Operations;

/// <summary>
/// Preserves a failed business operation after its failure callback was published.
/// The orchestrator owns subsequent retries; this delivery must not run again.
/// </summary>
public sealed class OrchestrationFailureReportedException : Exception
{
    /// <summary>Creates an observable reported failure retaining the original exception.</summary>
    public OrchestrationFailureReportedException(Exception businessException)
        : base("The business operation failed and its failure was reported to the orchestrator.",
            businessException ?? throw new ArgumentNullException(nameof(businessException)))
    {
        // Versioned, transport-neutral SquirrelBox exception protocol. This local
        // signal is emitted only after publication, never from incoming metadata.
        Data["SquirrelBox.Inbox.ReportedFailure.v1"] = "Krackend.Orchestrator";
    }
}
