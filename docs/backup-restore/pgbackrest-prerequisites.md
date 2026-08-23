# pgBackRest prerequisites for physical recovery

One stanza/repository binding is required for every mandatory PostgreSQL replication group. Citus Manager owns orchestration and evidence; the agent-local pgBackRest configuration owns repository paths, credentials, retention behavior, and encryption configuration.

## Preflight checklist

- Inventory coordinator and every active-primary/standby with Citus group/node identity, system identifier, timeline, PostgreSQL major, PGDATA hash, WAL location, and every tablespace OID/location hash. Reject duplicate/missing groups and stale topology.
- Install pgBackRest within the immutable repository profile's minimum version. Versions before 2.55 use the fixed text-version fallback; unsupported/malformed output fails closed.
- Configure exact allowlisted stanza and numeric repository key on the agent. Enable `AllowPgBackRestRead`; enable `AllowPgBackRestBackup` only on chosen sources. If encryption is required, fresh selected-repository `info` must report `aes-256-cbc`; stanza-level or another repo's cipher is insufficient.
- Configure continuous archiving and verify `check`. Keep archive checking enabled. Establish capacity, immutability/versioning, alerting, restore access, and separate credential/key recovery.
- Define source policy (`PrimaryOnly`, `PreferStandby`, `StandbyOnly`) and standby replay-lag limit. A standby with identity/timeline drift is ineligible.

The installed agent constructs these fixed operations (shown for verification, not for manual orchestration):

```text
pgbackrest --stanza=<ALLOWLISTED_STANZA> --repo=<LOCAL_REPOSITORY_KEY> --log-level-console=error check
pgbackrest --stanza=<ALLOWLISTED_STANZA> --repo=<LOCAL_REPOSITORY_KEY> --output=json --log-level-console=error info
pgbackrest --stanza=<ALLOWLISTED_STANZA> --repo=<LOCAL_REPOSITORY_KEY> --type=full|diff|incr --log-level-console=info backup
pgbackrest --stanza=<ALLOWLISTED_STANZA> --repo=<LOCAL_REPOSITORY_KEY> --set=<EXACT_SET> --output=none --log-level-console=error verify
```

Do not execute placeholders literally. Never use implicit latest for restore. Manager identifies a set only after before/after `info` proves exactly one new error-free set of the requested type. Verify exit zero must be followed by fresh inventory. Differential/incremental parents remain retention dependencies.

## WAL proof and ownership

The named Citus restore point supplies one coordinator LSN boundary. Each group captures a typed post-point probe and Manager checks exact WAL segments in the selected repository, with system identifier/timeline/archive identity binding. Archive start/stop strings are descriptive; they do not prove object presence. A gap, delayed segment, ambiguous archive, or more than the bounded lookup set blocks commit.

Default retention mode is `ExternalRetention`: Manager observes drift but does not mutate the repository. `ManagerControlled` expiration additionally requires matching profile/policy, global opt-in, agent `AllowPgBackRestExpire`, clean dry-run, two distinct Admin approvals, leases, a short-lived signed authorization, exact `expire --set=<EXACT_SET>`, and post-operation readback. Do not combine external cron expiry with Manager ownership.

Acceptance is a live multi-node backup, WAL delay/gap exercise, exact-set isolated restore, and measured RPO/RTO. See [physical PITR](physical-pitr.md), [retention planner](retention-planner.md), and [restore runbook](restore-runbook.md).
