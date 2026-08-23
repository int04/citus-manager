# Citus physical topology snapshot v2

`GET /api/clusters/{clusterId}/physical-topology` performs a read-only, fail-closed inventory of the
physical PostgreSQL replication groups registered in Citus metadata. It does not enroll agents, run
backup tools, mutate Citus metadata, or perform PostgreSQL recovery actions.

For every Citus group the collector requires exactly one active node whose registered role is
`primary`. Active `secondary`/`standby` registrations are classified as standby candidates. The
identity boundary returns the bound Citus node/group/endpoint, PostgreSQL system identifier,
checkpoint timeline, PostgreSQL major, recovery state, stable instance identifier, and tablespaces.
The result is rejected when a binding is wrong, mandatory identity is missing, a primary is actually
in recovery, a standby is not in recovery, replicas in one group have different system identifiers,
or one system identifier is ambiguously assigned to multiple groups.

The current production identity adapter connects directly to each registered endpoint and executes
only `pg_control_system()`, `pg_control_checkpoint()`, `pg_is_in_recovery()`, and a `pg_tablespace`
inventory. It is deliberately behind `IPostgresPhysicalIdentitySource`; BR-0303/BR-0304 can replace
it with authenticated agent results without weakening validation. Operators must grant the manager's
database role only the read privileges needed by these functions/catalogs. Connection and privilege
failures return a sanitized error and block physical orchestration.

The v2 fingerprint includes Citus group/node/role/endpoint, instance ID, system identifier, timeline,
PostgreSQL major, and tablespace identity. It intentionally excludes capture/observation timestamps,
reachability, replication lag, and other transient health state. Therefore health sampling does not
invalidate an immutable recovery plan, while failover, instance replacement, endpoint reassignment,
or tablespace changes do.
