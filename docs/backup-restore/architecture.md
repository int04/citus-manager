# Backup and restore architecture

Release maturity and evidence gates: [graduation criteria](graduation-criteria.md). Feature activation is an
operational switch and cannot change maturity; PhysicalPitr and CoordinatedSnapshot remain Beta.

This subsystem has three deliberately different engines. `LogicalPortable` is a portable coordinator export; `PhysicalPitr` is a per-replication-group pgBackRest recovery set; `CoordinatedSnapshot` is a provider snapshot set taken inside a bounded Citus cluster-change block. A successful logical dump is not physical DR, and a collection of node backups is not a cluster recovery point.

```mermaid
flowchart LR
  O[Operator / API] --> M[Citus Manager control plane]
  M --> A[Outbound HTTPS/mTLS host agents]
  A --> P[(pgBackRest repository)]
  M --> S[Allowlisted snapshot provider]
  M --> C[(Control DB: plans, leases, evidence, audit)]
  P --> R[Isolated restore target]
  S --> R
  R --> V[All-node barrier and validation]
  V --> T[Explicit traffic release]
```

## Responsibility boundary

Citus Manager freezes policy/topology, creates immutable hash-bound plans, grants leases, queues typed jobs, validates evidence, commits signed manifests, evaluates retention/drills, and exposes alerts/metrics. It never streams physical data, mounts `PGDATA`, uses host SSH/Docker sockets, or sends arbitrary shell commands. Agents run beside PostgreSQL, pull jobs over HTTPS with mTLS, and bind each operation to an allowlisted local instance, stanza, repository, path, service, and idempotency receipt. Repository/provider credentials remain local or in the provider credential chain.

Manifest v1 remains the compatibility contract for legacy logical custom-stream restores. Manifest v2 is the immutable physical/snapshot contract: exact topology fingerprint, mandatory groups, PostgreSQL system identifiers/timelines/major, exact backup-set or snapshot IDs, common recovery point, WAL evidence, compatibility requirements, artifacts, and signature.

## Recovery invariants

- One named Citus restore point is the physical boundary; selected base sets must complete before it and every mandatory group must prove archived WAL through it.
- Snapshot safety additionally requires exact mandatory-volume coverage plus a verified cluster-change block. The block does not freeze all single-shard writes.
- Missing groups, ambiguous provider results, topology/timeline drift, invalid manifests, or WAL gaps fail closed.
- Restore uses exact immutable mappings; never implicit `latest`, cross-major physical restore, partial promotion, or automatic production traffic release.
- Before target mutation, cancellation may become `Cancelled`/`Failed`. At or after mutation, cancellation, uncertainty, or failure becomes `RecoveryRequired`; the isolated target is preserved for forward recovery.
- Leases, mutation fences, nonces, immutable input hashes, and durable agent receipts make restart/retry adopt prior work instead of duplicating it.

Retention depends on the recovery-point graph, backup ancestry, exact WAL objects, active restores/drills, pins, and legal holds. Restore drills are the final restorability evidence; checksums/provider success alone do not produce `RestoreDrillPassed`. Observability is derived from durable evidence and does not probe data-plane systems during `/metrics` scrapes.

## Production boundary

Physical PITR and coordinated snapshots are Beta/environment-dependent capabilities. Deterministic tests cover 10/20/50-worker control-plane scale and injected faults, not live multi-node PostgreSQL/Citus behavior, provider throughput, storage latency, or real distributed 2PC. A production-like isolated restore drill is required before enablement. Passing tests or one drill does not automatically graduate a feature.

Before enablement, match the exact deployment against the [compatibility matrix](compatibility-matrix.md); missing or near-match evidence is `Not validated`.

Next: [logical backup](logical-backup.md), [physical PITR](physical-pitr.md), [coordinated snapshots](coordinated-snapshot.md), [restore runbook](restore-runbook.md), and [security](security.md).
