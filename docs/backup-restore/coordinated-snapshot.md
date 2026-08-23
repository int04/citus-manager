# Coordinated snapshot (Beta, high impact)

Use `CoordinatedSnapshot` only for an explicitly supported provider and tested topology. It creates one immutable provider request per active-primary node while Citus cluster changes are blocked for a bounded window. Independent or partial snapshots are not safe cluster recovery evidence.

## Required gates

- `Backup:SnapshotBlock:Enabled=true` only after exact extension-owned block, unblock, and status functions and privileges are proven.
- Provider profile binds exact cluster/group/node/instance and every required `PGDATA`, WAL, and tablespace volume. Missing roles, attachment drift, foreign ownership, stale topology, or incomplete acknowledgement fails before/after mutation.
- AWS EBS adapter is disabled by default and needs exact region, 12-digit owner account, allowlisted profile/instance/volume IDs, target profiles, private endpoint/IAM design, and a staging rehearsal. It uses the SDK default credential chain; do not configure access keys in application settings.

## Execution and watchdog

The orchestrator prepares all requests, acquires the cluster block, fences each provider create attempt durably, records acknowledgements within the budget, and releases the block through non-cancellable bounded cleanup. It then waits for exact completed snapshots, rechecks topology, and commits manifest v2 only when every mandatory group/volume is covered.

AWS `CreateSnapshots` lacks a client token. After an uncertain call or Manager restart, the same request token is lookup-only; never issue another create. Cancellation still invokes cleanup only for exactly owned snapshots and only after block inactivity is proven. Terminal phases include `SnapshotSetValidated`, `Incomplete`, and `BlockReleaseUncertain`; the latter requires immediate operator action.

Check `GET /api/clusters/{clusterId}/snapshot-block/status` independently. If overdue, use Admin emergency prepare/confirm endpoints only after verifying cluster/run ownership and the returned one-time phrase. Unowned blocks are refused unless the stronger explicit configuration permits them. Pass condition is status `Inactive`; provider cleanup alone is not proof.

Snapshot restore clones exact snapshot IDs into a different isolated target. AWS clone creation uses `CreateVolume` client-token idempotency; attachment is fenced and adopted only from exact readback. The typed agent validates exact PGDATA/WAL/tablespace mappings and starts isolated. Address reconciliation, all-node validation, and explicit traffic release still apply. No automatic traffic release occurs.

No live AWS request exists in deterministic tests. A real staging IAM/limit/latency rehearsal and full restore drill are mandatory; Beta is not graduated automatically.

See [AWS adapter contract](aws-ebs-snapshot-provider.md), [recovery-required runbook](recovery-required-runbook.md), [restore runbook](restore-runbook.md), and [security](security.md).
