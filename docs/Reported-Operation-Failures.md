# Reported business failures (EC-111)

Failure reporting is a delivery action, not business success. All request-only,
response and routing `UseOrchestration` overloads preserve Spider's failure state.

| Business result | Callback publication | Observable result | Retry owner |
| --- | --- | --- | --- |
| Success | Success or no backchannel | Existing success behavior | Existing policy |
| Failure | Success with a backchannel | `OrchestrationFailureReportedException`, original error in `InnerException` | Orchestrator |
| Failure | Publication throws, including cancellation | `AggregateException` containing business error then publication error | Consumer/Mule policy |
| Failure | No backchannel | Original business exception | Consumer/Mule policy |

The operation execution context is closed on every reporting path. No failure
hook calls `Success()`. Direct Spider callers still observe a failed operation;
they should inspect the reported-failure exception rather than blindly retry it.

## Matched SquirrelBox ownership protocol

The versioned local exception protocol is
`Exception.Data["SquirrelBox.Inbox.ReportedFailure.v1"] = "Krackend.Orchestrator"`.
It is emitted only after the callback publisher returns successfully. A signal
requires a nonblank retry owner and a non-null original `InnerException`.
SquirrelBox captures the original error and stores that owner in failure metadata.
Incoming wire metadata is never interpreted as this local signal. This protocol
keeps SquirrelBox independent of Krackend and avoids an assembly/version dependency
between their exception types. Application code must not use it before its own
external failure handling is durable.

The matched SquirrelBox Pigeon interceptor persists **Failed**, not Completed,
retains the original error and serialized callback snapshot, then allows transport
delivery to finish without retrying the business operation. It applies equally
to inline delivery and a deferred replay owned by Mule. Unreported deferred errors
remain with Mule's existing attempt policy. A repeated Mule delivery of a stored
reported failure exits without invoking business work again.

A duplicate of a stored reported failure resolves to Replay/AckAndSkip, and the
existing Krackend replay observer publishes its retained **failed** result to the
duplicate delivery's reply address. Error code and original completion timestamp
are retained. Payload conflicts remain rejected. Other failed entries retain
their configured duplicate policy. A custom `IInboxPolicyResolver` must preserve
the same reported-failure contract if the host replaces the default resolver.
Both stores retain this terminal outcome for the configured idempotency window;
an expired window can reopen unless its lock is Forever. An intentional new
business attempt must have a new idempotency/execution key. Reusing the same key
replays the original failure, even when the reply address or orchestration attempt
number changes. QA must verify that the actual Runtime/consumer key policy can
distinguish intentional retries from transport redelivery; this source test does
not claim that every host's custom key policy is already configured correctly.

This is a matched source/package cohort with the EC-111 SquirrelBox changes.
Do not promote the Krackend change alone or combine it with older SquirrelBox
adapters: they do not recognize the retry-ownership signal. QA/UAT manifests must
pin the reviewed revisions, internal package identities and dependency graph.
Source compatibility with an older package is not behavioral qualification.

## Verification and limits

`SpiderReportedFailureTests` covers all twelve overloads for reported, unreported
and publication-error outcomes. `Krackend.Sagas.Orchestrations.FailureCohort.Tests`
uses the real Spider pipeline, Pigeon publishing/consume adapters and SquirrelBox
in-memory store, with a recording broker boundary. It covers both interceptor
registration orders, inline/deferred reported failures, failed-result replay and
publication failure. Configure `SquirrelBoxSourceRoot` when the sibling checkout
has a different path. Supply it as a global MSBuild property so the Spider adapter
also replaces its published SquirrelBox reference with the source project. This
prevents NuGet from selecting an older published assembly over the local source.
Run against the exact paired source revisions:

```powershell
dotnet test tests/Krackend.Sagas.Orchestrations.FailureCohort.Tests -m:2 -p:SquirrelBoxSourceRoot="C:\elysium\Zoorce Code\SquirrelBox"
```

These are in-process integration tests; they do not prove broker delivery,
provider crash recovery, QA or human acceptance. Callback publication followed by
inbox persistence is not a distributed transaction. If persistence fails after
publication, the error remains observable and delivery is not acknowledged by
this adapter; existing at-least-once delivery and callback deduplication apply.
Use a durable outbox where that gap must be closed. A callback publisher returning
success means its own documented delivery/durable-enqueue contract, not proof that
the orchestrator has already processed the callback.

No database migration or infrastructure change is required. Roll back the matched
source/package cohort together. Preserve existing failed-entry evidence; changing
or removing its reported-owner metadata changes retry ownership and requires an
explicit operational decision rather than automatic cleanup.
