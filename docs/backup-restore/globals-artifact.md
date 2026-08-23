# Logical globals artifact (BR-0204)

Cluster globals are opt-in. Citus Manager discovers version-matched `pg_dumpall`
and `psql` alongside `pg_dump`/`pg_restore` for PostgreSQL 14–18. It runs typed
`pg_dumpall --globals-only --no-password` arguments and adds `--no-role-passwords`
by default. Password hashes require a separate high-impact opt-in and are never logged.

`globals.sql` is a distinct `GlobalsSql` artifact under `globals/`. It is always
AES-256-GCM framed/encrypted and authenticated, even when directory database data is
plaintext. Database and required globals artifacts commit together, manifests last.

Restore is opt-in, before database pre-data. Verified plaintext streams directly into
version-matched `psql` with `ON_ERROR_STOP=1`; no shell or plaintext SQL file is used.
Safe default skips globals. `FailOnConflict` stops on existing roles/tablespaces; Manager
never overwrites roles or rewrites SQL. Same-target restore always leaves globals unchanged.

Legacy custom v1 and directory backups without globals remain restorable. Retention,
deletion, destination repair, cancellation, and retry cleanup include the globals prefix.
