# Backup agent installation and operations

The agent is an outbound-only .NET process. It has no inbound listener and communicates with Manager through JSON HTTPS long polling, using mTLS after one-time enrollment. The current client neither implements gRPC nor pins HTTP/2; an ingress may negotiate HTTP/2, but operators must not make gRPC/HTTP/2-only routing a deployment assumption. Run it as a dedicated unprivileged service identity:

```text
CitusManager.Agent <absolute-local-config.json>
```

The repository currently ships the executable but no systemd unit, Windows-service installer, or automatic agent updater. Service packaging, restart policy, OS sandboxing, log destination, and rollback artifact retention are deployment-owned and must be rehearsed on each supported operating system.

## Prepare

1. Install a compatible agent build and version-matched PostgreSQL/pgBackRest tools. Create dedicated local directories for config, state, PFX, receipt HMAC key/state, and temporary work; owner-only permissions, local filesystem, no shared home.
2. Create fixed wrapper executables for service/storage/recovery actions. Do not point wrappers at a shell. Allowlist exact executable roots, PostgreSQL instance IDs, stanzas, repository IDs/keys, services, target storage roots, PGDATA hashes, and tablespaces.
3. Give the local PostgreSQL identity connection only loopback or an absolute Unix socket and the minimum read privileges for `pg_control_system()`, `pg_control_checkpoint()`, `pg_tablespace`, and required WAL probes. Keep the connection string agent-local.
4. Configure Manager CA at `Backup:AgentProtocol:CertificateAuthorityPfxPath`; inject its password with `Backup__AgentProtocol__CertificateAuthorityPfxPassword`. TLS termination must preserve the real client certificate.
5. Admin creates a short-lived one-time token under `/api/admin/backup-agents/enrollment-tokens`. Write it to the configured local `enrollmentTokenPath`; never pass it on the command line.

Minimal configuration shape (replace every placeholder; JSON property names are camelCase and unknown fields fail closed):

```json
{
  "managerUri": "https://manager.example.internal/",
  "hostId": "db-host-01",
  "hostIdentity": "<stable-installation-identity>",
  "agentVersion": "<installed-version>",
  "statePath": "/var/lib/citus-manager-agent/state.json",
  "certificatePfxPath": "/var/lib/citus-manager-agent/client.pfx",
  "certificatePasswordEnvironmentVariable": "CM_AGENT_PFX_PASSWORD",
  "enrollmentTokenPath": "/run/secrets/citus-manager-enrollment-token",
  "longPollSeconds": 25,
  "idleDelaySeconds": 2,
  "instances": [{
    "instanceId": "postgres-main",
    "port": 5432,
    "dataDirectory": "/var/lib/postgresql/data",
    "connectionString": "<agent-local-loopback-connection>"
  }]
}
```

Add `processSafety` only for capabilities approved on that host. Every `allow*` flag defaults false. `allowPgBackRestRead` gates version/check/info/verify; backup, WAL switch/read, physical phases, snapshot restore, cleanup, and expire each have separate flags. Keep output/time bounds at or below reviewed policy. The contract has no executable/argv/shell fields.

## Enroll and verify

Start the service once. The agent creates a 3072-bit RSA key locally, submits a CSR, stores only the returned public certificate with its private key, writes authenticated durable state, then deletes the token after durable installation. Verify Admin inventory shows exact agent/instance/capabilities and fresh heartbeat. Default job heartbeat is 10 seconds; Manager lease is 45 seconds and maximum long poll 30 seconds. Offline/revoked/expired/wrongly bound state stops work rather than silently falling back.

Certificate renewal begins within seven days of expiry and uses the valid old certificate plus a fresh nonce. Revoke an agent or certificate via `/api/admin/backup-agents/...`; effect is next request. Rotation failure: keep the host disabled, issue a new enrollment through approved incident procedure, and do not copy another host's state/private key.

For upgrade, stop acquisition, wait for leases or let them expire, back up protected identity/key material per key policy, deploy a protocol-compatible binary, restart, and confirm registration/heartbeat plus one read-only identity job. Roll back only to a version satisfying Manager's minimum and all installed schema-v1 operations; never delete receipt state to force replay. Production readiness requires live enrollment, renewal, revoke, restart, filesystem-permission, and 50-agent tests on each target OS.

See [agent protocol](agent-protocol.md), [process safety](agent-process-safety.md), and [pgBackRest handlers](pgbackrest-agent-handlers.md).
