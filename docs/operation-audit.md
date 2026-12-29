# Control Plane operation audit

EC-145 adds a durable operation event store to the Control Plane EF adapter. Each event records an authenticated actor, action, resource reference, version or artifact reference where available, result, UTC time, and correlation ID. Events form a SHA-256 chain anchored by a concurrency-checked head row. Reads can verify the complete chain and detect changed or missing rows. The code rejects edits and deletes of tracked event rows.

The optional REST API records mutating endpoint results when `IOperationAuditStore` is registered. Its EF adapter registers the store automatically. A configured store requires an authenticated actor; anonymous mutation requests are rejected. The API exposes `GET /audit/operations?take=25` and `GET /audit/operations/verify` under the host's `SecurityManagePolicy`. Authenticated Control Plane Razor Page posts also record operation results when the store is registered. Anonymous development pages retain their existing behavior but cannot produce a real-actor audit event. Requests and credential payloads are never stored.

The hash chain detects changes within the database relative to its head; a privileged database actor who can rewrite both events and the head remains outside that guarantee. Export or externally anchor the head when stronger evidence is required. Direct application-service calls that bypass HTTP remain to be connected before EC-145 is complete.

## Relational rollout

Apply `AddOperationAuditChain` to the Control Plane database before enabling the new API package. The migration adds only `Security.OperationAuditEvents` and `Security.OperationAuditChainHead`, including the genesis head row. It does not change preexisting orchestration or team tables. Verify a test append, a read from a new context, and a successful chain check. If the rollout fails before use, disable writes and roll back the migration. After use, retain exported audit evidence before any deliberate table removal.
