# Manifest v2 compatibility and canonicalization

`Services/Manifests` is a standalone codec foundation. It is not wired into backup or restore dispatch yet.

- Format version 2 is accepted exactly; future versions fail closed until a reader is added.
- Known fields are case-sensitive and required fields/types/enums are validated.
- Unknown fields on typed v2 objects are optional only when named with the `x-` prefix. They are preserved in the model, covered by HMAC, and emitted again. Other unknown fields fail closed because they may carry required semantics.
- `topologySnapshot` collection entries and `validation.restoreDrill` are informational provider snapshots. Their nested JSON is preserved and canonicalized but is never executable input. Duplicate properties, resource limits, and plaintext-secret field checks still apply recursively.
- Canonical JSON uses UTF-8, no insignificant whitespace, ordinal property ordering at every object depth, and original array ordering. HMAC-SHA256 covers canonical JSON with only `signature.value` omitted.
- Signing keys are resolved by key ID and positive key version through `IManifestKeyResolver`; key material is neither serialized nor embedded. Resolver retains ownership of its returned buffer. Codec clones it, clears only the private working copy, and never mutates resolver cache state.
- Artifact paths are portable forward-slash relative paths. Empty segments, `.`, `..`, rooted/drive/UNC paths, backslashes, control characters, and over-limit paths are rejected.
- `ManifestV1Reader` delegates to the existing authenticated v1 reader. It never rewrites v1 in place.
