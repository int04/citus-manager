# Backup and restore threat model

- Status: Accepted security baseline for staged implementation
- Date: 2026-08-22
- Issue: BR-0002
- Related decision: [ADR-0001: Cluster backup and restore architecture](../adr/ADR-0001-cluster-backup-restore.md)

## Purpose and scope

This document defines the security boundary for the planned cluster backup and restore
subsystem. It covers the existing coordinator-driven logical workflow and the planned
`LogicalPortable`, `PhysicalPitr`, and `CoordinatedSnapshot` engines described by
ADR-0001. It is a design and review baseline; it does not imply that the physical,
agent, recovery-point, or snapshot capabilities are currently implemented or enabled.

The primary security objective is to prevent an attacker, compromised component, or
ambiguous failure from turning backup authority into unnoticed data destruction, false
recovery confidence, credential disclosure, or an unbounded availability incident.
Availability is important, but integrity and explicit recovery state take precedence
over reporting success.

## Security objectives

Logical globals contain privileged role/tablespace DDL and may contain password hashes.
They are always encrypted/authenticated as a separate required artifact, never logged or
materialized as a plaintext restore file, and replayed only through typed fail-fast `psql`.
Storage plus key access remains high impact because it enables offline hash attacks.

- Accept a recovery set only when every mandatory replication group, exact backup set,
  WAL requirement, required artifact, signature, and commit marker has been verified.
- Keep physical backup data out of the ASP.NET control plane and keep repository secrets
  local to the approved data-plane boundary.
- Authorize and bind every destructive operation to an immutable plan, exact target,
  actor, expiry, and one-time execution context.
- Prevent untrusted names, paths, manifests, provider data, and diagnostics from becoming
  filesystem, command, query, or log instructions.
- Preserve a recoverable, externally verifiable catalog if the Control DB is unavailable.
- Bound fan-out, polling, artifact counts, manifest sizes, snapshot-block duration, log
  volume, and retry behavior.
- Make partial, ambiguous, interrupted, or post-mutation outcomes visible and fail closed.

## Assets

| Asset | Security property |
|---|---|
| Citus application data and coordinator metadata | Confidentiality, integrity, availability, and one consistent cluster recovery boundary |
| PostgreSQL instances, `PGDATA`, WAL, tablespaces, and service controls | Integrity; access only by an allowlisted local agent operation |
| Backup artifacts, physical backup sets, snapshots, and provider metadata | Confidentiality, authenticity, completeness, immutability, and retention availability |
| Manifest v1/v2, commit marker, recovery catalog, topology snapshot, and restore-drill evidence | Authenticity, deterministic interpretation, bounded parsing, and durable external recovery |
| Restore plan, plan hash, confirmation token, node mapping, and target isolation state | Immutability, freshness, actor/target binding, and auditability |
| Manager signing/HMAC keys, artifact encryption keys, Data Protection keyring, agent CA, enrollment material, and repository credentials | Confidentiality, integrity, rotation, revocation, and recoverability |
| Agent identity, local allowlists, durable nonce/idempotency state, leases, and job outcomes | Authenticity, anti-replay, least privilege, and crash-safe execution |
| Control DB state, policy snapshots, leases, audit events, progress, and terminal states | Integrity, availability, concurrency safety, and recoverability |
| Snapshot cluster-change block and its ownership evidence | Strictly bounded availability impact and guaranteed release |
| Logs, metrics, alerts, notifications, and diagnostic artifacts | Useful evidence without secrets, unsafe paths, or unbounded attacker-controlled data |

## Actors and attacker assumptions

Trusted actors are authenticated operators and administrators acting through authorized
API/UI workflows, Manager services running the reviewed release, enrolled agents bound
to an approved host and PostgreSQL instance, approved storage/provider APIs, and the
PostgreSQL/Citus roles scoped to each operation.

