# Backup and restore compatibility matrix

Compatibility evidence is not graduation evidence by itself. See the fail-closed
[graduation criteria](graduation-criteria.md); simulated scale and owner-reported core-cluster validation do not
satisfy live recovery gates.

Published: 2026-08-23. Machine-readable source: [`compatibility-matrix.json`](compatibility-matrix.json).

This matrix records repository evidence, not vendor support. A compiler target, installed client binary, fake provider, parser fixture, or deterministic scale test is never promoted into a live-tested claim. `Not validated` means exactly that; runtime capability discovery remains mandatory because installed Citus signatures and provider exposure can differ.

## Evidence levels

| Level | Meaning |
|---|---|
| Live end-to-end tested | An exact external combination was exercised. The row states whether a reproducible artifact is committed. |
| Integration/relational tested | Production service boundaries ran against a relational test store; external databases/providers may still be fake. |
| Deterministic simulated/control-plane tested | Orchestration, persistence, barriers, bounds, or chaos behavior ran with deterministic substitutes. |
| Parser/contract/unit tested | Formats, invariants, adapters, or command construction are tested without a live environment. |
| Implemented, not environment-validated | Code/configuration exists, but this repository contains no adequate execution proof. |
| Unsupported/rejected | The combination is absent or deliberately fails closed. |

## Exact matrix

