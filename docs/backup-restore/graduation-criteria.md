# Recovery feature graduation criteria

The machine-readable source for release evidence is
[`graduation-criteria.json`](graduation-criteria.json). Runtime activation and release maturity are deliberately
separate: an administrator may preflight, activate, or deactivate an enabled engine, but cannot edit its maturity.

Current compiled labels are `LogicalPortable: Stable`, `PhysicalPitr: Beta`, and
`CoordinatedSnapshot: Beta`. Unit tests, deterministic simulations, configuration activation, an owner-reported
core Citus cluster, or a single unrecorded drill never graduate a feature.

## Gate map and current evidence

`manual-review` means implementation/test evidence exists but is not a reviewed immutable release artifact.
`unmet` means the required live, provider, security, or operator evidence does not exist in this repository.

| Plan | Stable gate IDs | Current status | Required owner/action |
|---|---|---|---|
| 29.1 common | GR-COMMON-001..008 | 001/002/004/005/007 manual-review; 003/006/008 unmet | Release, DB, API, localization, and security owners attach reviewed build/test, fresh+upgrade migration, OpenAPI, localization, vulnerability, Compose, and secret-scan artifacts. |
| 29.2 LogicalParallel | GR-LOGICAL-001..005 | manual-review | Backup/security/compatibility owners review live directory E2E, real parallelism, traversal, legacy restore, restart, and cancellation evidence. |
| 29.3 PhysicalPitr Beta graduation | GR-PHYS-BETA-001..007 | live 1+3/1+6, all-group named point, and independent runbook unmet; remaining deterministic evidence manual-review | DR, provider, control-plane, security, and independent operations approvers. |
| 29.4 PhysicalPitr ProductionReady | GR-PHYS-PROD-001..006 | production-volume repeat drills, live 20+ scale, measured RPO/RTO, and Manager/Agent upgrade/rollback unmet; catalog and retention require manual review | DR, performance, SRE, control-plane, correctness, and release approvers. |
| 29.5 CoordinatedSnapshot Beta graduation | GR-SNAP-BETA-001..005 | live atomic volume proof and full restore drill unmet; simulated matrix/watchdog/partial-set evidence manual-review | Snapshot correctness/provider and DR approvers. |

The topology distinction is strict. A deterministic 1+50 simulation proves bounded control-plane behavior only;
it cannot satisfy GR-PHYS-PROD-002, which requires a live, production-like, provider-backed test with at least 20
workers. Likewise the owner-reported PostgreSQL 18/Citus 14 core-cluster run in the compatibility matrix proves no
backup, restore, RPO, RTO, or recovery gate.

## Hard acceptance invariants

All ten IDs are stable and release-blocking dependencies. Any violation means the feature does not pass.

| ID | Required invariant | Current evidence |
|---|---|---|
| INV-01 | Missing worker never appears restorable in UI. | Unit test; manual-review. |
| INV-02 | WAL must cover the point before a manifest commits `complete=true`. | Unit test; manual-review. |
| INV-03 | A snapshot block cannot remain active after terminal state without watchdog/alert. | Simulation; manual-review. |
| INV-04 | Agent accepts no arbitrary shell string. | Unit test; manual-review. |
| INV-05 | Restore selects no implicit latest backup set. | Unit test; manual-review. |
| INV-06 | No partial-node promotion before the all-node barrier. | Simulation; manual-review. |
| INV-07 | Physical restore rejects a different target PostgreSQL major. | Unit test; manual-review. |
| INV-08 | Manifest v1 remains restorable. | Fixture/unit test; manual-review. |
| INV-09 | Cancellation after target mutation becomes `RecoveryRequired`, never `Cancelled`. | Unit test; manual-review. |
| INV-10 | Production traffic remains closed until validation and explicit release. | Unit test; manual-review. |

## Release check

From the repository root:

```text
dotnet run -- graduation check --require PhysicalPitr:ProductionReady
dotnet run -- graduation check --require CoordinatedSnapshot:BetaGraduated --json
```

Exit code `0` means every selected gate and transitive dependency is `met` and has reviewed, immutable,
path-valid, SHA-256-bound evidence whose current bytes match the recorded hash. Exit code `7` means valid registry but unmet/manual gates;
exit code `4` means invalid registry/provenance. Physical ProductionReady and snapshot BetaGraduated fail closed
today by design. Normal tests validate this state and do not require intentionally absent environment evidence.

## Recording evidence and graduating

1. Store a new immutable evidence artifact in the approved release evidence store; never overwrite an old object.
2. Record its repository-relative reference (or checked-in attestation), SHA-256, environment identity, topology,
   exact PostgreSQL/Citus/provider/Manager/Agent versions, timestamps, actor, result, and reviewer.
3. Add the reference to the gate. Preserve previous references and provenance. Change `status` to `met` only after
   the responsible approver has reviewed every required artifact.
4. Run the checker for the requested maturity. A configuration flag or feature activation is not evidence.
5. Change the compiled label in `RecoveryMaturityCatalog`, the registry label, UI/API snapshots, release notes, and
   signed release commit together. There is no runtime or automatic graduation path.

For rollback, first deactivate the feature to stop new work while allowing existing recovery/cleanup, then roll
back Manager/Agent only through the tested compatibility path. If a safety claim regresses, ship a code/release
change that lowers the maturity label and preserve all historical evidence. Never rewrite a previous approval.

## Known environment gaps

No committed artifacts currently prove live 1+3 or 1+6 PITR, live 20+ provider-backed scale, production-like data
volume, measured RPO/RTO alert delivery, an independent runbook execution, Manager/Agent rolling upgrade and
rollback, live snapshot atomicity, or a full snapshot restore drill. These remain `unmet`, not inferred green.
