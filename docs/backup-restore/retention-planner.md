# Cluster-aware physical retention

BR-0802 treats retention as a dependency-graph operation, never an age-only delete. A recovery point owns exact
node backup-set bindings and WAL evidence; differential/incremental parents are included transitively. Every retained
point, active restore/drill, pin, and legal hold contributes to the keep closure.

The default repository mode is `ExternalRetention`. In that mode the manager only reconciles inventory drift: a point
with a missing backup set, ancestry member, WAL evidence, or valid manifest becomes `Expired`/`Invalid`; no repository
mutation occurs. Evidence and a sanitized audit event are preserved.

Plan and execution requests never supply dependency inventory. The optional client fingerprint is comparison-only.
The manager always collects fresh typed `pgbackrest info` from the exact bound agent, verifies provider ancestry (`prior`),
PostgreSQL identity, group/repository/stanza, and performs an exact repository lookup for every retained WAL object.
Archive start/stop ranges are descriptive only and never prove that a required WAL file still exists. Both planning and
post-expire readback reject more than 100 distinct WAL lookups per stanza so an operator must split/revise policy safely.

Manager expiration requires all of these gates:

1. Repository profile and immutable policy both say `ManagerControlled`.
2. `Backup:Retention:ManagerControlledExpirationEnabled` and the agent's `AllowPgBackRestExpire` are explicitly enabled.
3. A dry-run plan has no blockers and still matches its topology/inventory fingerprint.
4. Two distinct administrators approve the short-lived immutable plan; the requester cannot approve it.
5. No active operation or repository/stanza execution lease conflicts.
6. The agent receives only exact stanza/set IDs, plan hash, inventory fingerprint, and authorization binding.
7. `pgbackrest info` readback proves expired sets absent and every retained backup/WAL dependency still present.

Cancellation before the durable mutation fence is safe. Cancellation, process loss, or ambiguous readback after the
fence produces `RecoveryRequired`; retry must reconcile the exact provider inventory and never blindly rerun expire.
An `Executing` fenced plan adopts the same durable agent idempotency keys after manager restart. Repository/stanza leases
renew with compare-and-swap ownership; an unexpired foreign lease blocks, while an expired lease can be reclaimed. A
`RecoveryRequired` plan needs the explicit reconcile-resume API and a new exact inventory fingerprint before adoption.
Pins and legal holds are versioned and audited. A legal hold is never bypassed by execution; releasing any protection
requires a separate admin action, reason, and optimistic-concurrency version.
