# Control-plane disaster recovery

Citus Manager's Control DB, Data Protection keyring, manifest/catalog keys, agent CA, repository credentials, and backup artifacts are separate recovery dependencies. A signed recovery catalog locates and authenticates recovery evidence; it contains no secrets and cannot recreate missing keys.

## Scheduled exports

Run export from a protected administrative host after relevant backup/recovery-point/drill changes and on a fixed schedule. Supply keys only through secret-backed environment variables. Example syntax:

```powershell
$env:CM_CATALOG_KEY = '<secret-provider-reference-or-runtime-value>'
$env:CM_MANIFEST_KEY = '<secret-provider-reference-or-runtime-value>'
dotnet CitusManager.dll recovery-catalog export `
  --output D:\recovery\catalog.json `
  --key-env CM_CATALOG_KEY --key-id catalog-prod --key-version 1 `
  --manifest-key-env CM_MANIFEST_KEY --manifest-key-id manifest-key --manifest-key-version 3
```

Use `--overwrite` only after checking the exact regular-file target. Export writes/flushes/verifies a same-directory temporary file then atomically moves it; symlinks/reparse points fail. Store catalog copies separately from both keys and repositories. Back up the Control DB and matching Data Protection keyring together; separately protect agent CA recovery, artifact encryption keys, external v1 manifests, and repository credential procedures.

## Rebuild

1. Provision a fresh isolated Manager database and compatible application binary. Restore the matching Data Protection keyring if restoring the original DB; otherwise configure a fresh DB through `ConnectionStrings__ControlDatabase` via the secret provider.
2. Verify a v2 manifest offline before mutation:

```powershell
dotnet CitusManager.dll manifest verify --input manifest.v2.json `
  --key-file D:\keys\manifest-key.bin --key-id manifest-key --key-version 3 `
  --artifact-root D:\offline-artifacts --json
```

3. Import only after whole-catalog verification:

```powershell
dotnet CitusManager.dll recovery-catalog import `
  --input D:\recovery\catalog.json `
  --key-env CM_CATALOG_KEY --key-id catalog-prod --key-version 1 `
  --manifest-key-env CM_MANIFEST_KEY --manifest-key-id manifest-key --manifest-key-version 3 `
  --migrate --json
```

Import is transactional/idempotent for identical content; immutable-ID conflicts fail. Imported clusters/storage profiles are disabled secretless placeholders. Provider/topology/WAL reconciliation is mandatory before any restorability claim or restore plan.

Manifest v2 canonical bytes/HMAC are embedded. V1 catalogs store a secretless descriptor with `externalManifestRequired=true`; recover the external v1 manifest and its 32-byte artifact data key separately, then use the same `manifest verify` command with that key. A v1 catalog does not become v2 or a physical recovery set.

Exit codes: `0` success, `2` usage, `3` integrity/authentication, `4` validation/conflict, `5` secure I/O, `6` database, `130` cancelled. Stop on any nonzero result; preserve inputs/logs without secrets and investigate before retry.

After import, configure fresh credentials, re-establish agent trust intentionally, reconcile exact provider inventory and WAL, run a full isolated restore drill, then re-enable schedules one engine at a time. See [CLI contract](recovery-catalog-cli.md) and [security](security.md).
