# Physical repository profiles

BR-0401 introduces control-plane metadata for pgBackRest repositories. It does not run
pgBackRest, create backups, manage WAL, expire backup sets, or restore a PostgreSQL instance.
Those operations require later provider and scheduler phases plus version/capability preflight.

## Security boundary

Citus Manager stores only:

- the fixed `PgBackRest` provider identifier;
- a non-path repository ID;
- a deterministic stanza naming rule;
- retention ownership (`ExternalRetention` or `ManagerControlled`);
- a minimum provider version constraint;
- whether repository encryption is required;
- enabled state and an optimistic concurrency version.

The API has no fields for repository credentials, cipher passwords, S3/Azure/GCS secrets,
raw pgBackRest configuration, commands, argument arrays, executables, local paths, or local
secret values. Unknown JSON fields are captured and rejected instead of ignored. These values
remain in the agent's local secret/configuration boundary and must never be returned in profile
responses, audit payloads, or logs.

## Stanza mapping

The naming rule must contain `{clusterId}`, `{role}`, and `{groupId}` exactly once. Literal
characters are limited to lowercase letters, numbers, `_`, and `-`. The resolved stanza is
validated against the same character allowlist and a 64-character maximum. Roles are typed as
`coordinator` or `worker`; group IDs are non-negative. The default is:

```text
citus-{clusterId}-{role}-{groupId}
```

`clusterId` resolves to the 32-character lowercase GUID without separators. This makes the
mapping stable across cluster renames and prevents path, shell, and arbitrary-token input.
The agent must still independently allowlist every resolved stanza.

## Administration and concurrency

All `/api/physical-repository-profiles` endpoints require the `Admin` role and the bounded
`backup-administration` rate policy. Create, update, and delete also require antiforgery
validation. Updates carry the last observed `version`; stale writes return a conflict.

An enabled physical policy must select an enabled repository profile. Disabling a profile is
rejected while an enabled physical policy or active physical run references it. Deletion is
stricter: the profile must have no policy reference, preserving the database foreign-key
invariant as well as active-run safety.

## Immutable job/manifest projection

`PhysicalRepositoryProfileSnapshot` captures the profile ID/version and all safe orchestration
metadata as immutable values. Future physical jobs and manifests must use this captured value,
not re-read a mutable profile. Provider credentials are deliberately absent from the snapshot.

`ManagerControlled` currently records intended ownership only. Citus Manager must not invoke
repository expiration until the recovery-point dependency planner, authorization gates, dry-run
evidence, and later phase tests are complete. `ExternalRetention` remains the conservative
default.
