# Correlated control-plane audit (EC-146)

`GET /api/v1/control-plane/audit/correlated?take=25&actorId=...&correlationId=...`
returns a bounded JSON export of identity and operation events. The endpoint uses
the configured Control Plane security-management policy. `take` is 1–100; it
searches the newest 100 events from each source, filters by exact actor ID and/or
GUID correlation ID, orders by UTC occurrence time, then returns at most `take`
entries. This is a recent query, not a complete historical export. The existing
`/audit/operations` and `/audit/operations/verify` endpoints remain unchanged.

An event includes only `stream`, `actorId`, `correlationId`, `action`, `result`,
`occurredAt` and, for operations, `resourceType` and `resourceId`. It never
copies WolfAuth messages or metadata, operation before/after references, request
or response bodies, credentials or tokens. The host's identity adapter must
allowlist only these fields; it must not put sensitive values into an actor ID,
action or result. Audit access and retention remain host responsibilities.

## Common identifiers

The authenticated host should set the `krackend:actor_id` claim to the same
stable subject ID value used for WolfAuth `ActorSubjectId`. Krackend prefers this
claim, then uses its existing `oid`, `NameIdentifier`, `sub` and identity-name
fallbacks. Direct non-HTTP operations still require a valid explicit actor.
Known actor IDs are compared exactly. The explicit `system` and `unknown`
values are reserved for host background and unattributed identity events; the
host must not assign them to a signed-in person. Existing records with a
different actor convention cannot be joined retroactively by actor.

The host should provide one GUID correlation ID to WolfAuth identity recording
and to the Krackend request as `X-Correlation-Id` (N or D format). Krackend
reuses a valid nonempty ID across the HTTP operation boundary and direct audit
writers in that request, emits it in the response header, and creates a GUID
when none is supplied. A correlation ID groups events; it does not authorize
access or prove causation. WolfAuth stores the same GUID as `correlationId`
metadata in N format; the host adapter parses it into a GUID before export.

## Optional identity source

Krackend's REST API has no reference to WolfAuth storage. A host that uses
`UseWolfAuth` registers `WolfAuthIdentityAuditSource` in dependency injection;
the host must also configure WolfAuth's audit store. Its `ReadRecentAsync`
maps WolfAuth's bounded identity records to
`IdentityAuditEntry`: `ActorSubjectId.Value` (or the explicit `system`/`unknown`
marker), parsed `CorrelationId`, fixed action name, success/failure result and
UTC timestamp. It skips records without a parseable nonempty correlation ID.
The adapter reads at most 1,000 recent WolfAuth records, skips authorization
evaluation noise and records without a usable correlation ID, and returns at
most 100. It never copies `Message` or arbitrary `Metadata` values. The host
must apply its administrator authorization policy to the endpoint. WolfAuth
1.0.0 has the audit store contract but does not yet emit session events; those
appear when the EC-144 WolfAuth identity-audit change is released.
With no registered identity source, the same endpoint returns Krackend
operation events alone. Each store retains its own persistence and integrity
rules; this endpoint does not merge their storage or claim a cross-store
transaction.
