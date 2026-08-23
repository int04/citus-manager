# Explicit traffic release runbook

Traffic release is an `IMPACT` operation and is disabled by default. Citus Manager never releases traffic from a worker, scheduler, startup recovery path, or successful restore/validation callback. The restored target remains network isolated until an Admin completes the two-step API/UI action.

## Preconditions

Verify read-only evidence before preparing a challenge:

- the physical restore run is `Succeeded` at `ValidationPassed`;
- every target node is promoted and reached the common recovery barrier;
- network isolation is still acknowledged and `TrafficReleased=false`;
- BR-0604 address reconciliation and BR-0605 validation reports are successful, immutable, hash-bound, and fresh;
- the enabled target cluster and exact target endpoint set match the frozen restore plan;
- no target endpoint equals a source-production endpoint;
- every target hostname is explicitly listed in `Backup:TrafficRelease:AllowedEndpointHosts`.

For an explicitly planned same-cluster overwrite, `Backup:TrafficRelease:AllowSameClusterOverwrite` must also be enabled, the run must retain its destructive-action acknowledgement, and every target endpoint must equal the corresponding source endpoint for the same Citus group. Cross-node aliases and partial endpoint reuse are rejected. Cross-cluster restores reject every target endpoint that aliases any source-production endpoint.

Enable `Backup:TrafficRelease:Enabled` only after registering a typed `ITrafficReleaseAdapter` whose provider and endpoint identifiers come exclusively from allowlisted configuration. The built-in adapter is deliberately disabled and cannot run a command, script, or arbitrary URL. Manual evidence mode is a separate, stronger opt-in and must not be used merely to flip the database flag.

## Checkpoint 1 — prepare

As Admin, use the restore page action or POST the target-cluster-scoped `.../traffic-release/prepare` endpoint. The server returns a cryptographically random short-lived challenge once. Only its hash is stored. It is bound to the restore run, target cluster, release id, restore-plan hash, address/validation input hashes, actor, expiry, mode, and current endpoint-set hash.

Abort if any scope, endpoint, validation timestamp, or displayed release id is unexpected. An active challenge is never re-shown; let it expire before explicitly preparing another one.

## Checkpoint 2 — confirm

Type the exact phrase shown by the UI. Confirmation atomically consumes the challenge and records an immutable release intent before the adapter can mutate external routing. The adapter must apply idempotently with that release id and then read back the external state.

Pass criteria: readback returns the same release id, a sanitized provider reference, and immutable evidence SHA-256. Only then does Citus Manager set `TrafficReleased=true`, `CurrentPhase=TrafficReleased`, and a release timestamp/version.

Abort criteria: expired/replayed challenge, wrong actor, endpoint drift, stale evidence, lost cluster lease, disabled adapter, timeout, partial apply, or failed readback. All leave `TrafficReleased=false` and the target isolated.

## Uncertain outcome / forward recovery

Do not generate a new routing mutation and do not automate rollback. The run enters `TrafficReleaseRecoveryRequired`. After an operator establishes external state, use the explicit verify endpoint with the same immutable release id. This performs readback only; it never calls apply again. If readback is still inconclusive, preserve isolation and escalate to the routing-provider owner.

Readback-only adoption remains available after the original validation freshness window expires: the system verifies the already-recorded release id, immutable plan/address/validation/endpoint hashes, current run and endpoint identity, and absence of a conflicting intent. Expired validation can never authorize a new apply or challenge.

Manual mode requires its own config opt-in, the exact `I VERIFIED EXTERNAL TRAFFIC RELEASE <release-id>` phrase, a sanitized operator evidence reference, and an evidence SHA-256. Manual evidence must point to an independently verified change record; it is not a substitute for provider readback.

The sanitized GET status endpoint may be used for audit/polling. Challenge plaintext, credentials, arbitrary URLs, commands, scripts, and raw adapter responses must never enter logs or audit detail.
