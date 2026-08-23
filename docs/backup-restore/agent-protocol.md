# Backup agent enrollment and pull protocol

BR-0303 provides the manager-side control protocol only. It does not execute PostgreSQL,
pgBackRest, service-control, snapshot, backup, or restore commands.

## Trust and enrollment

1. An administrator creates a short-lived, one-time enrollment token. The plaintext is
   returned once; only its SHA-256 digest is stored.
2. The agent creates its key locally and submits a PKCS#10 CSR, stable installation identity,
   version, OS, and a typed capability list over HTTPS.
3. The manager consumes the token in a serializable database transaction, validates CSR proof
   of key possession, discards the CSR subject/extensions, and signs a manager-controlled
   subject plus immutable `AgentId` and `HostId` binding extensions with the configured agent
   CA. The CA must be currently valid, have `BasicConstraints CA=true`, and allow certificate
   signing. The response contains the public client certificate only.
   The private key never reaches or resides in Citus Manager.
4. Later calls use mutual TLS. The manager pins the presented certificate thumbprint to the
   durable registration and checks agent binding, certificate validity, and certificate/agent
   revocation for every call. Certificate renewal requires an already valid certificate and
   a fresh nonce, allowing an explicit overlap before the old certificate is revoked.

Configure the CA with `Backup:AgentProtocol:CertificateAuthorityPfxPath`. Supply the PFX
password through the deployment secret mechanism (for example the environment variable
`Backup__AgentProtocol__CertificateAuthorityPfxPassword`), not a committed settings file.
TLS must terminate at Citus Manager (or use a transport that preserves the actual client
certificate); identity is never accepted from a client-supplied forwarding header.

## Authorization and replay protection

- Enrollment is the only unauthenticated operation and still requires a one-time credential.
- Agent routes opt out of cookie authentication only because they perform their own mTLS
  authorization. They cannot administer another agent or lease another instance's job.
- Administrative token, queue, and revocation routes require the `Admin` policy and antiforgery.
- Enrollment, agent, and administration route groups have separate fixed-window rate limits.
- Every state-changing agent request supplies a random request nonce and timestamp within a
  five-minute clock-skew window. A digest is inserted into a durable unique
  `(AgentId, NonceHash)` ledger before the operation proceeds. A replay fails. Expired nonce
  rows are removed in bounded batches no more than once per manager process every five minutes.
- Host installation identity and enrollment tokens are stored only as hashes. Logs and protocol
  errors do not include CSRs, tokens, payloads, process output, or certificate contents.

## Pull queue and leases

Jobs and attempts live in PostgreSQL. `PayloadSchemaVersion`, operation enum, exact typed JSON,
idempotency key, server nonce, expiry, lease owner, lease expiry, progress, result, and attempt
history are durable. The optimistic `Version` token is incremented on every lease transition.

Acquire is a bounded long poll. The manager queries once, waits on a per-agent wake signal, then
queries once more after a signal or timeout. Thus 50 idle agents do not create hot polling loops.
The signal is only a latency optimization: after manager restart, durable pending jobs are found
on the next acquire and expired leases are eligible for a new attempt. A live lease cannot be
stolen. Heartbeat extends a bounded lease; result submission after expiry is rejected.

Currently schema v1 admits only the typed `DiscoverPostgresIdentity` payload:

```json
{
  "instanceId": "postgres-main",
  "expectedDataDirectoryHash": "<sha256>"
}
```

Unknown schema versions, unknown JSON properties, unsupported operation schemas, and arbitrary
`command`, `shell`, `arguments`, `executable`, or `workingDirectory` fields fail closed. Later
issues add typed handlers and schemas; they must not widen this envelope into a generic process
runner.

## HTTP surface

- `POST /api/backup-agents/enroll`
- `POST /api/backup-agents/{agentId}/certificates/renew`
- `PUT /api/backup-agents/{agentId}/instances`
- `POST /api/backup-agents/{agentId}/jobs/acquire`
- `POST /api/backup-agents/{agentId}/jobs/{jobId}/heartbeat`
- `POST /api/backup-agents/{agentId}/jobs/{jobId}/result`
- Admin-only enrollment-token, queue, agent-revoke, and certificate-revoke endpoints under
  `/api/admin/backup-agents`.

## Operational boundaries

Agent and certificate revocation take effect on the next request. A manager restart does not
cancel a live durable lease; the job becomes reacquirable only after lease expiry. Enrollment
token and nonce rows are security/audit data; retention cleanup must preserve the replay window
and audit requirements. Agent eligibility for mandatory Citus groups is evaluated by the
physical topology scheduler in later issues; declared capabilities alone are never proof that a
node is safe for a destructive operation.
