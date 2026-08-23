using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using CitusManager.Services.Manifests;
using CitusManager.Services.Snapshots;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class CoordinatedSnapshotOrchestratorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-08-23T00:00:00Z");
    private static readonly Guid RunId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ClusterId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ProfileId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public void Typed_snapshot_manifest_round_trips_exact_multi_volume_mapping()
    {
        var codec = Codec();
        var written = codec.Writer.Write(Manifest());
        var parsed = codec.Reader.Read(written.CanonicalBytes);

        var node = Assert.Single(parsed.RecoverySet.SnapshotNodes!);
        Assert.Empty(parsed.RecoverySet.Nodes);
        Assert.Equal(4, node.Volumes.Count);
        Assert.Collection(node.Volumes,
            x => AssertVolume(x, "vol-data", "snap-data", false, "PgData"),
            x => AssertVolume(x, "vol-root", "snap-root", true, "Root"),
            x => AssertVolume(x, "vol-ts", "snap-ts", false, "Tablespace"),
            x => AssertVolume(x, "vol-wal", "snap-wal", false, "Wal"));
        Assert.Equal(written.CanonicalBytes, codec.Writer.Write(parsed).CanonicalBytes);
    }

    [Fact]
    public void Partial_snapshot_group_coverage_is_rejected()
    {
        var manifest = Manifest() with
        {
            RecoverySet = Manifest().RecoverySet with
            {
                MandatoryGroupCount = 2,
                CoveredGroupCount = 2,
                Complete = true
            }
        };

        Assert.Throws<ManifestIntegrityException>(() => Codec().Writer.Write(manifest));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Duplicate_volume_or_snapshot_identity_is_rejected(bool duplicateVolume)
    {
        var manifest = Manifest();
        var node = Assert.Single(manifest.RecoverySet.SnapshotNodes!);
        var volumes = node.Volumes.ToArray();
        volumes[1] = duplicateVolume
            ? volumes[1] with { VolumeId = volumes[0].VolumeId }
            : volumes[1] with { SnapshotId = volumes[0].SnapshotId };
        manifest = manifest with
        {
            RecoverySet = manifest.RecoverySet with
            {
                SnapshotNodes = [node with { Volumes = volumes }]
            }
        };

        Assert.Throws<ManifestIntegrityException>(() => Codec().Writer.Write(manifest));
    }

    [Fact]
    public void Target_requires_pgdata_wal_root_and_tablespace_roles()
    {
        var node = TopologyNode(withTablespace: true);
        var valid = TargetWithTablespaces(
            [new SnapshotTablespaceBinding(16_384,
                CoordinatedSnapshotOrchestrator.TablespaceLocationHash("sha256:path"))],
            ("vol-data", SnapshotVolumeRole.PgData),
            ("vol-wal", SnapshotVolumeRole.Wal),
            ("vol-root", SnapshotVolumeRole.Root),
            ("vol-ts", SnapshotVolumeRole.Tablespace));

        CoordinatedSnapshotOrchestrator.ValidateVolumeRoles(valid, node);

        foreach (var omitted in Enum.GetValues<SnapshotVolumeRole>())
        {
            var kept = valid.RequiredVolumes
                .Where(x => !x.Roles.Contains(omitted))
                .Select(x => (x.VolumeId, x.Roles.Single())).ToArray();
            var incomplete = TargetWithTablespaces([], kept);
            Assert.Throws<InvalidOperationException>(() =>
                CoordinatedSnapshotOrchestrator.ValidateVolumeRoles(incomplete, node));
        }
    }

    [Fact]
    public void Target_without_tablespaces_does_not_require_tablespace_volume()
    {
        var target = Target(
            ("vol-data", SnapshotVolumeRole.PgData),
            ("vol-wal", SnapshotVolumeRole.Wal),
            ("vol-root", SnapshotVolumeRole.Root));

        CoordinatedSnapshotOrchestrator.ValidateVolumeRoles(target, TopologyNode(withTablespace: false));
    }

    [Fact]
    public void One_tablespace_requires_exact_oid_and_location_hash_mapping()
    {
        const string location = "/pg/tablespaces/customer";
        var node = TopologyNode(new PostgresTablespaceIdentity(16_384, "customer", location));
        var target = TargetWithTablespaces(
            [new(16_384, CoordinatedSnapshotOrchestrator.TablespaceLocationHash(location))],
            ("vol-data", SnapshotVolumeRole.PgData), ("vol-wal", SnapshotVolumeRole.Wal),
            ("vol-root", SnapshotVolumeRole.Root), ("vol-ts", SnapshotVolumeRole.Tablespace));

        CoordinatedSnapshotOrchestrator.ValidateVolumeRoles(target, node);
    }

    [Fact]
    public void Many_tablespaces_accept_distinct_exact_mappings()
    {
        var first = new PostgresTablespaceIdentity(16_384, "one", "/pg/ts/one");
        var second = new PostgresTablespaceIdentity(16_385, "two", "/pg/ts/two");
        var target = TargetMappedVolumes(
            ("vol-data", SnapshotVolumeRole.PgData, []),
            ("vol-wal", SnapshotVolumeRole.Wal, []),
            ("vol-root", SnapshotVolumeRole.Root, []),
            ("vol-ts-1", SnapshotVolumeRole.Tablespace,
                [Binding(first)]),
            ("vol-ts-2", SnapshotVolumeRole.Tablespace,
                [Binding(second)]));

        CoordinatedSnapshotOrchestrator.ValidateVolumeRoles(target, TopologyNode(first, second));
    }

    [Fact]
    public void Shared_tablespace_volume_accepts_multiple_exact_mappings()
    {
        var first = new PostgresTablespaceIdentity(16_384, "one", "/pg/shared/one");
        var second = new PostgresTablespaceIdentity(16_385, "two", "/pg/shared/two");
        var target = TargetMappedVolumes(
            ("vol-data", SnapshotVolumeRole.PgData, []),
            ("vol-wal", SnapshotVolumeRole.Wal, []),
            ("vol-root", SnapshotVolumeRole.Root, []),
            ("vol-ts-shared", SnapshotVolumeRole.Tablespace, [Binding(first), Binding(second)]));

        CoordinatedSnapshotOrchestrator.ValidateVolumeRoles(target, TopologyNode(first, second));
    }

    [Theory]
    [InlineData("omitted")]
    [InlineData("swapped")]
    [InlineData("location-drift")]
    public void Tablespace_mapping_omission_swap_or_location_drift_is_rejected(string mode)
    {
        var first = new PostgresTablespaceIdentity(16_384, "one", "/pg/ts/one");
        var second = new PostgresTablespaceIdentity(16_385, "two", "/pg/ts/two");
        var mappings = mode switch
        {
            "omitted" => new[] { Binding(first) },
            "swapped" => new[]
            {
                new SnapshotTablespaceBinding(first.Oid, Binding(second).LocationHash),
                new SnapshotTablespaceBinding(second.Oid, Binding(first).LocationHash)
            },
            _ => new[]
            {
                Binding(first),
                new SnapshotTablespaceBinding(second.Oid,
                    CoordinatedSnapshotOrchestrator.TablespaceLocationHash("/pg/ts/drifted"))
            }
        };
        var target = TargetWithTablespaces(mappings,
            ("vol-data", SnapshotVolumeRole.PgData), ("vol-wal", SnapshotVolumeRole.Wal),
            ("vol-root", SnapshotVolumeRole.Root), ("vol-ts", SnapshotVolumeRole.Tablespace));

        Assert.Throws<InvalidOperationException>(() =>
            CoordinatedSnapshotOrchestrator.ValidateVolumeRoles(target, TopologyNode(first, second)));
    }

    [Fact]
    public async Task Durable_fenced_adoption_uses_lookup_and_never_calls_create()
    {
        await using var db = Db();
        var prepared = Prepared();
        var attempt = new SnapshotCreateAttempt
        {
            SnapshotOrchestrationRunId = Guid.NewGuid(),
            CitusGroupId = 0,
            CitusNodeId = 10,
            RequestId = prepared.Request.RequestId,
            ConsistencyGroupId = prepared.Request.ConsistencyGroupId,
            RequestToken = prepared.RequestToken,
            InputHash = prepared.InputHash,
            PreparedJson = JsonSerializer.Serialize(prepared, JsonOptions),
            PreparedAt = Now.AddSeconds(-2),
            CreateAttemptFencedAt = Now.AddSeconds(-1),
            Phase = SnapshotCreateAttemptPhase.CreateAttemptFenced
        };
        db.SnapshotCreateAttempts.Add(attempt);
        await db.SaveChangesAsync();
        var provider = new RecordingProvider { LookupResult = Acknowledgement(prepared) };
        var orchestrator = Orchestrator(db);

        var adopted = await orchestrator.AdoptOneAsync(attempt, provider, CancellationToken.None);

        Assert.Equal(0, provider.CreateCalls);
        Assert.Equal(1, provider.LookupCalls);
        Assert.Equal(0, provider.InspectCalls);
        Assert.Equal(SnapshotCreateAttemptPhase.Acknowledged, adopted.Phase);
        Assert.NotNull(adopted.AcknowledgementJson);
    }

    [Fact]
    public async Task Empty_fenced_adoption_stays_fail_closed_and_never_calls_create()
    {
        await using var db = Db();
        var prepared = Prepared();
        var attempt = new SnapshotCreateAttempt
        {
            SnapshotOrchestrationRunId = Guid.NewGuid(), CitusGroupId = 0, CitusNodeId = 10,
            RequestId = prepared.Request.RequestId, ConsistencyGroupId = prepared.Request.ConsistencyGroupId,
            RequestToken = prepared.RequestToken, InputHash = prepared.InputHash,
            PreparedJson = JsonSerializer.Serialize(prepared, JsonOptions), PreparedAt = Now.AddSeconds(-2),
            CreateAttemptFencedAt = Now.AddSeconds(-1), Phase = SnapshotCreateAttemptPhase.CreateAttemptFenced
        };
        db.SnapshotCreateAttempts.Add(attempt);
        await db.SaveChangesAsync();
        var provider = new RecordingProvider
        {
            Observation = new(prepared.RequestToken, false, Now, [], "not visible")
        };

        var adopted = await Orchestrator(db).AdoptOneAsync(attempt, provider, CancellationToken.None);

        Assert.Equal(0, provider.CreateCalls);
        Assert.Equal(1, provider.LookupCalls);
        Assert.Equal(1, provider.InspectCalls);
        Assert.Equal(SnapshotCreateAttemptPhase.Incomplete, adopted.Phase);
    }

    [Fact]
    public async Task Exact_owned_deletion_result_is_durably_terminal()
    {
        await using var db = Db();
        var (state, attempt, prepared, ack) = await CleanupAttempt(db, acknowledged: true);
        var provider = new RecordingProvider
        {
            DeleteResult = new(Now, [ack.Snapshots[0].SnapshotId], [ack.Snapshots[1].SnapshotId], [])
        };

        await Orchestrator(db).CleanupIncompleteAsync(state.Id, provider);

        Assert.Equal(SnapshotCreateAttemptPhase.Deleted, attempt.Phase);
        var evidence = JsonSerializer.Deserialize<SnapshotDeleteResult>(attempt.ObservationJson!, JsonOptions)!;
        Assert.Empty(evidence.UncertainSnapshotIds);
        Assert.Equal(ack.Snapshots.Select(x => x.SnapshotId).Order(),
            evidence.DeletedSnapshotIds.Concat(evidence.AlreadyAbsentSnapshotIds).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Partial_or_uncertain_deletion_remains_durable_orphan_evidence(bool uncertain)
    {
        await using var db = Db();
        var (state, attempt, _, ack) = await CleanupAttempt(db, acknowledged: true);
        var result = uncertain
            ? new SnapshotDeleteResult(Now, [ack.Snapshots[0].SnapshotId], [], [ack.Snapshots[1].SnapshotId])
            : new SnapshotDeleteResult(Now, [ack.Snapshots[0].SnapshotId], [], []);
        var provider = new RecordingProvider { DeleteResult = result };

        await Orchestrator(db).CleanupIncompleteAsync(state.Id, provider);

        Assert.Equal(SnapshotCreateAttemptPhase.Uncertain, attempt.Phase);
        Assert.NotNull(attempt.ObservationJson);
        var durableAck = JsonSerializer.Deserialize<SnapshotCreateAcknowledgement>(
            attempt.AcknowledgementJson!, JsonOptions)!;
        Assert.Contains(durableAck.Snapshots, x => x.SnapshotId == ack.Snapshots[1].SnapshotId);
        if (uncertain)
            Assert.Contains(ack.Snapshots[1].SnapshotId, attempt.ObservationJson, StringComparison.Ordinal);
        Assert.Equal("SNAPSHOT_CLEANUP_ORPHAN_UNCERTAIN", attempt.SafeError);
    }

    [Fact]
    public async Task Persisted_cleanup_error_redacts_raw_secret_and_host_path()
    {
        await using var db = Db();
        var (state, attempt, _, _) = await CleanupAttempt(db, acknowledged: true);
        var provider = new RecordingProvider
        {
            DeleteException = new InvalidOperationException(
                "Access denied for secret-password at /var/lib/postgresql/18/main")
        };

        await Orchestrator(db).CleanupIncompleteAsync(state.Id, provider);

        Assert.Equal(SnapshotCreateAttemptPhase.Uncertain, attempt.Phase);
        Assert.DoesNotContain("secret-password", attempt.SafeError, StringComparison.Ordinal);
        Assert.DoesNotContain("/var/lib/postgresql", attempt.SafeError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SnapshotBlockPhase.Inactive, true)]
    [InlineData(SnapshotBlockPhase.Uncertain, false)]
    public async Task Terminal_status_reports_block_inactive_only_from_durable_proof(
        SnapshotBlockPhase blockPhase, bool expectedInactive)
    {
        await using var db = Db();
        var state = new SnapshotOrchestrationRun
        {
            BackupRunId = RunId, ClusterId = ClusterId, ProviderProfileId = ProfileId,
            Provider = "test", TopologyFingerprint = "sha256:" + new string('a', 64),
            PlanJson = "{}", PlanInputHash = new string('b', 64),
            Phase = expectedInactive ? SnapshotOrchestrationPhase.SnapshotSetValidated : SnapshotOrchestrationPhase.BlockReleaseUncertain,
            StartedAt = Now.AddMinutes(-1), HeartbeatAt = Now
        };
        db.SnapshotOrchestrationRuns.Add(state);
        db.SnapshotBlockOperations.Add(new SnapshotBlockOperation
        {
            ClusterId = ClusterId, RunId = RunId, OwnerInstanceId = "test", InputHash = new string('c', 64),
            Phase = blockPhase, TimeoutMilliseconds = 60_000, HeartbeatAt = Now,
            DeadlineAt = Now.AddMinutes(1), StartedAt = Now.AddSeconds(-10),
            CompletedAt = expectedInactive ? Now : null
        });
        await db.SaveChangesAsync();

        var status = await Orchestrator(db).StatusAsync(RunId, CancellationToken.None);

        Assert.Equal(expectedInactive, status.BlockProvenInactive);
        Assert.Equal(expectedInactive, status.Restorable);
    }

    [Theory]
    [InlineData("block")]
    [InlineData("create")]
    [InlineData("ack")]
    public async Task Cancellation_at_block_create_or_ack_boundary_proves_durable_and_live_inactive(string boundary)
    {
        await using var db = Db();
        using var cancellation = new CancellationTokenSource();
        var topology = SnapshotTopology();
        var profile = new SnapshotProviderProfile
        {
            Id = ProfileId, Name = "test", Provider = "test", IsEnabled = true
        };
        var cluster = new ClusterProfile
        {
            Id = ClusterId, Name = "cluster", Host = "db", Database = "app",
            CitusVersion = "14.2.0", IsEnabled = true
        };
        var policy = new ClusterBackupPolicy
        {
            Cluster = cluster, ClusterId = cluster.Id, Engine = BackupEngine.CoordinatedSnapshot,
            IsEnabled = true, SnapshotProviderProfile = profile, SnapshotProviderProfileId = profile.Id,
            SnapshotBlockTimeoutMs = 60_000, SnapshotCreateSafetyMarginMs = 10_000
        };
        var run = new BackupRun
        {
            Id = RunId, Cluster = cluster, ClusterId = cluster.Id, Policy = policy, PolicyId = policy.Id,
            Engine = BackupEngine.CoordinatedSnapshot, Status = BackupRunStatus.Running,
            PolicySnapshotJson = "{}", RequestedBy = Guid.NewGuid()
        };
        db.AddRange(cluster, profile, policy, run);
        await db.SaveChangesAsync();
        var provider = new BoundaryProvider(boundary, cancellation);
        var block = new BoundaryBlockService(db, boundary, cancellation);
        var target = Target(
            ("vol-data", SnapshotVolumeRole.PgData), ("vol-wal", SnapshotVolumeRole.Wal),
            ("vol-root", SnapshotVolumeRole.Root));
        var orchestrator = new CoordinatedSnapshotOrchestrator(db,
            new StaticTopologyService(topology), new SnapshotProviderFactory([provider]),
            new SnapshotTargetProfileSourceFactory([new StaticTargetSource(target)]), block,
            null!, null!, null!, null!, new TestLeases(),
            Options.Create(new CitusClusterChangesBlockOptions
            {
                BlockTimeoutMilliseconds = 60_000, SnapshotAcknowledgementBudgetMilliseconds = 30_000,
                SafetyMarginMilliseconds = 10_000, CleanupTimeoutSeconds = 5
            }), Options.Create(new CoordinatedSnapshotOptions { CleanupTimeoutSeconds = 5 }), TimeProvider.System,
            new PermissiveRecoveryFeatureGate());

        await Assert.ThrowsAnyAsync<Exception>(() => orchestrator.ExecuteAsync(run.Id, cancellation.Token));

        db.ChangeTracker.Clear();
        var durable = await db.SnapshotBlockOperations.SingleAsync(x => x.RunId == run.Id);
        Assert.Equal(SnapshotBlockPhase.Inactive, durable.Phase);
        Assert.NotNull(durable.CompletedAt);
        Assert.True((await block.StatusAsync(cluster.Id, CancellationToken.None)).IsInactive);
        Assert.Equal(1, block.ReleaseCalls);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static ManifestV2 Manifest()
    {
        var empty = JsonDocument.Parse("{}").RootElement.Clone();
        var snapshot = new ManifestSnapshotNode
        {
            CitusGroupId = 0, LogicalRole = "coordinator", SourceNodeId = 10,
            SystemIdentifier = "7440000000000000000", TimelineId = 1, PostgresMajor = 18,
            Provider = "AwsEbs", ProviderAccountId = "123456789012", ProviderRegion = "us-east-1",
            ProviderInstanceId = "i-0123456789abcdef0", ProviderRequestId = "request-1",
            RequestToken = "cm-request-token", InputHash = new string('a', 64),
            ConsistencyGroupId = "cm-consistency-0",
            Volumes =
            [
                Volume("vol-data", "/dev/sdf", "snap-data", false, "PgData"),
                Volume("vol-root", "/dev/sda1", "snap-root", true, "Root"),
                Volume("vol-ts", "/dev/sdh", "snap-ts", false, "Tablespace"),
                Volume("vol-wal", "/dev/sdg", "snap-wal", false, "Wal")
            ]
        };
        return new ManifestV2
        {
            Format = "citus-manager-backup", FormatVersion = 2, BackupId = RunId,
            OperationKind = "CoordinatedSnapshot", Engine = "CoordinatedSnapshot",
            ConsistencyClass = "ClusterChangeBlockedSnapshot", CreatedAt = Now,
            Cluster = new()
            {
                ClusterId = ClusterId, Name = "cluster", PostgresMajor = 18, CitusVersion = "14.2.0",
                DatabaseName = "app", TopologyFingerprint = "sha256:" + new string('b', 64),
                TopologySnapshot = new() { Coordinator = empty, Nodes = [empty], DistributedTables = [], ReferenceTables = [], ColocationGroups = [] }
            },
            RecoverySet = new() { MandatoryGroupCount = 1, CoveredGroupCount = 1, Complete = true, Nodes = [], SnapshotNodes = [snapshot] },
            Artifacts = [],
            Validation = new() { PreflightPassed = true, WalCoveragePassed = true, ArtifactValidationPassed = true },
            Compatibility = new() { PhysicalRestoreRequiresSamePostgresMajor = true, RequiredPostgresMajor = 18, RequiredCitusVersion = "14.2.0", RequiredAgentMinimumVersion = "0.0.0" },
            Security = new() { ManifestKeyId = "test-key", ManifestKeyVersion = 1, ContainsSecrets = false },
            Signature = new() { Algorithm = "HMAC-SHA256", Value = string.Empty }
        };
    }

    private static ManifestSnapshotVolume Volume(string volume, string device, string snapshot, bool root, string role) =>
        new() { VolumeId = volume, DeviceName = device, SnapshotId = snapshot, IsRoot = root, Roles = [role], Tablespaces = [] };

    private static void AssertVolume(ManifestSnapshotVolume value, string volume, string snapshot, bool root, string role)
    {
        Assert.Equal(volume, value.VolumeId); Assert.Equal(snapshot, value.SnapshotId);
        Assert.Equal(root, value.IsRoot); Assert.Equal([role], value.Roles);
    }

    private static (ManifestV2Writer Writer, ManifestV2Reader Reader) Codec()
    {
        var resolver = new KeyResolver();
        return (new(resolver), new(resolver));
    }

    private static SnapshotConfiguredNodeTarget Target(params (string Volume, SnapshotVolumeRole Role)[] volumes) =>
        new(ProfileId, ClusterId, 0, 10, "i-0123456789abcdef0",
            volumes.Select(x => new SnapshotRequiredVolume(x.Volume, [x.Role])).ToArray());

    private static SnapshotConfiguredNodeTarget TargetWithTablespaces(
        IReadOnlyList<SnapshotTablespaceBinding> tablespaces,
        params (string Volume, SnapshotVolumeRole Role)[] volumes) =>
        new(ProfileId, ClusterId, 0, 10, "i-0123456789abcdef0", volumes.Select(x =>
            new SnapshotRequiredVolume(x.Volume, [x.Role])
            {
                Tablespaces = x.Role == SnapshotVolumeRole.Tablespace ? tablespaces : []
            }).ToArray());

    private static SnapshotConfiguredNodeTarget TargetMappedVolumes(
        params (string Volume, SnapshotVolumeRole Role, SnapshotTablespaceBinding[] Tablespaces)[] volumes) =>
        new(ProfileId, ClusterId, 0, 10, "i-0123456789abcdef0", volumes.Select(x =>
            new SnapshotRequiredVolume(x.Volume, [x.Role]) { Tablespaces = x.Tablespaces }).ToArray());

    private static SnapshotTablespaceBinding Binding(PostgresTablespaceIdentity value) =>
        new(value.Oid, CoordinatedSnapshotOrchestrator.TablespaceLocationHash(value.Location));

    private static PhysicalTopologyNode TopologyNode(bool withTablespace) =>
        new(10, 0, "db", 5432, "primary", PhysicalNodeCandidateKind.ActivePrimary,
            "postgres:7440000000000000000", "7440000000000000000", 1, 18,
            withTablespace ? [new PostgresTablespaceIdentity(16_384, "ts", "sha256:path")] : [],
            Now, null);

    private static PhysicalTopologyNode TopologyNode(params PostgresTablespaceIdentity[] tablespaces) =>
        new(10, 0, "db", 5432, "primary", PhysicalNodeCandidateKind.ActivePrimary,
            "postgres:7440000000000000000", "7440000000000000000", 1, 18,
            tablespaces, Now, null);

    private static SnapshotPrepareResult Prepared()
    {
        var request = new SnapshotPrepareRequest(ProfileId, RunId, Guid.Parse("44444444-4444-4444-4444-444444444444"),
            "cm-consistency-0", new(ClusterId, 0, 10, true, "i-0123456789abcdef0",
                [new("vol-data", [SnapshotVolumeRole.PgData]), new("vol-wal", [SnapshotVolumeRole.Wal])]));
        return new("test", "us-east-1", "123456789012", SnapshotProviderRules.CreateRequestToken(request),
            SnapshotProviderRules.CreateInputHash(request), request,
            [new("vol-data", "/dev/sdf", false, [SnapshotVolumeRole.PgData]),
             new("vol-wal", "/dev/sdg", false, [SnapshotVolumeRole.Wal])], [], true);
    }

    private static SnapshotCreateAcknowledgement Acknowledgement(SnapshotPrepareResult prepared) =>
        new("test", "provider-request", prepared.RequestToken, prepared.InputHash,
            prepared.Request.ProfileId, prepared.Request.Node.ClusterId, prepared.Request.RunId,
            prepared.Request.RequestId, prepared.Request.Node.CitusGroupId, prepared.Request.Node.NodeId,
            prepared.Request.ConsistencyGroupId, prepared.Request.Node.ProviderInstanceId,
            prepared.Region, prepared.OwnerAccountId, Now,
            prepared.RequiredVolumes.Select(x => new SnapshotVolumeAcknowledgement(x.VolumeId,
                "snap-" + x.VolumeId, SnapshotSetStatus.Pending)).ToArray());

    private static async Task<(SnapshotOrchestrationRun State, SnapshotCreateAttempt Attempt,
        SnapshotPrepareResult Prepared, SnapshotCreateAcknowledgement Acknowledgement)> CleanupAttempt(
        ControlDbContext db, bool acknowledged)
    {
        var prepared = Prepared();
        var acknowledgement = Acknowledgement(prepared);
        var state = new SnapshotOrchestrationRun
        {
            BackupRunId = Guid.NewGuid(), ClusterId = ClusterId, ProviderProfileId = ProfileId,
            Provider = "test", TopologyFingerprint = "sha256:" + new string('d', 64),
            PlanJson = "{}", PlanInputHash = new string('e', 64), StartedAt = Now, HeartbeatAt = Now
        };
        var attempt = new SnapshotCreateAttempt
        {
            SnapshotOrchestrationRun = state, CitusGroupId = 0, CitusNodeId = 10,
            RequestId = prepared.Request.RequestId, ConsistencyGroupId = prepared.Request.ConsistencyGroupId,
            RequestToken = prepared.RequestToken, InputHash = prepared.InputHash,
            PreparedJson = JsonSerializer.Serialize(prepared, JsonOptions), PreparedAt = Now,
            CreateAttemptFencedAt = Now, Phase = acknowledged
                ? SnapshotCreateAttemptPhase.Acknowledged : SnapshotCreateAttemptPhase.CreateAttemptFenced,
            AcknowledgementJson = acknowledged ? JsonSerializer.Serialize(acknowledgement, JsonOptions) : null,
            AcknowledgedAt = acknowledged ? Now : null
        };
        state.Attempts.Add(attempt);
        db.SnapshotOrchestrationRuns.Add(state);
        await db.SaveChangesAsync();
        return (state, attempt, prepared, acknowledgement);
    }

    private static ControlDbContext Db() => new(new DbContextOptionsBuilder<ControlDbContext>()
        .UseInMemoryDatabase("coordinated-snapshot-" + Guid.NewGuid().ToString("N")).Options);

    private static CitusPhysicalTopologySnapshot SnapshotTopology()
    {
        var node = TopologyNode(withTablespace: false);
        PhysicalTopologyGroup[] groups = [new(0, node, [])];
        return new(2, groups, CitusPhysicalTopologyCollector.Fingerprint(groups), DateTimeOffset.UtcNow);
    }

    private static CoordinatedSnapshotOrchestrator Orchestrator(ControlDbContext db) =>
        new(db, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            Options.Create(new CitusClusterChangesBlockOptions()), Options.Create(new CoordinatedSnapshotOptions()),
            TimeProvider.System, new PermissiveRecoveryFeatureGate());

    private sealed class KeyResolver : IManifestKeyResolver
    {
        public bool TryResolve(string keyId, int keyVersion, out byte[] key)
        {
            key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
            return keyId == "test-key" && keyVersion == 1;
        }
    }

    private sealed class RecordingProvider : ISnapshotProvider
    {
        public int CreateCalls { get; private set; }
        public int LookupCalls { get; private set; }
        public int InspectCalls { get; private set; }
        public SnapshotCreateAcknowledgement? LookupResult { get; init; }
        public SnapshotCreateObservation? Observation { get; init; }
        public SnapshotDeleteResult? DeleteResult { get; init; }
        public Exception? DeleteException { get; init; }
        public SnapshotProviderCapabilities Capabilities { get; } = new("test", true, true, true, true, false, true, 1, 50, 64);
        public Task<SnapshotPrepareResult> PrepareAsync(SnapshotPrepareRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SnapshotCreateAcknowledgement?> LookupCreateAsync(SnapshotPrepareResult prepared, CancellationToken cancellationToken)
        { LookupCalls++; return Task.FromResult(LookupResult); }
        public Task<SnapshotCreateObservation> InspectCreateAsync(SnapshotPrepareResult prepared, CancellationToken cancellationToken)
        { InspectCalls++; return Task.FromResult(Observation ?? new(prepared.RequestToken, false, Now, [], null)); }
        public Task<SnapshotCreateAcknowledgement> CreateAsync(SnapshotPrepareResult prepared, CancellationToken cancellationToken)
        { CreateCalls++; throw new InvalidOperationException("Create must never run during fenced adoption."); }
        public Task<SnapshotStatusResult> GetStatusAsync(SnapshotCreateAcknowledgement acknowledgement, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SnapshotDeleteResult> DeleteAsync(SnapshotCreateAcknowledgement acknowledgement, CancellationToken cancellationToken)
        {
            if (DeleteException is not null) throw DeleteException;
            return Task.FromResult(DeleteResult ?? new(Now, acknowledgement.Snapshots.Select(x => x.SnapshotId).ToArray(), [], []));
        }
        public Task<SnapshotDeleteResult> DeleteIncompleteCreateAsync(SnapshotPrepareResult prepared, CancellationToken cancellationToken)
        {
            if (DeleteException is not null) throw DeleteException;
            return Task.FromResult(DeleteResult ?? new(Now, [], [], []));
        }
    }

    private sealed class BoundaryProvider(string boundary, CancellationTokenSource cancellation) : ISnapshotProvider
    {
        public SnapshotProviderCapabilities Capabilities { get; } =
            new("test", true, true, true, true, false, true, 1, 50, 64);

        public Task<SnapshotPrepareResult> PrepareAsync(SnapshotPrepareRequest request, CancellationToken ct)
        {
            var prepared = request.Node.RequiredVolumes.Select((x, index) =>
                new SnapshotPreparedVolume(x.VolumeId, $"/dev/test{index}", x.Roles.Contains(SnapshotVolumeRole.Root), x.Roles)
                { Tablespaces = x.Tablespaces }).ToArray();
            return Task.FromResult(new SnapshotPrepareResult("test", "test-region", "test-account",
                SnapshotProviderRules.CreateRequestToken(request), SnapshotProviderRules.CreateInputHash(request),
                request, prepared, [], false));
        }

        public Task<SnapshotCreateAcknowledgement> CreateAsync(SnapshotPrepareResult prepared, CancellationToken ct)
        {
            if (boundary == "create")
            {
                cancellation.Cancel();
                throw new OperationCanceledException(ct);
            }
            var acknowledgement = Acknowledgement(prepared);
            if (boundary == "ack") cancellation.Cancel();
            return Task.FromResult(acknowledgement);
        }

        public Task<SnapshotCreateAcknowledgement?> LookupCreateAsync(SnapshotPrepareResult prepared, CancellationToken ct) =>
            Task.FromResult<SnapshotCreateAcknowledgement?>(null);
        public Task<SnapshotCreateObservation> InspectCreateAsync(SnapshotPrepareResult prepared, CancellationToken ct) =>
            Task.FromResult(new SnapshotCreateObservation(prepared.RequestToken, false, Now, [], null));
        public Task<SnapshotStatusResult> GetStatusAsync(SnapshotCreateAcknowledgement acknowledgement, CancellationToken ct) =>
            Task.FromResult(new SnapshotStatusResult(SnapshotSetStatus.Pending, Now, acknowledgement.Snapshots, null));
        public Task<SnapshotDeleteResult> DeleteAsync(SnapshotCreateAcknowledgement acknowledgement, CancellationToken ct) =>
            Task.FromResult(new SnapshotDeleteResult(Now, acknowledgement.Snapshots.Select(x => x.SnapshotId).ToArray(), [], []));
        public Task<SnapshotDeleteResult> DeleteIncompleteCreateAsync(SnapshotPrepareResult prepared, CancellationToken ct) =>
            Task.FromResult(new SnapshotDeleteResult(Now, [], [], []));
    }

    private sealed class StaticTopologyService(CitusPhysicalTopologySnapshot topology) : ICitusPhysicalTopologyService
    {
        public Task<CitusPhysicalTopologySnapshot> GetAsync(Guid clusterId, CancellationToken cancellationToken) =>
            Task.FromResult(topology);
    }

    private sealed class StaticTargetSource(SnapshotConfiguredNodeTarget target) : ISnapshotTargetProfileSource
    {
        public string Provider => "test";
        public IReadOnlyList<SnapshotConfiguredNodeTarget> GetTargets(Guid profileId, Guid clusterId) => [target];
    }

    private sealed class BoundaryBlockService : ICitusClusterChangesBlockService
    {
        private readonly ControlDbContext _db;
        private readonly string _boundary;
        private readonly CancellationTokenSource _cancellation;

        public BoundaryBlockService(ControlDbContext db, string boundary, CancellationTokenSource cancellation)
        {
            _db = db; _boundary = boundary; _cancellation = cancellation;
        }

        public int ReleaseCalls { get; private set; }

        public async Task<IAsyncDisposable> AcquireAsync(Guid clusterId, Guid runId, string ownerInstanceId,
            Guid actorId, CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow;
            var row = new SnapshotBlockOperation
            {
                ClusterId = clusterId, RunId = runId, OwnerInstanceId = ownerInstanceId,
                InputHash = new string('f', 64), Phase = SnapshotBlockPhase.Active,
                RequestorPid = 777, TimeoutMilliseconds = 60_000, HeartbeatAt = now,
                DeadlineAt = now.AddSeconds(60), StartedAt = now, BlockStartTime = now
            };
            _db.SnapshotBlockOperations.Add(row);
            await _db.SaveChangesAsync(CancellationToken.None);
            var handle = new BoundaryHandle(this, row);
            if (_boundary == "block")
            {
                _cancellation.Cancel();
                await handle.DisposeAsync();
                throw new OperationCanceledException(ct);
            }
            return handle;
        }

        public async Task<ClusterChangesBlockStatus> StatusAsync(Guid clusterId, CancellationToken ct)
        {
            var active = await _db.SnapshotBlockOperations.AsNoTracking()
                .AnyAsync(x => x.ClusterId == clusterId && x.Phase != SnapshotBlockPhase.Inactive, ct);
            return active
                ? new(CitusClusterChangeBlockState.Active, 778, 777, DateTimeOffset.UtcNow, 60_000, 1)
                : new(CitusClusterChangeBlockState.Inactive, null, null, null, null, null);
        }

        public Task<SnapshotBlockEmergencyPrepared> PrepareEmergencyAsync(Guid clusterId, Guid? runId,
            Guid actorId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ClusterChangesBlockStatus> ConfirmEmergencyAsync(Guid clusterId, Guid challengeId,
            string confirmation, bool acknowledgeUnowned, Guid actorId, CancellationToken ct) =>
            throw new NotSupportedException();

        private sealed class BoundaryHandle(BoundaryBlockService owner, SnapshotBlockOperation row) : IAsyncDisposable
        {
            private int _disposed;
            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                owner.ReleaseCalls++;
                row.Phase = SnapshotBlockPhase.Inactive;
                row.CompletedAt = DateTimeOffset.UtcNow;
                await owner._db.SaveChangesAsync(CancellationToken.None);
            }
        }
    }

    private sealed class TestLeases : IPhysicalBackupLeaseService
    {
        public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey, Guid runId,
            string ownerInstanceId, CancellationToken cancellationToken) =>
            Task.FromResult<IPhysicalBackupLeaseHandle?>(new Handle());
        private sealed class Handle : IPhysicalBackupLeaseHandle
        {
            public CancellationToken LeaseLost => CancellationToken.None;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
