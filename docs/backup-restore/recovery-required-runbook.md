# `RecoveryRequired` runbook

`RecoveryRequired` means a mutation may have happened and the recorded outcome is not safe to replay or roll back automatically. Keep the target isolated. Do not press retry, delete evidence, regenerate a plan, promote a subset, issue another snapshot/create/attach/expire call, or release traffic.

## Establish the boundary

Record the run ID, immutable plan/manifest/input hashes, phase, node/job IDs, agent/instance binding, lease owner/expiry, idempotency keys/nonces, provider request/resource IDs, exact set/snapshot IDs, recovery point, WAL proof, block status, address/validation hashes, and sanitized audit events. Never collect plaintext secrets, connection strings, raw repository config, private keys, or unrestricted process output.

## Branch by durable evidence

- **Before mutation fence:** `Planned`, `Confirmed`, or a failed preflight with no node/provider mutation may be resolved as failed/cancelled after proving no external mutation. Fix inputs and create a new immutable plan.
- **Physical target mutation:** from `StopInstance`, `PrepareDataDirectory`, `RestoreBackupSet`, `ConfigureRecovery`, `StartIsolated`, `ObserveRecoveryTarget`, barrier, promotion, or address mutation onward, inspect every target. Adopt only exact signed job receipts and observation results. If incomplete, choose operator-owned forward recovery: finish the same exact plan or wipe/recreate only the allowlisted isolated target.
- **Snapshot create/clone/attach uncertainty:** perform lookup/readback using the same durable request token/client token/input hash. Accept only exact ownership tags, account/region, snapshot/volume/instance/device bindings. Preserve foreign/ambiguous resources; do not delete them.
- **Cluster block uncertainty:** query block status through an independent approved connection. If owned and active/overdue, use the bounded emergency prepare/confirm workflow. Pass only when `Inactive` is proven. Escalate unowned blocks.
- **Retention after mutation fence:** acquire the exact repository/stanza lease, collect fresh authoritative `info` and exact WAL objects, then use the reconcile-resume API with the new fingerprint. Never rerun expire blindly.
- **Traffic release uncertainty:** keep isolation where possible and call readback-only verify for the recorded release ID. Do not create a second routing mutation.
- **Restore drill cleanup:** inventory exact owned target resources; stop/reset/delete only when signed cleanup binding and provider readback match. Uncertain resources remain `RecoveryRequired`.

## Resolution

Resolution is an Admin action and must state the evidence and outcome. A legacy logical restore uses `POST /api/restore-runs/{id}/resolve-recovery`; physical/snapshot/retention/drill flows use their specific status/reconcile paths. Never set database status directly. A resolved incident does not prove restorability; run a new complete isolated drill and retain its report before promotion.

Escalate immediately for manifest authentication failure, lost required keys, WAL gap on a previously complete point, unknown provider resources, agent identity/nonce anomaly, block beyond deadline, unexplained promotion, or routing without the recorded release gate. See [troubleshooting](troubleshooting.md) and [security](security.md).
