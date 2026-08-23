using System.Text.Json;
using CitusManager.Domain;
using CitusManager.Services;
using CitusManager.Services.Manifests;
using Xunit;

namespace CitusManager.Tests;

public sealed class PhysicalRestorePlanTests
{
    [Fact]
    public void Canonical_plan_hash_is_deterministic_and_mapping_change_changes_bytes()
    {
        var plan = Plan([Node(0), Node(1)]);
        Assert.Equal(PhysicalRestorePlanService.Canonical(plan), PhysicalRestorePlanService.Canonical(plan));
        Assert.NotEqual(PhysicalRestorePlanService.Canonical(plan),
            PhysicalRestorePlanService.Canonical(plan with { Nodes = [Node(0), Node(2)] }));
    }

    [Fact]
    public void Mapping_requires_exact_mandatory_groups_and_coordinator_and_is_bounded()
    {
        var manifest = Manifest([ManifestNode(0, "coordinator"), ManifestNode(1, "worker")]);
        PhysicalRestorePlanService.ValidateMappingShape([Mapping(0), Mapping(1)], manifest);
        Assert.Throws<ArgumentException>(() => PhysicalRestorePlanService.ValidateMappingShape([Mapping(1)], manifest));
        Assert.Throws<ArgumentException>(() => PhysicalRestorePlanService.ValidateMappingShape(
            Enumerable.Range(0, 1_001).Select(Mapping).ToArray(), Manifest(Enumerable.Range(0, 1_001)
                .Select(x => ManifestNode(x, x == 0 ? "coordinator" : "worker")).ToArray())));
    }

    [Fact]
    public void Duplicate_host_instance_directory_or_service_fails_closed()
    {
        var first = Node(0);
        Assert.Throws<InvalidOperationException>(() => PhysicalRestorePlanService.EnsureUniqueTargets(
            [first, Node(1) with { TargetHostId = first.TargetHostId }]));
        Assert.Throws<InvalidOperationException>(() => PhysicalRestorePlanService.EnsureUniqueTargets(
            [first, Node(1) with { TargetDataDirectoryHash = first.TargetDataDirectoryHash }]));
    }

    [Theory]
    [InlineData("16.4", "14.2", true)]
    [InlineData("15.9", "14.2", false)]
    [InlineData("16.4", "13.6", false)]
    public void PostgreSql_and_Citus_major_compatibility_is_fail_closed(string postgres, string citus, bool valid)
    {
        var target = new ClusterProfile { Name = "target", Host = "target", PostgreSqlVersion = postgres, CitusVersion = citus };
        var manifest = Manifest([ManifestNode(0, "coordinator")]);
        if (valid) PhysicalRestorePlanService.EnsureCompatibility(target, manifest);
        else Assert.Throws<InvalidOperationException>(() => PhysicalRestorePlanService.EnsureCompatibility(target, manifest));
    }

    [Fact]
    public void Confirmation_is_bound_expires_and_cannot_be_replayed()
    {
        var now = DateTimeOffset.Parse("2026-08-22T00:00:00Z");
        var actor = Guid.NewGuid(); var point = Guid.NewGuid(); var target = Guid.NewGuid();
        const string phrase = "RESTORE-random"; const string planHash = "abc";
        var expiry = now.AddMinutes(15);
        var run = new RestoreRun
        {
            Status = RestoreRunStatus.Planned, Engine = BackupEngine.PhysicalPitr,
            RecoveryPointId = point, TargetClusterId = target, RequestedBy = actor,
            RestorePlanHash = planHash, ConfirmationChallengeExpiresAt = expiry,
            ConfirmationChallengeHash = PhysicalRestorePlanService.ConfirmationDigest(
                phrase, planHash, point, target, actor, expiry)
        };
        Assert.True(PhysicalRestorePlanService.IsConfirmationValid(run, phrase, actor, now));
        Assert.False(PhysicalRestorePlanService.IsConfirmationValid(run, phrase + "x", actor, now));
        Assert.False(PhysicalRestorePlanService.IsConfirmationValid(run, phrase, Guid.NewGuid(), now));
        Assert.False(PhysicalRestorePlanService.IsConfirmationValid(run, phrase, actor, expiry));
        run.ConfirmationChallengeUsedAt = now;
        Assert.False(PhysicalRestorePlanService.IsConfirmationValid(run, phrase, actor, now));
    }

