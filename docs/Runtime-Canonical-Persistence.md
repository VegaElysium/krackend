# Canonical runtime persistence

EC-110 makes attempts, dispatch identities and lifecycle transitions durable
regardless of the provider's physical optimizations. Each retry gets a new attempt
and dispatch identity. Successful completion updates both transport records;
failure, retry, timeout, compensation and recovery transitions use the same durable
transition history as routine success. Reactive notifications remain post-commit.

The removed storage switches are `PersistRoutineExecutionTransitions`,
`PersistSuccessfulTransportOutcomes` and `EmbedCurrentTransportState`. Remove
their assignments from host code/configuration during upgrade. They are no longer
host-selectable ways to omit functional records. New writes use canonical rows.
Provider batching, snapshot compression, durability barriers and projections remain
internal implementation choices; they cannot reuse identities across attempts or
suppress terminal outcomes. The legacy embedded transport interface no longer
changes identity allocation in the engine.

Successful history retention is explicit through `Runtime:HistoryRetention` and
`RuntimeHistoryRetentionOptions`. It is disabled by default; the existing policy
selects expired terminal successful graphs after the configured retention period.
It does not suppress initial history writes or remove active/failed graphs.
Choose retention and backup requirements deliberately before enabling cleanup.

## Existing embedded and relational data

Relational rows remain readable unchanged. Point, task-batch and summary readers
also recognize legacy expanded/compressed `Runtime.Transport.Current` projections
without a configuration switch. Existing canonical rows take precedence when a
legacy snapshot has the same identity. Summaries expose dispatch identity while
omitting large request/response payloads. Legacy-only callback updates retain their
established durable journal boundary outside a lease. Canonical point/batch/callback
reads also consult acknowledged hot-state records while SQL projection is pending.
Publication confirmation orders its complete task/attempt/dispatch update with a
fenced graph lease and atomic journal commit outside an existing activation lease.
Publication receipts also apply to legacy tasks cached before confirmation, so
point, attempt, batch and execution reads agree without materializing new transport
rows during a read.

Before enabling the upgraded runtime against an existing store, perform the
bounded transport migration while all writers/recovery/dispatchers are quiesced:

1. Stop the relevant runtime workers deliberately; drain its existing durable
   projection/journal and verify no pending work can write during migration.
2. Retain a consistent database backup and the current source, package, provider,
   configuration and shared-resource inventory. Do not reset shared infrastructure.
3. Resolve `IRuntimeTransportMigrationProcessor` from a normal configured storage
   scope and call `MigrateQuiescedBatchAsync(skip, take)` in stable task-ID order.
   Use at most 1000 tasks per batch, advance by `ScannedTasks`, and finish when
   fewer than `take` tasks were scanned. Do not mutate the task set concurrently.
4. The processor materializes the available legacy attempt/dispatch pair with
   the original identities and payloads, leaves existing canonical rows unchanged,
   and archives the original metadata under `Runtime.Transport.LegacyArchive`.
   The relational batch commits before its hot-state refresh. A failed refresh
   must be retried before reopening traffic; replaying the batch refreshes its
   archived task cache without duplicating rows.
5. Require `UnresolvedProjections == 0`. Damaged/incomplete projections remain
   untouched and are reported for deliberate recovery; do not invent missing
   attempts, dispatches or past transitions. History overwritten by an old
   shared-identity configuration cannot be reconstructed by this migration.
6. Verify canonical point, batch, recovery and diagnostic queries, row counts,
   original IDs, current statuses and representative payloads. Restart the selected
   source candidate only after migration/cache verification. Preserve results and
   backup references with the owning feature. The API is an explicit administrative
   operation; no background migration or distributed migration lock is implied.

No table/column migration, new database, network or container is required by this
change. All feature deployments must include the migration ordering above before
describing legacy operational/recovery queries as qualified.

Rollback uses the retained candidate and consistent backup when required. Keep
canonical rows, archived metadata and new attempts created after upgrade. Do not
restore an older snapshot over live new work. When reverting source without a
database restore, configure the old source to use relational transport and persist
successful outcomes/transitions; do not re-enable its lossy embedding/omission
switches. Reconcile in-flight callbacks and review the exact rollback cohort.

## Measurements and acceptance

The previous numerical throughput/latency targets are unavailable. Mario asked
for new benchmarks and will judge the identified candidate at UAT. Measurements
are not automatic performance or human acceptance.

The source tool in `tools/Krackend.Runtime.PersistenceBenchmarks` measures an
actual one-stage runtime start, recorded messaging dispatch, successful callback
and durable SQLite completion read. It uses one in-process worker, an in-memory
SQLite database and a recorded transport; it is not a network/broker, shared-host
or production benchmark. It reports cold/warm context, provider/runtime/resources,
requested/accepted/completed/failed/pending counts, useful throughput, successful
p50/p95/p99/max latency and raw samples. Run against a clean identified source and
retain the dependency lock. Extend/compare on the QA-approved standalone runtime
host before presenting the UAT benchmark cohort. No threshold is invented here.

```powershell
dotnet run --project tools/Krackend.Runtime.PersistenceBenchmarks -c Release -f net10.0 --no-build -- '<fresh-evidence.json>' 100 '<full-source-sha>'
```

The benchmark pins SQLitePCLRaw bundle 3.0.5 to avoid the older native SQLite
dependency advisory in the existing test graph. Its lock identifies that exact
scope; this does not silently upgrade every library/test dependency in the repo.