The model assumes an attacker may obtain one application account, compromise one agent
host, steal one class of repository credential, control or tamper with a storage/provider
response, replay observed traffic, or cause component crashes and network partitions.
Compromise of several independent roots of trust at once (for example Manager, signing
keys, repository, and all out-of-band audit storage) can defeat the controls. That case
is addressed through separation of duties, offline recovery material, external audit,
key rotation, and incident response rather than an absolute prevention claim.

TLS protects a channel but does not make either endpoint honest. A provider exit code,
agent success response, artifact checksum, `pg_verifybackup`, or database process start
is evidence for only one gate and is never sufficient proof of cluster restorability.

## Trust boundaries and data flows

```text
Browser/operator
    | authenticated, authorized, antiforgery-protected request
    v
Manager/API ---------------------------> Control DB
    | signed, typed, leased job              | policy/run/audit/recovery metadata
    | over outbound agent mTLS               |
    v                                        v
Node agent ---> local PostgreSQL       external recovery catalog/manifest copies
    |
    +----> pgBackRest repository
    |
    +----> approved snapshot provider
```

1. **Operator to Manager.** Authentication, RBAC, anti-forgery, high-impact warnings,
   immutable-plan review, and audit are required. A browser-supplied boolean alone is
   not destructive authorization.
2. **Manager to Control DB.** The database is the durable orchestration source of truth,
   but not the only recovery catalog. Policy snapshots and plans become immutable when
   a run starts. State transitions require concurrency guards.
3. **Manager to agent.** The agent opens the connection. Mutual TLS authenticates both
   sides. Jobs are versioned typed payloads with target binding, lease, nonce, expiry,
   idempotency key, and channel/signature binding. No command string or secret is sent.
4. **Agent to local host/PostgreSQL.** Local configuration maps an instance/profile ID
   to allowlisted executable, stanza, service, data directory, tablespaces, and secret.
   The agent does not infer a path or command from Manager-supplied free text.
5. **Agent to physical repository.** Backup bytes move directly between the node and
   repository. Credential scope is stanza/repository and operation specific. Manager
   receives only bounded, redacted inventory and evidence.
6. **Manager/agent to snapshot provider.** Provider identifiers and responses are
   untrusted input until correlated with the immutable request, mandatory volume set,
   run tags, and a subsequent lookup. Partial success never forms a recovery set.
7. **Artifact storage to restore spool.** Manifests, object keys, logical-directory
   entries, filenames, sizes, and counts are hostile input. Authentication precedes
   reconstruction, and containment is rechecked at filesystem use time.
8. **Control plane to external recovery material.** Signed manifests, commit markers,
   catalog exports, key identifiers, and key-recovery procedures live outside the
   Control DB failure domain. No plaintext secret is embedded in the catalog.

## Required security controls

### Authorization, separation, and audit

- Separate read-only discovery, logical dump, restore-point/snapshot-block,
  agent identity, repository write, repository read, and restore credentials.
- Require a dedicated high-impact authorization policy for recovery-point creation,
  cluster-change block, destructive restore confirmation, promotion, emergency unblock,
  retention deletion, and traffic release.
- Bind destructive confirmation to the canonical restore-plan hash, recovery-point ID,
  target agent and instance IDs, normalized target-directory hashes, authenticated user,
  nonce, and short expiry. Any plan change invalidates confirmation.
- Audit request, preflight override, agent enrollment/revocation, job issue/result,
  snapshot block acquire/release/watchdog action, target mutation, promotion, manifest
  validation failure, key rotation, recovery-catalog import, and traffic release.
- Send critical audit/security events to an append-only or independently administered
  destination so a Manager compromise cannot silently rewrite all evidence.

### Agent and execution boundary

- The application container receives no Docker socket, host root, `PGDATA`, or database
  host SSH key. Physical execution remains disabled until the separate agent controls
  are implemented and reviewed.
