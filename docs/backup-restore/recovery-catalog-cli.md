# Recovery catalog CLI

These commands are the minimal control-plane-loss path. They dispatch before the ASP.NET host is built, do not start listeners or background workers, and never contact a backup provider.

Keep the catalog, manifest HMAC keys, artifact encryption keys, agent CA recovery material, and repository credential recovery procedure in separate protected locations. A catalog contains key IDs/versions only; it never contains key material, connection strings, credentials, protected secrets, cluster hosts, usernames, or raw diagnostic logs.

## Export

```powershell
$env:CM_CATALOG_KEY = 'base64:<BASE64_KEY>'
$env:CM_MANIFEST_KEY = 'base64:<BASE64_KEY>'
dotnet CitusManager.dll recovery-catalog export `
  --output D:\recovery\catalog.json `
  --key-env CM_CATALOG_KEY --key-id catalog-prod --key-version 1 `
  --manifest-key-env CM_MANIFEST_KEY --manifest-key-id manifest-key --manifest-key-version 3
```

Use `--overwrite` explicitly to replace an existing regular file. Export writes a same-directory temporary file, flushes it, verifies the canonical checksum/HMAC and embedded manifests, then atomically moves it into place. Symlinks and Windows reparse points are rejected.

Manifest v2 canonical bytes are embedded and their persisted HMAC must exactly equal the manifest signature. Legacy v1 contains a protected data key, so the catalog deliberately stores a secretless versioned descriptor instead: persisted HMAC, `externalManifestRequired=true`, exact copy/object reference, artifact hashes, and non-secret encryption key ID. The external v1 manifest and recovered key material must therefore be backed up separately.

Copy evidence distinguishes `manifest.v1.json`, `manifest.v2.json`, and `directory.manifest.json`; it never fabricates one format from another. The current production artifact model has no separate commit-marker hash, so the catalog calls this an exact manifest object reference rather than claiming commit-marker verification. The catalog HMAC authenticates that reference. Restore-drill evidence retains immutable IDs/bindings/status and manifest, topology, engine, cleanup, and report hashes; raw report/environment/provider configuration is omitted.

## Import after Control DB loss

Configure `ConnectionStrings__ControlDatabase` through the environment/secret provider; connection strings are intentionally not CLI arguments.

```powershell
dotnet CitusManager.dll recovery-catalog import `
  --input D:\recovery\catalog.json `
  --key-env CM_CATALOG_KEY --key-id catalog-prod --key-version 1 `
  --manifest-key-env CM_MANIFEST_KEY --manifest-key-id manifest-key --manifest-key-version 3 `
  --migrate --json
```

The command validates the whole bounded catalog and every embedded manifest before schema/data mutation, then imports in one data transaction. Replaying identical content is idempotent; immutable-ID conflicts fail closed. Fresh-database cluster and storage records are disabled placeholders with no secrets. Imported backup-set availability and restorability are not promoted: provider/topology reconciliation is required before restore.

## Offline manifest verification

```powershell
dotnet CitusManager.dll manifest verify --input manifest.v2.json `
  --key-file D:\keys\manifest-key.bin --key-id manifest-key --key-version 3 `
  --artifact-root D:\offline-artifacts --json
```

For v2, the production strict reader verifies canonical schema, exact key ID/version and HMAC. With `--artifact-root`, every declared artifact is contained beneath that root, cannot traverse a symlink/reparse point, and must match exact length/SHA-256. Legacy v1 uses the production v1 compatibility gate and requires the recovered 32-byte artifact data key as `--key-file`/`--key-env`; it verifies the legacy HMAC and, when requested, every committed object checksum. Never put key values on the command line.

Stable exit codes: `0` success, `2` usage, `3` integrity/authentication, `4` validation/conflict, `5` secure I/O, `6` database, `130` cancelled.