    private static PhysicalRestoreTargetMappingV1 Mapping(int group) => new(group, Guid.NewGuid(),
        $"pg-{group}", new string((char)('A' + group % 20), 64), $"pg-{group}", []);

    private static PhysicalRestorePlanNodeV1 Node(int group) => new(group, group == 0 ? "coordinator" : "worker",
        Guid.NewGuid(), "PgBackRest", "repo", "stanza", $"set-{group}", $"100{group}", 1, 16,
        Guid.NewGuid(), $"host-{group}", $"pg-{group}", $"pg-{group}",
        new string((char)('A' + group % 20), 64), $"200{group}", 1, [], DateTimeOffset.UnixEpoch);

    private static PhysicalRestorePlanV1 Plan(IReadOnlyList<PhysicalRestorePlanNodeV1> nodes) => new(1,
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Guid.Parse("22222222-2222-2222-2222-222222222222"),
        Guid.Parse("33333333-3333-3333-3333-333333333333"), "rp", "0/10", new string('a', 64),
        "sha256:topology", 16, "14.2", true, true, DateTimeOffset.UnixEpoch, new string('b', 64), nodes);

    private static ManifestNodeBackup ManifestNode(int group, string role) => new()
    {
        CitusGroupId = group, LogicalRole = role, SourceRole = "primary", SystemIdentifier = $"100{group}",
        TimelineId = 1, PostgresMajor = 16, Provider = "PgBackRest", RepositoryId = "repo", Stanza = "stanza",
        BackupSetId = $"set-{group}", BackupType = "Full", BackupStartLsn = "0/1", BackupStopLsn = "0/2",
        WalCoverageProbeLsn = "0/3", WalCoverageSegment = "000000010000000000000001", Tablespaces = [],
        ProviderMetadataSha256 = new string('a', 64)
    };

    private static ManifestV2 Manifest(IReadOnlyList<ManifestNodeBackup> nodes) => new()
    {
        Format = "citus-manager-backup", FormatVersion = 2, BackupId = Guid.NewGuid(),
        OperationKind = "ClusterRecoveryPoint", Engine = "PhysicalPitr", ConsistencyClass = "ClusterRestorePoint",
        CreatedAt = DateTimeOffset.UnixEpoch,
        Cluster = new ManifestCluster
        {
            ClusterId = Guid.NewGuid(), Name = "source", PostgresMajor = 16, CitusVersion = "14.2", DatabaseName = "db",
            TopologyFingerprint = "sha256:topology", TopologySnapshot = new ManifestTopologySnapshot
            {
                Coordinator = JsonSerializer.SerializeToElement(new { group = 0 }), Nodes = [], DistributedTables = [],
                ReferenceTables = [], ColocationGroups = []
            }
        },
        RecoveryPoint = new ManifestRecoveryPoint { Name = "rp", CoordinatorLsn = "0/10", CreatedAt = DateTimeOffset.UnixEpoch },
        RecoverySet = new ManifestRecoverySet { MandatoryGroupCount = nodes.Count, CoveredGroupCount = nodes.Count, Complete = true, Nodes = nodes },
        Artifacts = [], Validation = new ManifestValidation { PreflightPassed = true, WalCoveragePassed = true, ArtifactValidationPassed = true },
        Compatibility = new ManifestCompatibility { PhysicalRestoreRequiresSamePostgresMajor = true,
            RequiredPostgresMajor = 16, RequiredCitusVersion = "14.2", RequiredAgentMinimumVersion = "1.0.0" },
        Security = new ManifestSecurity { ManifestKeyId = "key", ManifestKeyVersion = 1, ContainsSecrets = false },
        Signature = new ManifestSignature { Algorithm = "HMAC-SHA256", Value = "signature" }
    };
}