- The agent accepts a closed, versioned discriminated union. Unknown operation or schema
  versions fail closed. There is no `CommandText`, shell fragment, `eval`, or generic SQL
  execution field.
- Local wrappers construct argument arrays from enums and validated identifiers. Stanza,
  executable, service, instance, repository profile, data directory, WAL path, and
  tablespaces must match local allowlists.
- Run as a dedicated OS identity with minimal filesystem and `sudo` permissions. Bound
  execution time, process trees, output, concurrency, CPU/I/O, and disk consumption.
- Keep a durable local record of destructive job ID, nonce, idempotency key, payload
  digest, phase, and outcome. A reconnect or lease reassignment must return the prior
  outcome or require reconciliation, not repeat mutation.
- Enrollment tokens are single-use and short-lived. Certificates bind agent and stable
  host identity, rotate before expiry, and are revocable. A revoked agent cannot lease a
  new job.

### Manifest, provider, and repository integrity

- Authenticate canonical manifest bytes before trusting paths or recovery semantics.
  Reject duplicate JSON properties, unsupported required fields, invalid signatures,
  mismatched commit markers, oversized manifests, excessive nesting, node/artifact count
  limits, duplicate mandatory groups, and integer/length overflow.
- Verify each required artifact's declared length and cryptographic checksum before use.
  Decrypt authenticated frames before release to restore tooling. Never treat encryption
  without authenticity as integrity.
- Record and select exact repository, stanza, backup-set ID, system identifier, timeline,
  PostgreSQL major, backup chain, tablespaces, and WAL evidence. Implicit `latest` is
  forbidden.
- Treat provider JSON as hostile, schema-limited data. Cap response/log size and parse
  with versioned fixtures. Correlate before/after inventory and fail on ambiguous set
  selection. Human-readable progress cannot establish the selected set.
- Use repository immutability/object lock and versioning where available. Separate backup
  write, restore read, retention delete, and inventory permissions. Prefer a second copy
  or failure domain for manifests/catalog and tested recovery material.
- Reconcile repository state independently. A missing set, WAL gap, changed identity,
  or unexpected retention mutation invalidates or expires the affected recovery point
  and raises an alert; it is not repaired by relabeling metadata.

### Filesystem and logical-directory reconstruction

- Interpret manifest paths as portable relative names, never native absolute paths.
  Reject empty names, rooted or drive-qualified paths, UNC/device paths, `.`/`..`
  segments, alternate separators, NUL/control characters, invalid Unicode normalization,
  duplicate/case-colliding destinations, reserved device names, and paths above length
  or depth limits.
- Resolve each candidate beneath a newly created, run-specific spool root and verify that
  the normalized full path remains below that root using platform-appropriate comparison.
  Perform the containment check again immediately before create/open/move.
- Create spool directories with restrictive permissions and unpredictable names. Refuse
  symlinks, junctions, reparse points, hard-link substitution, and any existing output
  entry. Open new files without following links where the platform supports it.
- Enumerate deterministic manifest entries, not filesystem-discovered names. Enforce
  declared and actual per-file, aggregate byte, file-count, compression-ratio, and free-
  space limits. Clean only the verified run-specific root.
- Restore tools receive an argument array and the verified spool root. No manifest path
  is interpolated into a shell command. Failure before mutation removes staged plaintext;
  failure after mutation preserves `RecoveryRequired` state and forensic evidence.

### Secrets and diagnostics

- Never log or return connection strings, passwords, repository keys, enrollment tokens,
  certificate private keys, Data Protection material, protected data keys, raw
  `archive_command`, `pg_dist_authinfo.authinfo`, or provider configuration contents.
- Redact at collection time and again at the Manager ingestion boundary. Use structured
  allowlisted diagnostic fields rather than blacklist-only regular expressions.
- Cap line length, total bytes, retained tail, cardinality, and retention. Escape control
  characters and neutralize multiline/log-forging content before normal logs or UI.
