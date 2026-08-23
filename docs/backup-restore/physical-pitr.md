# Physical PITR (Beta)

`PhysicalPitr` is cluster DR built from exact pgBackRest sets for every mandatory replication group plus continuous WAL through one named Citus restore point. It is disabled until repository, agent, capability, and restore-drill gates are explicitly satisfied.

## Preconditions

- Capability scan proves the exact extension-owned `citus_create_restore_point(text)` signature and a fresh, stable physical topology.
- Each mandatory group maps to exactly one eligible enrolled agent instance and an enabled `PgBackRest` repository profile/stanza. Identity evidence includes group/node, system identifier, timeline, PostgreSQL major, PGDATA hash, and tablespace hashes.
- pgBackRest read capability is enabled locally; backup capability is separately enabled. Repository credentials and paths never enter Manager jobs.
- Physical restore is same PostgreSQL major only and requires compatible Citus binaries/catalogs. Never use it as an upgrade path.

## Backup and commit

Queue a manual base backup with `POST /api/clusters/{clusterId}/physical-base-backup-runs`, selecting `Full`, `Differential`, or `Incremental`. Scheduler freezes topology and uses bounded global/host/stanza leases. Source choice is explicit: `PrimaryOnly`, `PreferStandby`, or `StandbyOnly`; standby identity and lag must pass policy.

Success requires fresh `pgbackrest info --output=json` to identify exactly one new error-free set of the requested type. Console progress and process exit are not completion proof. The node inventory remains non-restorable until `POST /api/clusters/{clusterId}/cluster-restore-points` creates a common boundary, WAL probes and repository lookup prove uninterrupted coverage on every group, and `POST /api/backup-runs/{id}/commit-recovery-point` commits a valid signed manifest v2. `GET /api/clusters/{clusterId}/physical-backup-inventory` and `/recovery-points` expose bounded sanitized evidence.

Exact-set rules: restore the manifest's set label, repository, stanza, ancestry, system identifier, timeline, and major. Never request `latest`, substitute another set, infer coverage from archive-range strings alone, or mix timelines. Required WAL objects are checked directly.

## Failure and verification

One failed mandatory node leaves the cluster run incomplete while retaining successful node evidence. Reconciliation can mark externally removed/drifted sets unavailable and downgrade recovery points. Do not “repair” this by editing the manifest. Re-run a fresh base/recovery-point workflow or reconcile provider evidence.

Before production use, perform a live multi-node staging backup and full isolated restore, measure WAL archival delay/RPO and end-to-end RTO, validate representative distributed transactions, and retain the drill report. The deterministic suite is not a live repository/provider benchmark.

See [pgBackRest prerequisites](pgbackrest-prerequisites.md), [agent installation](agent-installation.md), [restore runbook](restore-runbook.md), [operator workflow](physical-backup-operator-workflow.md), and [manifest v2](../manifest-v2.md).
