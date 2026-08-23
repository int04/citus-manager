# Cluster restore runbook

Physical and snapshot restore are `DESTRUCTIVE` operations. Name an execution owner, validation owner, routing owner, and forward-recovery owner. Restore into a different network-isolated target by default. Never test against the production source.

## 1. Read-only preflight

1. Select an exact signed recovery point; verify manifest/key version, topology fingerprint, every mandatory group, exact set/snapshot ID, ancestry, WAL evidence, system identifier, timeline, PostgreSQL major, and latest provider reconciliation. Do not select `latest`.
2. Confirm target cluster differs from source unless the explicit same-cluster overwrite gate is approved. Prove target endpoints do not alias production, network isolation is active, target agents/instances are exact and healthy, data/tablespace hashes and service IDs are allowlisted, repository/provider access works, and compatible PostgreSQL/Citus binaries exist.
3. Estimate restore bytes/time/capacity. Preserve source and repository immutability. Stop if evidence is stale, missing, ambiguous, cross-major, or topology has drifted.

## 2. Freeze and confirm the plan

Admin submits `POST /api/clusters/{clusterId}/physical-restore-plans` with schema version 1, one request ID, exact recovery point, target cluster, and one mapping per mandatory group. Store the returned plan hash and inspect every node. The response returns a one-time `RESTORE-...` phrase; it is actor-, plan-, point-, target-, and expiry-bound.

Only after independent review, submit that exact phrase to `POST /api/clusters/{clusterId}/physical-restore-runs/{runId}/confirm`. A changed mapping requires a new plan; never edit persisted JSON or reuse a phrase.

## 3. Execute under isolation

For physical PITR, phases are `StopInstance`, `PrepareDataDirectory`, `RestoreBackupSet`, `ConfigureRecovery`, `StartIsolated`, and `ObserveRecoveryTarget`. Every node must reach the exact target before `TargetBarrierCommitted`; workers promote first and coordinator last, all still isolated. Snapshot restore similarly clones/attaches exact volumes, performs typed storage validation/start, and reaches its all-node barrier.

Poll `GET /api/clusters/{clusterId}/physical-restore-runs/{runId}`. Do not cancel merely because progress is slow; first inspect heartbeat/lease and provider/agent state. Cancellation before mutation may be safe. After `StopInstance` or any provider/storage mutation, cancellation/failure/uncertainty is `RecoveryRequired`.

## 4. Validate

Run address reconciliation from the frozen plan, then bounded post-restore checks: PostgreSQL reachability/identity/timeline/major, Citus version and coordinator/worker metadata, exact node/topology mapping, no missing mandatory groups, representative table/shard counts, named application checks, and transaction-consistency evidence. Keep raw data and credentials out of reports. Pass only with immutable successful address and validation hashes.

## 5. Explicit traffic release

Success leaves the run at isolated validated state; it never changes routing automatically. Follow [traffic release](traffic-release-runbook.md): Admin prepares a short-lived challenge, verifies endpoint/hash scope, then confirms it. Adapter apply and readback must bind the same release ID. On ambiguity, use readback-only verify; do not reapply or improvise rollback. Manual evidence is a separate stronger opt-in.

After release, monitor application errors/latency, Citus nodes/shards, WAL, locks, prepared transactions, and audit events. Keep the old environment isolated and recoverable until the rollback window closes. Rollback means a separately reviewed routing action to a known-good environment; never rewind a mutated target blindly.

If any post-mutation step fails, stop here and follow [RecoveryRequired](recovery-required-runbook.md).
