# Physical node base-backup scheduler

BR-0403 enables `PhysicalPitr` runs for **base-backup refresh only**. The manager freezes the
repository profile/version, physical topology fingerprint, source selection, agent/instance bindings,
stanzas, backup type, and concurrency limits before it dispatches any agent job. Backup bytes travel
from PostgreSQL/pgBackRest on the agent host directly to the configured repository; they never pass
through the ASP.NET process.

The scheduler maps every mandatory Citus replication group to exactly one active, non-revoked agent
instance whose system identifier, timeline, PostgreSQL major, host, port, and instance ID match the
discovered topology. `PrimaryOnly` always selects the primary. `PreferStandby` selects the freshest
eligible standby within both the frozen lag and identity-age limits, otherwise it falls back to the
primary. `StandbyOnly` fails closed when no standby meets both limits.

Concurrency is bounded globally and per host. PostgreSQL-backed renewable leases additionally exclude
overlapping cluster and repository/stanza work across manager replicas. Lease loss cancels the affected
operation. Agent completion uses in-process notification plus durable initial/final reads, so it does
not hot-poll the control database. Per-node job keys are stable within a run attempt; after manager
restart, successful bound nodes are preserved. Before issuing a new run-attempt key, the manager adopts
an exact-bound durable job from the prior attempt: it waits for a live job or persists its already
validated result. Failed, expired, or incompatible terminal jobs may advance to a new bounded attempt.
This closes the crash window between agent completion and `NodeBackupSet` persistence without creating
a second physical backup.

Each successful group persists `BackupRunNode` evidence and a `NodeBackupSet`. One failed mandatory
group fails the overall refresh without deleting successful sets. A successful refresh still remains
`Restorability=Incomplete` and `RecoverySetComplete=false`: BR-0403 does not create a Citus restore
point, prove WAL coverage, commit a cluster manifest, reconcile retention, or claim cluster PITR.

pgBackRest archive start/stop values are WAL segment names, not PostgreSQL LSNs. The typed result keeps
both fields distinct and only fills `BackupStartLsn`/`BackupStopLsn` from validated `lsn.start/stop`
evidence. Missing evidence stays empty rather than being invented.
