# Backup and restore troubleshooting

Start with durable facts: cluster/run/plan IDs, engine, status, exact phase, safe machine code, topology/plan/manifest hashes, lease/heartbeat timestamps, group/node/job IDs, provider request/resource IDs, and sanitized audit records. Do not collect secrets, raw connection strings, private keys, repository config, unrestricted logs, or data rows.

## Machine-code guide

| Evidence | Meaning | Safe action |
| --- | --- | --- |
| `SNAPSHOT_ACK_DEADLINE_MISSED`, `SNAPSHOT_ACK_NOT_DURABLE_IN_WINDOW` | Provider acknowledgement missed the bounded block window | Prove block inactive; reconcile same fenced token by lookup only. |
| `SNAPSHOT_CREATE_FAILED`, `SNAPSHOT_CREATE_UNCERTAIN`, `SNAPSHOT_LOOKUP_EMPTY`, `SNAPSHOT_LOOKUP_PARTIAL` | Create outcome is failed/unknown/incomplete | Do not create again; inspect exact owned tags/request/input hash. |
| `SNAPSHOT_BLOCK_OWNERSHIP_MISMATCH`, `BlockReleaseUncertain` | Manager cannot prove it owns/released the block | Independent status check; bounded emergency workflow; escalate unowned state. |
| `SNAPSHOT_INCOMPLETE_CLEANUP`, `SNAPSHOT_CLEANUP_ORPHAN_UNCERTAIN`, `SNAPSHOT_CLEANUP_FAILED` | Owned-resource cleanup not proven | Preserve ambiguous resources; delete only exact owned IDs after readback. |
| `SNAPSHOT_MANIFEST_INTEGRITY_FAILED`, `ManifestIntegrity` | Signed recovery contract failed authentication | Quarantine point/artifacts; verify key ID/version offline; security escalation. |
| `RecoveryRequired`, `AddressReconciliationRecoveryRequired`, `TrafficReleaseRecoveryRequired` | Mutation happened or outcome is ambiguous | Keep isolated; follow [RecoveryRequired](recovery-required-runbook.md); no blind retry. |
| `RpoExceeded`, `WalArchiveGap`, `RecoveryEvidenceLost` | No timely complete point or prior evidence degraded | Inspect recovery point, exact set ancestry/WAL objects, provider reconciliation; create new validated point after repair. |
| `MandatoryAgentOffline` | Required exact agent/instance is revoked, stale, or absent | Check service, mTLS validity, heartbeat, binding, lease; do not fall back to another host/direct SQL. |
| `RestoreTargetFailed` | A restore node failed or entered recovery-required state | Keep all nodes isolated; preserve per-node phase/receipt; never promote subset. |
| `RestoreDrillOverdue`, `BaseBackupStale` | Policy evidence age exceeds configured limit | Schedule fresh base backup/drill; investigate scheduler lease/profile acknowledgement. |
| `SecondaryCopyFailed`, `ExternalRetentionDrift` | Optional copy failed or external repository changed | Restore quorum may remain, but reconcile exact retained dependencies and repair the copy/process. |

## Common investigations

**Agent does not enroll/poll:** verify Manager hostname/CA chain, client clock, one-time token validity, owner-only files, absolute config/state/PFX paths, exact HostId/identity, and no TLS terminator stripping the client certificate. Revoked/expired/wrong binding intentionally stops the agent. Do not delete state/receipt files to “reset” it.

**pgBackRest command succeeds but no set appears:** process exit/progress is insufficient. Compare fresh bounded `info` before/after for the exact stanza/repo/type, version/cipher/status, identity/timeline/major, and ambiguity. Keep raw repository diagnostics local.

**Recovery point will not commit:** verify all mandatory groups, selected base completion before point, post-point typed probes, exact WAL objects, topology fingerprint, manifest key, and required destination commit. Never downgrade the required group count.

**Restore appears stuck:** check run/node heartbeat and leases, then exact phase. Waiting at `ObserveRecoveryTarget` or the all-node barrier can be correct. A lost lease is adopted only by immutable job/idempotency evidence. After mutation, manual cancellation may deliberately yield `RecoveryRequired`.

**Metrics/alerts:** `/metrics` requires Operator authentication and reads Control DB evidence only. Unknown measurements are omitted, not zero. Alert resolution is evidence-driven; acknowledgement only records operator handling. Defaults include 60-minute RPO, 5-minute agent offline, 60-second snapshot block, 24-hour base age, 30-day drill age, and two observations for fire/resolve unless configured/policy-overridden.

Use default targeted O(N) checks. Pairwise node health can be O(N²) and is an explicit warned deep diagnostic. The deterministic scale/chaos suite does not validate live provider throughput, storage, Citus distributed 2PC, or production RPO/RTO; escalate to a staging drill when infrastructure evidence is needed.

Related: [observability](observability.md), [restore runbook](restore-runbook.md), [snapshot runbook](coordinated-snapshot.md), and [control-plane DR](control-plane-disaster-recovery.md).
