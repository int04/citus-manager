# Backup agent process safety (BR-0305)

Phase 3 installs an outbound-only agent host and one read-only job handler:
`DiscoverPostgresIdentity`. It does not install pgBackRest backup/restore, snapshot,
PostgreSQL service-control, or any other destructive handler.

## Execution boundary

- The agent accepts a versioned job envelope and a typed operation enum. Wire models have no
  executable, command, shell, argument-list, or working-directory fields.
- Unknown operations fail closed. Manager-side payload validation and agent-side dispatch both
  require an installed typed handler.
- The process runner is future scaffolding only. Its sole installed wrapper constructs
  `postgres --version` with `ProcessStartInfo.ArgumentList`, `UseShellExecute=false`, no working
  directory, and an empty environment. Executable roots and instance/stanza/service identifiers
  are fixed local allowlists.
- Timeout, cancellation, or the shared stdout/stderr byte budget being exceeded kills the full
  process tree within a second bounded wait. Captured output retains only bounded byte tails and
  reports `OutputLimitExceeded` distinctly from timeout/cancellation before redacting credentials,
  repository keys, configured sensitive values, and local paths.

## Durable receipts

Identity results use a shared local idempotency store. The store binds each key to an immutable
job fingerprint, records hashed nonces only after success, authenticates state with a local 256-bit
HMAC key, writes atomically, applies owner-only Unix modes where supported, and has bounded
retention. A separately authenticated initialization marker distinguishes first bootstrap from
lost state. Missing state/key/marker, corruption, tampering, or changed bindings fail closed—even
when both the state and key disappeared.

The `.key`, receipt, client-state, enrollment-token, and certificate files must live on local
storage readable only by the agent service identity. Back them up only through the organization's
secret-management procedure.

## Outbound host

Run the agent with one absolute local configuration path:

```text
CitusManager.Agent <absolute-local-config.json>
```

The enrollment token is read from a local file, never a command-line value, and deleted only after
the certificate and client state are durably installed. The client private key
is generated locally and exported only to the protected local PFX. The PFX password comes from the
configured local environment-variable name.

The client uses platform certificate-chain and hostname verification without a permissive callback,
disables redirects, presents mTLS after enrollment, registers locally probed PostgreSQL identities,
and uses bounded long polling. Unauthorized, revoked, expired, malformed, or wrongly bound state
stops the agent rather than creating a retry storm. There is no inbound listener.

## Verification

Automated tests cover fixed argv/no arbitrary command fields, traversal and metacharacter rejection,
timeout/cancellation tree kill, byte-tail caps, redaction, restart replay, store corruption/tampering,
wrong binding, certificate expiry/revocation, nonce replay, lease reacquisition, and 50 concurrent
waiters without hot polling. Production readiness still requires a live drill for CA trust, renewal,
revocation, service-account file permissions, PostgreSQL privileges, manager restart, and 50 agent
processes on each target operating system.
