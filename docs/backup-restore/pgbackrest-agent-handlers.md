# Typed pgBackRest agent handlers

BR-0402 installs a deliberately small local command surface. The manager sends only a schema-v1
operation, registered instance ID, repository reference, resolved stanza, immutable minimum version,
encryption requirement, and (where applicable) backup type or expected labels. Repository numbers,
configuration, credentials, paths, and secrets remain in the agent's protected local configuration.

## Command surface

The agent executes the configured absolute pgBackRest executable without a shell:

Local capability flags default closed. `AllowPgBackRestRead` must be enabled for version, check, info,
and verify; `AllowPgBackRestBackup` must be enabled separately for full/diff/incr and requires read.
An executable path alone grants nothing. Enabling either capability requires nonempty local stanza and
repository allowlists. The manager filters acquisition against the enrolled instance capabilities.

| Operation | Fixed arguments after local binding |
| --- | --- |
| Version | `version --output=num`; fixed `version` fallback for pre-2.55 |
| Check | `--stanza=<allowlisted> --repo=<local-key> --log-level-console=error check` |
| Info | `--stanza=<allowlisted> --repo=<local-key> --output=json --log-level-console=error info` |
| Backup | `--stanza=<allowlisted> --repo=<local-key> --type=full\|diff\|incr --log-level-console=info backup` |
| Verify | `--stanza=<allowlisted> --repo=<local-key> --output=none --log-level-console=error verify` |

The official command reference documents `full`, `diff`, and `incr` backup types; stable exhaustive
JSON for `info`; numeric output for `version`; and only `none`/`text` output for `verify`. Therefore
verify output is never parsed. A zero verify exit is followed by a fresh `info --output=json`
inventory reconciliation. Backup completion also requires a fresh inventory containing exactly one new,
error-free backup of the requested type. Process exit alone is insufficient.

Official source: <https://pgbackrest.org/command.html>

## Validation and compatibility

- JSON is limited to 8 MiB and depth 32; duplicate properties and trailing data fail closed.
- Unknown pgBackRest `info` fields are ignored for forward compatibility. Required stanza, repository,
  status, cipher, label, type, and timestamp evidence remains strict.
- `version --output=num` is converted to a semantic version and compared with the immutable profile
  minimum when configured. Numeric output was added in pgBackRest 2.55, so an unsupported-option exit
  triggers one fixed `version` call and a strict `pgBackRest <numeric-version>` fixture parser. Timeout,
  cancellation, or output-limit failure never triggers fallback.
- Required encryption needs both local repository configuration evidence and an explicit
  `aes-256-cbc` cipher on the selected `info.repo[key]`. Stanza-level cipher, another encrypted
  repository, missing/unknown selected-repository cipher, or `none` does not prove encryption.
- Console backup progress has no equivalent machine-readable backup-command stream. The parser is
  explicitly limited to pgBackRest 2.40-2.x fixtures and bounded output. Unknown versions/formats yield
  no intermediate percentage; they never imply completion. Final 100% is emitted only after inventory proof.
- Results sent to the manager contain normalized inventory/evidence only. Raw logs, repository paths,
  configuration, and secrets never cross the agent boundary.

This issue does not schedule backups, mutate retention, create a Citus recovery point, restore data, or
claim cluster restorability.
