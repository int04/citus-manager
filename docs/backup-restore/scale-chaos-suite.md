# Scale and chaos acceptance suite

Run the normal test command. `RecoveryScaleChaosTests` includes a coordinator plus 10, 20, and 50 seeded workers. Assertions use deterministic gates and counters rather than wall-clock timings.

`RecoveryProtocolScaleTests` runs the real `BackupAgentProtocolService` on relational SQLite with `DbCommandInterceptor` and `SaveChangesInterceptor`. It queues, acquires, expires leases, reconstructs the service, reacquires, and heartbeats every persisted job. Its result contains actual SELECT/mutation commands, saved rows, jobs, attempts, nonces, heartbeat rows, and typed response bytes. The 10/20/50 slopes fail if query or write growth resembles N².

The control-plane result contains calls observed at the real physical-backup bounded dispatcher, snapshot-provider dispatcher, WAL validator, extracted production restore phase-runner, completed all-node barriers, manifest bytes, and serialized `PhysicalRestoreProgressV1` bytes. Global and per-host concurrency are saturated with deterministic gates. Normal topology inspection never calls the pairwise delegate. Only the explicit production deep-check seam performs and reports pairwise calls.

`RecoveryChaosAcceptanceTests` injects distinct faults through production boundaries: disconnect/reconnect and lease adoption, coordinator reset, worker unreachable, ambiguous provider process outcome, repository timeout/500, WAL delay/gap, disk-full-style post-mutation failure, Manager restart, transient Control DB failure, partial snapshot, block timeout/cancel, topology drift, timeline drift, corrupt manifest/artifact/provider metadata, and lost keys. It verifies durable fail-closed state after a fresh context/service where applicable.

`RecoveryTransactionConsistencyValidatorTests` compare two independent streams: immutable source transaction history and restored effects. Only transactions committed by the recovery boundary are replayed. Exact effect identity detects torn, duplicated, changed, unknown, uncommitted, prepared, rolled-back, and post-boundary effects even when aggregate debit and credit happen to match.

This is a deterministic control-plane suite, not an infrastructure benchmark. Provider throughput, storage latency, PostgreSQL/Citus version behavior, real distributed 2PC, and measured RPO/RTO still require the staging restore drill.