- Store any necessary raw diagnostic artifact encrypted, separately authorized, audited,
  short-lived, and excluded from notifications. Notifications contain stable safe error
  codes and opaque run IDs, not stderr or host paths.
- Use key identifiers/versions in manifests. Back up signing, encryption-key recovery,
  Data Protection keyring, and agent CA recovery material outside the data cluster. Test
  rotation without making retained manifests unverifiable.

### Availability and snapshot block safety

- Prepare and validate every snapshot request and mandatory volume before acquiring the
  cluster-change block. The block surrounds only bounded provider acknowledgement, not
  upload, readiness polling, or cleanup.
- Set an operation timeout shorter than the Citus block timeout by a measured safety
  margin. Use bounded provider fan-out and a non-cancellable, separately timed unblock
  path in `finally`.
- Verify status after acquire and after release. Startup reconciliation checks interrupted
  runs and their ownership evidence. It may release only a block attributable to Manager;
  an unknown external block raises a critical alert rather than being claimed silently.
- Partial or ambiguous snapshot acknowledgement is invalid, followed by recorded orphan
  cleanup outside the block. Unblock has priority over provider cleanup and cancellation.
- Rate-limit recovery-point probes, agent work, provider calls, progress writes, manifest
  parsing, artifact downloads, and UI aggregation. Default checks are targeted O(N), not
  pairwise O(N²).

## Threat analysis

### T1: Manager compromise

**Attack paths.** An attacker with Manager process, admin session, or Control DB write
access can attempt to issue restore/wipe/promote jobs, enroll a rogue agent, lower a
policy gate, forge progress, disclose protected configuration, commit a false manifest,
release traffic early, or erase audit records.

**Mitigations.** Minimize Manager host privileges; do not mount host control surfaces;
keep repository credentials agent-local; require typed target-bound jobs; separate
high-impact credentials and authorization; use immutable policy/restore plans and
short-lived hash-bound confirmation; require all-node and explicit traffic-release
gates; protect keys outside the database; forward audit externally; permit agent-local
policy to reject even a validly authenticated but unsafe Manager request.

**Residual risk.** A Manager compromise combined with signing keys and a sufficiently
privileged operator identity can create plausible malicious work. The local agent
allowlist limits scope but cannot distinguish malicious intent within an approved target.
Two-person approval and hardware-backed signing are recommended before high-value
production graduation, but are not claimed by the first implementation.

### T2: Agent compromise

**Attack paths.** A compromised agent or host can read local repository credentials,
tamper with backup bytes or identity evidence, falsely report WAL coverage, invoke local
service controls, exfiltrate accessible database files, or impersonate a healthy source.

**Mitigations.** Use one dedicated least-privilege OS identity, narrow stanza/instance
and wrapper allowlists, outbound mTLS identity bound to the host, short certificate
lifetime and revocation, repository credentials limited by group and operation, output
caps/redaction, independent provider inventory reconciliation, system-identifier and
timeline correlation, and cross-group completeness checks. Quarantine a compromised
agent without automatically trusting replacement identity.

**Residual risk.** An agent authorized to read `PGDATA` can disclose that instance's
data, and an agent authorized to restore can destroy its allowlisted target. Encryption
at the repository does not protect plaintext available on that host. Host hardening,
EDR, isolated backup identities, and independent restore drills remain necessary.

### T3: Repository credential theft

**Attack paths.** Stolen write/delete credentials can alter or remove backup sets and WAL;
stolen read credentials can exfiltrate data; one broad credential can cross all stanzas;
an attacker can exploit external retention to create a false catalog/repository view.

**Mitigations.** Separate scoped read, append/write, inventory, and delete identities;
keep them out of Manager jobs and logs; use repository encryption, immutable retention or
object lock, versioning, independent manifest/catalog copies, short-lived credentials
where supported, access alerts, periodic reconciliation, and restore drills. Manager-
controlled expiration remains disabled until dependency planning and confirmation exist.