| ID | Exact combination | Evidence | Status and boundary |
|---|---|---|---|
| `runtime-manager-net10` | Manager: net10.0; ASP.NET Core/EF Core 10.0.10; Npgsql EF 10.0.3 | Parser/contract/unit | Build/test graph only; OS runtime certification not committed. |
| `runtime-agent-net10` | Agent: net10.0; Npgsql 10.0.3 | Parser/contract/unit | Build/test graph only; packaged host matrix not committed. |
| `container-linux-amd64-arm64` | Ubuntu Noble .NET 10 image; linux/amd64 + linux/arm64 publish targets | Implemented, not environment-validated | CI configuration exists; it is not retained runtime proof. |
| `control-db-pg18-4` | PostgreSQL 18.4 / Alpine 3.23 control DB | Implemented, not environment-validated | Compose and migrations exist; automated relational suite uses SQLite/InMemory. |
| `owner-live-pg18-citus14` | PostgreSQL 18 + Citus 14 | Live end-to-end tested | Owner-reported core cluster validation; no committed transcript and no physical/snapshot recovery claim. |
| `citus-server-image` | No Citus server image/package is declared in this repository | Implemented, not environment-validated | External cluster exact image/package/architecture/signatures must be captured by the operator. |
| `logical-tools-pg14-18` | PostgreSQL client majors 14, 15, 16, 17, 18 | Parser/contract/unit | Exact selection/argv tested; server combinations are not certified by client presence. |
| `logical-custom-format` | Logical CustomStream; single-job restore | Parser/contract/unit | Implemented and archive behavior tested; no production RPO/RTO. |
| `logical-directory-format` | ParallelDirectory; dump jobs 1-16; restore jobs 1-32 | Parser/contract/unit | Opt-in; encryption combination rejected; no live throughput result. |
| `logical-cross-major-portability` | Logical source/target transition using client majors 14-18 | Implemented, not environment-validated | Not a server-version matrix; validate exact source/client/target SQL, Citus/extensions, collation, roles, and dump compatibility. |
| `physical-pg16-citus14-2` | Source PG16/Citus14.2 -> target PG16.x/Citus14.x | Parser/contract/unit | Compatibility and identity checks only; no live restore. |
| `physical-cross-pg-major` | Physical source/target PostgreSQL major mismatch | Unsupported/rejected | Rejected before restore; use a separately validated logical migration. |
| `physical-citus-major-drift` | Physical target Citus major differs from manifest | Unsupported/rejected | Rejected; patch/minor still needs runtime scan and isolated drill. |
| `topology-1-plus-3` | 1 coordinator + 3 workers | Deterministic simulated/control-plane | Four-group drill/barrier behavior; no live Citus restore. |
| `topology-1-plus-6` | 1 coordinator + 6 workers | Deterministic simulated/control-plane | Seven-group drill/barrier behavior; no live Citus restore. |
| `topology-1-plus-10-20-50` | 1 coordinator + 10, 20, or 50 workers | Deterministic simulated/control-plane | Linear seams/protocol/barriers; no live DB/storage/provider/RPO/RTO proof. |
| `topology-over-1000-groups` | More than 1000 mandatory groups | Unsupported/rejected | Hard fail-closed safety bound, not a capacity result. |
| `citus-utility-signatures` | `citus_create_restore_point(text)`, `citus_cluster_changes_block(integer)`, status/unblock no-argument signatures | Parser/contract/unit | Discovery/gating tested; live execution not committed. |
| `pgbackrest-2-40` | pgBackRest 2.40 info/progress fixtures and version fallback | Parser/contract/unit | No live 2.40 repository execution. |
| `pgbackrest-2-56` | pgBackRest 2.56 info/progress fixtures | Parser/contract/unit | No live 2.56 repository execution. |
| `pgbackrest-repository-policy` | Registered repository/stanza, archive, encryption proof, exact readback | Parser/contract/unit | Operator-owned configuration and live restore still required. |
| `manifest-v1` | Authenticated logical manifest v1 | Parser/contract/unit | Read-only compatibility adapter; not physical recovery evidence. |
| `manifest-v2` | v2 canonical/HMAC manifest; 8 MiB, 1000 nodes, 10000 artifacts | Parser/contract/unit | Hostile input and 50-node round trip tested; key recovery is operator-owned. |
| `agent-protocol-v1` | Manager/Agent schema 1, typed payload schema 1, certificate binding | Integration/relational | SQLite relational semantics; direct HTTP, no reverse-proxy/mTLS deployment certification or release-version matrix. |
| `restore-engines` | LogicalPortable, PhysicalPitr, CoordinatedSnapshot | Deterministic simulated/control-plane | Dispatch/barriers/traffic release tested; physical and snapshot remain Beta. |
| `aws-ebs-sdk-contract` | AWSSDK.EC2 4.0.90; fake-client region us-east-1 | Parser/contract/unit | AWS lifecycle contracts tested; no live account/region/IAM/KMS/quota validation. |
| `snapshot-non-aws` | Snapshot provider other than AwsEbs | Unsupported/rejected | No production adapter registered. |
| `storage-logical` | Local, S3-compatible, Google Drive logical destinations | Parser/contract/unit | No vendor/account/region/quota/throughput certification. |
| `physical-repository-storage` | Registered pgBackRest repository ID + stanza | Implemented, not environment-validated | Backend/vendor/encryption/retention/live restore are Not validated. |
| `upgrade-manager-agent` | Manager update protocol 1, Compose generation 1, Agent schema 1 | Implemented, not environment-validated | No rolling/mixed-version/downgrade/rollback matrix. |
| `ha-production-drill` | Manager/control DB HA, live PITR/snapshot, measured RPO/RTO | Implemented, not environment-validated | Not validated; simulated chaos is not infrastructure durability proof. |
| `hard-bounds` | 1000 groups/nodes; 8 MiB/10000 manifest; 100000 logical artifacts/1 TiB | Parser/contract/unit | Safety guards, not certified operating capacity. |

Every row's exact source/test provenance is in the JSON source and is validated by an automated repository test.

## Release use

Physical PITR and coordinated snapshots remain Beta. Enable a Beta recovery engine only when the row matches the exact Manager/Agent, PostgreSQL, Citus, provider, region, repository, topology, and artifact combination being deployed, and only after an operator-owned isolated restore drill succeeds with recorded RPO/RTO and cleanup evidence. A near match is `Not validated`; do not infer compatibility from a client package, fixture, or simulated test.

Before every activation, run capability discovery against every relevant node, verify exact Citus function signatures and extension versions, validate repository/WAL or snapshot ownership, preserve manifest keys, and keep traffic isolated until post-restore validation explicitly releases it.

## Largest evidence gaps

- No committed live multi-node PhysicalPitr or CoordinatedSnapshot restore drill.
- No live AWS region/IAM/KMS/volume/quota matrix.
- No live pgBackRest 2.40 or 2.56 base-backup, WAL, expire, and restore transcript.
- No Manager/Agent mixed-version upgrade, downgrade, or rollback proof.
- No Manager HA/control DB HA failover proof or measured production-like RPO/RTO.
- No committed browser/OS matrix; UI compatibility is Not validated.
