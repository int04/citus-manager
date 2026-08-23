# Physical recovery-point manifest v2

BR-0504 turns already-captured evidence into an advertised cluster recovery point. It does not create a
restore point, probe WAL, expire recovery points, or restore PostgreSQL.

## Commit gate

A commit is accepted only when all of these durable facts still bind exactly:

- the backup run is `PhysicalPitr` and has a PASSED `RecoveryCoverageValidationReportV1` from BR-0503;
- the report binds the same cluster, run, restore-point operation, frozen/capture topology fingerprints,
  mandatory groups, manager-created pgBackRest backup sets, and successful per-node WAL probe jobs;
- every backup set still has the exact repository, stanza, set label, PostgreSQL system identifier,
  timeline, major, stop LSN, and completion time recorded in the report;
- coordinator restore-point LSN and each per-node probe LSN remain distinct fields;
- the configured manifest HMAC key is available.

`Backup__Manifest__KeyBase64` must come from an environment/secret provider. It must decode to at least
32 bytes. The key is never serialized, logged, or persisted in a manifest.

The manifest ID and storage path are derived from the immutable validation input plus caller idempotency
key. A retry after manager failure therefore produces the same signed bytes and the same path. Existing
bytes at that path are reused only after an exact SHA-256 match; different bytes fail closed.

The signed `manifest.v2.json` is the complete marker and is committed last by `ArtifactCommitter`. The
required destination is read back, parsed by `ManifestV2Reader`, HMAC-verified, and checksum-verified.
Only then are `ClusterRecoveryPoint`, its exact group-to-backup-set rows, and these run fields persisted in
one transaction:

- `OperationKind=ClusterRecoveryPoint`
- `ConsistencyClass=ClusterRestorePoint`
- `Restorability=RecoverySetValidated`
- `RecoverySetComplete=true`

The BR-0501 operation remains capture-only evidence and is never rewritten as validated.

## Secondary copies and list API

The first stable storage-profile ID is the required manifest destination. Other configured destinations
are secondary copies. Secondary failure does not delay or invalidate a verified required commit. Later
idempotent calls retry only missing secondary copies and never downgrade or rewrite the required copy.

`GET /api/clusters/{clusterId}/recovery-points` is cluster-scoped and bounded. It lists committed recovery
points, exact per-group backup/WAL coverage, base-backup age at the captured point, current recovery-point
age/RPO, and sanitized copy health. Node-level physical backup inventory remains a separate endpoint and
is never presented as a cluster-restorable recovery point.

BR-0505 owns periodic dependency reconciliation and `Invalid`/`Expired` transitions.
