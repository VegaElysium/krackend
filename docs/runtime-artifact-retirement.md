# Runtime artifact retirement

Runtime **Artifacts → installed version → Manage version** applies an approved
Control Plane lifecycle release to that exact definition and semantic version.
The flow uses the existing package checksum validation, lifecycle fencing,
active-instance checks, transaction, projection and delivery acknowledgement.
It does not delete orchestration history or fabricate an unreviewed package.

1. Request the version's deprecation review in Control Plane. Approve it through
   the configured independent lifecycle review and create a Direct release for
   the intended Runtime node.
2. In Runtime, select the enabled Control Plane connection, load approved changes,
   review the version and confirm **Stop new instances**. Deprecation stops trigger
   ingress and preserves response ingress while existing sagas finish.
3. Once those sagas finish, request/approve the archive change in Control Plane
   and create its Direct release. In Runtime, confirm **Retire version**.
   The installer rejects retirement while active/recoverable sagas remain.
   Successful retirement marks the artifact Archived/Retired, releases its
   trigger claims and deactivates both trigger and response ingress.
4. Verify Runtime Artifacts/Health and Control Plane Artifacts/Releases for the
   identified version and node. A successful release target means delivery of
   the lifecycle change completed; it does not mean the version is active.

The host owns authentication and authorization. The lifecycle page and both POST
handlers require an authenticated user satisfying the host's configured
`OrchestratorRuntimeWebUIOptions.ManagePolicy`. An empty policy denies lifecycle
management; it never falls back to authenticated-only access. The same check
applies to friendly and area routes. Hydra's local Runtime source already selects
its `HydraOperator` policy, which requires the Operator role; the deployed matched
candidate must still demonstrate operator access and non-operator denial during QA.
Razor forms use antiforgery protection. Runtime records
the authenticated identifier (`NameIdentifier`, then `sub`, then identity name)
as `AppliedBy`, never an actor supplied by the form. Lifecycle release creation
also derives its requester from the authenticated Control Plane user. Existing
automated delivery can have no interactive operator; that audit field remains
null instead of inventing one. `PromotedBy` and the promotion timestamp come from
the original release record. Historical requester values remain historical data.
Preexisting history rows have no actor and display **Not recorded**.

The scoped application context also carries the reviewed artifact ID and ingress
generation through package retrieval into the transaction. Both interactive
lifecycle phases fence that exact generation before changing lifecycle/history
or ingress. A stale generation or storage provider without transactional lifecycle
fencing rejects interactive application; refreshing a pending list is not a
substitute for the transactional check. Acknowledgement-only recovery does not
perform another mutation or require a new lifecycle fence.

## Confirmation recovery

If local application succeeds but the remote acknowledgement fails, the page
offers **Retry Control Plane confirmation**. This verifies the installed
definition, version, release and artifact references and sends only the
acknowledgement. It never re-applies the package. Recovery is also available in
the existing connection release view if the temporary page state expires.
For an uncertain transport failure, inspect version history before retrying an
application; do not interpret a failed HTTP response as proof of rollback.

## Schema, rollout and rollback

The shared Runtime database's `RuntimeArtifactDeploymentHistory` gains nullable
`AppliedBy` and `PromotedBy`, each at most 256 characters. Existing rows and indexes
remain unchanged. No Control Plane schema or delivery protocol field is added.

Before each dev, QA or UAT deployment, identify the actual Runtime database,
provider, schema and host migration owner. Back it up and record its candidate,
dependency set, image, current schema and rollback image in the feature manifest.
For the default SQL Server `dbo` mapping, apply
[`runtime-lifecycle-audit-20261222-up.sql`](sql/runtime-lifecycle-audit-20261222-up.sql)
before starting the new runtime. It is additive and can be rerun; it fails when
the prerequisite history table is absent. Hosts with a different mapping must
adapt it through their own migration process. An EF-managed host should generate
and review its own migration containing the two nullable string columns.
`EnsureCreated` does not upgrade an existing database.

For an existing SQLite host, use its migration owner to add nullable TEXT columns
with these names after inspecting `PRAGMA table_info('RuntimeArtifactDeploymentHistory')`.
Do not execute duplicate SQLite ADD COLUMN statements. Other providers require
their normal equivalent reviewed migration. New databases use the updated EF
model. The relational storage test verifies both actor fields round trip.

Roll out schema first, then the matched Runtime/WebUI and Control Plane/WebUI
candidate. Validate both lifecycle phases, an active-saga rejection, operator
history, new-trigger rejection, final inactive ingress and acknowledgement retry
before handing the candidate to QA. No environment is upgraded merely by adding
these source files.

Rollback the application to its recorded prior image while **retaining the
nullable columns and audit data**; older code ignores these extra columns.
Do not drop populated audit columns as routine rollback. A schema restore needs
an explicit data-preservation plan and the recorded backup. Retirement itself is
not reversed by rolling back an application image: use the separately governed
supported release/redeployment process for a new active candidate and verify
trigger ownership. Never re-enable retired ingress with manual database edits.
