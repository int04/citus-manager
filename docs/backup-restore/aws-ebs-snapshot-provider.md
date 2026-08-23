# AWS EBS coordinated snapshot provider

## Decision

`AwsEbsSnapshotProvider` is the first production snapshot adapter. It uses EC2 `CreateSnapshots` once per
active-primary node so every included EBS volume on that instance belongs to one crash-consistent,
multi-volume set. It does not issue independent `CreateSnapshot` calls.

This provider is infrastructure control-plane code. A per-node EBS set is not, by itself, a recoverable
Citus cluster backup. The later cluster orchestrator must capture the coordinator and every mandatory
worker group while the verified Citus cluster-change block is active, then validate the complete set.

## Safety contract

- Disabled by default.
- Requires exact region and 12-digit AWS owner account configuration.
- Requires a typed `TargetProfiles` entry keyed by exact profile, cluster, Citus group, node, and EC2
  instance. Its complete required-volume/role mapping is authoritative; a request cannot omit WAL or
  tablespace coverage, change roles, or add another globally allowlisted volume. Global allowlists remain
  defense in depth.
- Requires an active-primary topology binding and PGDATA volume. WAL and tablespace volumes are explicit
  typed roles when present.
- Re-reads EC2 attachments immediately before create. Missing required volumes or attachment drift fails
  before mutation.
- Includes required root/data volumes. Only non-required root/data volumes are expressed through EC2's
  exclusion fields. More than 40 excluded data volumes fails because that is the EC2 API limit.
- Applies immutable managed-by, profile, cluster, run, request, consistency-group, Citus group/node,
  instance, full input-hash, and deterministic request-token tags to every snapshot.
- Accepts an acknowledgement only when the snapshot-to-volume mapping is exact, unique, owned by the
  expected account, and every mandatory tag matches.
- Describes and validates exact ownership again before status/delete. EC2 `InvalidSnapshot.NotFound` is
  resolved per requested snapshot ID and reported as already absent; AccessDenied and foreign-object errors
  are propagated rather than converted into uncertainty.
- Uses only the AWS SDK default credential chain (including instance roles). Access-key and secret-key
  values are not part of this provider's options, contracts, persistence, or logs.

## Idempotency limitation

EC2 `CreateSnapshots` does not expose a client-token parameter. Therefore the capability explicitly reports
`NativeCreateIdempotency = false` and `RequiresDurableCreateAttemptFence = true`.

The adapter derives one deterministic request token, looks it up before create, issues the mutating API call
at most once per provider lifetime, and after an uncertain result only looks up snapshots with that same token
and exact tags. `LookupCreateAsync` never creates. The cluster orchestrator must durably record the create
attempt before calling `CreateAsync`; after restart it must use lookup-only recovery and must not authorize a
new create for the same token.

## AWS API facts

- [CreateSnapshots API](https://docs.aws.amazon.com/AWSEC2/latest/APIReference/API_CreateSnapshots.html)
- [InstanceSpecification API](https://docs.aws.amazon.com/AWSEC2/latest/APIReference/API_InstanceSpecification.html)
- [Create multi-volume EBS snapshots](https://docs.aws.amazon.com/ebs/latest/userguide/ebs-create-snapshots.html)
- [DescribeSnapshots API](https://docs.aws.amazon.com/AWSEC2/latest/APIReference/API_DescribeSnapshots.html)
- [DeleteSnapshot API](https://docs.aws.amazon.com/AWSEC2/latest/APIReference/API_DeleteSnapshot.html)

No live AWS request is part of the unit-test suite. Test-environment enablement requires a real staging
account, IAM policy rehearsal, and a restore drill before the provider can be considered production-ready.

## Snapshot restore contract

`AwsEbsSnapshotRestoreProvider` restores only an immutable, signed, complete coordinated-snapshot set into
a different, explicitly network-isolated target cluster. It never selects the newest snapshot and never
reuses a source instance. Every clone binds the source snapshot, source volume, role, tablespace OID/location
hash, target instance, availability zone, device, source/target cluster, restore run, and profile into one
SHA-256 input hash.

AWS `CreateVolume` supports a client token, so clone creation is natively idempotent. The adapter also tags
the volume at creation and accepts lookup/readback only when all immutable tags, snapshot ID, account, region,
and availability zone match. AWS `AttachVolume` has no client token. The orchestrator therefore persists an
`AttachFenced` transition before the request and adopts an uncertain response only from exact `DescribeVolumes`
evidence for the same volume, instance, and device. Clone and attachment readiness use bounded polling and
bounded throttling retries (`RestorePollAttempts`, `RestorePollDelayMilliseconds`).

After all volumes attach, a typed agent boundary validates the exact PGDATA, WAL, and tablespace mappings and
starts each node isolated. No command or shell string is present in the contract. Address reconciliation and
the physical-restore validation workflow run only after the all-node storage barrier. Production traffic is
never released by snapshot restore; the existing explicit traffic-release control remains a separate step.

The production Agent path is `SnapshotValidateAndStartIsolated` (schema v1). It binds the immutable plan,
Manager Agent UUID, registered PostgreSQL Agent instance ID, cloud instance ID, exact clone/device/role list,
and expected storage hashes. The host executes only the configured physical-service wrapper verbs
`snapshot-validate-start-isolated` and `snapshot-observe-storage`. A durable Agent mutation fence is written
before the first verb; after Agent restart, only the observation verb can adopt exact evidence. Enable it with
`Backup:Snapshots:RestoreAgent:Enabled=true` and the Agent-side `AllowSnapshotRestore=true` only after the
wrapper, target/service allowlists, mTLS enrollment, and staging restore have been verified.

Cancellation before mutation becomes `Cancelled`. Cancellation, timeout, provider uncertainty, address drift,
or validation failure after the first durable mutation fence becomes `RecoveryRequired`, leaving the target
isolated for operator inspection.

AWS API facts used by restore:

- [CreateVolume and ClientToken](https://docs.aws.amazon.com/AWSEC2/latest/APIReference/API_CreateVolume.html)
- [EC2 request idempotency](https://docs.aws.amazon.com/ec2/latest/devguide/ec2-api-idempotency.html)
- [AttachVolume](https://docs.aws.amazon.com/AWSEC2/latest/APIReference/API_AttachVolume.html)
- [DescribeVolumes](https://docs.aws.amazon.com/AWSEC2/latest/APIReference/API_DescribeVolumes.html)
