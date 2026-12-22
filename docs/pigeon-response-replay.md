# Completed Pigeon delivery response replay

## Explicit consumer participation

Configure completion replay for the exact Pigeon topic, version and subscription:

```csharp
pigeon.ForConsumer("orders", SemanticVersion.Default, "billing")
    .UseOrchestration();
```

The consumer must also report its original outcome through the orchestration
client, directly or with the Spider pipeline `UseOrchestration` extension. The
route opt-in permits replay before the skipped business pipeline executes; the
Spider extension alone cannot identify a route during a terminal inbox decision.
Configure each participating route once. Enabling one subscription does not
enable other subscriptions, topics or versions in the host.

The global observer continues to handle terminal rejections. Completed duplicate
decisions on routes without this explicit opt-in emit no orchestration callback,
even when incoming orchestration metadata or retained response data is present.
Inbox completion alone is never proof of orchestration participation.

The Pigeon orchestration client retains the original logical callback response
after its producer accepts publication. Non-null responses use the configured
Pigeon serializer; a legitimate null is stored explicitly. A publication failure
does not produce a successful retained response.

The versioned `Krackend.Orchestration.Response.v1` value contains schema version
1, the serialized JSON payload and the execution result metadata. The matching
SquirrelBox adapter copies reply metadata into its existing inbox completion
and exposes it under `SquirrelBox.Inbox.Completion.Metadata.v1` on replay.
No new inbox schema or public package version is introduced by this change.

For `AckAndSkip` with `AlreadyProcessed`, Krackend skips business execution and
publishes the retained payload to the duplicate delivery's orchestration reply
address, with its current orchestration identity and attempt. Successful results
are marked `AlreadyProcessed`; an original failure remains a failure. Original
completion timing is retained. The existing null-payload marker remains valid.
Response snapshots are excluded from diagnostic metadata groups.

Missing, invalid or unsupported retained data yields a non-retryable failed
callback with status `ReplayUnavailable` and error code
`Krackend.ResponseReplay.Unavailable`. This includes inbox entries completed by
older adapters. Completed handlers are never rerun to reconstruct missing data.

Deploy the Krackend and SquirrelBox adapter changes as one qualified source and
dependency set. Older SquirrelBox adapters cannot supply retained results. Inbox
retention, expiry and storage access policy also apply to the retained business
response. Do not log the snapshot or copy it into callback diagnostic headers.
Rollback restores the prior adapter set without deleting inbox state. Public
release, QA, UAT and human acceptance remain separate delivery gates.
