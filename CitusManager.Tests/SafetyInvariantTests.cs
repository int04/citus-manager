using CitusManager.Security;
using CitusManager.Agent;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed class SafetyInvariantTests : IDisposable
{
    private const string FixtureResource = "CitusManager.Tests.Fixtures.manifest.v1.json";
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "citus-manager-safety-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    [Trait("SafetyInvariant", "MissingMandatoryWorker")]
    public async Task MissingMandatoryWorker_CannotBecomeRestorable()
    {
        var now = new DateTimeOffset(2026, 8, 23, 0, 0, 0, TimeSpan.Zero);
        var clusterId = Guid.NewGuid(); var runId = Guid.NewGuid(); var operationId = Guid.NewGuid();
        var groups = new[] { CoverageGroup(0, "sys-coordinator"), CoverageGroup(1, "sys-worker") };
        var eligibility = CoverageTopology(groups, now.AddMinutes(-1));
        var capture = CoverageTopology(groups, now);
        var run = new BackupRun
        {
            Id = runId,
            ClusterId = clusterId,
            PolicySnapshotJson = "{}",
            Engine = CitusManager.Domain.BackupEngine.PhysicalPitr,
            Status = BackupRunStatus.Succeeded,
            Restorability = BackupRestorability.Incomplete,
            RecoverySetComplete = false,
            MandatoryNodeGroupCount = 2,
            CompletedMandatoryNodeGroupCount = 1,
            CurrentPhase = "CoverageRejected"
        };
        var candidate = CoveredCandidate(run, groups[0], now);
        run.Nodes.Add(candidate.Node);
        var request = new RecoveryCoverageValidationRequestV1(1, runId, operationId, eligibility, capture);
        var report = RecoveryCoverageValidator.Validate(new RecoveryCoverageValidationInput(request, clusterId,
            eligibility.Fingerprint, "0/1000000", now, 2, groups, [candidate], "invariant-input"));

        Assert.False(report.Passed);
        Assert.Equal(2, report.MandatoryGroupCount);
        Assert.Equal(1, report.CoveredGroupCount);
        Assert.Contains(report.Issues, x => x.Code == "MandatoryGroupMissing" && x.CitusGroupId == 1);
        Assert.False(run.RecoverySetComplete);
        Assert.Equal("Incomplete", BackupService.MapProgress(run).Restorability);

        await using var db = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>()
            .UseInMemoryDatabase("missing-worker-invariant-" + Guid.NewGuid().ToString("N")).Options);
        var cluster = new ClusterProfile { Id = clusterId, Name = "source", Host = "db", Database = "postgres", IsEnabled = true };
        run.Cluster = cluster;
        run.DestinationCopies.Add(new BackupDestinationCopy
        {
            StorageProfileId = Guid.NewGuid(),
            StorageProfileVersion = 1,
            ProtectedStorageSnapshot = "{}"
        });
        run.Steps.Add(new BackupRunStep
        {
            Sequence = 1,
            Name = RecoveryCoverageValidationService.StepName,
            Status = "EvidenceRejected",
            DetailJson = JsonSerializer.Serialize(new { kind = "RecoveryCoverageValidationReportV1", inputHash = report.InputSha256, report })
        });
        db.Clusters.Add(cluster); db.BackupRuns.Add(run); await db.SaveChangesAsync();
        var manifests = new PhysicalRecoveryPointManifestService(db, null!, null!, null!, null!,
            new InvariantLeases(), new FixedTimeProvider(now));

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => manifests.CommitAsync(
            new CommitPhysicalRecoveryPointRequestV1(1, runId, operationId, "missing-worker-invariant"), CancellationToken.None));
        Assert.Contains("PASSED recovery coverage", rejected.Message);
        Assert.Empty(await db.ClusterRecoveryPoints.ToListAsync());
        Assert.False((await db.BackupRuns.SingleAsync()).RecoverySetComplete);
    }

    [Fact]
    [Trait("SafetyInvariant", "SnapshotBlockCleanup")]
    [Trait("ImplementationIssue", "BR-0701,BR-0703")]
    public async Task SnapshotBlock_AlwaysUnblocksOnCancellation()
    {
        await using var db = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>()
            .UseInMemoryDatabase("snapshot-block-invariant-" + Guid.NewGuid().ToString("N")).Options);
        var cluster = new ClusterProfile { Name = "cluster", Host = "db", Database = "postgres", IsEnabled = true };
        db.Clusters.Add(cluster);
        await db.SaveChangesAsync();
        var database = new InvariantBlockDatabase();
        var options = Options.Create(new CitusClusterChangesBlockOptions
        {
            BlockTimeoutMilliseconds = 60_000,
            SnapshotAcknowledgementBudgetMilliseconds = 30_000,
            SafetyMarginMilliseconds = 10_000,
            CleanupTimeoutSeconds = 5
        });
        var service = new CitusClusterChangesBlockService(db, database, new InvariantLeases(),
            options, TimeProvider.System, null!);
        using var cancelled = new CancellationTokenSource();
        var handle = await service.AcquireAsync(cluster.Id, Guid.NewGuid(), "invariant-owner",
            Guid.NewGuid(), cancelled.Token);

        cancelled.Cancel();
        await handle.DisposeAsync();

        Assert.True(database.Status.IsInactive);
        Assert.Equal(1, database.ReleaseCalls);
        Assert.False(database.ReleaseTokenWasCancelled);
        var durable = await db.SnapshotBlockOperations.SingleAsync();
        Assert.Equal(SnapshotBlockPhase.Inactive, durable.Phase);
        Assert.NotNull(durable.CompletedAt);
    }

    [Fact]
    [Trait("SafetyInvariant", "ExactPhysicalBackupSet")]
    [Trait("ImplementationIssue", "BR-0602")]
    public void PhysicalRestore_CannotUseLatestImplicitly()
    {
        Assert.Contains(AgentProcessOperation.PhysicalPgBackRestRestore,
            Enum.GetValues<AgentProcessOperation>());
        Assert.DoesNotContain(typeof(AgentProcessRequest).GetProperties(), property =>
            property.Name.Contains("Command", StringComparison.OrdinalIgnoreCase) ||
            property.Name.Contains("Arguments", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("BackupSet", typeof(AgentProcessRequest).GetProperties().Select(x => x.Name));
    }

    [Fact]
    [Trait("SafetyInvariant", "RestoreConfirmationBinding")]
    public async Task RestorePlanMutation_InvalidatesConfirmation()
    {
        var now = new DateTimeOffset(2026, 8, 23, 1, 0, 0, TimeSpan.Zero);
        var actor = Guid.NewGuid(); var point = Guid.NewGuid(); var source = Guid.NewGuid(); var target = Guid.NewGuid();
        var sourceSet = Guid.NewGuid(); var agent = Guid.NewGuid();
        var node = new PhysicalRestorePlanNodeV1(0, "coordinator", sourceSet, "PgBackRest", "repo", "stanza",
            "set-exact", "sys-source", 1, 16, agent, "host-target", "pg-main", "pg-main", new string('a', 64),
            "sys-empty-target", 1, [], now, [], 1, "source.internal", 5432, "target.internal", 5432);
        var plan = new PhysicalRestorePlanV1(1, point, source, target, "rp-invariant", "0/1000000",
            new string('b', 64), "topology", 16, "14.2", true, true, now, new string('c', 64), [node]);
        var originalBytes = PhysicalRestorePlanService.Canonical(plan);
        var originalHash = Convert.ToHexStringLower(SHA256.HashData(originalBytes));
        const string phrase = "RESTORE-bound-invariant";
        var expiry = now.AddMinutes(15);
        var run = new RestoreRun
        {
            Id = Guid.NewGuid(),
            BackupRunId = Guid.NewGuid(),
            SourceClusterId = source,
            TargetClusterId = target,
            Engine = CitusManager.Domain.BackupEngine.PhysicalPitr,
            RecoveryPointId = point,
            Status = RestoreRunStatus.Planned,
            CurrentPhase = "PlanCreated",
            RequestedBy = actor,
            RestorePlanJson = Encoding.UTF8.GetString(originalBytes),
            RestorePlanHash = originalHash,
            ConfirmationChallengeExpiresAt = expiry,
            ConfirmationChallengeHash = PhysicalRestorePlanService.ConfirmationDigest(
                phrase, originalHash, point, target, actor, expiry),
            Nodes = [new RestoreRunNode { CitusGroupId = 0, SourceBackupSetId = sourceSet,
                TargetAgentId = agent, TargetInstanceId = "pg-main", Status = NodeOperationStatus.Pending }]
        };
        Assert.True(PhysicalRestorePlanService.IsConfirmationValid(run, phrase, actor, now));

        // Attacker rewrites a meaningful exact-set binding and even recomputes the plan hash. The already-issued
        // confirmation remains bound to the original immutable hash and must be unusable.
        var mutated = plan with { Nodes = [node with { BackupSetId = "set-attacker-substitution" }] };
        var mutatedBytes = PhysicalRestorePlanService.Canonical(mutated);
        run.RestorePlanJson = Encoding.UTF8.GetString(mutatedBytes);
        run.RestorePlanHash = Convert.ToHexStringLower(SHA256.HashData(mutatedBytes));

        await using var db = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>()
            .UseInMemoryDatabase("restore-confirmation-invariant-" + Guid.NewGuid().ToString("N")).Options);
        db.RestoreRuns.Add(run); await db.SaveChangesAsync();
        var service = new PhysicalRestorePlanService(db, null!, null!, null!, new ConfigurationBuilder().Build(),
            new FixedTimeProvider(now), null!);

        Assert.False(await service.VerifyAndConsumeConfirmationAsync(run.Id, phrase, actor, CancellationToken.None));
        db.ChangeTracker.Clear();
        var persisted = await db.RestoreRuns.Include(x => x.Nodes).SingleAsync(x => x.Id == run.Id);
        Assert.Equal(RestoreRunStatus.Planned, persisted.Status);
        Assert.Equal("PlanCreated", persisted.CurrentPhase);
        Assert.Null(persisted.ConfirmationChallengeUsedAt);
        Assert.False(persisted.DestructiveActionAcknowledged);
        Assert.All(persisted.Nodes, x => Assert.Equal(NodeOperationStatus.Pending, x.Status));
    }

    [Fact]
    [Trait("SafetyInvariant", "ManifestV1Compatibility")]
    [Trait("ImplementationIssue", "BR-0003")]
    public async Task ManifestV1_RemainsReadable()
    {
        Directory.CreateDirectory(_root);
        var storage = new LocalBackupStorageProvider(new LocalBackupStorageOptions(_root));
        await using var fixture = typeof(SafetyInvariantTests).Assembly.GetManifestResourceStream(FixtureResource)
            ?? throw new InvalidOperationException($"Embedded fixture '{FixtureResource}' was not found.");
        const string manifestKey = "legacy/manifest.v1.json";
        await storage.WriteAsync(
            manifestKey,
            fixture,
            fixture.Length,
            "application/vnd.citus-manager.backup-manifest+json",
            CancellationToken.None);

        var reader = new BackupArtifactReader(new FixtureSecretProtector());
        var manifest = await reader.ReadManifestAsync(manifestKey, storage, CancellationToken.None);

        Assert.Equal(1, manifest.FormatVersion);
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", manifest.ArchiveSha256);
        Assert.Empty(manifest.Objects);
        Assert.Equal("legacy-fixture", manifest.CitusMetadata?.GetProperty("cluster").GetString());
    }

    private static RecoveryCoverageTopologyGroupV1 CoverageGroup(int groupId, string systemIdentifier) =>
        new(groupId, systemIdentifier, 1, 16);

    private static CitusPhysicalTopologySnapshot CoverageTopology(
        IReadOnlyList<RecoveryCoverageTopologyGroupV1> groups, DateTimeOffset observedAt)
    {
        var physical = groups.Select(group => new PhysicalTopologyGroup(group.CitusGroupId,
            new PhysicalTopologyNode(group.CitusGroupId + 100, group.CitusGroupId,
                $"node-{group.CitusGroupId}.internal", 5432, "primary", PhysicalNodeCandidateKind.ActivePrimary,
                $"pg-{group.CitusGroupId}", group.SystemIdentifier, group.TimelineId, group.PostgresMajor,
                [], observedAt, null), [])).ToArray();
        return new(2, physical, CitusPhysicalTopologyCollector.Fingerprint(physical), observedAt);
    }

    private static RecoveryCoverageCandidate CoveredCandidate(BackupRun run,
        RecoveryCoverageTopologyGroupV1 group, DateTimeOffset point)
    {
        var agentId = Guid.NewGuid();
        var node = new BackupRunNode
        {
            Id = 1,
            BackupRunId = run.Id,
            BackupRun = run,
            CitusGroupId = group.CitusGroupId,
            Status = NodeOperationStatus.Succeeded,
            AgentId = agentId,
            InstanceId = "pg-0",
            SystemIdentifier = group.SystemIdentifier,
            TimelineId = group.TimelineId,
            PostgresMajor = group.PostgresMajor,
            ProviderBackupSetId = "set-0",
            ProviderStanza = "stanza-0",
            BackupStopLsn = "0/F00000",
            WalCoverageProbeLsn = "0/1800000",
            WalCoverageSegment = "000000010000000000000001"
        };
        var set = new NodeBackupSet
        {
            Id = Guid.NewGuid(),
            ClusterId = run.ClusterId,
            CitusGroupId = group.CitusGroupId,
            Provider = "PgBackRest",
            ProviderRepositoryId = "repo-main",
            ProviderStanza = "stanza-0",
            ProviderBackupSetId = "set-0",
            SystemIdentifier = group.SystemIdentifier,
            TimelineId = 1,
            PostgresMajor = 16,
            Origin = NodeBackupSetOrigin.ManagerCreated,
            IsCurrentlyAvailable = true,
            CompletedAt = point.AddMinutes(-5),
            BackupStopLsn = "0/F00000"
        };
        var observation = new NodeBackupSetReconciliationObservation
        {
            NodeBackupSetId = set.Id,
            ExistsAtProvider = true,
            ObservedAt = point.AddMinutes(1),
            ObservedSystemIdentifier = group.SystemIdentifier,
            ObservedTimelineId = 1,
            ObservedPostgresMajor = 16
        };
        var payload = new CaptureWalCoverageProbePayloadV1(node.InstanceId, "repo-main", "stanza-0",
            group.SystemIdentifier, 1, 16, "0/1000000", node.Id, false, 300, 1000);
        var result = new CaptureWalCoverageProbeResultV1(1, node.InstanceId, "repo-main", "stanza-0", node.Id,
            "0/1000000", "0/1800000", "000000010000000000000001", 1, group.SystemIdentifier, 16,
            false, null, "000000010000000000000001", "000000010000000000000001", point.AddMinutes(1), 1);
        return new(node, set, observation, Guid.NewGuid(), payload, result, "repo-main", "stanza-0",
            1, agentId, 1, 1);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FixtureSecretProtector : IBackupSecretProtector
    {
        private static readonly byte[] DataKey = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();

        public string Protect(string value) => throw new NotSupportedException();

        public string Unprotect(string protectedValue) => throw new NotSupportedException();

        public string ProtectBytes(ReadOnlySpan<byte> value) => throw new NotSupportedException();

        public byte[] UnprotectBytes(string protectedValue) =>
            protectedValue == "fixture-v1-data-key"
                ? DataKey.ToArray()
                : throw new InvalidOperationException("Unexpected fixture key identifier.");
    }

    private sealed class InvariantBlockDatabase : ICitusClusterChangesBlockDatabase
    {
        public int ReleaseCalls { get; private set; }
        public bool ReleaseTokenWasCancelled { get; private set; }
        public ClusterChangesBlockStatus Status { get; private set; } =
            new(CitusClusterChangeBlockState.Inactive, null, null, null, null, null);

        public bool IsConfiguredFor(ClusterProfile cluster) => true;
        public Task<ClusterChangesBlockStatus> GetStatusAsync(ClusterProfile cluster, CancellationToken ct) =>
            Task.FromResult(Status);
        public async Task<ClusterChangesBlockStatus> AcquireAsync(ClusterProfile cluster, int timeoutMilliseconds,
            Func<SnapshotBlockPreparedEvidence, CancellationToken, Task> beforeBlock, CancellationToken ct)
        {
            await beforeBlock(new(777), ct);
            Status = new(CitusClusterChangeBlockState.Active, 778, 777, DateTimeOffset.UtcNow,
                timeoutMilliseconds, 1);
            return Status;
        }
        public Task<ClusterChangesBlockStatus> ReleaseExpectedAsync(ClusterProfile cluster,
            SnapshotBlockOwnershipEvidence expected, CancellationToken ct)
        {
            ReleaseCalls++;
            ReleaseTokenWasCancelled = ct.IsCancellationRequested;
            Status = new(CitusClusterChangeBlockState.Inactive, null, null, null, null, null);
            return Task.FromResult(Status);
        }
    }

    private sealed class InvariantLeases : IPhysicalBackupLeaseService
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

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
