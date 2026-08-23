# Scheduled restore drills

Restore drills are disabled by default (`Backup:RestoreDrills:Enabled=false`). A drill profile is an
immutable binding to a source cluster, a different isolated target cluster, an exact backup run and
recovery point, the signed manifest SHA-256, topology fingerprint, engine-specific typed plan, and a
schedule/time zone. Enabling a profile requires an explicit administrator acknowledgement.

The scheduler creates at most one catch-up run per profile and never selects `latest`. A durable lease
prevents overlapping runs. Physical PITR drills dispatch the immutable physical restore plan, address
reconciliation, and post-restore validation. Coordinated snapshot drills dispatch the snapshot restore
orchestrator, whose post-attach workflow performs the same address and cluster validation. Neither path
invokes production traffic release.

Every possible snapshot clone is journaled as an input-hash intent before provider mutation and is
reconciled to its exact provider ID by readback. Cleanup uses a typed adapter with a durable prepare
receipt and an exact readback result bound to the frozen engine plan, account/region, target instances,
ownership tags, and idempotency tokens. Missing, foreign, or ambiguous evidence leaves the run in
`RecoveryRequired`. The built-in `Disabled` adapter never reports success; a configured cleanup adapter
must prove both `TargetsStopped` and `OwnedResourcesAbsent` before restorability can be promoted.
`AgentProviderV1` is also disabled by default. Enabling it requires an explicitly allowlisted cleanup
configuration profile and every target Agent/instance must advertise `RestoreDrillCleanup`. Its fixed
wrapper action stops the allowlisted service, unmounts snapshot storage when requested, and resets only
the exact allowlisted drill data directory. AWS snapshot cleanup validates immutable ownership tags and
attachment binding, then detach/delete/readback proves each clone absent; mismatches never delete.

Administrators manage versioned profiles through `/api/clusters/{clusterId}/restore-drills`: create or
update while disabled, acknowledge with `ACKNOWLEDGE-ISOLATED-RESTORE-DRILL`, enable/disable, run now,
list runs, and retrieve reports. Mutations require the Admin policy, antiforgery validation, rate limits,
and the expected optimistic-concurrency version. Updating a profile clears its acknowledgement.

A successful report records source size, topology fingerprint, backup type, base-backup age, WAL replay
bytes, restore concurrency, per-node duration, all-node barrier time, validation time, and end-to-end
RTO. Metrics absent from durable provider/node evidence remain `null` with a machine-readable evidence
code; the scheduler never fabricates zero or duplicates total duration across nodes. Only a successful restore and validation followed by confirmed cleanup promotes the exact backup
and recovery point to `RestoreDrillPassed`. Evidence older than the profile maximum age deterministically
downgrades to `RecoverySetValidated` while retaining the historic timestamp/report.

Operator recovery for `RecoveryRequired`:

1. Keep the target network isolated.
2. Inspect the durable drill resource inventory and provider readback.
3. Delete only resources whose ownership and idempotency bindings match the drill.
4. Preserve uncertain resources and escalate; never delete production or user-owned resources.
5. Do not manually promote restorability without a new complete drill.
