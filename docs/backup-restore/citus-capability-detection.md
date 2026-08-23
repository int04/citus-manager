# Citus capability detection

`CitusCapabilityService` performs the read-only capability gate used by cluster inventory and backup preflight.
It treats the connected database, rather than a hard-coded Citus version, as the source of truth.

The scan collects PostgreSQL's numeric/server version, the installed Citus extension version, registered node
metadata, MX/metadata-worker state, the current cluster-change block state, and direct node reachability. The
snapshot is stored on a backup run so later orchestration can explain why a physical engine was enabled or
blocked.

## Safety properties

- Required functions are resolved by exact signature with `to_regprocedure` and verified as members of the
  `citus` extension through `pg_proc`/`pg_depend`. A same-named function on `search_path` is not sufficient.
- Discovery never invokes `citus_create_restore_point`, `citus_cluster_changes_block`,
  `citus_cluster_changes_unblock`, topology mutators, or `citus_check_cluster_node_health`.
- The block-status function is invoked only after its exact zero-argument signature is found. It is the
  read-only monitoring operation defined for this purpose.
- Reachability runs one bounded `SELECT 1` against each unique registered endpoint: O(N) connections for N
  nodes. It does not use the pairwise Citus health function, whose connection cost can be O(N²).
- Missing signatures, unknown versions, unreadable block state, inactive/unsynchronized nodes, and unreachable
  nodes produce explicit blockers. Coordinated snapshot support therefore fails closed.
- Probe errors exposed through API or persisted capability snapshots are generic (`unreachable`) and never
  contain connection exception text, credentials, or connection strings.

This issue only inventories capabilities. It does not discover physical PostgreSQL instance identity, map
replication groups to agents, acquire a cluster-change block, create a restore point, or perform backup/restore
actions.
