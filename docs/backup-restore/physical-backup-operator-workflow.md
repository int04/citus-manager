# Physical base-backup operator workflow

BR-0405 exposes the Phase 4 pgBackRest orchestration evidence without claiming cluster recovery readiness.

## Operator workflow

1. Configure an enabled `PgBackRest` repository profile. Credentials and repository configuration remain on the agent.
2. Select the `PhysicalPitr` engine, repository, scheduled full/differential/incremental type, source preference, and bounded concurrency.
3. Save with the displayed policy version. A stale version is rejected; reload before retrying.
4. For a manual refresh, select full, differential, or incremental and queue the dedicated physical base-backup endpoint. The request is Operator-authorized, antiforgery-validated, and rate-limited.
5. Inspect per-Citus-group source role, attempt, phase, safe error, and provider set label. One node failure makes the run incomplete while successful node-set evidence remains in inventory.
6. Inspect the latest reconciliation status. Missing, drifted, WAL-gap, or externally deleted sets remain visible as unavailable with a safe reason. Unknown provider sets are explicitly external, unmanaged, and inventory-only.

API and UI lists are paginated or capped at 50 items. Responses omit host paths, connection strings, credentials, raw provider metadata/logs, agent host identity, and diagnostic JSON.

## Safety boundary

A physical base-backup set is node-level inventory, not a cluster recovery point. Phase 4 always reports physical runs as incomplete for cluster restorability. It never emits `RecoverySetValidated` and never enables restore from this inventory.

Phase 5 must create a coordinated Citus recovery point and prove WAL coverage for every mandatory replication group before cluster recovery can be considered.

## Phase 4 completion evidence

- Scheduler freezes topology and orchestrates all mandatory Citus groups with durable global, host, and stanza leases.
- pgBackRest runs only on enrolled agents; physical data does not traverse or spool through ASP.NET.
- Reconciliation records append-only observations and detects provider loss, identity/timeline/PostgreSQL-major drift, archive-range regression, and WAL gaps.
- UI/API render manager-created and external inventory separately and preserve partial per-node evidence.

A live multi-node pgBackRest drill is still environment-dependent and must be performed against an enrolled staging cluster and real repository before production acceptance.
