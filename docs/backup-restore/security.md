# Backup and restore security

The main threats are stolen repository or signing credentials, manifest/artifact tampering, agent impersonation/replay, arbitrary host execution, path traversal, provider resource confusion, unsafe restore into production, retention abuse, sensitive diagnostics, and Control DB/key loss.

## Least privilege and trust boundaries

- Web/control plane: no host root, `PGDATA`, Docker socket, broad SSH key, or physical-data path. Admin is required for recovery-point commit, plans/confirms, traffic release, agent trust/revocation, retention approvals/execution, and destructive deletion. Operator covers ordinary backup/restore queueing and authenticated metrics.
- Agent: outbound JSON HTTPS long polling, mTLS certificate pinned to AgentId/HostId, local private key, typed schema-v1 jobs, exact instance/lease/nonce/idempotency binding, fixed executable/argument construction, empty inherited environment, bounded output/time, process-tree termination, and durable authenticated receipts. The current transport does not require gRPC or HTTP/2. Every dangerous capability is a separate local `Allow*` flag.
- PostgreSQL: separate least-privilege roles for topology/capability read, recovery-point creation, block status/block/unblock, address reconciliation, and validation. Discover exact extension-owned signatures; do not grant generic superuser merely for convenience.
- Repository/provider: one scoped identity per environment/repository/profile where possible; immutable/versioned storage and deletion protection. AWS adapter uses role/default credential chain and exact account/region/resource/tag allowlists.

## Key lifecycle

Inventory owner, key ID/version, creation, activation, rotation, escrow, revocation, retention compatibility, and destruction for: ASP.NET Data Protection, manifest HMAC, catalog HMAC, artifact encryption/data keys, agent CA/client certificates, restore-authorization signing key, repository encryption/access credentials, and routing/provider identities. Never remove an old verification/decryption key while retained artifacts reference it. Back up keys separately from catalogs/artifacts and test recovery.

Enrollment tokens are one-time/short-lived and stored hashed; request nonces are hashed in a durable replay ledger. PFX passwords, bearer tokens, database strings, repository secrets, private keys, and key bytes belong in the deployment secret provider or protected local files—not committed JSON, CLI arguments, job payloads, audit details, or support bundles.

## Audit and redaction

Audit every high-impact prepare/confirm/approve/revoke/release/reconcile action with actor, immutable resource IDs/hashes, reason, phase, and sanitized outcome. Preserve external copies for control-plane compromise scenarios. Diagnostics must omit raw provider JSON/logs, connection strings, paths, CSRs/cert contents, host identities, tokens, keys, SQL data, arbitrary URLs, and response bodies. Treat even redacted logs as sensitive.

On suspected compromise: disable scheduling, isolate targets, revoke affected agents/certificates/credentials, retain repository versions and immutable evidence, verify block status independently, export sanitized audit, rotate with backward-compatible key retention, reconcile through trusted tools, and perform a fresh drill. Never “clean up” ambiguous resources before ownership proof.

Full threat analysis: [backup/restore threat model](../security/backup-restore-threat-model.md). Operational response: [RecoveryRequired](recovery-required-runbook.md).
