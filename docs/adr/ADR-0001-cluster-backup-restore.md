# ADR-0001: Cluster backup and restore architecture

- Status: Accepted for staged implementation
- Date: 2026-08-22
- Issue: BR-0001

## Context

Citus Manager currently creates a portable logical backup through the coordinator with
`pg_dump --format=custom`, stores an authenticated v1 artifact manifest, and restores
the archive in ordered schema, topology, data, and validation phases. This remains a
supported compatibility path. It is not physical disaster recovery or cluster-wide
point-in-time recovery.

A Citus cluster contains coordinator data and metadata plus shard data on multiple
PostgreSQL replication groups. Recovery must preserve the relationship between that
metadata, every mandatory worker group, distributed transactions, and the WAL history
used to reach a common recovery boundary. The design must work for large clusters
without making the ASP.NET control plane a physical-data bottleneck or granting it
broad host access.

This ADR records the target architecture. It does not enable or implement physical or
snapshot execution. Those capabilities remain disabled until their later implementation
issues and release gates are complete.

## Decision

### Backup engines and use cases

The backup and restore subsystem will expose three distinct engines. Their names and
consistency claims must remain distinct in APIs, manifests, UI, and operator guidance.

| Engine | Primary use case | Recovery contract |
|---|---|---|
| `LogicalPortable` | Portability, selective migration, and small or medium clusters | Coordinator-driven logical export. Online mode is best effort; strict consistency requires a separate write-quiesce or maintenance gate. |
| `PhysicalPitr` | Disaster recovery for large clusters, low RPO, and faster restore | A base backup for every mandatory PostgreSQL replication group, continuous WAL through one named Citus restore point, and one committed cluster manifest. |
| `CoordinatedSnapshot` | Fast recovery on infrastructure that can atomically snapshot every required volume | Provider-orchestrated snapshots created inside a bounded Citus cluster-change block, with guaranteed unblock cleanup. |

The engine is an explicit policy and manifest field. A logical backup must not be
presented as physical DR, cluster PITR, or application-consistent unless the matching
consistency gate has been satisfied.

### Per-worker logical dumps are not cluster DR

Independent `pg_dump` runs on the coordinator and each worker are rejected as the
primary cluster backup strategy because:

- exported PostgreSQL snapshots coordinate sessions within one PostgreSQL instance,
  not across independent instances;
- worker shard relations are coupled to coordinator placement metadata;
- independent dump windows can split multi-shard transactions or topology changes;
- replaying physical shard relations separately can produce metadata/placement drift;
- the approach does not establish a safe boundary for Citus two-phase commit.

A future worker-level logical export may serve a narrowly defined forensic or tenant
export workflow, but it must not be advertised as a restorable cluster recovery set.

### Control-plane and data-plane boundary

Citus Manager is the control plane. It owns policy snapshots, immutable plans,
capability discovery, leases, bounded scheduling, typed job delivery, progress,
recovery-point creation, coverage validation, manifest signing/commit, restore barriers,
and audit records.

The data plane runs next to PostgreSQL or in an approved provider. It reads `PGDATA`,
runs physical backup and restore tools, moves backup bytes directly to or from the
physical repository, and invokes storage snapshot APIs. Multi-terabyte physical data
must not stream through the ASP.NET process.

The application container must not gain `PGDATA`, host-root, database-host SSH keys,
or Docker-socket access to implement this feature. The separately scoped updater
sidecar does not change this boundary.

### Pull-based, mutually authenticated agent

Host operations will use a minimal agent that opens an outbound HTTP/2 connection to
Manager using mutual TLS. The versioned protocol uses typed jobs with leases,
heartbeats, expiry, nonce, agent/instance binding, and idempotency keys. Database hosts
do not require an inbound agent port.

The agent accepts only a versioned discriminated union of allowlisted operations. It
must not accept a shell command string. Repository credentials remain in an agent-local
secret profile and are not included in job payloads or logs. Certificate enrollment,
rotation, revocation, output limits, redaction, and durable anti-replay state are part
of the agent security boundary.

### First physical provider: pgBackRest

The first `PhysicalPitr` provider is pgBackRest. It operates per PostgreSQL replication
group and transfers data directly between the node and repository. The provider uses
exit status plus bounded diagnostics for command execution and
`pgbackrest info --output=json` before and after an operation as the source of truth for
the exact backup set and repository/WAL inventory. Human-readable progress is
observability only.

Restore must name the backup set recorded in the manifest; implicit `latest` selection
is forbidden. Ambiguous inventory reconciliation fails closed. Archive checking remains
enabled unless a future provider supplies and proves an equivalent safety contract.

### Baselines and capability gates

The initial strict `PhysicalPitr` support baseline is the project's validated
PostgreSQL 18 and Citus 14 lane. Logical compatibility remains tied to the tested
PostgreSQL client/server matrix and does not inherit physical restore guarantees.
Physical restore is same-PostgreSQL-major only and also requires compatible Citus
binaries and catalogs.

No high-impact feature is enabled from a version string alone. Preflight must inspect
installed function signatures and provider/agent capabilities. In particular:

