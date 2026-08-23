# Recovery feature gates

Citus Manager uses two independent gates. Deployment configuration is the upper bound; a durable database activation never overrides `false` configuration.

Safe defaults:

```json
"BackupEngines": {
  "LogicalPortable": true,
  "PhysicalPitr": false,
  "CoordinatedSnapshot": false
},
"Agents": {
  "Enabled": false,
  "TrustBootstrapFingerprint": ""
}
```

Physical PITR and coordinated snapshot remain Beta. Configuration alone is insufficient. An Admin refreshes cluster inventory, calls `POST /api/admin/recovery-features/{feature}/preflight?clusterId=...`, then activates with the exact returned `proofHash` and `proofVersion`. Every successful re-preflight increments the proof version. Proofs expire after 24 hours and are invalidated by cluster profile, capability, topology evidence, enabled policy bindings, or non-secret repository/provider profile configuration changes. Agent activation is global and additionally requires a configured SHA-256 trust-bootstrap fingerprint.

`GET /api/admin/recovery-features?clusterId=...` reports deployment, activation, proof freshness, and a stable reason code. Deactivation blocks policy changes, manual/scheduled queueing, queued worker dispatch, drill starts, provider mutation, new agent enrollment/registration, and ordinary job acquisition. Read-only catalogs, evidence, status, and metrics remain available.

Grandfathering is deliberately narrow:

- queued work is not grandfathered and cannot make its first mutation after deactivation;
- already-running backup/restore/drill cleanup can reach a safe terminal state;
- signed agent jobs are allowed while disabled only when bound to an already-mutated `RecoveryRequired` restore or mutated drill cleanup;
- cancellation, emergency snapshot unblock/watchdog, readback/adoption, traffic isolation, and explicit recovery resolution remain available.

Rejected APIs return HTTP 409 Problem Details with machine-readable `code` and `feature` extensions. Codes include `FEATURE_DISABLED_BY_DEPLOYMENT`, `FEATURE_NOT_PREFLIGHTED`, `FEATURE_NOT_ACTIVATED`, `FEATURE_PREFLIGHT_STALE`, and `FEATURE_TRUST_BOOTSTRAP_MISSING`.