**Residual risk.** Credential rotation cannot restore deleted WAL, and immutable storage
cannot prevent confidentiality loss from stolen read access. Recovery objectives must
include offline/independent copies and measured detection time.

### T4: Replayed or destructive restore job

**Attack paths.** Capture and replay of a valid job, stale lease delivery, Manager/agent
restart, duplicate completion, changed mapping after confirmation, or ambiguous provider
timeout could wipe a target twice, restore the wrong set, promote only some nodes, or
connect an isolated target to production.

**Mitigations.** Bind job ID, idempotency key, nonce, issue/expiry, agent, instance,
payload schema and digest, plan hash, exact set, normalized target path hash, recovery
point, actor, and confirmation. Persist outcome locally and centrally. Reconcile unknown
results before new work. Stop all targets before destructive phases; never use `latest`;
never blindly retry after mutation; require the all-node target barrier and separate
authorized traffic release. Post-mutation cancel/failure is `RecoveryRequired`.

**Residual risk.** A correctly bound destructive job still destroys the intended target.
Target isolation, independent review, recent target inventory, and an operator-owned
forward-recovery runbook are required safeguards, not optional UX polish.

### T5: Malicious manifest or provider response

**Attack paths.** Tampered or oversized JSON, duplicate properties, count/length bombs,
unknown enum coercion, forged backup-set IDs, missing groups, inconsistent topology,
malicious object keys, provider response ambiguity, log injection, or validly signed but
stale metadata can select the wrong data or exhaust Manager/agent resources.

**Mitigations.** Authenticate canonical manifest bytes and commit marker before semantic
use; use strict versioned schemas and limits; reject duplicates and inconsistent group
coverage; verify artifact hashes and exact provider identity; correlate provider inventory
before/after; re-query repository availability; require system identifier, timeline,
major, chain, WAL, and tablespace consistency; use stable error codes and bounded raw
diagnostics. A provider response never overrides the immutable recovery contract.

**Residual risk.** HMAC authenticity is only as strong as key custody and does not prove
that the original producer was uncompromised. A restore drill provides stronger evidence
than parsing and checksums but still samples a point in time.

### T6: Path traversal during logical-directory reconstruction

**Attack paths.** `../`, rooted paths, Windows drive/UNC/device names, separator tricks,
Unicode/case collisions, symlinks/junctions, hard links, time-of-check/time-of-use swaps,
oversized sparse/compressed content, or cleanup of a substituted path could overwrite
host files, leak plaintext, or exhaust disk.

**Mitigations.** Apply all controls in **Filesystem and logical-directory reconstruction**:
portable relative path grammar, canonical containment, link/reparse rejection, exclusive
creation, deterministic manifest enumeration, restrictive run root, limits and reserve,
argument-array process execution, containment recheck at use, and cleanup restricted to
the verified run root. Add unit and integration tests for every supported OS behavior
before `ParallelDirectory` is enabled.

**Residual risk.** Filesystem semantics and race-resistant APIs differ by platform.
Unsupported filesystems or platforms must fail preflight rather than silently weakening
containment. A privileged local attacker can still race a less-privileged process if the
spool parent is not protected.

### T7: Snapshot-block denial of service

**Attack paths.** Manager crash, cancellation, provider latency, network partition,
worker failure, stolen superuser capability, repeated block requests, or ownership
confusion can leave distributed commits/schema/topology queued or cause repeated
availability disruption.

**Mitigations.** Capability and privilege gate; cluster-exclusive lease; prepare before
block; short server timeout and shorter provider acknowledgement budget; verify active
state; unblock in a non-cancellable bounded `finally`; verify inactive state; startup
watchdog using matching run/lease evidence; critical realtime alert and audited emergency
action; rate limits and no automatic blind retry. Never hold the block while snapshots
become ready or upload.

