# Physical provider reconciliation

The manager periodically reconciles persisted pgBackRest backup-set inventory through a typed
`PgBackRestInfo` agent job. The agent reads provider metadata locally; backup data and repository
credentials never pass through the ASP.NET process.

Reconciliation is deliberately bounded: the default interval is 30 minutes, at most 50 stanzas are
considered in a sweep, at most two run concurrently, and a stanza inventory is capped at 10,000 items
by default. Each target first acquires the durable cluster, host-slot, and repository/stanza leases
used by physical backup orchestration. A busy target is skipped safely;
the worker does not poll a busy operation. Job completion uses the durable event-driven agent queue.
Each scope has durable `NextAttemptAt`/attempt state. Due scopes are ordered by oldest provider-set
reconciliation plus stable identity tie-breakers, so successive bounded sweeps cover clusters larger
than 50 scopes and retain fairness after manager restart. Busy scopes wait at least five minutes;
failures use bounded exponential backoff.

For every persisted set, the manager records an append-only reconciliation observation containing
the observed archive/WAL range and the currently registered PostgreSQL system identifier, timeline,
and major version. Original provider metadata is never overwritten. A missing set, an identity drift,
or a regressed archive range immediately clears `IsCurrentlyAvailable` and raises one deduplicated
critical alert. A later healthy observation resolves that alert. In `ExternalRetention` mode, a
missing set is treated as an external deletion and audited; the manager never deletes provider data.
`ManagerControlled` mode also performs no expiration or deletion in this phase.

Discovery is fail-closed too. A missing/disabled repository profile, missing binding, revoked agent,
or agent without the typed pgBackRest read capability produces an unavailable state plus deduplicated
alert/audit; the scope is never silently omitted while retaining stale availability.

Provider sets unknown to the manager are ingested with origin `ExternalInventory`. They are inventory
only and unmanaged: reconciliation never creates a `BackupRunNode` link and they are not recovery-set
evidence. Later recovery-point selection must require manager-created, currently available sets plus
the Phase 5 WAL-coverage proof.

Operators can disable the worker or tune its bounded cadence under `Backup:PhysicalReconciliation`.
The scoped reconciliation service also exposes cluster-specific reconciliation for a future
read-on-demand API without adding a hot polling endpoint.
