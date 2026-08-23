# Logical portable backup

Use `LogicalPortable` for portability, migrations, and small/medium clusters. It runs through the coordinator and supports existing manifest-v1 backups. It is not per-worker physical DR or a globally consistent snapshot across PostgreSQL instances.

## Choose mode and consistency

- `CustomStream` (default): one version-matched `pg_dump --format=custom`; legacy v1 format remains readable. Choose it when encryption is required.
- `ParallelDirectory` (opt-in): fixed `pg_dump --format=directory --jobs=<N> --file=<owned-run-directory>` and `pg_restore --format=directory --jobs=<N> --dbname=... <owned-restore-directory>`. Defaults are dump jobs `1`, restore jobs `4`; configured maxima are `16` and `32`. Directory data is plaintext in this release, so encryption-enabled directory policies fail preflight.
- `OnlineBestEffort` (default): records `BestEffortLogical`; topology fingerprint is compared before/after archive validation, but this is not a cross-node snapshot.
- `QuiescedWrites`: requires the configured fixed HTTPS maintenance webhook. Manager persists enter intent/evidence, always attempts bounded idempotent exit, and reconciles an interrupted lease on startup. A request cannot supply its own URL/header/token/command.

Directory preflight requires free spool space of at least estimated database bytes multiplied by `Backup:Logical:DirectorySpoolSafetyFactor` (`1.25` default), PostgreSQL connection headroom of dump jobs plus one, and artifact count/byte/path checks. Symlinks, reparse points, traversal, case collisions, and cleanup outside the run-owned spool directory fail closed.

## Globals

Globals are opt-in. The agent/controller uses version-matched `pg_dumpall --globals-only --no-password` and adds `--no-role-passwords` by default. `globals.sql` is a distinct AES-256-GCM authenticated artifact even when directory data is plaintext. Restoring globals is also opt-in and runs before database pre-data through version-matched `psql` with `ON_ERROR_STOP=1`. `SkipGlobals` is safe default; `FailOnConflict` stops rather than overwriting roles/tablespaces. Same-target restore leaves globals unchanged.

## Safe operation

1. Confirm server/client major compatibility, coordinator endpoint, available spool and connection headroom, storage profile, required-copy quorum, and maintenance exit ownership if quiescing.
2. Save the policy, then queue `POST /api/clusters/{clusterId}/backup-runs` as Operator. Inspect `GET /api/backup-runs/{id}/progress` and `/manifest`.
3. Pass only when archive/directory/global artifacts validate and at least one required destination manifest commits. `ArtifactValidated` is the strongest logical restorability state; logical backups never become `RecoverySetValidated` merely from export.
4. Restore with `POST /api/backup-runs/{id}/restores`; follow ordered pre-data, Citus topology, data, post-data, and validation phases. Keep the target isolated until checks pass.

Cancellation terminates the process tree and bounded uploads. Resume trusts persisted destination state only after remote length/SHA-256 readback. Cleanup removes only an explicitly owned directory below the configured spool root. If quiesce exit cannot be proven, stop writes through the application-owner runbook and escalate; do not mark the backup consistent manually.

See [artifact-set contract](artifact-set.md), [logical consistency](logical-consistency.md), [directory mode](logical-parallel-directory.md), [globals](globals-artifact.md), and [restore runbook](restore-runbook.md).