**Residual risk.** A database/network failure can prevent immediate unblock, and the
function intentionally affects workload availability. Operators need direct database
access, an emergency procedure, and alerts independent of Manager.

### T8: Secret leakage through logs and diagnostics

**Attack paths.** Tool stderr, provider JSON, exception messages, `archive_command`,
connection strings, manifest fields, support bundles, notifications, structured log
properties, and newline/control characters can expose credentials or forge audit context.

**Mitigations.** Allowlist diagnostic fields, redact at source and ingestion, never log
known secret-bearing fields, cap/tail output, escape control characters, avoid command-
line passwords, use secret-profile IDs, encrypt and role-gate raw diagnostics, set short
retention, scan source/test artifacts, and keep notifications limited to safe codes and
opaque IDs. Review exception-to-`SafeError` paths because truncation alone is not redaction.

**Residual risk.** Unknown provider formats and database/tool errors may embed unexpected
secrets. Logs are treated as sensitive operational data even after redaction, and access
must be monitored.

### T9: Control DB loss or corruption

**Attack paths.** Volume deletion, failed migration, ransomware, operator error, or loss
of the Data Protection keyring can erase policies, agent trust, run state, audit evidence,
and the ability to decrypt stored profiles even while physical backups remain intact.

**Mitigations.** Back up and restore the Control DB and Data Protection keyring together;
export signed recovery catalogs and committed manifests outside the Control DB; keep key
IDs and documented recovery procedures without plaintext secrets; protect agent CA and
enrollment recovery separately; test offline manifest verification and catalog import;
reconcile exact provider sets and WAL before claiming restorability; rebuild leases/jobs
as new control-plane state rather than replaying stale destructive work.

**Residual risk.** Backup sets without their encryption/signing/key-recovery material may
be permanently unusable. A catalog can locate data but cannot recreate lost secrets,
operator intent, or all audit history. Control-plane DR requires recurring drills.

## Safety invariant binding

| Invariant | Threat-model requirement |
|---|---|
| `INV-01` | Manifest and plan name one authenticated Citus restore point; no independent per-node time is promoted as the cluster boundary. |
| `INV-02` | Mandatory-group coverage and all-node restore barrier fail closed; partial promotion and traffic release are forbidden. |
| `INV-03` | Selected exact base-backup completion time is verified before the recovery point. |
| `INV-04` | Per-group post-point WAL probe evidence is validated against provider inventory; missing/gapped/ambiguous coverage prevents commit. |
| `INV-05` | Independent snapshots without the verified Citus block are invalid for 2PC-safe recovery. |
| `INV-06` | Provider request/mandatory-volume coverage is prepared and verified separately; the block is not described as freezing every write. |
| `INV-07` | Non-cancellable bounded unblock, inactive-state verification, startup reconciliation, and external alerting are mandatory. |
| `INV-08` | Plan/preflight binds PostgreSQL major and compatible Citus binaries/catalogs; physical restore cannot be an upgrade path. |
| `INV-09` | Checksums, provider verification, and manifest authentication cannot set `RestoreDrillPassed`; a full isolated drill is required. |
| `INV-10` | Security and health fan-out is bounded O(N) by default; O(N²) diagnostics require explicit warned opt-in. |

The hard acceptance gates also apply: no missing worker may be called restorable; no
manifest may claim complete without WAL coverage; no terminal snapshot run may silently
leave a block active; agents accept no arbitrary command; physical restore selects no
implicit latest set; no partial promotion occurs; no cross-major physical restore occurs;
manifest v1 remains readable; post-mutation cancellation is `RecoveryRequired`; and
production traffic is never automatically released before full validation and explicit
authorization.

## Incident response

The first responder must preserve evidence and stop expansion before attempting normal
cleanup. Do not retry a destructive operation merely to make state look terminal.