- strict PITR requires the verified `citus_create_restore_point(text)` capability;
- snapshots are considered only in tested Citus 13.3+ and 14.1+ lanes and require the
  exact block, unblock, and status functions used by the adapter;
- the snapshot provider must prove atomic coverage of `PGDATA`, WAL volumes or
  symlinks, and every tablespace for each mandatory instance;
- missing capabilities disable the engine; scanning never calls a high-impact
  function.

The snapshot version lanes describe candidates for testing, not unconditional support.
The published compatibility matrix will list exact tested PostgreSQL, Citus, agent, and
provider versions.

### Recovery-set completeness and manifest compatibility

Manifest v2 is the immutable, machine-readable recovery contract. It records the
engine and consistency class, topology snapshot and fingerprint, all mandatory groups,
the exact per-group backup set or snapshot, PostgreSQL system identifiers and timelines,
the common recovery point, per-group WAL coverage evidence, artifact checksums,
compatibility requirements, key identifiers, validation state, and signature.

A physical recovery point becomes restorable only after every mandatory group is
covered, WAL reaches the common point, required artifacts are verified, and at least
one required destination contains the signed manifest and commit marker. Process exit
code, a partial node set, or a secondary-copy failure cannot independently establish
restorability.

Existing v1 manifests remain readable by a dedicated v1 reader and continue to dispatch
to the legacy logical restore path. They are not rewritten in place or promoted to a
stronger consistency class. Existing manifest JSON, Citus metadata, and archive checksum
fields remain available through additive migrations.

### Restore isolation, all-node barrier, and traffic release

Physical and snapshot restore use an immutable, hash-bound plan mapping every source
group and exact backup set to an allowlisted target instance. Before mutation, targets
must be isolated from production traffic and from the source cluster. Target paths,
mounts, tablespaces, versions, identities, and repository access are validated before
an explicit destructive confirmation bound to that plan.

Every mandatory group restores and replays to the same named recovery point in the
isolated environment. Nodes pause at the target; no node is promoted or opened as soon
as it arrives. Promotion or recovery completion is allowed only after the all-node
barrier proves that every mandatory group reached the target. Any failure after target
mutation becomes `RecoveryRequired` and is not blindly retried.

After address reconciliation and PostgreSQL, Citus, topology, and data validation, the
run waits in `AwaitTrafficRelease`. Production traffic release is a separate authorized
and audited action. Automatic release defaults to disabled.

## Safety invariants

Implementation issues following this ADR must preserve these invariants:

1. `INV-01`: one Citus recovery point defines the physical recovery boundary.
2. `INV-02`: all mandatory groups restore to that same point.
3. `INV-03`: every selected base backup completed before the recovery point.
4. `INV-04`: archived WAL coverage is proved on every group after the point.
5. `INV-05`: independent snapshots without the Citus block are not accepted for 2PC safety.
6. `INV-06`: the block complements provider snapshot orchestration; it does not replace volume coverage or freeze every single-shard write.
7. `INV-07`: unblock runs through non-cancellable failure cleanup and startup reconciliation.
8. `INV-08`: physical restore is never a PostgreSQL major-upgrade workflow.
9. `INV-09`: artifact verification does not replace a full restore drill.
10. `INV-10`: default health and coverage checks are targeted O(N); pairwise O(N²) diagnostics are explicit and warned.

## Consequences

- Logical backup remains available without changing current public behavior while
  physical and snapshot work proceeds in reviewable phases.
- Physical recovery requires an agent deployment, repository preparation, WAL
  archiving, and per-group inventory. This is more operational work than coordinator
  logical dump, but it supplies an auditable cluster recovery contract.
- Backup execution status, recovery-set completeness, destination-copy health, and
  restore-drill evidence must be modeled separately.
- Snapshot support remains provider- and capability-specific; partial snapshot sets are
  invalid even when some provider calls succeed.
- Control-plane loss recovery requires signed manifests, a recovery catalog, and key
  recovery material outside the control database.
- Production readiness depends on restore drills and measured RPO/RTO, not successful
  backup commands alone.

## Rejected alternatives

- **Independent logical dumps of every worker:** no cross-instance snapshot or safe
  coordinator-placement contract.
- **Physical streaming through Citus Manager:** creates a throughput bottleneck and
  expands application-host privileges.
- **SSH or Docker socket from the web application:** grants an unnecessarily broad host
  control surface.
- **Push agent with inbound database-host port:** complicates network exposure without
  improving job correctness.
- **Version-only feature enablement:** cannot prove that required signatures, privileges,
  provider behavior, or volume coverage exist.
- **Automatic traffic release after restore:** risks exposing an incompletely mapped or
  insufficiently validated cluster.

## Follow-up boundaries

Threat modeling, invariant test skeletons, domain/schema changes, engine dispatch,
agent protocol, pgBackRest execution, recovery points, restore orchestration, snapshot
providers, restore drills, and operator runbooks are separate issues. No physical or
snapshot execution code is introduced by BR-0001.
