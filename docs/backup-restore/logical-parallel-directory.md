# Logical parallel directory backups (BR-0203)

`ParallelDirectory` is opt-in. Existing policies and legacy manifests remain `CustomStream` with one dump job.
Defaults: `CustomStream`, dump jobs `1`, restore jobs `4`.

Directory mode runs version-matched tools directly, without shell:

- `pg_dump --format=directory --jobs=<N> --file=<owned-run-directory>`
- `pg_restore --format=directory --jobs=<N> --dbname=... <owned-restore-directory>`

No tar, gzip, or single-file conversion. Each dump file is separate artifact. `directory.manifest.json` records
deterministic relative paths, sizes, SHA-256 checksums, dump/restore jobs. Manifest commits only after every required
file verifies at destination. Persisted destination state enables verified upload resume.

## Guardrails

- Free spool >= estimated DB size × safety factor (default `1.25`).
- PostgreSQL headroom >= `dump jobs + 1` after active/reserved connections.
- Dump jobs `1..16`; restore jobs `1..32` by default.
- File count/size/total, traversal, symlink/reparse, case-insensitive collision, file/directory collision guards.
- Cleanup deletes only run-owned directory under configured spool.

Directory artifacts are plaintext in this release. Encryption-enabled directory policy fails before dump; explicitly
disable encryption or use `CustomStream`. Custom-stream `manifest.v1.json` backup/restore remains unchanged.
