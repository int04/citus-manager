# Backup agent PostgreSQL identity (v1)

`BR-0304` adds the agent handler/runtime library for the read-only `DiscoverPostgresIdentity`
operation. `CitusManager.Agent` is not yet a runnable enrollment/long-poll host executable; that host
must integrate this runtime before deployment. This issue does not install pgBackRest, PostgreSQL
service control, restore, snapshot, or arbitrary process execution.

## Safety boundary

- The agent accepts only schema version 1 and the exact `DiscoverPostgresIdentity` operation.
- An acquired job must match the configured agent ID, local instance ID, SHA-256 data-directory
  binding, nonce, expiry, lease, and idempotency key before the first database query.
- Each configured connection must resolve to loopback (`localhost`, `127.0.0.1`, `::1`) or an
  absolute local Unix-domain socket directory. Multi-host connection strings are rejected.
- The PostgreSQL probe starts a repeatable-read, read-only transaction and uses fixed SQL only.
- Durable receipts return the same successful outcome after agent restart without querying again.
- Manager waits use job-scoped completion notifications plus durable initial/final reads. There is no
  per-node timer polling loop; each wait performs at most two job-state queries.
- Results contain hashes for the data directory and tablespace locations. They never contain raw
  paths, connection strings, passwords, PostgreSQL configuration, or provider diagnostics.
- The manager validates the exact result shape against the enrolled instance and stores only an
  accepted result plus discovery freshness. Identity replacement requires explicit re-registration.

## Manager selection

`Backup:PhysicalIdentity:UseAgents` is `false` by default, preserving the direct read-only adapter.
When explicitly enabled, each Citus endpoint must map by exact normalized host and port to exactly
one non-revoked enrolled agent instance with `PostgreSqlIdentityRead`. Missing or ambiguous mappings
fail closed; the manager does not silently fall back to direct SQL.

Example manager configuration:

```json
{
  "Backup": {
    "PhysicalIdentity": {
      "UseAgents": true,
      "AgentResultTimeoutSeconds": 30
    }
  }
}
```

The local agent configuration must protect its connection strings and durable receipt file with
host filesystem permissions. Those values are agent-local secrets and are never submitted to the
manager.