1. **Contain.** Disable new backup/restore scheduling for the affected cluster; revoke
   suspected user, agent certificate, and scoped repository credentials; isolate restore
   targets; retain repository versions and diagnostic artifacts. If a snapshot block may
   be active, check it through an independent approved database session and prioritize a
   bounded unblock according to the runbook.
2. **Establish facts.** Record run/plan/manifest hashes, recovery-point name, exact set
   IDs, job IDs/nonces, agent and instance binding, leases, phase, mutation boundary,
   provider request IDs, WAL evidence, audit export, and current block/target state. Do
   not include plaintext secrets in the incident record.
3. **Classify recovery state.** Before target mutation, fail/cancel safely. At or after
   target preparation, wipe, restore, recovery, or partial promotion, mark
   `RecoveryRequired`, keep traffic isolated, and require an operator-owned forward-
   recovery decision. Ambiguous snapshot/provider responses remain invalid until lookup
   reconciles them.
4. **Rotate and invalidate.** Rotate affected repository credentials, signing/encryption
   keys according to retained-manifest compatibility, enrollment tokens, certificates,
   database roles, and Data Protection material as applicable. Preserve old verification
   capability securely when retained backups require it.
5. **Reconcile independently.** Verify manifests and commit markers from a trusted tool,
   inventory exact provider sets, confirm system identifiers/timelines and WAL, account
   for every mandatory group and volume, and compare external audit records. Never trust
   the compromised Manager/agent's status alone.
6. **Recover.** Restore the Control DB and matching keyring together when needed, import
   a verified recovery catalog, enroll replacement agents through a new trust path, and
   perform an isolated restore drill before changing restorability or releasing traffic.
7. **Learn.** Preserve a redacted timeline, root cause, affected recovery points, data
   exposure/deletion assessment, detection gap, credential scope, and corrective tests.
   Add regression/chaos coverage before re-enabling the affected engine.

Specific triggers require immediate critical handling: manifest authentication failure,
unexpected repository deletion, WAL gap in a previously valid point, agent identity or
nonce replay, snapshot block beyond its safety threshold, post-mutation Manager loss,
unexplained promotion, traffic release without the recorded gate, or loss of a key needed
for retained recovery material.

## Explicit non-goals

- This threat model is not a claim that planned physical, agent, or snapshot features are
  implemented, production-ready, or enabled.
- It does not make an independently timed `pg_dump` per worker a cluster-consistent
  backup, and it does not treat drain/rebalance as backup.
- It does not provide zero RPO when WAL archiving is asynchronous or unverified.
- It does not make Citus Manager an HA/failover manager, infrastructure provisioner,
  general remote shell, arbitrary SQL executor for agents, or physical data proxy.
- It does not permit mounting Docker socket, host root, `PGDATA`, or broad SSH keys into
  the web application.
- It does not support cross-major physical restore, single-shard physical recovery,
  in-place tenant restore, or automatic restoration into a live production network.
- It does not guarantee every snapshot provider, filesystem, operating system, or Citus
  version is safe. Support requires exact capability detection and tested adapters.
- It does not replace database/network/host hardening, repository immutability, external
  audit, organizational separation of duties, restore drills, or operator incident and
  disaster-recovery runbooks.
- It does not claim checksums, HMAC, encryption, provider success, WAL presence, or
  `pg_verifybackup` alone prove application recovery correctness.

## Review and validation gates

Every implementation issue touching this boundary must identify the threats and safety
invariants it covers, add success/failure/cancellation/restart/security tests appropriate
to its phase, and keep physical/snapshot features disabled until their release gates pass.
Security review must reject changes that add arbitrary execution, implicit backup-set
selection, unchecked paths, secret-bearing logs, unbounded work, unaudited high-impact
actions, or a false-positive restorability path.

This model must be revisited when the agent protocol, manifest v2, a physical provider,
a snapshot adapter, destructive restore handlers, retention deletion, asymmetric signing,
or production traffic integration is introduced or materially changed.
